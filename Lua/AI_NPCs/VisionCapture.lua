--[[
	Server-authoritative room screenshot broker.

	The renderer remains AI_NPCs.RoomOnlyScreenshot. This module only chooses a
	capable peer, requests that existing capture, and transports its PNG base64
	back to the server for the server-owned Chat LLM request.
--]]

AI_NPC.VisionCapture = AI_NPC.VisionCapture or {}
local Broker = AI_NPC.VisionCapture

local PROTOCOL_VERSION = 2
local MESSAGE_PREFIX = "ai_npc_vision_capture_v2_"
local CAPABILITY_MESSAGE = MESSAGE_PREFIX .. "capability"
local REQUEST_MESSAGE = MESSAGE_PREFIX .. "request"
local RESULT_START_MESSAGE = MESSAGE_PREFIX .. "result_start"
local RESULT_CHUNK_MESSAGE = MESSAGE_PREFIX .. "result_chunk"
local RESULT_END_MESSAGE = MESSAGE_PREFIX .. "result_end"
local CANCEL_MESSAGE = MESSAGE_PREFIX .. "cancel"

local CAPTURE_TIMEOUT_MS = 3000
local UPLOAD_TIMEOUT_MS = 20000
local BASE64_CHUNK_SIZE = 900
-- RoomOnlyScreenshot already caps captures at 1.2 million pixels. This bound
-- leaves headroom for a poorly-compressing PNG plus base64 expansion while
-- preventing a selected client from growing an unbounded server buffer.
local MAX_BASE64_CHARS = 8 * 1024 * 1024
local MAX_CHUNKS = math.ceil(MAX_BASE64_CHARS / BASE64_CHUNK_SIZE)
local CHUNKS_PER_PUMP = 8
local CHUNK_PUMP_DELAY_MS = 10
local MAX_IMAGE_WIDTH = 2400
local MAX_IMAGE_HEIGHT = 800
local MAX_IMAGE_PIXELS = 1200000

local base64Values = {}
local SharedUtils = nil
do
	local alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/"
	for index = 1, #alphabet do base64Values[alphabet:sub(index, index)] = index - 1 end
end

local function ValidatePngBase64Header(value, requireFullValidation)
	if type(value) ~= "string" or #value < 32 or #value % 4 ~= 0 then
		return false, "invalid base64 length"
	end
	local bytes = {}
	for index = 1, 32, 4 do
		local first = base64Values[value:sub(index, index)]
		local second = base64Values[value:sub(index + 1, index + 1)]
		local thirdChar = value:sub(index + 2, index + 2)
		local fourthChar = value:sub(index + 3, index + 3)
		local third = thirdChar == "=" and 0 or base64Values[thirdChar]
		local fourth = fourthChar == "=" and 0 or base64Values[fourthChar]
		if first == nil or second == nil or third == nil or fourth == nil then
			return false, "invalid base64 alphabet"
		end
		local packed = first * 262144 + second * 4096 + third * 64 + fourth
		bytes[#bytes + 1] = math.floor(packed / 65536) % 256
		if thirdChar ~= "=" then bytes[#bytes + 1] = math.floor(packed / 256) % 256 end
		if fourthChar ~= "=" then bytes[#bytes + 1] = packed % 256 end
	end
	local signature = { 137, 80, 78, 71, 13, 10, 26, 10 }
	for index, expected in ipairs(signature) do
		if bytes[index] ~= expected then return false, "invalid PNG signature" end
	end
	if bytes[13] ~= 73 or bytes[14] ~= 72 or bytes[15] ~= 68 or bytes[16] ~= 82 then
		return false, "PNG did not begin with IHDR"
	end
	local function UInt32BE(offset)
		return bytes[offset] * 16777216 + bytes[offset + 1] * 65536 +
			bytes[offset + 2] * 256 + bytes[offset + 3]
	end
	local width, height = UInt32BE(17), UInt32BE(21)
	if width <= 0 or height <= 0 or width > MAX_IMAGE_WIDTH or height > MAX_IMAGE_HEIGHT or
		width * height > MAX_IMAGE_PIXELS
	then
		return false, "PNG dimensions exceeded RoomOnlyScreenshot limits"
	end
	local validatorAvailable, fullyValid = false, false
	if SharedUtils then
		validatorAvailable, fullyValid = pcall(function()
			return SharedUtils.IsValidPngBase64(value, MAX_BASE64_CHARS,
				MAX_IMAGE_WIDTH, MAX_IMAGE_HEIGHT, MAX_IMAGE_PIXELS)
		end)
	end
	if validatorAvailable and fullyValid ~= true then
		return false, "PNG data or chunk structure was invalid"
	end
	if requireFullValidation and not validatorAvailable then
		return false, "server PNG validator was unavailable"
	end
	return true, nil, width, height
end

-- Key capability advertisements by the connection used for the later targeted
-- request. A strong key avoids a Lua userdata wrapper being collected while the
-- corresponding C# client remains connected; stale connections are never
-- considered because source construction iterates the live ClientList.
local clientCapabilities = {}
local pendingRequests = {}
local activeRequest = nil
local nextRequestId = 0
local lastAutomaticProbeFingerprint = nil

local RoomOnlyScreenshot = nil
if CLIENT then
	pcall(LuaUserData.RegisterType, "AI_NPCs.RoomOnlyScreenshot")
	local bound, result = pcall(
		LuaUserData.CreateStatic, "AI_NPCs.RoomOnlyScreenshot", true)
	if bound then
		RoomOnlyScreenshot = result
		pcall(function()
			RoomOnlyScreenshot.DebugLog = AI_NPC.Config and AI_NPC.Config.DebugVision == true
		end)
	end
end

-- Uploaded bytes are untrusted until the server has fully decoded and walked
-- their PNG chunk structure. This existing shared utility validates transport
-- data only; RoomOnlyScreenshot remains the sole image renderer.
if LuaUserData then
	pcall(LuaUserData.RegisterType, "AI_NPCs.Utils")
	local bound, result = pcall(LuaUserData.CreateStatic, "AI_NPCs.Utils", true)
	if bound then SharedUtils = result end
end

local function IsManifestDigest(value)
	return type(value) == "string" and #value == 64 and
		value:match("^[0-9a-f]+$") ~= nil
end

local function ComputeLocalCaptureManifest()
	if not SharedUtils or type(AI_NPC.Path) ~= "string" or AI_NPC.Path == "" then
		return nil, "shared manifest helper or mod path was unavailable"
	end
	local ok, result = pcall(function()
		return SharedUtils.ComputeVisionCaptureManifestSha256(AI_NPC.Path)
	end)
	if not ok then
		return nil, "capture manifest calculation failed: " .. tostring(result)
	end
	local digest = tostring(result or "")
	if not IsManifestDigest(digest) then
		return nil, "capture manifest was missing or malformed"
	end
	return digest, nil
end

-- Calculate once per Lua load. LuaCs compiles/loads the corresponding C# code
-- before this autorun, and changing source bytes requires a Lua/C# restart to
-- affect execution. The server's independently calculated value is canonical.
local localCaptureManifestHash, localCaptureManifestError = ComputeLocalCaptureManifest()
local serverCaptureManifestHash = SERVER and localCaptureManifestHash or nil

local function Debug(message)
	if AI_NPC.Config and AI_NPC.Config.DebugVision then
		print("[AI_NPC Banter/Vision] " .. tostring(message))
	end
end

local function IsCurrent(request)
	if not request or request.completed then return false end
	if type(request.isCurrent) ~= "function" then return true end
	local ok, current = pcall(request.isCurrent)
	return ok and current == true
end

local function SafeTimer(callback, delay)
	if not Timer or type(Timer.Wait) ~= "function" then return false end
	return pcall(Timer.Wait, callback, delay)
end

local function SendToServer(name, writer)
	local ok, err = pcall(function()
		local message = Networking.Start(name)
		writer(message)
		Networking.Send(message)
	end)
	return ok, err
end

local function SendToClient(name, client, writer)
	if not client or not client.Connection then return false, "client connection unavailable" end
	local ok, err = pcall(function()
		local message = Networking.Start(name)
		writer(message)
		Networking.Send(message, client.Connection)
	end)
	return ok, err
end

local function ProviderDeclaresVisionSupport()
	local providers = AI_NPC.AI_Providers
	if type(providers) ~= "table" or type(providers.GetConfiguredProviderId) ~= "function" then
		return false
	end
	local ok, providerId = pcall(providers.GetConfiguredProviderId, "vision", AI_NPC.Config)
	if not ok or not providerId then return false end
	local provider = providers[providerId]
	local meta = type(provider) == "table" and provider.Meta or nil
	if type(meta) ~= "table" then return false end
	if type(meta.capabilities) == "table" and meta.capabilities.vision ~= nil then
		return meta.capabilities.vision == true
	end
	return type(meta.endpoints) == "table" and meta.endpoints.vision ~= nil
end

function Broker.GetModelVisionStatus()
	if not AI_NPC.Config or AI_NPC.Config.EnableVision ~= true then
		return { Result = "disabled", Message = "Vision capture is disabled by the server." }
	end
	if AI_NPC.Config.EnableAPI ~= true or AI_NPC.Config.EnableChat ~= true then
		return { Result = "disabled", Message = "Chat/API is disabled." }
	end
	if not ProviderDeclaresVisionSupport() then
		return { Result = "unsupported", Message = "The selected Chat provider does not support image input." }
	end
	local getter = AI_NPC.AI_Providers and AI_NPC.AI_Providers.GetCachedVisionCapability
	if type(getter) ~= "function" then
		return { Result = "untested", Message = "Vision capability has not been verified." }
	end
	local ok, status = pcall(getter, AI_NPC.Config)
	if not ok or type(status) ~= "table" then
		return { Result = "untested", Message = "Vision capability has not been verified." }
	end
	return status
end

function Broker.IsModelVisionReady()
	local status = Broker.GetModelVisionStatus()
	if status.Result == "supported" then return true, status end
	-- Reuse the existing model-specific vision probe. Do not hold a conversation
	-- open while it runs: this opportunity simply uses a normal topic, and a
	-- later opportunity can use vision after the cached fingerprint is supported.
	if (SERVER or (Game and Game.IsSingleplayer == true)) and
		status.Result == "untested" and status.Fingerprint and
		lastAutomaticProbeFingerprint ~= status.Fingerprint and
		AI_NPC.Bestiary and type(AI_NPC.Bestiary.TestVisionCapability) == "function"
	then
		local probeOk, started = pcall(AI_NPC.Bestiary.TestVisionCapability, nil, false)
		-- A busy/error return did not establish a test and must not permanently
		-- latch this exact model fingerprint out of later automatic retries.
		if probeOk and started ~= false then
			lastAutomaticProbeFingerprint = status.Fingerprint
		end
	end
	return false, status
end

local function LocalCaptureAvailable()
	local canCapture = AI_NPC.Globals and AI_NPC.Globals.CanCaptureRoomScreenshot
	if type(canCapture) ~= "function" then return false end
	local ok, available = pcall(canCapture)
	return ok and available == true
end

local function BuildCaptureSources()
	local sources = {}
	if LocalCaptureAvailable() then
		sources[#sources + 1] = { kind = "local" }
	end
	if not SERVER or not Game or Game.IsMultiplayer ~= true or not Client or not Client.ClientList then
		return sources
	end

	local ownerConnection = nil
	pcall(function() ownerConnection = Game.Server and Game.Server.OwnerConnection end)
	local ownerSource = nil
	local remoteSources = {}
	pcall(function()
		for client in Client.ClientList do
			local connection = client.Connection
			local capability = connection and clientCapabilities[connection] or nil
			if capability and capability.available == true and
				capability.compatibleBuild == true and connection
			then
				local source = { kind = "client", client = client }
				if ownerConnection and connection == ownerConnection then
					ownerSource = source
				else
					remoteSources[#remoteSources + 1] = source
				end
			end
		end
	end)
	-- The listen-server owner represents the server's graphical peer and is tried
	-- before the remaining capable clients. Dedicated servers simply have no
	-- owner capture source and begin with the first advertised client.
	if ownerSource then sources[#sources + 1] = ownerSource end
	for _, source in ipairs(remoteSources) do sources[#sources + 1] = source end
	return sources
end

function Broker.CanRequestCapture()
	local ready, status = Broker.IsModelVisionReady()
	if not ready then return false, status and status.Message or "Chat model vision is unavailable." end
	local sources = BuildCaptureSources()
	return #sources > 0, #sources > 0 and nil or "No compatible C# capture peer is available."
end

local function AllocateRequestId()
	for _ = 1, 1000000 do
		nextRequestId = (nextRequestId % 2147483000) + 1
		if not pendingRequests[nextRequestId] then return nextRequestId end
	end
	return nil
end

local function SendCancel(request, client)
	if not request or not client then return end
	SendToClient(CANCEL_MESSAGE, client, function(message)
		message.WriteByte(PROTOCOL_VERSION)
		message.WriteInt32(request.id)
	end)
end

local function IsSelectedClient(request, client)
	if not request or not client or not request.currentConnection then return false end
	local ok, connection = pcall(function() return client.Connection end)
	return ok and connection ~= nil and connection == request.currentConnection
end

local function FinishRequest(request, imageBase64, mime, err)
	if not request or request.completed then return end
	request.completed = true
	pendingRequests[request.id] = nil
	if activeRequest == request then activeRequest = nil end
	if request.currentClient then SendCancel(request, request.currentClient) end
	local callbackOk, callbackError = pcall(request.callback, imageBase64, mime, err)
	if not callbackOk then
		Debug("capture callback failed: " .. tostring(callbackError))
		if type(request.onCallbackError) == "function" then
			pcall(request.onCallbackError, callbackError)
		end
	end
end

local AttemptNextSource

local function RecordAttemptFailure(request, reason)
	request.errors[#request.errors + 1] = tostring(reason or "capture failed")
	if request.currentClient then SendCancel(request, request.currentClient) end
	request.currentClient = nil
	request.currentConnection = nil
	request.phase = nil
	request.chunks = nil
	request.receivedChars = 0
	request.nextSequence = 0
	AttemptNextSource(request)
end

local function ArmAttemptTimeout(request, token)
	local scheduled = SafeTimer(function()
		if request.completed or request.attemptToken ~= token or request.phase ~= "capture" then return end
		RecordAttemptFailure(request, "room screenshot timed out after 3 seconds")
	end, CAPTURE_TIMEOUT_MS)
	if not scheduled then
		RecordAttemptFailure(request, "room screenshot timeout scheduler is unavailable")
	end
end

local function AttemptLocalCapture(request, token)
	local capture = AI_NPC.Globals and AI_NPC.Globals.CaptureRoomScreenshot
	if type(capture) ~= "function" then
		RecordAttemptFailure(request, "server room capture bridge unavailable")
		return
	end
	local callbackCalled = false
	local ok, started = pcall(capture, request.character, {
		fileName = request.fileName,
		isCurrent = function()
			return request.attemptToken == token and IsCurrent(request)
		end
	}, function(imageBase64, err)
		if callbackCalled then return end
		callbackCalled = true
		if request.completed or request.attemptToken ~= token then return end
		if type(imageBase64) == "string" and imageBase64 ~= "" then
			local imageValid, imageError = false, "image exceeded the upload limit"
			if #imageBase64 <= MAX_BASE64_CHARS then
				imageValid, imageError = ValidatePngBase64Header(imageBase64)
			end
			if imageValid then
				FinishRequest(request, imageBase64, "image/png", nil)
			else
				RecordAttemptFailure(request, "server room screenshot was invalid: " ..
					tostring(imageError))
			end
		else
			RecordAttemptFailure(request, err or "server room capture failed")
		end
	end)
	if not ok then
		RecordAttemptFailure(request, "server room capture bridge failed: " .. tostring(started))
	elseif started == false and not callbackCalled then
		RecordAttemptFailure(request, "server room capture could not start")
	else
		ArmAttemptTimeout(request, token)
	end
end

local function AttemptClientCapture(request, source, token)
	request.currentClient = source.client
	request.currentConnection = source.client and source.client.Connection or nil
	local sent, sendError = SendToClient(REQUEST_MESSAGE, source.client, function(message)
		message.WriteByte(PROTOCOL_VERSION)
		message.WriteInt32(request.id)
		message.WriteUInt16(request.character.ID)
	end)
	if not sent then
		RecordAttemptFailure(request, "could not request client room capture: " .. tostring(sendError))
		return
	end
	ArmAttemptTimeout(request, token)
end

AttemptNextSource = function(request)
	if request.completed then return end
	if not IsCurrent(request) then
		FinishRequest(request, nil, nil, "vision conversation became stale")
		return
	end
	request.sourceIndex = request.sourceIndex + 1
	local source = request.sources[request.sourceIndex]
	if not source then
		FinishRequest(request, nil, nil,
			#request.errors > 0 and table.concat(request.errors, "; ") or "no capture source succeeded")
		return
	end
	request.attemptToken = request.attemptToken + 1
	request.phase = "capture"
	request.currentClient = nil
	request.currentConnection = nil
	local token = request.attemptToken
	if source.kind == "local" then
		AttemptLocalCapture(request, token)
	else
		AttemptClientCapture(request, source, token)
	end
end

function Broker.RequestCapture(character, options, callback)
	options = options or {}
	if not SERVER and not (Game and Game.IsSingleplayer == true) then return false end
	if not character or character.Removed or type(callback) ~= "function" then return false end
	local ready, reason = Broker.CanRequestCapture()
	if not ready then
		pcall(callback, nil, nil, reason or "vision capture is unavailable")
		return false
	end
	if activeRequest and not activeRequest.completed then
		pcall(callback, nil, nil, "another server vision capture is already running")
		return false
	end
	local requestId = AllocateRequestId()
	if not requestId then
		pcall(callback, nil, nil, "no server vision capture request ID was available")
		return false
	end
	local request = {
		id = requestId,
		character = character,
		fileName = tostring(options.fileName or "VisionBanterScreenshot.png"),
		callback = callback,
		onCallbackError = options.onCallbackError,
		isCurrent = options.isCurrent,
		sources = BuildCaptureSources(),
		sourceIndex = 0,
		attemptToken = 0,
		errors = {},
		completed = false
	}
	pendingRequests[requestId] = request
	activeRequest = request
	AttemptNextSource(request)
	return not request.completed, requestId
end

function Broker.CancelRequest(requestId, reason)
	local request = requestId and pendingRequests[requestId] or activeRequest
	if not request or request.completed then return false end
	FinishRequest(request, nil, nil, reason or "vision capture cancelled")
	return true
end

function Broker.CancelAll(reason)
	local requests = {}
	for _, request in pairs(pendingRequests) do requests[#requests + 1] = request end
	for _, request in ipairs(requests) do
		FinishRequest(request, nil, nil, reason or "all vision captures cancelled")
	end
	return #requests > 0
end

-- Server receives capability advertisements and only accepts upload traffic
-- from the exact client currently selected for that one-time request.
if SERVER and Game and Game.IsMultiplayer == true then
	Networking.Receive(CAPABILITY_MESSAGE, function(message, client)
		if not client then return end
		local connectionOk, connection = pcall(function() return client.Connection end)
		if not connectionOk or not connection then return end
		-- Every new advertisement replaces prior trust state. A truncated or
		-- malformed packet therefore cannot leave a stale accepted capability.
		clientCapabilities[connection] = {
			available = false,
			compatibleBuild = false,
			rendererAvailable = false
		}
		local ok, version, available, manifestHash = pcall(function()
			return message.ReadByte(), message.ReadByte(), message.ReadString()
		end)
		if not ok then return end
		local compatibleBuild = version == PROTOCOL_VERSION and
			available == 1 and IsManifestDigest(serverCaptureManifestHash) and
			IsManifestDigest(manifestHash) and manifestHash == serverCaptureManifestHash
		clientCapabilities[connection] = {
			available = compatibleBuild == true,
			compatibleBuild = compatibleBuild == true,
			rendererAvailable = available == 1,
			protocol = version,
			manifestHash = IsManifestDigest(manifestHash) and manifestHash or nil
		}
		if available == 1 and not compatibleBuild then
			local clientName = "unknown client"
			pcall(function() clientName = tostring(client.Name or clientName) end)
			Debug("ignoring client capture capability because its four-file build " ..
				"manifest did not match the server: " .. clientName)
		end
	end)

	Networking.Receive(RESULT_START_MESSAGE, function(message, client)
		local ok, version, requestId, succeeded = pcall(function()
			return message.ReadByte(), message.ReadInt32(), message.ReadByte()
		end)
		if not ok or version ~= PROTOCOL_VERSION then return end
		local request = pendingRequests[requestId]
		if not request or request.completed or not IsSelectedClient(request, client) or request.phase ~= "capture" then return end
		if not IsCurrent(request) then FinishRequest(request, nil, nil, "vision conversation became stale") return end
		if succeeded ~= 1 then
			local reasonOk, reason = pcall(function() return message.ReadString() end)
			RecordAttemptFailure(request, reasonOk and reason or "client room capture failed")
			return
		end
		local metadataOk, totalChars, chunkCount, mime = pcall(function()
			return message.ReadInt32(), message.ReadInt32(), message.ReadString()
		end)
		if not metadataOk or totalChars <= 0 or totalChars > MAX_BASE64_CHARS or
			chunkCount <= 0 or chunkCount > MAX_CHUNKS or
			chunkCount ~= math.ceil(totalChars / BASE64_CHUNK_SIZE) or mime ~= "image/png"
		then
			RecordAttemptFailure(request, "client room capture upload metadata was invalid")
			return
		end
		request.phase = "upload"
		request.totalChars = totalChars
		request.expectedChunks = chunkCount
		request.nextSequence = 0
		request.receivedChars = 0
		request.chunks = {}
		local token = request.attemptToken
		local scheduled = SafeTimer(function()
			if request.completed or request.attemptToken ~= token or request.phase ~= "upload" then return end
			RecordAttemptFailure(request, "client room screenshot upload timed out")
		end, UPLOAD_TIMEOUT_MS)
		if not scheduled then
			RecordAttemptFailure(request, "client room screenshot upload timeout scheduler is unavailable")
		end
	end)

	Networking.Receive(RESULT_CHUNK_MESSAGE, function(message, client)
		local ok, version, requestId, sequence, chunk = pcall(function()
			return message.ReadByte(), message.ReadInt32(), message.ReadInt32(), message.ReadString()
		end)
		if not ok or version ~= PROTOCOL_VERSION then return end
		local request = pendingRequests[requestId]
		if not request or request.completed or not IsSelectedClient(request, client) or request.phase ~= "upload" then return end
		local isLastChunk = sequence == request.expectedChunks - 1
		local expectedLength = math.min(BASE64_CHUNK_SIZE,
			request.totalChars - sequence * BASE64_CHUNK_SIZE)
		local alphabetInvalid = type(chunk) ~= "string" or
			chunk:find("[^A-Za-z0-9%+/=]") ~= nil or
			(not isLastChunk and chunk:find("=", 1, true) ~= nil) or
			(isLastChunk and chunk:match("^[A-Za-z0-9%+/]*=?=?$") == nil)
		if type(chunk) ~= "string" or #chunk <= 0 or #chunk > BASE64_CHUNK_SIZE or
			#chunk ~= expectedLength or alphabetInvalid or
			sequence ~= request.nextSequence or request.receivedChars + #chunk > request.totalChars
		then
			RecordAttemptFailure(request, "client room screenshot upload chunk was invalid")
			return
		end
		request.chunks[#request.chunks + 1] = chunk
		request.nextSequence = request.nextSequence + 1
		request.receivedChars = request.receivedChars + #chunk
	end)

	Networking.Receive(RESULT_END_MESSAGE, function(message, client)
		local ok, version, requestId = pcall(function()
			return message.ReadByte(), message.ReadInt32()
		end)
		if not ok or version ~= PROTOCOL_VERSION then return end
		local request = pendingRequests[requestId]
		if not request or request.completed or not IsSelectedClient(request, client) or request.phase ~= "upload" then return end
		if request.nextSequence ~= request.expectedChunks or request.receivedChars ~= request.totalChars then
			RecordAttemptFailure(request, "client room screenshot upload ended before all chunks arrived")
			return
		end
		local imageBase64 = table.concat(request.chunks)
		-- Every PNG produced by RoomOnlyScreenshot begins with this encoded PNG
		-- signature. Full image semantics remain the vision provider's concern.
		local imageValid, imageError = ValidatePngBase64Header(imageBase64, true)
		if #imageBase64 ~= request.totalChars or not imageValid then
			RecordAttemptFailure(request, "client room screenshot was invalid: " ..
				tostring(imageError or "length mismatch"))
			return
		end
		FinishRequest(request, imageBase64, "image/png", nil)
	end)
end

local activeClientCaptures = {}
local clientCaptureBusy = false

local function SendClientFailure(requestId, reason)
	SendToServer(RESULT_START_MESSAGE, function(message)
		message.WriteByte(PROTOCOL_VERSION)
		message.WriteInt32(requestId)
		message.WriteByte(0)
		message.WriteString(tostring(reason or "client room capture failed"))
	end)
end

local function UploadClientImage(requestId, imageBase64)
	if type(imageBase64) ~= "string" or imageBase64 == "" or #imageBase64 > MAX_BASE64_CHARS then
		SendClientFailure(requestId, "captured room image exceeded the upload limit")
		return
	end
	local chunkCount = math.ceil(#imageBase64 / BASE64_CHUNK_SIZE)
	local transfer = { cancelled = false, nextSequence = 0 }
	activeClientCaptures[requestId] = transfer
	local started = SendToServer(RESULT_START_MESSAGE, function(message)
		message.WriteByte(PROTOCOL_VERSION)
		message.WriteInt32(requestId)
		message.WriteByte(1)
		message.WriteInt32(#imageBase64)
		message.WriteInt32(chunkCount)
		message.WriteString("image/png")
	end)
	if not started then activeClientCaptures[requestId] = nil return end

	local function Pump()
		if transfer.cancelled or activeClientCaptures[requestId] ~= transfer then return end
		for _ = 1, CHUNKS_PER_PUMP do
			if transfer.nextSequence >= chunkCount then break end
			local sequence = transfer.nextSequence
			local first = sequence * BASE64_CHUNK_SIZE + 1
			local chunk = imageBase64:sub(first, first + BASE64_CHUNK_SIZE - 1)
			local sent = SendToServer(RESULT_CHUNK_MESSAGE, function(message)
				message.WriteByte(PROTOCOL_VERSION)
				message.WriteInt32(requestId)
				message.WriteInt32(sequence)
				message.WriteString(chunk)
			end)
			if not sent then activeClientCaptures[requestId] = nil return end
			transfer.nextSequence = sequence + 1
		end
		if transfer.nextSequence < chunkCount then
			if not SafeTimer(Pump, CHUNK_PUMP_DELAY_MS) then activeClientCaptures[requestId] = nil end
			return
		end
		SendToServer(RESULT_END_MESSAGE, function(message)
			message.WriteByte(PROTOCOL_VERSION)
			message.WriteInt32(requestId)
		end)
		activeClientCaptures[requestId] = nil
	end
	Pump()
end

local function CaptureForServer(requestId, character)
	if not RoomOnlyScreenshot then SendClientFailure(requestId, "C# room capture is unavailable") return end
	if clientCaptureBusy then SendClientFailure(requestId, "client room capture is busy") return end
	clientCaptureBusy = true
	local state = { reported = false, cancelled = false, rendererFinished = false }
	activeClientCaptures[requestId] = state
	local function Report(imageBase64, err)
		if state.reported then return end
		state.reported = true
		if state.cancelled then return end
		if imageBase64 then UploadClientImage(requestId, imageBase64)
		else SendClientFailure(requestId, err) end
	end
	local function RendererCompleted(imageBase64, err)
		if state.rendererFinished then return end
		state.rendererFinished = true
		clientCaptureBusy = false
		if activeClientCaptures[requestId] == state then
			activeClientCaptures[requestId] = nil
		end
		Report(imageBase64, err)
	end
	local captureOk, started = pcall(function()
		-- Reuse the existing renderer and all of its image dimensions, output scale,
		-- particles, labels, and pixel limits. Only disk persistence is disabled for
		-- this transient network capture.
		RoomOnlyScreenshot.DebugLog = AI_NPC.Config and AI_NPC.Config.DebugVision == true
		return RoomOnlyScreenshot.SaveRoomSized(character, "", 0, 1.0, false, function()
			local resultOk, lastOk, lastBase64, lastError = pcall(function()
				return RoomOnlyScreenshot.LastOk, RoomOnlyScreenshot.LastBase64,
					RoomOnlyScreenshot.LastError
			end)
			if resultOk and lastOk == true and type(lastBase64) == "string" and lastBase64 ~= "" then
				RendererCompleted(lastBase64, nil)
			else
				RendererCompleted(nil, resultOk and tostring(lastError or "room capture failed") or
					("could not read room capture result: " .. tostring(lastOk)))
			end
		end)
	end)
	if not captureOk then
		-- The call itself threw, so no C# job owns the shared result fields.
		RendererCompleted(nil, tostring(started))
		return
	end
	if started == false then
		-- RoomOnlyScreenshot's documented contract still posts its callback when
		-- SaveRoomSized returns false. Report promptly, but keep the shared renderer
		-- lock until that callback arrives and releases it.
		Report(nil, "room capture could not start")
		return
	end
	-- Report the timeout promptly, but keep the physical renderer lock until the
	-- real C# callback returns. RoomOnlyScreenshot publishes results through
	-- shared Last* fields, so starting another capture early could cross-wire them.
	if not SafeTimer(function() Report(nil, "room screenshot timed out after 3 seconds") end,
		CAPTURE_TIMEOUT_MS)
	then
		Report(nil, "room screenshot timeout scheduler is unavailable")
	end
end

local function SendCapability()
	if not CLIENT or not Game or Game.IsMultiplayer ~= true then return end
	SendToServer(CAPABILITY_MESSAGE, function(message)
		message.WriteByte(PROTOCOL_VERSION)
		message.WriteByte(RoomOnlyScreenshot and 1 or 0)
		message.WriteString(localCaptureManifestHash or "")
	end)
end

if CLIENT and Game and Game.IsMultiplayer == true then
	Networking.Receive(REQUEST_MESSAGE, function(message)
		local ok, version, requestId, characterId = pcall(function()
			return message.ReadByte(), message.ReadInt32(), message.ReadUInt16()
		end)
		if not ok or version ~= PROTOCOL_VERSION or requestId <= 0 then return end
		local character = nil
		pcall(function() character = Entity.FindEntityByID(characterId) end)
		if not character or character.Removed then
			SendClientFailure(requestId, "requested bot is unavailable on this client")
			return
		end
		CaptureForServer(requestId, character)
	end)

	Networking.Receive(CANCEL_MESSAGE, function(message)
		local ok, version, requestId = pcall(function()
			return message.ReadByte(), message.ReadInt32()
		end)
		if not ok or version ~= PROTOCOL_VERSION then return end
		local state = activeClientCaptures[requestId]
		if state then
			state.cancelled = true
			-- A queued upload can be discarded immediately. A capture retains the
			-- renderer lock and state until RoomOnlyScreenshot's callback releases it.
			if state.rendererFinished == nil then activeClientCaptures[requestId] = nil end
		end
	end)

	SafeTimer(SendCapability, 1500)
	Hook.Add("roundStart", "AI_NPC.VisionCapture.AdvertiseCapability", function()
		SafeTimer(SendCapability, 500)
	end)
end

Hook.Add("roundEnd", "AI_NPC.VisionCapture.Clear", function()
	Broker.CancelAll("round ended")
	local rendererStillRunning = false
	for requestId, state in pairs(activeClientCaptures) do
		state.cancelled = true
		if state.rendererFinished ~= nil and state.rendererFinished ~= true then
			rendererStillRunning = true
		else
			activeClientCaptures[requestId] = nil
		end
	end
	clientCaptureBusy = rendererStillRunning
end)

Broker.Constants = {
	ProtocolVersion = PROTOCOL_VERSION,
	MessagePrefix = MESSAGE_PREFIX,
	CaptureTimeoutMs = CAPTURE_TIMEOUT_MS,
	UploadTimeoutMs = UPLOAD_TIMEOUT_MS,
	Base64ChunkSize = BASE64_CHUNK_SIZE,
	MaxBase64Chars = MAX_BASE64_CHARS,
	CaptureManifestSha256 = localCaptureManifestHash,
	CaptureManifestError = localCaptureManifestError,
	Messages = {
		Capability = CAPABILITY_MESSAGE,
		Request = REQUEST_MESSAGE,
		ResultStart = RESULT_START_MESSAGE,
		ResultChunk = RESULT_CHUNK_MESSAGE,
		ResultEnd = RESULT_END_MESSAGE,
		Cancel = CANCEL_MESSAGE
	}
}
