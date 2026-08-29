--[[
	MemoryManagementControls

	Host-authoritative memory inspection and maintenance controls for the
	Options Screen. The server performs every operation in multiplayer; clients
	receive only bounded, human-readable results.
--]]

local Manager = {}

local REQUEST = "AI_NPC.MemoryManager.Request"
local RESULT = "AI_NPC.MemoryManager.Result"
local MAX_RESULT_CHARACTERS = 28000
local INSPECTION_LIMIT = 60

local CSUtils = nil
pcall(function()
	LuaUserData.RegisterType("AI_NPCs.Utils")
	CSUtils = LuaUserData.CreateStatic("AI_NPCs.Utils", true)
end)

local function Trim(value)
	return tostring(value or ""):gsub("^%s+", ""):gsub("%s+$", "")
end

local function CleanLine(value, limit)
	local text = Trim(value):gsub("[%c]+", " "):gsub("%s+", " ")
	limit = math.max(8, tonumber(limit) or 600)
	if #text > limit then text = text:sub(1, limit - 3):gsub("%s+$", "") .. "..." end
	return text
end

local function ParseJson(raw)
	local ok, value = pcall(json.parse, tostring(raw or ""))
	return ok and type(value) == "table" and value or nil
end

local function Field(value, lowerName, upperName, fallback)
	if type(value) ~= "table" then return fallback end
	local result = value[lowerName]
	if result == nil and upperName then result = value[upperName] end
	if result == nil then return fallback end
	return result
end

local function ArrayField(value, lowerName, upperName)
	local result = Field(value, lowerName, upperName, {})
	return type(result) == "table" and result or {}
end

local function NumberField(value, lowerName, upperName)
	return tonumber(Field(value, lowerName, upperName, 0)) or 0
end

local function BoolField(value, lowerName, upperName)
	return Field(value, lowerName, upperName, false) == true
end

local function FormatMemoryStatus(raw)
	local status = type(raw) == "table" and raw or ParseJson(raw)
	if not status then return "Memory status is unavailable: " .. CleanLine(raw, 500), false end
	if not BoolField(status, "configured", "Configured") then
		return "Waiting for an active campaign or round.", false
	end

	local memories = NumberField(status, "memories", "Memories")
	local owners = NumberField(status, "memoryOwners", "MemoryOwners")
	local pending = NumberField(status, "pendingJobs", "PendingJobs")
	local failed = NumberField(status, "failedJobs", "FailedJobs")
	local readOnly = not BoolField(status, "memoryStoreWritable", "MemoryStoreWritable") or
		not BoolField(status, "jobsStoreWritable", "JobsStoreWritable") or
		not BoolField(status, "combatStoreWritable", "CombatStoreWritable") or
		not BoolField(status, "crewStoreWritable", "CrewStoreWritable") or
		not BoolField(status, "conversationSessionsStoreWritable", "ConversationSessionsStoreWritable")

	local summary = tostring(memories) .. " saved " ..
		(memories == 1 and "memory" or "memories") .. " across " .. tostring(owners) .. " " ..
		(owners == 1 and "crewmate" or "crewmates") .. "."
	if readOnly then
		return "Needs attention — part of the memory store is read-only. " .. summary, false
	elseif failed > 0 then
		return "Needs attention — " .. tostring(failed) .. " embedding " ..
			(failed == 1 and "job failed. " or "jobs failed. ") .. summary, false
	elseif pending > 0 then
		return "Working — " .. tostring(pending) .. " " ..
			(pending == 1 and "memory is" or "memories are") .. " being indexed. " .. summary, true
	end
	return "Working normally — " .. summary, true
end

local MEMORY_TYPE_LABELS = {
	manual_memory = "Manual memory",
	conversation = "Conversation",
	order_lifecycle = "Order outcome",
	crew_death = "Crew event",
	expedition_reflection = "Expedition reflection",
	autonomous_conversation = "Crew conversation"
}

local function FormatInspection(raw)
	local packet = type(raw) == "table" and raw or ParseJson(raw)
	if not packet or Field(packet, "available", "Available", false) ~= true then
		return "No memory data is available for this crewmate."
	end

	local ownerName = CleanLine(Field(packet, "ownerName", "OwnerName", "Selected crewmate"), 160)
	local total = NumberField(packet, "total", "Total")
	local active = NumberField(packet, "active", "Active")
	local pending = NumberField(packet, "pending", "Pending")
	local failed = NumberField(packet, "failed", "Failed")
	local lines = {
		ownerName .. " — " .. tostring(total) .. " long-term " ..
			(total == 1 and "memory" or "memories") ..
			" (" .. tostring(active) .. " ready, " .. tostring(pending) .. " indexing, " ..
			tostring(failed) .. " failed)."
	}

	local combat = Field(packet, "combat", "Combat", {})
	local personalKills = NumberField(combat, "personalKills", "PersonalKills")
	local witnessedKills = NumberField(combat, "witnessedKills", "WitnessedKills")
	if personalKills > 0 or witnessedKills > 0 then
		lines[#lines + 1] = "Combat record: " .. tostring(personalKills) .. " personal kills; " ..
			tostring(witnessedKills) .. " witnessed."
	end

	local recentOrders = ArrayField(packet, "recentOrders", "RecentOrders")
	if #recentOrders > 0 then
		lines[#lines + 1] = ""
		lines[#lines + 1] = "Recent work"
		for _, order in ipairs(recentOrders) do
			local command = CleanLine(Field(order, "command", "Command", "task"), 80):lower()
			local target = CleanLine(Field(order, "target", "Target", ""), 220)
			local outcome = CleanLine(Field(order, "outcomeText", "OutcomeText", ""), 360)
			local detail = command .. (target ~= "" and " — " .. target or "")
			if outcome ~= "" then detail = detail .. ": " .. outcome end
			lines[#lines + 1] = "• " .. detail
		end
	end

	local relationships = ArrayField(packet, "relationships", "Relationships")
	if #relationships > 0 then
		lines[#lines + 1] = ""
		lines[#lines + 1] = "Crew relationships"
		for _, relationship in ipairs(relationships) do
			local details = {}
			local function AddCount(lower, upper, label)
				local count = NumberField(relationship, lower, upper)
				if count > 0 then details[#details + 1] = label .. " " .. tostring(count) end
			end
			AddCount("rescuedBy", "RescuedBy", "rescued by")
			AddCount("rescuedThem", "RescuedThem", "rescued")
			AddCount("cprReceivedFrom", "CPRReceivedFrom", "CPR received")
			AddCount("cprGivenTo", "CPRGivenTo", "CPR given")
			AddCount("cprHurtBy", "CPRHurtBy", "painful CPR received")
			AddCount("cprHurtThem", "CPRHurtThem", "painful CPR given")
			AddCount("skilledCprReceivedFrom", "SkilledCPRReceivedFrom", "skilled CPR received")
			AddCount("skilledCprGivenTo", "SkilledCPRGivenTo", "skilled CPR given")
			AddCount("harmedBy", "HarmedBy", "harmed by")
			AddCount("harmedThem", "HarmedThem", "harmed")
			AddCount("beneficialMedicineReceivedFrom", "BeneficialMedicineReceivedFrom", "helpful medicine received")
			AddCount("beneficialMedicineGivenTo", "BeneficialMedicineGivenTo", "helpful medicine given")
			AddCount("harmfulMedicineReceivedFrom", "HarmfulMedicineReceivedFrom", "harmful medicine received")
			AddCount("harmfulMedicineGivenTo", "HarmfulMedicineGivenTo", "harmful medicine given")
			AddCount("armedAssistanceReceivedFrom", "ArmedAssistanceReceivedFrom", "armed assistance received")
			AddCount("armedAssistanceGivenTo", "ArmedAssistanceGivenTo", "armed assistance given")
			AddCount("arrestedBy", "ArrestedBy", "arrested by")
			AddCount("arrestedThem", "ArrestedThem", "arrested")
			AddCount("releasedBy", "ReleasedBy", "released by")
			AddCount("releasedThem", "ReleasedThem", "released")
			local function MusicDescription(level, received)
				level = math.max(0, math.min(7, math.floor(tonumber(level) or 0)))
				if level <= 0 then return nil end
				local descriptions = {
					"a little encouraging",
					"occasionally uplifting",
					"a welcome comfort",
					"often uplifting",
					"regularly inspiring",
					"a powerful source of morale",
					"profoundly inspiring"
				}
				return (received and "their music is " or "your music is ") .. descriptions[level]
			end
			local musicReceived = MusicDescription(
				NumberField(relationship, "musicAppreciationLevel", "MusicAppreciationLevel"), true)
			local musicGiven = MusicDescription(
				NumberField(relationship, "musicPerformanceLevel", "MusicPerformanceLevel"), false)
			if musicReceived then details[#details + 1] = musicReceived end
			if musicGiven then details[#details + 1] = musicGiven end
			local name = CleanLine(Field(relationship, "name", "Name", "Unknown crewmate"), 160)
			lines[#lines + 1] = "• " .. name .. (#details > 0 and ": " .. table.concat(details, ", ") or "")
		end
	end

	local items = ArrayField(packet, "items", "Items")
	lines[#lines + 1] = ""
	lines[#lines + 1] = "Saved recollections"
	if #items == 0 then
		lines[#lines + 1] = "No long-term recollections have been saved yet."
	else
		for index, item in ipairs(items) do
			local eventType = tostring(Field(item, "eventType", "EventType", "event"))
			local label = MEMORY_TYPE_LABELS[eventType] or eventType:gsub("_", " ")
			local step = NumberField(item, "campaignStep", "CampaignStep")
			local status = tostring(Field(item, "status", "Status", ""))
			local suffix = step > 0 and ", expedition " .. tostring(step) or ""
			if status ~= "" and status ~= "active" then suffix = suffix .. ", " .. status:gsub("_", " ") end
			local summary = CleanLine(Field(item, "summary", "Summary", ""), 800)
			lines[#lines + 1] = tostring(index) .. ". [" .. label .. suffix .. "] " .. summary
		end
		if total > #items then
			lines[#lines + 1] = "...and " .. tostring(total - #items) .. " older memories."
		end
	end
	return table.concat(lines, "\n")
end

local function FormatRecallTrace(raw, path)
	local trace = type(raw) == "table" and raw or ParseJson(raw)
	if not trace then return "The recall test completed, but its report could not be read.\n" .. tostring(path or "") end
	local query = CleanLine(Field(trace, "query", "Query", ""), 500)
	local candidates = ArrayField(trace, "candidates", "Candidates")
	local selected = {}
	for _, candidate in ipairs(candidates) do
		if BoolField(candidate, "selected", "Selected") then selected[#selected + 1] = candidate end
	end

	local lines = { "Recall test: “" .. query .. "”", "" }
	if #selected == 0 then
		lines[#lines + 1] = "No saved recollection matched strongly enough."
	else
		lines[#lines + 1] = "Recollections this crewmate would receive:"
		for _, candidate in ipairs(selected) do
			local eventType = tostring(Field(candidate, "eventType", "EventType", "event"))
			local label = MEMORY_TYPE_LABELS[eventType] or eventType:gsub("_", " ")
			local score = NumberField(candidate, "score", "Score")
			local summary = CleanLine(Field(candidate, "summary", "Summary", ""), 700)
			lines[#lines + 1] = "• [" .. label .. ", match " ..
				string.format("%.0f", math.max(0, score) * 100) .. "%] " .. summary
		end
	end

	local context = {}
	for _, block in ipairs(ArrayField(trace, "blockDecisions", "BlockDecisions")) do
		if BoolField(block, "included", "Included") then
			local name = tostring(Field(block, "name", "Name", ""))
			if name == "crew_profile" then context[#context + 1] = "crew relationships or recent work" end
			if name == "combat" then context[#context + 1] = "confirmed combat record" end
			if name == "reflection" then context[#context + 1] = "latest relevant reflection" end
		end
	end
	if #context > 0 then
		lines[#lines + 1] = ""
		lines[#lines + 1] = "Additional context: " .. table.concat(context, ", ") .. "."
	end
	if Trim(path) ~= "" then
		lines[#lines + 1] = ""
		lines[#lines + 1] = "Full diagnostic report: " .. tostring(path)
	end
	return table.concat(lines, "\n")
end

local function FormatReflection(raw)
	local packet = type(raw) == "table" and raw or ParseJson(raw)
	if not packet then return "The reflection preview could not be read." end
	local selected = ArrayField(packet, "selected", "Selected")
	local ownerName = CleanLine(Field(packet, "ownerName", "OwnerName", "Selected crewmate"), 160)
	local lines = { ownerName .. " — expedition reflection sources", "" }
	if #selected == 0 then
		lines[#lines + 1] = "No current-expedition events qualify for a reflection yet."
	else
		for _, source in ipairs(selected) do
			local category = CleanLine(Field(source, "category", "Category", "event"), 80):lower()
			local text = CleanLine(Field(source, "text", "Text", ""), 700)
			lines[#lines + 1] = "• [" .. category .. "] " .. text
		end
	end
	return table.concat(lines, "\n")
end

local function FormatValidation(raw)
	local packet = type(raw) == "table" and raw or ParseJson(raw)
	if not packet then return "Memory validation completed, but its report could not be read." end
	local errors = ArrayField(packet, "errors", "Errors")
	local warnings = ArrayField(packet, "warnings", "Warnings")
	local valid = BoolField(packet, "valid", "Valid")
	local lines = {
		valid and "Memory validation passed." or "Memory validation found problems.",
		tostring(#errors) .. " errors; " .. tostring(#warnings) .. " warnings."
	}
	local shown = 0
	for _, group in ipairs({ errors, warnings }) do
		for _, issue in ipairs(group) do
			if shown >= 12 then break end
			shown = shown + 1
			local code = CleanLine(Field(issue, "code", "Code", "issue"), 100)
			local message = CleanLine(Field(issue, "message", "Message", ""), 600)
			lines[#lines + 1] = "• " .. code .. ": " .. message
		end
	end
	if #errors + #warnings > shown then
		lines[#lines + 1] = "...and " .. tostring(#errors + #warnings - shown) .. " more issues."
	end
	return table.concat(lines, "\n")
end

local function ReadJsonFile(path)
	if Trim(path) == "" or not File.Exists(path) then return nil end
	local ok, raw = pcall(function() return File.Read(path) end)
	return ok and ParseJson(raw) or nil
end

local function Finish(callback, result, message, output, refreshStatus)
	callback({
		result = result,
		message = CleanLine(message, 800),
		output = tostring(output or message or ""),
		refreshStatus = refreshStatus == true
	})
end

local function MemoriesAvailable(callback, requireEnabled)
	local memories = AI_NPC.Memories
	if not memories then
		Finish(callback, "error", "The memory service is unavailable.")
		return nil
	end
	if requireEnabled and AI_NPC.Config.EnableNPCMemories ~= true then
		Finish(callback, "error", "Enable long-term NPC memories and apply the setting first.")
		return nil
	end
	return memories
end

function Manager.Execute(action, character, payload, source, callback)
	callback = callback or function() end
	action = tostring(action or "")
	payload = Trim(payload)

	if action == "status" then
		local memories = MemoriesAvailable(callback, false)
		if not memories then return false end
		local raw = memories.GetStatus and memories.GetStatus() or ""
		local output, healthy = FormatMemoryStatus(raw)
		Finish(callback, healthy and "success" or "warning", output, output)
		return true
	end

	if action == "open_folder" then
		local memories = MemoriesAvailable(callback, false)
		if not memories then return false end
		local status = ParseJson(memories.GetStatus and memories.GetStatus() or "")
		local path = status and tostring(Field(status, "storeDirectory", "StoreDirectory", "")) or ""
		if path == "" then
			Finish(callback, "error", "Start a campaign round before opening the memory folder.")
			return false
		end
		if not CSUtils then
			Finish(callback, "error", "The operating-system folder opener is unavailable.")
			return false
		end
		local ok, error = pcall(function() return CSUtils.OpenDirectory(path) end)
		error = ok and tostring(error or "") or tostring(error)
		if error ~= "" then
			Finish(callback, "error", "Could not open the memory folder: " .. error)
			return false
		end
		Finish(callback, "success", "Opened the memory folder on the server host.", path)
		return true
	end

	if not character or not character.IsHuman or not character.IsOnPlayerTeam then
		Finish(callback, "error", "Select an available crewmate first.")
		return false
	end

	if action == "view" then
		local memories = MemoriesAvailable(callback, false)
		if not memories then return false end
		local raw, error = memories.GetOwnerInspection(character, INSPECTION_LIMIT)
		if not raw then Finish(callback, "error", error or "Memory inspection failed.") return false end
		Finish(callback, "success", "Loaded " .. tostring(character.Name) .. "'s memories.", FormatInspection(raw))
		return true
	elseif action == "add" then
		local memories = MemoriesAvailable(callback, true)
		if not memories then return false end
		if payload == "" then Finish(callback, "error", "Enter a memory to add.") return false end
		if #payload > 1200 then Finish(callback, "error", "Manual memories are limited to 1,200 characters.") return false end
		local ok, added = pcall(memories.AddMemoryAsync, character, payload, "M", "E")
		if not ok or added ~= true then
			Finish(callback, "error", ok and "The memory could not be added." or tostring(added))
			return false
		end
		Finish(callback, "success", "Added a memory to " .. tostring(character.Name) .. ".",
			"Added memory to " .. tostring(character.Name) .. ":\n\n“" .. payload .. "”", true)
		return true
	elseif action == "forget" then
		local memories = MemoriesAvailable(callback, false)
		if not memories then return false end
		local ok, error = pcall(memories.RemoveMemories, character)
		if not ok then Finish(callback, "error", tostring(error)) return false end
		Finish(callback, "success", tostring(character.Name) .. "'s long-term memories were deleted.",
			"Deleted long-term memories, combat history, work history, and relationship records for " ..
			tostring(character.Name) .. ". Conversation-session history was not deleted.", true)
		return true
	elseif action == "recall" then
		local memories = MemoriesAvailable(callback, true)
		if not memories then return false end
		if payload == "" then Finish(callback, "error", "Enter a recall question first.") return false end
		if #payload > 1000 then Finish(callback, "error", "Recall questions are limited to 1,000 characters.") return false end
		local started = memories.WriteTraceAsync(character, source, payload, function(path, error)
			if not path then Finish(callback, "error", error or "The recall test failed.") return end
			Finish(callback, "success", "Recall test completed.", FormatRecallTrace(ReadJsonFile(path), path))
		end)
		return started ~= false
	elseif action == "reflection" then
		local memories = MemoriesAvailable(callback, true)
		if not memories then return false end
		local raw, error = memories.BuildReflectionSelectionPreview(character)
		if not raw then Finish(callback, "error", error or "The reflection preview failed.") return false end
		Finish(callback, "success", "Reflection preview completed.", FormatReflection(raw))
		return true
	end

	Finish(callback, "error", "Unknown memory-manager action.")
	return false
end

function Manager.ExecuteValidation(callback)
	callback = callback or function() end
	local memories = MemoriesAvailable(callback, true)
	if not memories then return false end
	local raw, error = memories.BuildValidationPreview(nil)
	if not raw then Finish(callback, "error", error or "Memory validation failed.") return false end
	Finish(callback, "success", "Memory validation completed.", FormatValidation(raw))
	return true
end

local function IsServerOwner(client)
	return client and client.Connection and Game.Server and
		client.Connection == Game.Server.OwnerConnection
end

local function SendResult(client, action, requestId, result)
	result = type(result) == "table" and result or { result = "error", message = "No result was returned." }
	result.action = action
	result.requestId = requestId
	result.output = tostring(result.output or result.message or "")
	if #result.output > MAX_RESULT_CHARACTERS then
		result.output = result.output:sub(1, MAX_RESULT_CHARACTERS - 28) .. "\n\n[Output was shortened.]"
	end
	local message = Networking.Start(RESULT)
	message.WriteString(json.serialize(result))
	Networking.Send(message, client.Connection)
end

if SERVER then
	Networking.Receive(REQUEST, function(message, client)
		if not IsServerOwner(client) then return end
		local action = tostring(message.ReadString() or "")
		local requestId = tostring(message.ReadString() or "")
		local characterId = tonumber(message.ReadUInt16()) or 0
		local payload = tostring(message.ReadString() or "")
		local character = characterId > 0 and Entity.FindEntityByID(characterId) or nil
		local function Reply(result) pcall(SendResult, client, action, requestId, result) end
		if action == "validate" then
			Manager.ExecuteValidation(Reply)
		else
			Manager.Execute(action, character, payload, client.Character, Reply)
		end
	end)
end

local ui = nil
local requestSequence = 0
local pendingRequests = {}

local function CanManageLocally()
	return not Game.IsMultiplayer or
		(Game.Client and Game.Client.IsServerOwner == true)
end

local function SetOutput(text)
	if not ui or not ui.outputText then return end
	ui.outputText.Text = tostring(text or "")
	local generation = ui.generation
	Timer.Wait(function()
		if not ui or ui.generation ~= generation or not ui.outputText or not ui.outputList then return end
		pcall(function()
			local wrapped = ui.outputText.WrappedText or ui.outputText.Text
			local size = ui.outputText.Font.MeasureString(wrapped)
			ui.outputText.RectTransform.NonScaledSize = Point(
				math.max(100, ui.outputList.Content.Rect.Width - 14),
				math.max(ui.outputList.Content.Rect.Height, size.Y + 18))
			ui.outputList.UpdateScrollBarSize()
			ui.outputList.ScrollBar.BarScroll = 0
		end)
	end, 1)
end

local function RefreshButtons()
	if not ui then return end
	local canManage = CanManageLocally()
	local hasCharacter = ui.selectedCharacter ~= nil
	local enabled = AI_NPC.Config.EnableNPCMemories == true
	local idle = not ui.busy
	if ui.refreshButton then ui.refreshButton.Enabled = canManage and idle end
	if ui.viewButton then ui.viewButton.Enabled = canManage and hasCharacter and idle end
	if ui.forgetButton then ui.forgetButton.Enabled = canManage and hasCharacter and idle end
	if ui.recallButton then ui.recallButton.Enabled = canManage and hasCharacter and enabled and idle end
	if ui.addButton then ui.addButton.Enabled = canManage and hasCharacter and enabled and idle end
	if ui.reflectionButton then ui.reflectionButton.Enabled = canManage and hasCharacter and enabled and idle end
	if ui.validateButton then ui.validateButton.Enabled = canManage and enabled and idle end
	if ui.openButton then ui.openButton.Enabled = canManage and idle end
	if ui.crewDropDown then ui.crewDropDown.Enabled = canManage and idle end
end

local function CompleteClientRequest(packet)
	if type(packet) ~= "table" then return end
	local requestId = tostring(packet.requestId or packet.RequestId or "")
	local pending = pendingRequests[requestId]
	if not pending then return end
	pendingRequests[requestId] = nil
	if not ui or pending.generation ~= ui.generation then return end
	ui.busy = false
	local action = tostring(packet.action or packet.Action or pending.action or "")
	if action == "status" then
		ui.statusText.Text = tostring(packet.output or packet.message or "Memory status unavailable.")
		if tostring(packet.result or "") == "success" then
			ui.statusText.TextColor = Color(100, 220, 120)
		else
			ui.statusText.TextColor = Color(255, 180, 100)
		end
	else
		SetOutput(packet.output or packet.message or "The operation completed.")
	end
	RefreshButtons()
	if packet.refreshStatus == true then Manager.Request("status", nil, "", true) end
end

if Game.IsMultiplayer and CLIENT then
	Networking.Receive(RESULT, function(message)
		local packet = ParseJson(message.ReadString())
		CompleteClientRequest(packet)
	end)
end

function Manager.Request(action, character, payload, silent)
	if not ui or ui.busy then return false end
	if not CanManageLocally() then
		SetOutput("Only the multiplayer server host can manage persistent memories.")
		return false
	end

	requestSequence = requestSequence + 1
	local requestId = tostring(requestSequence) .. "-" .. tostring(math.floor(Timer.GetTime() * 1000 + 0.5))
	ui.busy = true
	pendingRequests[requestId] = {
		action = action,
		generation = ui.generation,
		silent = silent == true
	}
	RefreshButtons()
	if not silent and action ~= "status" then SetOutput("Working...") end

	if Game.IsMultiplayer then
		local ok, error = pcall(function()
			local message = Networking.Start(REQUEST)
			message.WriteString(tostring(action or ""))
			message.WriteString(requestId)
			message.WriteUInt16(character and character.ID or 0)
			message.WriteString(tostring(payload or ""))
			Networking.Send(message)
		end)
		if not ok then
			CompleteClientRequest({ action = action, requestId = requestId, result = "error", output = tostring(error) })
			return false
		end
		local timeoutMs = action == "recall" and 60000 or 12000
		Timer.Wait(function()
			if not pendingRequests[requestId] then return end
			CompleteClientRequest({
				action = action,
				requestId = requestId,
				result = "error",
				output = action == "recall" and
					"The recall test timed out after 60 seconds." or
					"The server did not answer the memory request within 12 seconds."
			})
		end, timeoutMs)
	else
		local function Reply(result)
			result = type(result) == "table" and result or {}
			result.action = action
			result.requestId = requestId
			CompleteClientRequest(result)
		end
		if action == "validate" then
			Manager.ExecuteValidation(Reply)
		else
			Manager.Execute(action, character, payload, Character.Controlled, Reply)
		end
	end
	return true
end

local function MakeButton(parent, width, text, tooltip)
	local button = GUI.Button(
		GUI.RectTransform(Vector2(width, 1), parent), text, GUI.Alignment.Center, "GUIButton")
	button.ToolTip = tooltip or text
	return button
end

function Manager.Build(parent, addSectionHeader, addHintStrip, setTooltip)
	if not CLIENT then return end
	local generation = ui and ui.generation + 1 or 1
	ui = { generation = generation, busy = false, selectedCharacter = nil }
	pendingRequests = {}
	setTooltip = setTooltip or function(component, tooltip) component.ToolTip = tooltip end

	addSectionHeader("Memory Status", true,
		"Shows whether long-term memory storage and indexing are working.")
	local statusRow = GUI.LayoutGroup(GUI.RectTransform(Vector2(1, 0.06), parent), nil)
	statusRow.isHorizontal = true
	statusRow.AbsoluteSpacing = 6
	ui.statusText = GUI.TextBlock(
		GUI.RectTransform(Vector2(0.76, 1), statusRow.RectTransform),
		"Loading memory status...", nil, nil, GUI.Alignment.CenterLeft)
	ui.statusText.CanBeFocused = false
	ui.statusText.Wrap = true
	ui.refreshButton = MakeButton(statusRow.RectTransform, 0.24, "Refresh Status",
		"Refreshes memory counts, indexing progress, and storage health.")
	ui.refreshButton.OnClicked = function() Manager.Request("status", nil, "") return true end

	addSectionHeader("Crewmate Memory", true,
		"Review, test, add, or delete one crewmate's long-term memories.")
	if addHintStrip then
		addHintStrip(CanManageLocally() and
			"Choose a crewmate. These tools do not make the crewmate speak." or
			"Only the multiplayer server host can use these controls.")
	end

	local crewmates = {}
	for character in Character.CharacterList do
		if character.IsHuman and character.IsOnPlayerTeam then crewmates[#crewmates + 1] = character end
	end
	table.sort(crewmates, function(left, right)
		return string.lower(tostring(left.Name)) < string.lower(tostring(right.Name))
	end)

	local crewRow = GUI.LayoutGroup(GUI.RectTransform(Vector2(1, 0.055), parent), nil)
	crewRow.isHorizontal = true
	crewRow.AbsoluteSpacing = 6
	local crewLabel = GUI.TextBlock(
		GUI.RectTransform(Vector2(0.22, 1), crewRow.RectTransform),
		"Crewmate", nil, nil, GUI.Alignment.CenterLeft)
	crewLabel.CanBeFocused = false
	ui.crewDropDown = GUI.DropDown(
		GUI.RectTransform(Vector2(0.78, 1), crewRow.RectTransform),
		#crewmates > 0 and tostring(crewmates[1].Name) or "No crewmates available",
		math.max(3, math.min(10, #crewmates)), nil, false)
	ui.crewDropDown.MustSelectAtLeastOne = true
	for _, character in ipairs(crewmates) do ui.crewDropDown.AddItem(tostring(character.Name), character) end
	if #crewmates > 0 then
		ui.selectedCharacter = crewmates[1]
		pcall(function() ui.crewDropDown.SelectItem(crewmates[1]) end)
	end
	ui.crewDropDown.OnSelected = function(_, character)
		ui.selectedCharacter = character
		ui.confirmForgetSequence = (ui.confirmForgetSequence or 0) + 1
		if ui.forgetButton and ui.forgetButton.TextBlock then
			ui.forgetButton.TextBlock.Text = "Forget Memories"
		end
		RefreshButtons()
		return true
	end

	local memoryButtonRow = GUI.LayoutGroup(GUI.RectTransform(Vector2(1, 0.06), parent), nil)
	memoryButtonRow.isHorizontal = true
	memoryButtonRow.AbsoluteSpacing = 6
	ui.viewButton = MakeButton(memoryButtonRow.RectTransform, 0.5, "View Memories",
		"Shows this crewmate's saved recollections, recent work, relationships, and combat totals.")
	ui.forgetButton = MakeButton(memoryButtonRow.RectTransform, 0.5, "Forget Memories",
		"Permanently deletes this crewmate's long-term memory and profile records. Conversation history is kept.")
	ui.viewButton.OnClicked = function()
		Manager.Request("view", ui.selectedCharacter, "")
		return true
	end
	ui.forgetButton.OnClicked = function()
		if not ui.selectedCharacter then return true end
		local now = Timer.GetTime()
		if not ui.confirmForgetUntil or now > ui.confirmForgetUntil then
			ui.confirmForgetUntil = now + 8
			ui.confirmForgetSequence = (ui.confirmForgetSequence or 0) + 1
			local sequence = ui.confirmForgetSequence
			ui.forgetButton.TextBlock.Text = "Confirm Forget"
			SetOutput("This permanently deletes " .. tostring(ui.selectedCharacter.Name) ..
				"'s long-term memories, combat history, work history, and relationship records. " ..
				"Click Confirm Forget within eight seconds to continue.")
			Timer.Wait(function()
				if not ui or sequence ~= ui.confirmForgetSequence then return end
				ui.confirmForgetUntil = nil
				ui.forgetButton.TextBlock.Text = "Forget Memories"
			end, 8000)
			return true
		end
		ui.confirmForgetUntil = nil
		ui.confirmForgetSequence = (ui.confirmForgetSequence or 0) + 1
		ui.forgetButton.TextBlock.Text = "Forget Memories"
		Manager.Request("forget", ui.selectedCharacter, "")
		return true
	end

	local recallRow = GUI.LayoutGroup(GUI.RectTransform(Vector2(1, 0.06), parent), nil)
	recallRow.isHorizontal = true
	recallRow.AbsoluteSpacing = 6
	local recallLabel = GUI.TextBlock(
		GUI.RectTransform(Vector2(0.18, 1), recallRow.RectTransform),
		"Recall question", nil, nil, GUI.Alignment.CenterLeft)
	recallLabel.CanBeFocused = false
	ui.recallInput = GUI.TextBox(
		GUI.RectTransform(Vector2(0.56, 1), recallRow.RectTransform),
		"", nil, nil, GUI.Alignment.CenterLeft)
	setTooltip(ui.recallInput,
		"Enter a question or subject. The test shows which memories would be supplied without making the crewmate speak.")
	ui.recallButton = MakeButton(recallRow.RectTransform, 0.26, "Test Recall",
		"Tests memory retrieval without making the crewmate speak.")
	ui.recallButton.OnClicked = function()
		Manager.Request("recall", ui.selectedCharacter, ui.recallInput.Text)
		return true
	end

	local addRow = GUI.LayoutGroup(GUI.RectTransform(Vector2(1, 0.06), parent), nil)
	addRow.isHorizontal = true
	addRow.AbsoluteSpacing = 6
	local addLabel = GUI.TextBlock(
		GUI.RectTransform(Vector2(0.18, 1), addRow.RectTransform),
		"New memory", nil, nil, GUI.Alignment.CenterLeft)
	addLabel.CanBeFocused = false
	ui.addInput = GUI.TextBox(
		GUI.RectTransform(Vector2(0.56, 1), addRow.RectTransform),
		"", nil, nil, GUI.Alignment.CenterLeft)
	setTooltip(ui.addInput, "Adds a medium-importance, owner-only long-term memory to the selected crewmate.")
	ui.addButton = MakeButton(addRow.RectTransform, 0.26, "Add Memory",
		"Adds the entered text to this crewmate's long-term memory.")
	ui.addButton.OnClicked = function()
		local text = Trim(ui.addInput.Text)
		if Manager.Request("add", ui.selectedCharacter, text) then ui.addInput.Text = "" end
		return true
	end

	local reviewLabel = GUI.TextBlock(
		GUI.RectTransform(Vector2(1, 0.04), parent),
		"Review", nil, nil, GUI.Alignment.BottomLeft)
	reviewLabel.CanBeFocused = false
	ui.outputList = GUI.ListBox(GUI.RectTransform(Vector2(1, 0.28), parent))
	ui.outputText = GUI.TextBlock(
		GUI.RectTransform(Vector2(0.98, 1), ui.outputList.Content.RectTransform),
		"Choose a crewmate and select View Memories, or enter a recall question.",
		nil, nil, GUI.Alignment.TopLeft)
	ui.outputText.CanBeFocused = false
	ui.outputText.Wrap = true
	ui.outputText.AutoScaleHorizontal = false
	ui.outputText.AutoScaleVertical = false

	addSectionHeader("Maintenance", true,
		"Preview reflection sources, validate saved memory data, or open the storage folder.")
	local maintenanceRow = GUI.LayoutGroup(GUI.RectTransform(Vector2(1, 0.065), parent), nil)
	maintenanceRow.isHorizontal = true
	maintenanceRow.AbsoluteSpacing = 6
	ui.reflectionButton = MakeButton(maintenanceRow.RectTransform, 0.34, "Preview Reflection",
		"Shows which current-expedition events could ground this crewmate's next reflection.")
	ui.validateButton = MakeButton(maintenanceRow.RectTransform, 0.33, "Validate Memory Data",
		"Checks all loaded memory files for damaged records and broken references without changing them.")
	ui.openButton = MakeButton(maintenanceRow.RectTransform, 0.33, "Open Memory Folder",
		"Opens the current save's MemoryV2 folder on the machine running the server.")
	ui.reflectionButton.OnClicked = function()
		Manager.Request("reflection", ui.selectedCharacter, "")
		return true
	end
	ui.validateButton.OnClicked = function()
		Manager.Request("validate", nil, "")
		return true
	end
	ui.openButton.OnClicked = function()
		Manager.Request("open_folder", nil, "")
		return true
	end

	RefreshButtons()
	SetOutput(ui.outputText.Text)
	if CanManageLocally() then
		Manager.Request("status", nil, "", true)
	else
		ui.statusText.Text = "Only the multiplayer server host can view persistent memory status."
		ui.statusText.TextColor = Color(255, 180, 100)
	end
end

function Manager.Refresh()
	RefreshButtons()
	if ui and not ui.busy then Manager.Request("status", nil, "", true) end
end

return Manager
