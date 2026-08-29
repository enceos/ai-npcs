--[[
	OptionsScreen - GUI screen for editing config settings.
--]]

LuaUserData.RegisterType('Barotrauma.GameMain')
GameMain = LuaUserData.CreateStatic('Barotrauma.GameMain')

AI_NPC.Globals.CachedModels = AI_NPC.Globals.CachedModels or {}
local Utils = AI_NPC.Utils
local AI_Providers = AI_NPC.AI_Providers
local BestiaryService = nil
local BestiaryScreen = nil
local TTS_CONNECTION_TEST_REQUEST = "testTTSConnection"
local TTS_CONNECTION_TEST_RESULT = "receiveTTSConnectionTestResult"
local EMBEDDING_TEST_REQUEST = "testMemoryEmbedding"
local EMBEDDING_TEST_RESULT = "receiveMemoryEmbeddingTestResult"
local CREW_CONVERSATION_TEST_REQUEST = "testCrewConversation"
local CREW_CONVERSATION_TEST_RESULT = "receiveCrewConversationTestResult"
local CREW_CONVERSATION_TEST_DELAY_MS = 5000

local function NotifyConversationSessionSettingChanged(previousConfig, currentConfig)
	local wasEnabled = type(previousConfig) == "table" and
		previousConfig.EnableConversationSessionMemory == true
	local isEnabled = type(currentConfig) == "table" and
		currentConfig.EnableConversationSessionMemory == true
	if wasEnabled and not isEnabled and AI_NPC.Memories and
		type(AI_NPC.Memories.OnConversationSessionMemorySettingChanged) == "function"
	then
		pcall(AI_NPC.Memories.OnConversationSessionMemorySettingChanged, false)
	end
end

pcall(function() LuaUserData.RegisterType("AI_NPCs.Shared.Bestiary.BestiaryDiscoveryService") end)
local bestiaryServiceOk, bestiaryServiceResult = pcall(function()
	return LuaUserData.CreateStatic("AI_NPCs.Shared.Bestiary.BestiaryDiscoveryService", true)
end)
if bestiaryServiceOk then
	BestiaryService = bestiaryServiceResult
	pcall(function() BestiaryService.SetDebugLoggingEnabled(AI_NPC.Config.DebugBestiary == true) end)
	pcall(function() BestiaryService.Initialize(AI_NPC.Path) end)
end
if CLIENT then
	pcall(function()
		LuaUserData.RegisterType("AI_NPCs.Client.BestiaryScreen")
		BestiaryScreen = LuaUserData.CreateStatic("AI_NPCs.Client.BestiaryScreen", true)
	end)
end

local function GetBestiaryStatusJson()
	if not BestiaryService then return json.serialize({ Error = "Bestiary service is unavailable." }) end
	local ok, value = pcall(function() return BestiaryService.GetCatalogStatusJson() end)
	return ok and tostring(value or "{}") or json.serialize({ Error = tostring(value) })
end

local function CanTriggerCrewConversationTest(config)
	config = type(config) == "table" and config or {}
	if not Game or not Game.GameSession or not Game.GameSession.CrewManager then
		return false, "Start a round before testing a crew conversation."
	end
	local autonomousReady = config.EnableAutonomousCrewConversations == true and
		config.EnableChat == true and config.EnableAPI == true
	local vanillaReady = config.EnableVanillaRandomConversations == true
	if not autonomousReady and not vanillaReady then
		return false, "Enable AI Crew Banter or vanilla random conversations, then apply the setting."
	end
	return true
end

-- This is intentionally the same method Barotrauma invokes for a naturally
-- scheduled random conversation. The AI hook may replace it with autonomous
-- banter; otherwise the original vanilla conversation is allowed to continue.
local function TriggerCrewConversationTest()
	local available, reason = CanTriggerCrewConversationTest(AI_NPC.Config)
	if not available then return false, reason end

	local manager = AI_NPC.AutonomousConversations
	if manager and type(manager.ArmNextVanillaOpportunityForTest) == "function" then
		local armOk, armed, armReason = pcall(manager.ArmNextVanillaOpportunityForTest)
		if not armOk then return false, tostring(armed) end
		if armed ~= true then return false, tostring(armReason or "The crew cannot start a test conversation now.") end
	end

	local ok, errorMessage = pcall(function()
		Game.GameSession.CrewManager.CreateRandomConversation()
	end)
	if manager and type(manager.ClearPendingTestOpportunity) == "function" then
		pcall(manager.ClearPendingTestOpportunity)
	end
	if not ok then return false, tostring(errorMessage) end
	return true, "Random conversation triggered."
end

-- Server only needs these networking events for sending/receiving configuration data.
if SERVER then 
	local crewConversationTestPending = false
	local crewConversationTestSequence = 0

	local function SendCrewConversationTestStatus(client, status)
		local response = Networking.Start(CREW_CONVERSATION_TEST_RESULT)
		response.WriteString(json.serialize(status))
		Networking.Send(response, client.Connection)
	end

	local function SendBestiaryStatus(client)
		local statusMessage = Networking.Start("receiveBestiaryStatus")
		statusMessage.WriteString(GetBestiaryStatusJson())
		Networking.Send(statusMessage, client.Connection)
	end

	local function SendVisionCapabilityStatus(client, status)
		local response = Networking.Start("receiveChatVisionTestResult")
		response.WriteString(json.serialize(status))
		Networking.Send(response, client.Connection)
	end

	local function SendTTSConnectionTestStatus(client, status)
		local response = Networking.Start(TTS_CONNECTION_TEST_RESULT)
		response.WriteString(json.serialize(status))
		Networking.Send(response, client.Connection)
	end

	local function SendEmbeddingTestStatus(client, status)
		local response = Networking.Start(EMBEDDING_TEST_RESULT)
		response.WriteString(json.serialize(status))
		Networking.Send(response, client.Connection)
	end

	-- If the client opens the Options Screen, send it the latest copy of the configuration file.
	Networking.Receive("clientOpenedOptionsScreen", function (message, client)
		if client.Connection == Game.Server.OwnerConnection then
			local configMessage = Networking.Start("receiveConfigFromServer")
			configMessage.WriteString(json.serialize(AI_NPC.Config))
			Networking.Send(configMessage, client.Connection)
		end
	end)

	-- If the client has sent an updated configuration file, load it and overwrite the current one.
	Networking.Receive("loadConfigFromClient", function (message, client)
		if client.Connection == Game.Server.OwnerConnection then
			local config = message.ReadString()

			local success, info = pcall(json.parse, config)
			if success then
				local previousConfig = AI_NPC.Config
				if AI_NPC.Globals.NormalizeCrewAddressingConfig then
					AI_NPC.Globals.NormalizeCrewAddressingConfig(info)
				end
				AI_NPC.Config = info
				NotifyConversationSessionSettingChanged(previousConfig, AI_NPC.Config)
				pcall(function()
					if AI_NPC.Bestiary and AI_NPC.Bestiary.RefreshDebugLogging then
						AI_NPC.Bestiary.RefreshDebugLogging()
					end
				end)
				File.Write(AI_NPC.ConfigPath, json.serialize(info))
				-- The host-client only edits server settings; reconcile the actual
				-- server-side Player2 loops after accepting the new configuration.
				if AI_Providers.Player2 and AI_Providers.Player2.RefreshHealthPings then
					AI_Providers.Player2:RefreshHealthPings()
				end
			end
		end
	end)
	
	-- If the client has requested for the config to be reverted to default, use the default config from the server and send it to the client.
	Networking.Receive("resetConfig", function (message, client)
		if client.Connection == Game.Server.OwnerConnection then
			local previousConfig = AI_NPC.Config
			AI_NPC.Config, AI_NPC.ConfigDescription, AI_NPC.ConfigType = dofile(AI_NPC.Path .. "/Lua/defaultconfig.lua")
			AI_NPC.DefaultConfig = AI_NPC.Config
			NotifyConversationSessionSettingChanged(previousConfig, AI_NPC.Config)
			pcall(function()
				if AI_NPC.Bestiary and AI_NPC.Bestiary.RefreshDebugLogging then
					AI_NPC.Bestiary.RefreshDebugLogging()
				end
			end)
			File.Write(AI_NPC.ConfigPath, json.serialize(AI_NPC.Config))
			if AI_Providers.Player2 and AI_Providers.Player2.RefreshHealthPings then
				AI_Providers.Player2:RefreshHealthPings()
			end

			-- Send the new config to the client.
			local configMessage = Networking.Start("receiveConfigFromServer")
			configMessage.WriteString(json.serialize(AI_NPC.Config))

			Networking.Send(configMessage, client.Connection)
		end
	end)

	Networking.Receive("requestBestiaryStatus", function(message, client)
		if client.Connection == Game.Server.OwnerConnection then SendBestiaryStatus(client) end
	end)

	Networking.Receive("retryBestiaryVisionDescriptions", function(message, client)
		if client.Connection ~= Game.Server.OwnerConnection then return end
		if BestiaryService then pcall(function() BestiaryService.RetryFailedVisionJobs() end) end
		SendBestiaryStatus(client)
	end)

	Networking.Receive("testChatVisionCapability", function(message, client)
		if client.Connection ~= Game.Server.OwnerConnection then return end
		local bestiary = AI_NPC.Bestiary
		if not bestiary or type(bestiary.TestVisionCapability) ~= "function" then
			SendVisionCapabilityStatus(client, {
				Fingerprint = AI_Providers.GetVisionConfigFingerprint(AI_NPC.Config),
				Result = "unavailable",
				Message = "The server's bestiary vision tester is unavailable."
			})
			return
		end
		local ok, error = pcall(function()
			bestiary.TestVisionCapability(function(status)
				pcall(function() SendVisionCapabilityStatus(client, status) end)
			end, true)
		end)
		if not ok then
			SendVisionCapabilityStatus(client, {
				Fingerprint = AI_Providers.GetVisionConfigFingerprint(AI_NPC.Config),
				Result = "unavailable",
				Message = tostring(error)
			})
		end
	end)

	Networking.Receive(TTS_CONNECTION_TEST_REQUEST, function(message, client)
		if client.Connection ~= Game.Server.OwnerConnection then return end
		local fingerprint = message.ReadString()
		local requestId = message.ReadString()
		local replied = false
		local function Reply(status)
			if replied then return end
			replied = true
			status = type(status) == "table" and status or {
				Result = "error",
				Message = "The TTS connection check returned no status."
			}
			status.Fingerprint = fingerprint
			status.RequestId = requestId
			pcall(function() SendTTSConnectionTestStatus(client, status) end)
		end

		local textToSpeech = AI_NPC.TextToSpeech
		if not textToSpeech or type(textToSpeech.CheckConnectionAsync) ~= "function" then
			Reply({ Result = "error", Message = "The server's TTS connection tester is unavailable." })
			return
		end
		local ok, started = pcall(textToSpeech.CheckConnectionAsync, client.Character, Reply)
		if not ok then
			Reply({ Result = "error", Message = tostring(started) })
		elseif started == false and not replied then
			Reply({ Result = "error", Message = "The server could not start the TTS connection check." })
		end
	end)

	Networking.Receive(EMBEDDING_TEST_REQUEST, function(message, client)
		if client.Connection ~= Game.Server.OwnerConnection then return end
		local fingerprint = message.ReadString()
		local requestId = message.ReadString()
		local replied = false
		local function Reply(status)
			if replied then return end
			replied = true
			status = type(status) == "table" and status or {
				Result = "error",
				Message = "The embedding test returned no status."
			}
			status.Fingerprint = fingerprint
			status.RequestId = requestId
			pcall(function() SendEmbeddingTestStatus(client, status) end)
		end

		local memories = AI_NPC.Memories
		if not memories or type(memories.TestEmbeddingAsync) ~= "function" then
			Reply({ Result = "error", Message = "The server's embedding tester is unavailable." })
			return
		end
		local ok, started = pcall(memories.TestEmbeddingAsync, Reply)
		if not ok then
			Reply({ Result = "error", Message = tostring(started) })
		elseif started == false and not replied then
			Reply({ Result = "error", Message = "The server could not start the embedding test." })
		end
	end)

	Networking.Receive(CREW_CONVERSATION_TEST_REQUEST, function(message, client)
		if client.Connection ~= Game.Server.OwnerConnection then return end
		local requestId = tostring(message.ReadString() or "")
		local function Reply(result, messageText)
			pcall(function()
				SendCrewConversationTestStatus(client, {
					RequestId = requestId,
					Result = result,
					Message = tostring(messageText or "")
				})
			end)
		end

		if crewConversationTestPending then
			Reply("error", "A crew conversation test is already counting down.")
			return
		end
		local available, reason = CanTriggerCrewConversationTest(AI_NPC.Config)
		if not available then
			Reply("error", reason)
			return
		end
		if not Timer or type(Timer.Wait) ~= "function" then
			Reply("error", "The five-second countdown timer is unavailable.")
			return
		end

		crewConversationTestPending = true
		crewConversationTestSequence = crewConversationTestSequence + 1
		local sequence = crewConversationTestSequence
		Timer.Wait(function()
			if not crewConversationTestPending or sequence ~= crewConversationTestSequence then return end
			crewConversationTestPending = false
			local started, resultMessage = TriggerCrewConversationTest()
			Reply(started and "success" or "error", resultMessage)
		end, CREW_CONVERSATION_TEST_DELAY_MS)
	end)

	-- Do not need to load anything else for the server.
	return 
end

local MarkdownHelp = nil
do
	local helpModuleOk, helpModuleResult = pcall(
		dofile, AI_NPC.Path .. "/Lua/AI_NPCs/GUIs/MarkdownHelp.lua")
	if helpModuleOk and type(helpModuleResult) == "table" and
		type(helpModuleResult.Build) == "function" then
		MarkdownHelp = helpModuleResult
	else
		local helpModuleError = helpModuleOk and
			"MarkdownHelp.lua did not return a usable module." or tostring(helpModuleResult)
		MarkdownHelp = {
			Build = function(parent)
				local message = GUI.TextBlock(
					GUI.RectTransform(Vector2(0.96, 0.96), parent, GUI.Anchor.Center),
					"The Help browser could not be loaded.\n\n" .. helpModuleError,
					nil, nil, GUI.Alignment.TopLeft)
				message.CanBeFocused = false
				message.Wrap = true
				message.AutoScaleHorizontal = false
				message.AutoScaleVertical = false
				message.TextColor = Color(255, 150, 130)
			end
		}
		pcall(function()
			Utils.PrintErrorText("OptionsScreen: could not load Markdown Help: " .. helpModuleError)
		end)
	end
end

local TemporaryConfigCopy = {}
-- These preferences belong to this client even when the host temporarily
-- loads the server's shared configuration into the same options screen.
local LOCAL_CLIENT_CONFIG_KEYS = {
	AddressClosestCrewWhenUnaddressed = true
}
local LocalClientConfig = {}

local function CaptureLocalClientConfig(config)
	if type(config) ~= "table" then return end
	for key in pairs(LOCAL_CLIENT_CONFIG_KEYS) do
		LocalClientConfig[key] = config[key] == true
	end
end

local function ApplyLocalClientConfig(config)
	if type(config) ~= "table" then return end
	for key in pairs(LOCAL_CLIENT_CONFIG_KEYS) do
		config[key] = LocalClientConfig[key] == true
	end
end

CaptureLocalClientConfig(AI_NPC.Config)

local BestiaryStatus = nil
local BestiaryStatusChanged = nil
local VisionCapabilityStatus = nil
local VisionCapabilityStatusChanged = nil
local ChatTestStatus = nil
local ChatTestStatusChanged = nil
local OrdersTestStatus = nil
local OrdersTestStatusChanged = nil
local STTTestStatus = nil
local STTTestStatusChanged = nil
local TTSConnectionTestStatus = nil
local TTSConnectionTestStatusChanged = nil
local TTSConnectionExpectedRequestId = nil
local EmbeddingTestStatus = nil
local EmbeddingTestStatusChanged = nil
local EmbeddingTestExpectedRequestId = nil
local CrewConversationTestStatus = nil
local CrewConversationTestStatusChanged = nil
local CrewConversationTestExpectedRequestId = nil
local CrewConversationTestRequestSequence = 0

local function ParseBestiaryStatus(raw)
	local ok, value = pcall(json.parse, tostring(raw or "{}"))
	return ok and type(value) == "table" and value or { Error = "Could not read bestiary status." }
end

local function SetBestiaryStatus(status)
	BestiaryStatus = status
	if BestiaryStatusChanged then pcall(BestiaryStatusChanged, status) end
end

local function SetVisionCapabilityStatus(status)
	VisionCapabilityStatus = status
	if type(status) == "table" and tostring(status.Fingerprint or "") ~= "" and
		(status.Result == "supported" or status.Result == "unsupported" or status.Result == "error") then
		for _, config in ipairs({ TemporaryConfigCopy, AI_NPC.Config }) do
			config.ChatVisionTestFingerprint = tostring(status.Fingerprint)
			config.ChatVisionTestResult = tostring(status.Result)
			config.ChatVisionTestMessage = tostring(status.Message or "")
		end
	end
	if VisionCapabilityStatusChanged then pcall(VisionCapabilityStatusChanged, status) end
end

local function SetChatTestStatus(status)
	ChatTestStatus = status
	if ChatTestStatusChanged then pcall(ChatTestStatusChanged, status) end
end

local function SetOrdersTestStatus(status)
	OrdersTestStatus = status
	if OrdersTestStatusChanged then pcall(OrdersTestStatusChanged, status) end
end

local function SetSTTTestStatus(status)
	STTTestStatus = status
	if STTTestStatusChanged then pcall(STTTestStatusChanged, status) end
end

local function SetTTSConnectionTestStatus(status)
	TTSConnectionTestStatus = status
	if TTSConnectionTestStatusChanged then pcall(TTSConnectionTestStatusChanged, status) end
end

local function SetEmbeddingTestStatus(status)
	EmbeddingTestStatus = status
	if EmbeddingTestStatusChanged then pcall(EmbeddingTestStatusChanged, status) end
end

local function SetCrewConversationTestStatus(status)
	CrewConversationTestStatus = status
	if CrewConversationTestStatusChanged then
		pcall(CrewConversationTestStatusChanged, status)
	end
end

if Game.IsMultiplayer then
	Networking.Receive("receiveBestiaryStatus", function(message)
		SetBestiaryStatus(ParseBestiaryStatus(message.ReadString()))
	end)
	Networking.Receive("receiveChatVisionTestResult", function(message)
		SetVisionCapabilityStatus(ParseBestiaryStatus(message.ReadString()))
	end)
	Networking.Receive(TTS_CONNECTION_TEST_RESULT, function(message)
		local status = ParseBestiaryStatus(message.ReadString())
		if TTSConnectionExpectedRequestId == nil or
			tostring(status.RequestId or "") == tostring(TTSConnectionExpectedRequestId) then
			SetTTSConnectionTestStatus(status)
		end
	end)
	Networking.Receive(EMBEDDING_TEST_RESULT, function(message)
		local status = ParseBestiaryStatus(message.ReadString())
		if EmbeddingTestExpectedRequestId == nil or
			tostring(status.RequestId or "") == tostring(EmbeddingTestExpectedRequestId) then
			SetEmbeddingTestStatus(status)
		end
	end)
	Networking.Receive(CREW_CONVERSATION_TEST_RESULT, function(message)
		local status = ParseBestiaryStatus(message.ReadString())
		if CrewConversationTestExpectedRequestId == nil or
			tostring(status.RequestId or "") == tostring(CrewConversationTestExpectedRequestId)
		then
			SetCrewConversationTestStatus(status)
		end
	end)
end

local function RequestBestiaryStatus()
	SetBestiaryStatus(ParseBestiaryStatus(GetBestiaryStatusJson()))
end

local function FormatConfigLabel(input)
	local displayNames = {
		EnableStoreInventoryExpansion = "Enable Smart STORE Matching",
		EnableOrderReportSpeech = "Enable order report speech",
		EnableNaturalSpeechInOrderReports = "Enable natural speech in order reports",
		EnableAutonomousCrewConversations = "Enable AI Crew Banter",
		EnableVanillaRandomConversations = "Enable vanilla random conversations",
		EnableConversationSessionMemory = "Use new conversation memory",
		EnableLegacyConversationHistory = "Use legacy conversation history",
		ConversationHistoryToUse = "Legacy history lines",
		FirstWordMatching = "First word matching",
		EnableBestiaryContext = "Use bestiary knowledge in dialogue",
		EnableAutomaticBestiaryExpansion = "Discover modded creatures automatically",
		EnableBestiaryVisionDescriptions = "Generate field-guide descriptions",
		EnableBestiaryTargetingAdvice = "Generate creature aiming advice",
		BestiaryShortcutKey = "Bestiary Shortcut",
		OrderScannerItemsPerFrame = "Bot Item Search Speed",
		OrderReportFlushWindowMs = "Order Report Grouping Time",
		ChatGPTSubscriptionChatModel = "Model",
		ChatGPTSubscriptionChatReasoningEffort = "Reasoning Effort",
		ChatGPTSubscriptionChatServiceTier = "Service Tier",
		ChatGPTSubscriptionOrdersModel = "Model",
		ChatGPTSubscriptionOrdersReasoningEffort = "Reasoning Effort",
		ChatGPTSubscriptionOrdersServiceTier = "Service Tier",
		ResolveAddressedCrewThroughLLM = "Resolve addressed crew through LLM",
		AddressClosestCrewWhenUnaddressed = "Address closest nearby bot",
		DebugCombatOrders = "Debug combat orders",
		DebugFlipXPathFinderCacheInvalidationPatch = "Patch: FlipX path cache invalidation",
		DebugPathNodeLiveWaypointPositionPatch = "Patch: live waypoint positions"
	}
	if displayNames[input] then return displayNames[input] end

    -- Insert space between lowercase letter followed by uppercase (e.g., PromptInstructions → Prompt Instructions)
    input = input:gsub("(%l)(%u)", "%1 %2")

    -- Insert space between all-uppercase acronym and next capitalized word (e.g., APIKey → API Key)
    input = input:gsub("(%u)(%u%l)", "%1 %2")

    return input
end

-- Build a configKey -> purpose map from Base's shared mapping
local function BuildConfigKeyToPurpose()
    local map = {}
    local p2k = AI_NPC.AI_Providers and AI_NPC.AI_Providers.PurposeToEndpointConfigKey
    if not p2k then return map end

    for purpose, key in pairs(p2k) do
        -- Prefer chat over vision when both map to APIEndpoint
        if key == "APIEndpoint" then
            if purpose == "chat" then map[key] = "chat" end
        else
            map[key] = map[key] or purpose
        end
    end
    return map
end

local CONFIGKEY_TO_PURPOSE = BuildConfigKeyToPurpose()

local function IsEndpointConfigKey(configKey)
    return CONFIGKEY_TO_PURPOSE[configKey] ~= nil
end

local function GetProvidersForPurpose(purpose)
    local items = {}
    for id, Provider in pairs(AI_NPC.AI_Providers or {}) do
        if type(Provider) == "table" and Provider.Meta and Provider.Meta.id ~= "Base" then
            local meta = Provider.Meta
            local available = true
            if type(Provider.IsAvailable) == "function" then
                local ok, result = pcall(Provider.IsAvailable)
                available = ok and result == true
            end
            local supported =
                (meta.capabilities and meta.capabilities[purpose] == true) or
                (meta.endpoints and meta.endpoints[purpose] ~= nil)

            if supported and available then
                table.insert(items, { id = id, name = meta.displayName or id })
            end
        end
    end
    table.sort(items, function(a, b) return a.name < b.name end)
    return items
end


local function InferProviderId(purpose, endpoint)
    return AI_NPC.AI_Providers.GetProviderIdForEndpoint(purpose, endpoint) or "OpenAICompatible"
end

local function GetProviderMeta(providerId)
    local p = AI_NPC.AI_Providers and AI_NPC.AI_Providers[providerId]
    return p and p.Meta or nil
end

local function ProviderAllowsCustomEndpoint(meta, purpose)
	if AI_Providers and type(AI_Providers.AllowsCustomEndpoint) == "function" then
		local ok, result = pcall(AI_Providers.AllowsCustomEndpoint, meta, purpose)
		if ok then return result == true end
	end
	if type(meta) ~= "table" then return false end
	if type(meta.customEndpointPurposes) == "table" and
		meta.customEndpointPurposes[purpose] ~= nil then
		return meta.customEndpointPurposes[purpose] == true
	end
	return meta.allowsCustomEndpoint == true
end

local function DeepCopyTable(value, seen)
	if type(value) ~= "table" then return value end
	seen = seen or {}
	if seen[value] then return seen[value] end
	local copy = {}
	seen[value] = copy
	for key, entry in pairs(value) do
		copy[DeepCopyTable(key, seen)] = DeepCopyTable(entry, seen)
	end
	return copy
end

local function LoadDefaultOrderPrompt(config, input, refreshLayout)
	if type(config) ~= "table" or not input then return false end

	-- Read the file on every click so this always reflects the installed default,
	-- including defaults updated while a custom prompt remains in config.json.
	local ok, defaultConfig = pcall(dofile, AI_NPC.Path .. "/Lua/defaultconfig.lua")
	local defaultPrompt = ok and type(defaultConfig) == "table" and
		defaultConfig.OrderInstructions or nil
	if type(defaultPrompt) ~= "string" then
		local detail = ok and "OrderInstructions is missing." or tostring(defaultConfig)
		Utils.PrintErrorText("Could not load the default order prompt: " .. detail)
		return false
	end

	config.OrderInstructions = defaultPrompt
	input.Text = defaultPrompt
	if type(refreshLayout) == "function" then refreshLayout() end
	return true
end

local function BuildServerConfig(config)
	local serverConfig = DeepCopyTable(config)
	-- Never let a host's personal client preferences become server settings.
	for key in pairs(LOCAL_CLIENT_CONFIG_KEYS) do
		serverConfig[key] = nil
	end
	return serverConfig
end

local function EnsureProviderSettings(config)
	if type(config.ProviderSettings) ~= "table" then
		config.ProviderSettings = {}
	end
	return config.ProviderSettings
end

local function EnsureProviderSelections(config)
	if type(config.ProviderSelections) ~= "table" then
		config.ProviderSelections = {}
	end
	return config.ProviderSelections
end

-- Explicit selections distinguish custom-address providers; legacy configs still
-- infer their provider from the active endpoint until a selection is saved.
local function GetConfiguredProviderId(config, purpose, endpoint)
	local selections = EnsureProviderSelections(config)
	local selected = tostring(selections[purpose] or "")
	if selected == "" and type(config.ProviderSettings) == "table" and
		type(config.ProviderSettings[purpose]) == "table" then
		-- Read the early prototype location once so custom endpoints migrate cleanly.
		selected = tostring(config.ProviderSettings[purpose]._selectedProvider or "")
	end
	local meta = selected ~= "" and GetProviderMeta(selected) or nil
	local supportsPurpose = meta and (
		(meta.capabilities and meta.capabilities[purpose] == true) or
		(meta.endpoints and meta.endpoints[purpose] ~= nil))
	if supportsPurpose then return selected end
	return InferProviderId(purpose, endpoint)
end

local function SetConfiguredProviderId(config, purpose, providerId)
	if not purpose or not providerId or providerId == "" then return end
	EnsureProviderSelections(config)[purpose] = providerId
end

local RESET_PRESERVED_OPENAI_COMPATIBLE_PURPOSES = {
	"chat",
	"orders",
	"embeddings"
}

local function BuildDefaultConfigPreservingCredentials(currentConfig, defaultConfig)
	currentConfig = type(currentConfig) == "table" and currentConfig or {}
	local resetConfig = DeepCopyTable(type(defaultConfig) == "table" and defaultConfig or {})

	-- API keys are credentials, not gameplay preferences. Preserve both the active
	-- purpose keys and every saved provider profile key when loading defaults.
	local activeApiKeyNames = {}
	for _, configKey in pairs(AI_Providers.PurposeToApiKeyConfigKey or {}) do
		if configKey and configKey ~= "" then activeApiKeyNames[configKey] = true end
	end
	for configKey in pairs(currentConfig) do
		if type(configKey) == "string" and string.match(configKey, "APIKey$") then
			activeApiKeyNames[configKey] = true
		end
	end
	for configKey in pairs(activeApiKeyNames) do
		if currentConfig[configKey] ~= nil then
			resetConfig[configKey] = DeepCopyTable(currentConfig[configKey])
		end
	end

	local currentSettings = type(currentConfig.ProviderSettings) == "table" and
		currentConfig.ProviderSettings or {}
	local resetSettings = EnsureProviderSettings(resetConfig)
	local function EnsureResetProfile(purpose, providerId)
		if type(resetSettings[purpose]) ~= "table" then resetSettings[purpose] = {} end
		if type(resetSettings[purpose][providerId]) ~= "table" then
			resetSettings[purpose][providerId] = {}
		end
		return resetSettings[purpose][providerId]
	end

	for purpose, purposeSettings in pairs(currentSettings) do
		if type(purposeSettings) == "table" then
			for providerId, profile in pairs(purposeSettings) do
				if type(profile) == "table" and profile.apiKey ~= nil then
					EnsureResetProfile(purpose, providerId).apiKey = DeepCopyTable(profile.apiKey)
				end
			end
		end
	end

	-- Custom OpenAI-compatible endpoints and models are user connection data for
	-- these three LLM purposes. Preserve their complete profiles, even when a
	-- different provider is currently selected.
	for _, purpose in ipairs(RESET_PRESERVED_OPENAI_COMPATIBLE_PURPOSES) do
		local purposeSettings = currentSettings[purpose]
		local compatibleProfile = type(purposeSettings) == "table" and
			purposeSettings.OpenAICompatible or nil
		if type(compatibleProfile) == "table" then
			if type(resetSettings[purpose]) ~= "table" then resetSettings[purpose] = {} end
			resetSettings[purpose].OpenAICompatible = DeepCopyTable(compatibleProfile)
		end

		local endpointKey = AI_Providers.GetEndpointConfigKeyForPurpose(purpose)
		local selectedProvider = GetConfiguredProviderId(
			currentConfig, purpose, endpointKey and currentConfig[endpointKey] or "")
		if selectedProvider == "OpenAICompatible" then
			SetConfiguredProviderId(resetConfig, purpose, "OpenAICompatible")
			for _, configKey in ipairs({
				endpointKey,
				AI_Providers.GetApiKeyConfigKeyForPurpose(purpose),
				AI_Providers.GetModelConfigKeyForPurpose(purpose)
			}) do
				if configKey and currentConfig[configKey] ~= nil then
					resetConfig[configKey] = DeepCopyTable(currentConfig[configKey])
				end
			end
		end
	end

	return resetConfig
end

-- menu frame
local menu = nil
local configButton = nil
local setupConfigMenu
local selectedConfigSectionId = "general_chat"

local function OpenBestiary()
	if not BestiaryScreen then return false, "The bestiary screen is unavailable." end
	return pcall(function()
		BestiaryScreen.Open()
	end)
end

local function RecreateConfigMenu()
	if menu then
		menu.RectTransform.Parent = nil
	end
	menu = GUI.Frame(GUI.RectTransform(Vector2(0.80, 0.95), GUI.GUI.PauseMenu.RectTransform, GUI.Anchor.Center), "GUIFrame")
	-- Keep the menu responsive on smaller screens, while preventing it from growing past
	-- a comfortable fixed size on high-resolution displays.
	menu.RectTransform.MaxSize = Point(2000, 1330)
	setupConfigMenu()
	menu.Visible = true
end

-- returns the children of a component
local function GetChildren(comp)
    local tbl = {}
    for value in comp.GetAllChildren() do
        table.insert(tbl, value)
    end
    return tbl
end

-- Setup config menu
setupConfigMenu = function()
	if not menu then return end
	if AI_NPC.Globals.NormalizeCrewAddressingConfig then
		AI_NPC.Globals.NormalizeCrewAddressingConfig(TemporaryConfigCopy)
	end

	-- Add a button that goes behind the menu content, so we can close it when we click outside.
	local closeButton = GUI.Button(GUI.RectTransform(Vector2(1, 1), menu.RectTransform, GUI.Anchor.Center), "", GUI.Alignment.Center, nil)
	closeButton.OnClicked = function ()
		menu.Visible = not menu.Visible
	end

	-- Section navigation and section content host.
	local bodyLayout = GUI.LayoutGroup(
		GUI.RectTransform(Vector2(0.96, 0.85), menu.RectTransform, GUI.Anchor.TopCenter), nil)
	bodyLayout.RectTransform.RelativeOffset = Vector2(0, 0.065)
	bodyLayout.isHorizontal = true
	bodyLayout.Stretch = true

	local sectionNavigationFrame = GUI.Frame(
		GUI.RectTransform(Vector2(0.19, 1), bodyLayout.RectTransform), nil)
	sectionNavigationFrame.CanBeFocused = false
	-- LEFT NAVIGATION INNERFRAME: visible rounded background behind section buttons.
	local sectionNavigationBackground = GUI.Frame(
		GUI.RectTransform(Vector2(1, 1), sectionNavigationFrame.RectTransform, GUI.Anchor.TopCenter), "InnerFrame")
	sectionNavigationBackground.CanBeFocused = false
	local sectionNavigationList = GUI.ListBox(
		GUI.RectTransform(Vector2(1, 1), sectionNavigationBackground.RectTransform))
	-- The ListBox remains the scroll/content host; the visible container is the
	-- vanilla InnerFrame above it.
	sectionNavigationList.ContentBackground.Color = Color(0, 0, 0, 0)
	-- GUIListBox spacing is pixel-based, so derive it from 1% of the responsive
	-- navigation height.
	sectionNavigationList.Spacing = math.max(1, math.floor(sectionNavigationList.Rect.Height * 0.01 + 0.5))
	sectionNavigationList.CanBeFocused = false
	local helpNavigationFrame = GUI.Frame(
		GUI.RectTransform(Vector2(0.94, 0.085), sectionNavigationBackground.RectTransform, GUI.Anchor.BottomCenter), nil)
	helpNavigationFrame.RectTransform.RelativeOffset = Vector2(0, 0.05)
	helpNavigationFrame.CanBeFocused = false
	local pinnedNavigationFrame = GUI.Frame(
		GUI.RectTransform(Vector2(0.94, 0.085), sectionNavigationBackground.RectTransform, GUI.Anchor.BottomCenter), nil)
	pinnedNavigationFrame.RectTransform.RelativeOffset = Vector2(0, -0.02)
	pinnedNavigationFrame.CanBeFocused = false

	local navigationSpacer = GUI.Frame(
		GUI.RectTransform(Vector2(0.01, 1), bodyLayout.RectTransform), nil)
	navigationSpacer.CanBeFocused = false

	local sectionContentFrame = GUI.Frame(
		GUI.RectTransform(Vector2(0.80, 1), bodyLayout.RectTransform), nil)
	sectionContentFrame.CanBeFocused = false
	-- RIGHT CONTENT INNERFRAME: visible rounded background behind each section page.
	local sectionContentBackground = GUI.Frame(
		GUI.RectTransform(Vector2(1, 1), sectionContentFrame.RectTransform), "InnerFrame")
	sectionContentBackground.CanBeFocused = false
	-- Existing control builders consistently parent to menuList.Content.RectTransform.
	-- Route that stable interface to whichever section page is currently being built.
	local menuList = { Content = {} }
	local function SetSettingsContentList(listBox)
		if not listBox or not listBox.Content then
			error("OptionsScreen: invalid settings section list")
		end
		menuList.Content.RectTransform = listBox.Content.RectTransform
	end

	local footerLayout = GUI.LayoutGroup(
		GUI.RectTransform(Vector2(0.96, 0.075), menu.RectTransform, GUI.Anchor.BottomCenter), nil)
	footerLayout.isHorizontal = true
	footerLayout.Stretch = true
	local footerNavigationSpace = GUI.Frame(
		GUI.RectTransform(Vector2(0.20, 1), footerLayout.RectTransform), nil)
	footerNavigationSpace.CanBeFocused = false
	local buttonRow = GUI.LayoutGroup(
		GUI.RectTransform(Vector2(0.80, 1), footerLayout.RectTransform), nil)
	buttonRow.isHorizontal = true
	buttonRow.Stretch = true
	buttonRow.RelativeSpacing = 0.015
	
	-- Use the same framed subheading treatment as the settings pages while keeping
	-- the top margin compact.
	local titleFrame = GUI.Frame(
		GUI.RectTransform(Vector2(0.35, 0.045), menu.RectTransform, GUI.Anchor.TopCenter), "GUIFrame")
	titleFrame.RectTransform.RelativeOffset = Vector2(0, 0.012)
	titleFrame.CanBeFocused = false
	local titleFont = GUIStyle and GUIStyle.SubHeadingFont or nil
	local textTitle = GUI.TextBlock(
		GUI.RectTransform(Vector2(1, 1), titleFrame.RectTransform),
		"AI NPCS OPTIONS", nil, titleFont, GUI.Alignment.Center)
	textTitle.CanBeFocused = false
	textTitle.textScale = titleFont and 1.0 or 1.35
	textTitle.TextColor = Color(255, 255, 255)

	local canCustomizeCrewmates = Game.IsSingleplayer or
		(Game.IsMultiplayer and Game.Client ~= nil and Game.Client.IsServerOwner)

	local function OpenCustomizeScreen(character)
		if not character then return end

		if Game.IsSingleplayer then
			AI_NPC.CustomizeCharacterScreen.OpenLocal(character)
		elseif Game.IsMultiplayer and Game.Client and Game.Client.IsServerOwner then
			AI_NPC.CustomizeCharacterScreen.RequestOpenFromClient(character)
		end
	end

	local function GetConfigTooltip(configSetting)
		if not AI_NPC.ConfigDescription then return nil end
		local tooltip = AI_NPC.ConfigDescription[configSetting]
		if not tooltip or tooltip == "" then return nil end
		return tooltip
	end

	local function SetTooltip(component, tooltip)
		if component and tooltip and tooltip ~= "" then
			component.ToolTip = tooltip
		end
		return component
	end

	local function SetConfigTooltip(component, configSetting)
		return SetTooltip(component, GetConfigTooltip(configSetting))
	end

	local function IsExperimentalSetting(configSetting)
		local tooltip = GetConfigTooltip(configSetting)
		if not tooltip then return false end

		tooltip = string.lower(tostring(tooltip))
		return string.find(tooltip, "experimental", 1, true) ~= nil or
			string.find(tooltip, "not fully implemented", 1, true) ~= nil
	end

	local function GetSettingLabel(configSetting)
		local label = FormatConfigLabel(configSetting)
		if IsExperimentalSetting(configSetting) then
			label = label .. " (Experimental)"
		end
		return label
	end

	local function AddSettingLabel(configSetting)
		local text = GUI.TextBlock(
			GUI.RectTransform(Vector2(0.55, 0.04), menuList.Content.RectTransform),
			GetSettingLabel(configSetting),
			nil, nil, GUI.Alignment.BottomLeft
		)
		text.CanBeFocused = false
		SetConfigTooltip(text, configSetting)
		return text
	end

	local function AddHintStrip(text)
		if not text or text == "" then return nil end
		local hint = GUI.TextBlock(
			GUI.RectTransform(Vector2(1, 0.035), menuList.Content.RectTransform),
			text,
			nil, nil, GUI.Alignment.Center
		)
		hint.CanBeFocused = false
		hint.TextColor = Color(169, 212, 187)
		hint.Wrap = true
		return hint
	end

	local function AddSettingHintStrip(configSetting)
		return AddHintStrip(GetConfigTooltip(configSetting))
	end

	local function AddOrderInstructionsHintStrip(input, refreshInputLayout)
		local strip = GUI.Frame(
			GUI.RectTransform(Vector2(1, 0.045), menuList.Content.RectTransform), nil)
		local stripHeight = 24
		strip.RectTransform.MinSize = Point(0, stripHeight)
		strip.RectTransform.MaxSize = Point(100000, stripHeight)
		strip.CanBeFocused = false

		-- Keep the description centered across the full menu width. The button is
		-- independently anchored on top of the strip's unused right-hand space.
		local hint = GUI.TextBlock(
			GUI.RectTransform(Vector2(1, 1), strip.RectTransform),
			GetConfigTooltip("OrderInstructions"),
			nil, nil, GUI.Alignment.Center)
		hint.CanBeFocused = false
		hint.TextColor = Color(169, 212, 187)
		hint.Wrap = true

		local loadButton = GUI.Button(
			GUI.RectTransform(Vector2(0.12, 1), strip.RectTransform, GUI.Anchor.CenterRight),
			"Load default prompt", GUI.Alignment.Center, "GUIButtonSmall")
		local buttonWidth = 160
		pcall(function()
			buttonWidth = math.ceil(loadButton.TextBlock.Font.MeasureString(loadButton.Text).X + 32)
		end)
		loadButton.RectTransform.MinSize = Point(buttonWidth, 0)
		loadButton.RectTransform.MaxSize = Point(buttonWidth, 100000)
		pcall(function() loadButton.TextBlock.SetTextPos() end)
		loadButton.TextBlock.TextOffset = Vector2(0, -2)
		SetTooltip(loadButton,
			"Replace the editor contents with OrderInstructions from Lua/defaultconfig.lua. Press Apply to save it.")
		loadButton.OnClicked = function()
			LoadDefaultOrderPrompt(TemporaryConfigCopy, input, refreshInputLayout)
			return true
		end

		return strip
	end
	
	-- Begin special options.
	local moderationCheckbox -- Moderation checkbox.
	--local apiKeyCheckbox -- API Key checkbox.
	local linkButton -- OpenRouter helper link.

	-- ----------------------------
	-- OpenRouter models (global cache, load-once)
	-- ----------------------------
	AI_NPC.Globals.CachedModels = AI_NPC.Globals.CachedModels or {}
	local openRouterModelsLoading = false

	local function EnsureOpenRouterModelsLoaded(onDone)
		onDone = onDone or function() end
		if AI_NPC.Globals.CachedModels and #AI_NPC.Globals.CachedModels > 0 then
			onDone(true)
			return
		end
		if openRouterModelsLoading then return end
		openRouterModelsLoading = true

		Networking.HttpRequest(
			"https://openrouter.ai/api/v1/models",
			function(res)
				openRouterModelsLoading = false
				local ok, parsed = pcall(json.parse, res)
				if not ok or not parsed then
					AI_NPC.Utils.PrintErrorText("OpenRouter models: JSON parse failed.")
					AI_NPC.Utils.PrintErrorText("Raw: " .. tostring(res))
					onDone(false)
					return
				end
				if parsed.error then
					AI_NPC.Utils.PrintErrorText("OpenRouter models error: " .. tostring(parsed.error.message or parsed.error))
					onDone(false)
					return
				end
				if type(parsed.data) ~= "table" then
					AI_NPC.Utils.PrintErrorText("OpenRouter models: missing data[]")
					onDone(false)
					return
				end
				AI_NPC.Globals.CachedModels = parsed.data
				onDone(true)
			end,
			nil,
			"GET",
			"application/json",
			nil,
			AI_NPC.Path .. "/HTTP_Models.txt"
		)
	end

	-- ----------------------------
	-- Provider selector
	-- ----------------------------
	local BUNDLED_STT_PROVIDER_ID = "BundledWhisper"
	local BUNDLED_STT_PROVIDER_NAME = "Bundled Whisper (Free)"

	local function AddProviderSelector(endpointConfigKey, purpose, opts)
		opts = opts or {}

		local title = AddSettingLabel(endpointConfigKey)

		local row = GUI.LayoutGroup(GUI.RectTransform(Vector2(1, 0.045), menuList.Content.RectTransform), nil)
		row.isHorizontal = true
		SetConfigTooltip(row, endpointConfigKey)

		local providers = GetProvidersForPurpose(purpose)
		local extraProviderCount = purpose == "stt" and 1 or 0
		local dd = GUI.DropDown(GUI.RectTransform(Vector2(0.35, 1), row.RectTransform), "Select provider", #providers + extraProviderCount + 1, nil, false)
		dd.MustSelectAtLeastOne = true
		SetConfigTooltip(dd, endpointConfigKey)
		if purpose == "stt" then
			dd.AddItem(BUNDLED_STT_PROVIDER_NAME, BUNDLED_STT_PROVIDER_ID)
		end
		for _, item in ipairs(providers) do
			dd.AddItem(item.name, item.id)
		end

		local tb = GUI.TextBox(
			GUI.RectTransform(Vector2(0.65, 1), row.RectTransform),
			tostring(TemporaryConfigCopy[endpointConfigKey] or ""),
			nil, nil, GUI.Alignment.CenterLeft
		)
		tb.Visible = false
		SetConfigTooltip(tb, endpointConfigKey)

		local suppressEndpointChanged = false
		local suppressProviderSelected = false

		local state = {
			purpose = purpose,
			endpointConfigKey = endpointConfigKey,
			title = title,
			row = row,
			dropdown = dd,
			endpointTextBox = tb,
			providerId = nil,
			providerMeta = nil,
		}
		state.SetEndpointValue = function(value)
			value = Utils.TrimSurroundingWhitespace(tostring(value or ""))
			TemporaryConfigCopy[endpointConfigKey] = value
			suppressEndpointChanged = true
			tb.Text = value
			suppressEndpointChanged = false
		end

		local function Apply(providerId, applyDefaults)
			local previousProviderId = state.providerId
			if previousProviderId and previousProviderId ~= providerId and
				previousProviderId ~= BUNDLED_STT_PROVIDER_ID and opts.onProviderChanging then
				opts.onProviderChanging(previousProviderId, state.providerMeta, state)
			end

			state.providerId = providerId
			state.providerMeta = GetProviderMeta(providerId)
			local usesBundledSTT = purpose == "stt" and providerId == BUNDLED_STT_PROVIDER_ID
			if usesBundledSTT then
				TemporaryConfigCopy.UseLocalSpeechToText = true
				tb.Visible = false
				tb.Enabled = false
				if opts.onProviderChanged then
					opts.onProviderChanged(providerId, nil, applyDefaults, state)
				end
				return
			end
			if purpose == "stt" then
				TemporaryConfigCopy.UseLocalSpeechToText = false
			end
			SetConfiguredProviderId(TemporaryConfigCopy, purpose, providerId)
			local meta = state.providerMeta

			local usesDedicatedEndpointEditor = opts.usesDedicatedEndpointEditor and
				opts.usesDedicatedEndpointEditor(providerId, meta) == true
			local allowsCustom = ProviderAllowsCustomEndpoint(meta, purpose)

			if usesDedicatedEndpointEditor then
				local endpoint = tb.Text
				if opts.getEndpointForProvider then
					endpoint = opts.getEndpointForProvider(providerId, endpoint)
				end
				TemporaryConfigCopy[endpointConfigKey] =
					Utils.TrimSurroundingWhitespace(tostring(endpoint or ""))
				suppressEndpointChanged = true
				tb.Text = TemporaryConfigCopy[endpointConfigKey]
				suppressEndpointChanged = false
				tb.Visible = false
				tb.Enabled = false
			elseif allowsCustom or not meta then
				tb.Visible = true
				tb.Enabled = true
				local endpoint = tb.Text
				if opts.getEndpointForProvider then
					endpoint = opts.getEndpointForProvider(providerId, endpoint)
				end
				endpoint = Utils.TrimSurroundingWhitespace(tostring(endpoint or ""))
				TemporaryConfigCopy[endpointConfigKey] = endpoint
				if tb.Text ~= endpoint then
					suppressEndpointChanged = true
					tb.Text = endpoint
					suppressEndpointChanged = false
				end
			else
				local ep = meta.endpoints and meta.endpoints[purpose]
				TemporaryConfigCopy[endpointConfigKey] = ep or ""

				tb.Visible = false
				tb.Enabled = false
			end

			if opts.onProviderChanged then
				opts.onProviderChanged(providerId, meta, applyDefaults, state)
			end
		end

		tb.OnTextChangedDelegate = function(comp)
			if suppressEndpointChanged then return end

			TemporaryConfigCopy[endpointConfigKey] = Utils.TrimSurroundingWhitespace(comp.Text)
			-- Editing a custom address must not change the provider that interprets it.
			local pid = state.providerId or
				GetConfiguredProviderId(TemporaryConfigCopy, purpose, TemporaryConfigCopy[endpointConfigKey])
			if opts.onEndpointChanged then
				opts.onEndpointChanged(pid, TemporaryConfigCopy[endpointConfigKey])
			end
		end

		local initialPid
		if purpose == "stt" and TemporaryConfigCopy.UseLocalSpeechToText == true then
			initialPid = BUNDLED_STT_PROVIDER_ID
		else
			initialPid = GetConfiguredProviderId(
				TemporaryConfigCopy, purpose, TemporaryConfigCopy[endpointConfigKey] or "") or "OpenAICompatible"
		end
		pcall(function() dd.SelectItem(initialPid) end)
		Apply(initialPid, false)

		dd.OnSelected = function(_, providerId)
			if suppressProviderSelected then return end
			Apply(providerId, true)
		end

		state.Apply = Apply
		return state
	end

	-- ----------------------------
	-- Per-purpose provider section
	-- ----------------------------

	local SKIP_KEYS = {}

	local function MarkSkipKey(k)
		if k and k ~= "" then SKIP_KEYS[k] = true end
	end

	-- mark all provider-bound config keys (so the generic loop doesn't also render them)
	for _, k in pairs(AI_Providers.PurposeToEndpointConfigKey or {}) do MarkSkipKey(k) end
	for _, k in pairs(AI_Providers.PurposeToApiKeyConfigKey or {}) do MarkSkipKey(k) end
	for _, k in pairs(AI_Providers.PurposeToModelConfigKey or {}) do MarkSkipKey(k) end
	for _, k in ipairs({
		"ProviderSelections",
		"ProviderSettings",
		"ChatVisionTestFingerprint",
		"ChatVisionTestResult",
		"ChatVisionTestMessage",
		"ChatGPTSubscriptionChatModel",
		"ChatGPTSubscriptionChatReasoningEffort",
		"ChatGPTSubscriptionChatServiceTier",
		"ChatGPTSubscriptionOrdersModel",
		"ChatGPTSubscriptionOrdersReasoningEffort",
		"ChatGPTSubscriptionOrdersServiceTier",
		"BestiaryShortcutModifier"
	}) do MarkSkipKey(k) end
	--MarkSkipKey("UseAPIKey")
	MarkSkipKey("Moderation")

	local function GetSubscriptionConfigKeys(purpose)
		if purpose == "chat" then
			return {
				model = "ChatGPTSubscriptionChatModel",
				effort = "ChatGPTSubscriptionChatReasoningEffort",
				serviceTier = "ChatGPTSubscriptionChatServiceTier"
			}
		elseif purpose == "orders" then
			return {
				model = "ChatGPTSubscriptionOrdersModel",
				effort = "ChatGPTSubscriptionOrdersReasoningEffort",
				serviceTier = "ChatGPTSubscriptionOrdersServiceTier"
			}
		end
		return nil
	end

	local function AddPurposeProviderSection(purpose, opts)
		opts = opts or {}

		local endpointKey = AI_Providers.GetEndpointConfigKeyForPurpose(purpose)
		local apiKeyKey  = AI_Providers.GetApiKeyConfigKeyForPurpose(purpose)
		local modelKey   = AI_Providers.GetModelConfigKeyForPurpose(purpose)
		local subscriptionKeys = GetSubscriptionConfigKeys(purpose)

		local section = {
			purpose = purpose,
			endpointKey = endpointKey,
			apiKeyKey = apiKeyKey,
			modelKey = modelKey,
			providerId = nil,
			providerMeta = nil,
			ExternalEnabled = true,

			-- controls
			providerState = nil,
			player2InstanceTitle = nil,
			player2InstanceRow = nil,
			player2InstanceDropDown = nil,
			player2RefreshButton = nil,
			player2StatusText = nil,
			player2BaseTitle = nil,
			player2BaseRow = nil,
			player2BaseTextBox = nil,
			player2Profiles = {},
			player2SelectionMap = {},
			player2ProfilesLoaded = false,
			player2LastValidEndpoint = nil,
			apiKeyTitle = nil,
			apiKeyRow = nil,
			apiKeyTextBox = nil,
			modelRowTitle = nil,
			modelRow = nil,
			modelTextBox = nil,
			modelInfoText = nil,
			ttsOutputFormatTitle = nil,
			ttsOutputFormatRow = nil,
			ttsOutputFormatDropDown = nil,
			ttsVoicesEndpointTitle = nil,
			ttsVoicesEndpointRow = nil,
			ttsVoicesEndpointTextBox = nil,
			ttsCustomVoicesTitle = nil,
			ttsCustomVoicesRow = nil,
			ttsCustomVoicesTextBox = nil,
			ttsOutputFormatValue = "",
			subscriptionStatusRow = nil,
			subscriptionStatusText = nil,
			subscriptionRefreshButton = nil,
			subscriptionModelTitle = nil,
			subscriptionModelRow = nil,
			subscriptionModelDropDown = nil,
			subscriptionEffortTitle = nil,
			subscriptionEffortRow = nil,
			subscriptionEffortDropDown = nil,
			subscriptionServiceTierTitle = nil,
			subscriptionServiceTierRow = nil,
			subscriptionServiceTierDropDown = nil,
			subscriptionModels = {},

			moderationTitle = nil,
			moderationRow = nil,

			-- OpenRouter picker controls (created on-demand)
			orDropDown = nil,
			orFreeOnly = nil,
			orRefresh = nil,
		}
		section.SetExternalEnabled = function(enabled)
			section.ExternalEnabled = enabled ~= false
			local providerState = section.providerState
			for _, component in pairs({
				providerState and providerState.title,
				providerState and providerState.row,
				section.player2InstanceTitle,
				section.player2InstanceRow,
				section.player2BaseTitle,
				section.player2BaseRow,
				section.modelRowTitle,
				section.modelRow,
				section.modelInfoText,
				section.ttsOutputFormatTitle,
				section.ttsOutputFormatRow,
				section.ttsVoicesEndpointTitle,
				section.ttsVoicesEndpointRow,
				section.ttsCustomVoicesTitle,
				section.ttsCustomVoicesRow,
				section.apiKeyTitle,
				section.apiKeyRow,
				section.subscriptionStatusRow,
				section.subscriptionModelTitle,
				section.subscriptionModelRow,
				section.subscriptionEffortTitle,
				section.subscriptionEffortRow,
				section.subscriptionServiceTierTitle,
				section.subscriptionServiceTierRow,
				section.moderationTitle,
				section.moderationRow
			}) do
				if component then
					component.Enabled = section.ExternalEnabled and component.Visible
				end
			end

			if providerState then
				providerState.dropdown.Enabled = section.ExternalEnabled
				providerState.dropdown.ButtonEnabled = section.ExternalEnabled
				providerState.endpointTextBox.Enabled =
					section.ExternalEnabled and providerState.endpointTextBox.Visible
			end
			local player2Enabled = section.ExternalEnabled and section.player2InstanceRow and
				section.player2InstanceRow.Visible
			if section.player2InstanceDropDown then
				section.player2InstanceDropDown.Enabled = player2Enabled == true
				section.player2InstanceDropDown.ButtonEnabled = player2Enabled == true
			end
			if section.player2RefreshButton then
				section.player2RefreshButton.Enabled = player2Enabled == true
			end
			if section.player2BaseTextBox then
				section.player2BaseTextBox.Enabled = section.ExternalEnabled and
					section.player2BaseRow and section.player2BaseRow.Visible
			end
			if section.modelTextBox then
				section.modelTextBox.Enabled =
					section.ExternalEnabled and section.modelRow and section.modelRow.Visible
			end
			if section.apiKeyTextBox then
				section.apiKeyTextBox.Enabled =
					section.ExternalEnabled and section.apiKeyRow and section.apiKeyRow.Visible
			end
			if section.ttsOutputFormatDropDown then
				local enabled = section.ExternalEnabled and section.ttsOutputFormatRow and
					section.ttsOutputFormatRow.Visible
				section.ttsOutputFormatDropDown.Enabled = enabled
				section.ttsOutputFormatDropDown.ButtonEnabled = enabled
			end
			if section.ttsVoicesEndpointTextBox then
				section.ttsVoicesEndpointTextBox.Enabled = section.ExternalEnabled and
					section.ttsVoicesEndpointRow and section.ttsVoicesEndpointRow.Visible
			end
			if section.ttsCustomVoicesTextBox then
				section.ttsCustomVoicesTextBox.Enabled = section.ExternalEnabled and
					section.ttsCustomVoicesRow and section.ttsCustomVoicesRow.Visible
			end
		end
		local subscriptionModelsLoading = false
		local subscriptionSelectionUpdating = false
		local providerProfileUpdating = false
		local ttsSettingsUpdating = false
		local player2SelectionUpdating = false
		local player2EndpointUpdating = false
		local player2LoadToken = 0

		local function GetProviderProfile(providerId, create)
			if not providerId or providerId == "" then return nil end
			local settings = EnsureProviderSettings(TemporaryConfigCopy)
			if type(settings[purpose]) ~= "table" then
				if not create then return nil end
				settings[purpose] = {}
			end
			if type(settings[purpose][providerId]) ~= "table" then
				if not create then return nil end
				settings[purpose][providerId] = {}
			end
			return settings[purpose][providerId]
		end

		local function CustomVoicesToText(value)
			if type(value) ~= "table" then return tostring(value or "") end
			local values = {}
			for _, entry in ipairs(value) do
				if type(entry) == "table" then
					entry = entry.id or entry.Id or entry.name or entry.Name
				end
				entry = Utils.TrimSurroundingWhitespace(tostring(entry or ""))
				if entry ~= "" then table.insert(values, entry) end
			end
			return table.concat(values, ", ")
		end

		local function ProfileValueOrAlias(profile, primaryKey, aliasKey)
			if type(profile) ~= "table" then return nil end
			local value = profile[primaryKey]
			if type(value) == "string" and Utils.TrimSurroundingWhitespace(value) == "" then
				value = nil
			elseif type(value) == "table" and next(value) == nil then
				value = nil
			end
			return value ~= nil and value or profile[aliasKey]
		end

		local PLAYER2_DEFAULT_SELECTION = "__player2_default"
		local PLAYER2_MANUAL_SELECTION = "__player2_manual"
		local PLAYER2_UNAVAILABLE_SELECTION = "__player2_unavailable"

		local function SupportsPlayer2InstancePicker()
			return purpose == "chat" or purpose == "orders" or purpose == "tts"
		end

		local function GetPlayer2Provider()
			return AI_Providers and AI_Providers.Player2 or nil
		end

		local function TryNormalizePlayer2Base(value)
			value = Utils.TrimSurroundingWhitespace(tostring(value or ""))
			if value == "" then return nil end
			-- Avoid calling NormalizeBaseUrl on partial textbox input: its safe fallback
			-- is the local default, which must not replace a saved/manual address.
			if value:find("%s") or value:find("[?#]") or
				not string.lower(value):match("^https?://[^/%s]+") then return nil end
			local player2 = GetPlayer2Provider()
			local normalizer = player2 and
				(player2.TryNormalizeBaseUrl or player2.NormalizeBaseUrl) or nil
			if type(normalizer) == "function" then
				local ok, normalized = pcall(normalizer, value)
				normalized = ok and Utils.TrimSurroundingWhitespace(tostring(normalized or "")) or ""
				if normalized ~= "" then return normalized end
			end
			return value:gsub("/+$", "")
		end

		local function GetDefaultPlayer2Base()
			local player2 = GetPlayer2Provider()
			if player2 and type(player2.GetDefaultBaseUrl) == "function" then
				local ok, value = pcall(player2.GetDefaultBaseUrl)
				local normalized = ok and TryNormalizePlayer2Base(value) or nil
				if normalized then return normalized end
			end
			return "http://127.0.0.1:4315"
		end

		local function SetPlayer2Status(text)
			if section.player2StatusText then
				section.player2StatusText.Text = tostring(text or "")
			end
		end

		local function SetPlayer2ControlsVisible(visible)
			visible = visible == true and SupportsPlayer2InstancePicker()
			for _, component in ipairs({
				section.player2InstanceTitle,
				section.player2InstanceRow,
				section.player2BaseTitle,
				section.player2BaseRow
			}) do
				if component then
					component.Visible = visible
					component.Enabled = visible and section.ExternalEnabled
				end
			end
			section.SetExternalEnabled(section.ExternalEnabled)
		end

		local function SetPlayer2EndpointValue(value, writeProfile)
			value = Utils.TrimSurroundingWhitespace(tostring(value or ""))
			local normalized = TryNormalizePlayer2Base(value)
			if normalized then
				value = normalized
				section.player2LastValidEndpoint = normalized
			end

			if section.providerState and section.providerState.SetEndpointValue then
				section.providerState.SetEndpointValue(value)
			else
				TemporaryConfigCopy[endpointKey] = value
			end
			if section.player2BaseTextBox then
				player2EndpointUpdating = true
				section.player2BaseTextBox.Text = value
				player2EndpointUpdating = false
			end
			if writeProfile and normalized then
				GetProviderProfile("Player2", true).endpoint = normalized
			end
			return normalized
		end

		local function CommitPlayer2Endpoint(value)
			local profile = GetProviderProfile("Player2", true)
			local raw = Utils.TrimSurroundingWhitespace(tostring(value or ""))
			local normalized = TryNormalizePlayer2Base(raw)
			local restoredPrevious = false
			if not normalized then
				normalized = TryNormalizePlayer2Base(section.player2LastValidEndpoint) or
					TryNormalizePlayer2Base(profile.endpoint)
				restoredPrevious = normalized ~= nil
			end

			-- Only a genuinely new Player2 profile gets the local default implicitly.
			if not normalized and raw == "" and
				Utils.TrimSurroundingWhitespace(tostring(profile.endpoint or "")) == "" then
				normalized = GetDefaultPlayer2Base()
			end

			if normalized then
				SetPlayer2EndpointValue(normalized, true)
				if restoredPrevious then
					SetPlayer2Status("Invalid base URL; kept the previous saved Player2 instance.")
				end
				return normalized
			end

			-- Preserve an old unrecognized value instead of silently redirecting it.
			profile.endpoint = raw
			SetPlayer2EndpointValue(raw, false)
			SetPlayer2Status("Enter a Player2 base URL beginning with http:// or https://.")
			return raw
		end

		local function GetPlayer2CurrentEndpoint()
			local profile = GetProviderProfile("Player2", false)
			local value = section.player2BaseTextBox and section.player2BaseTextBox.Text or nil
			if Utils.TrimSurroundingWhitespace(tostring(value or "")) == "" and profile then
				value = profile.endpoint
			end
			if Utils.TrimSurroundingWhitespace(tostring(value or "")) == "" then
				value = TemporaryConfigCopy[endpointKey]
			end
			return Utils.TrimSurroundingWhitespace(tostring(value or ""))
		end

		local function PopulatePlayer2Instances()
			local dropDown = section.player2InstanceDropDown
			if not dropDown then return end
			local profile = GetProviderProfile("Player2", true)
			local current = TryNormalizePlayer2Base(GetPlayer2CurrentEndpoint())
			local defaultBase = GetDefaultPlayer2Base()
			local savedId = tostring(profile.player2ProfileId or "")
			local savedName = tostring(profile.player2ProfileName or "")

			player2SelectionUpdating = true
			dropDown.ClearChildren()
			section.player2SelectionMap = {}
			dropDown.AddItem("Default local (" .. defaultBase .. ")", PLAYER2_DEFAULT_SELECTION)

			local selectedKey = nil
			for index, discovered in ipairs(section.player2Profiles or {}) do
				local base = TryNormalizePlayer2Base(
					discovered.base_url or discovered.BaseUrl or discovered.endpoint)
				if base then
					local id = tostring(discovered.id or discovered.Id or "")
					local name = tostring(discovered.name or discovered.Name or id)
					if name == "" then name = base end
					local key = "__player2_profile_" .. tostring(index)
					section.player2SelectionMap[key] = { id = id, name = name, base_url = base }
					dropDown.AddItem(name, key)
					if not selectedKey and savedId ~= "" and id == savedId then
						selectedKey = key
						-- A stable profile ID is authoritative when Player2 moves that
						-- profile to a new base. The previous URL remains usable offline
						-- until discovery succeeds and this pending config is applied.
						if current ~= base then
							profile.player2ProfileName = name
							SetPlayer2EndpointValue(base, true)
							current = base
						end
					elseif savedId == "" and current and base == current then
						selectedKey = key
					end
				end
			end

			if not selectedKey and savedId ~= "" then
				local label = savedName ~= "" and savedName or savedId
				dropDown.AddItem(label .. " (saved; unavailable)", PLAYER2_UNAVAILABLE_SELECTION)
				selectedKey = PLAYER2_UNAVAILABLE_SELECTION
			end
			dropDown.AddItem("Manual / custom URL", PLAYER2_MANUAL_SELECTION)

			if not selectedKey then
				selectedKey = current == defaultBase and PLAYER2_DEFAULT_SELECTION or PLAYER2_MANUAL_SELECTION
			end
			pcall(function() dropDown.SelectItem(selectedKey) end)
			player2SelectionUpdating = false
		end

		local function LoadPlayer2Profiles(forceRefresh)
			if not SupportsPlayer2InstancePicker() or not section.player2InstanceDropDown then return end
			local player2 = GetPlayer2Provider()
			if not player2 or type(player2.LoadProfiles) ~= "function" then
				section.player2Profiles = {}
				section.player2ProfilesLoaded = false
				PopulatePlayer2Instances()
				SetPlayer2Status("Player2 profile discovery is unavailable; saved settings are preserved.")
				return
			end

			player2LoadToken = player2LoadToken + 1
			local token = player2LoadToken
			SetPlayer2Status("Discovering Player2 instances...")
			player2.LoadProfiles(function(profiles, err)
				-- Menus can be rebuilt or providers switched while the HTTP request is pending.
				if token ~= player2LoadToken or section.providerId ~= "Player2" then return end
				section.player2ProfilesLoaded = true
				section.player2Profiles = type(profiles) == "table" and profiles or {}
				PopulatePlayer2Instances()
				if err then
					if #section.player2Profiles > 0 then
						SetPlayer2Status("Refresh failed; showing cached instances and preserving the saved URL.")
					else
						SetPlayer2Status("Discovery unavailable; saved/manual URL preserved.")
					end
				elseif #section.player2Profiles == 0 then
					SetPlayer2Status("No discovered profiles; use the local default or a manual URL.")
				else
					SetPlayer2Status("Found " .. tostring(#section.player2Profiles) .. " Player2 instance(s).")
				end
			end, forceRefresh == true)
		end

		local function ApplyPlayer2InstanceUI(providerId)
			local isPlayer2 = SupportsPlayer2InstancePicker() and providerId == "Player2"
			SetPlayer2ControlsVisible(isPlayer2)
			if not isPlayer2 then
				-- Invalidate callbacks from a profile request started for the previous provider.
				player2LoadToken = player2LoadToken + 1
				return
			end
			if not section.player2InstanceDropDown then return end

			local profile = GetProviderProfile("Player2", true)
			local saved = Utils.TrimSurroundingWhitespace(tostring(
				profile.endpoint or TemporaryConfigCopy[endpointKey] or ""))
			local normalized = TryNormalizePlayer2Base(saved)
			if normalized then
				SetPlayer2EndpointValue(normalized, true)
			elseif saved == "" then
				SetPlayer2EndpointValue(GetDefaultPlayer2Base(), true)
			else
				SetPlayer2EndpointValue(saved, false)
				SetPlayer2Status("Saved Player2 URL is unrecognized; edit it before applying.")
			end

			PopulatePlayer2Instances()
			if not section.player2ProfilesLoaded then
				LoadPlayer2Profiles(false)
			end
		end

		local function StoreProviderProfile(providerId, endpointOverride)
			if not providerId or providerId == "" or providerId == "ChatGPTSubscription" then return end
			local profile = GetProviderProfile(providerId, true)
			local meta = GetProviderMeta(providerId)
			if providerId == "Player2" and SupportsPlayer2InstancePicker() then
				if section.player2BaseTextBox then endpointOverride = section.player2BaseTextBox.Text end
				endpointOverride = CommitPlayer2Endpoint(endpointOverride or TemporaryConfigCopy[endpointKey])
			elseif meta and not ProviderAllowsCustomEndpoint(meta, purpose) then
				endpointOverride = TemporaryConfigCopy[endpointKey]
			end
			profile.endpoint = Utils.TrimSurroundingWhitespace(tostring(endpointOverride or TemporaryConfigCopy[endpointKey] or ""))
			if modelKey then profile.model = tostring(TemporaryConfigCopy[modelKey] or "") end
			if apiKeyKey then profile.apiKey = tostring(TemporaryConfigCopy[apiKeyKey] or "") end
			if purpose == "tts" then
				if section.ttsOutputFormatValue ~= "" then
					profile.outputFormat = section.ttsOutputFormatValue
				end
				if section.ttsVoicesEndpointTextBox then
					profile.voicesEndpoint = Utils.TrimSurroundingWhitespace(
						section.ttsVoicesEndpointTextBox.Text or "")
				end
				if section.ttsCustomVoicesTextBox then
					profile.customVoices = tostring(section.ttsCustomVoicesTextBox.Text or "")
				end
			end
		end

		local function ProviderProfileValue(providerId, field, configKey)
			local profile = GetProviderProfile(providerId, false)
			-- An explicit blank model is meaningful for compatible servers that do not use one.
			if profile and profile[field] ~= nil then
				return tostring(profile[field])
			end
			if field == "model" then
				local meta = GetProviderMeta(providerId)
				local defaultModel = meta and meta.defaultModels and meta.defaultModels[purpose]
				if defaultModel and defaultModel ~= "" then return tostring(defaultModel) end
			end
			return tostring((AI_NPC.DefaultConfig and AI_NPC.DefaultConfig[configKey]) or "")
		end

		local function RestoreProviderProfile(providerId)
			if providerId == "ChatGPTSubscription" then return end
			providerProfileUpdating = true
			if modelKey then
				TemporaryConfigCopy[modelKey] = ProviderProfileValue(providerId, "model", modelKey)
				if section.modelTextBox then section.modelTextBox.Text = TemporaryConfigCopy[modelKey] end
			end
			if apiKeyKey then
				TemporaryConfigCopy[apiKeyKey] = ProviderProfileValue(providerId, "apiKey", apiKeyKey)
				if section.apiKeyTextBox then section.apiKeyTextBox.Text = TemporaryConfigCopy[apiKeyKey] end
			end
			providerProfileUpdating = false
		end

		local initialProviderId = GetConfiguredProviderId(
			TemporaryConfigCopy, purpose, TemporaryConfigCopy[endpointKey] or "") or "OpenAICompatible"
		local storedSelection = type(TemporaryConfigCopy.ProviderSelections) == "table" and
			tostring(TemporaryConfigCopy.ProviderSelections[purpose] or "") or ""
		-- Legacy configurations need their active values migrated into a profile. A
		-- brand-new explicit provider instead starts from its metadata defaults.
		if storedSelection ~= initialProviderId or GetProviderProfile(initialProviderId, false) then
			StoreProviderProfile(initialProviderId, TemporaryConfigCopy[endpointKey])
		end
		if initialProviderId == "ChatGPTSubscription" and not GetProviderProfile("OpenAICompatible", false) then
			local profile = GetProviderProfile("OpenAICompatible", true)
			profile.endpoint = tostring((AI_NPC.DefaultConfig and AI_NPC.DefaultConfig[endpointKey]) or "")
			if modelKey then profile.model = tostring(TemporaryConfigCopy[modelKey] or "") end
			if apiKeyKey then profile.apiKey = tostring(TemporaryConfigCopy[apiKeyKey] or "") end
		end

		local function SetSubscriptionControlsVisible(visible)
			for _, component in ipairs({
				section.subscriptionModelTitle,
				section.subscriptionModelRow,
				section.subscriptionEffortTitle,
				section.subscriptionEffortRow,
				section.subscriptionServiceTierTitle,
				section.subscriptionServiceTierRow
			}) do
				if component then
					component.Visible = visible
					component.Enabled = visible
				end
			end
		end

		local function FindSubscriptionModel(modelId)
			modelId = tostring(modelId or "")
			if modelId == "" then
				for _, model in ipairs(section.subscriptionModels or {}) do
					if model.isDefault == true then return model end
				end
				return section.subscriptionModels and section.subscriptionModels[1] or nil
			end

			for _, model in ipairs(section.subscriptionModels or {}) do
				if tostring(model.id or model.model or "") == modelId then return model end
			end
			return nil
		end

		local function PopulateSubscriptionTuning()
			if not subscriptionKeys then return end
			local model = FindSubscriptionModel(TemporaryConfigCopy[subscriptionKeys.model])
			local effortDropDown = section.subscriptionEffortDropDown
			local tierDropDown = section.subscriptionServiceTierDropDown

			subscriptionSelectionUpdating = true
			if effortDropDown then
				effortDropDown.ClearChildren()
				local defaultEffort = model and tostring(model.defaultReasoningEffort or "") or ""
				local defaultLabel = defaultEffort ~= "" and ("Model default (" .. defaultEffort .. ")") or "Model default"
				effortDropDown.AddItem(defaultLabel, "")

				local supported = {}
				for _, entry in ipairs(model and model.supportedReasoningEfforts or {}) do
					local effort = tostring(entry.reasoningEffort or "")
					if effort ~= "" then
						supported[effort] = true
						effortDropDown.AddItem(effort, effort)
					end
				end

				local selectedEffort = tostring(TemporaryConfigCopy[subscriptionKeys.effort] or "")
				if model and selectedEffort ~= "" and not supported[selectedEffort] then
					selectedEffort = ""
					TemporaryConfigCopy[subscriptionKeys.effort] = ""
				end
				pcall(function() effortDropDown.SelectItem(selectedEffort) end)
				effortDropDown.Enabled = model ~= nil
			end

			if tierDropDown then
				tierDropDown.ClearChildren()
				local defaultTier = model and tostring(model.defaultServiceTier or "") or ""
				local defaultLabel = defaultTier ~= "" and ("Default (" .. defaultTier .. ")") or "Default"
				tierDropDown.AddItem(defaultLabel, "")

				local supported = {}
				for _, entry in ipairs(model and model.serviceTiers or {}) do
					local tierId = tostring(entry.id or "")
					if tierId ~= "" then
						supported[tierId] = true
						tierDropDown.AddItem(tostring(entry.name or tierId), tierId)
					end
				end

				local selectedTier = tostring(TemporaryConfigCopy[subscriptionKeys.serviceTier] or "")
				if model and selectedTier ~= "" and not supported[selectedTier] then
					selectedTier = ""
					TemporaryConfigCopy[subscriptionKeys.serviceTier] = ""
				end
				pcall(function() tierDropDown.SelectItem(selectedTier) end)
				tierDropDown.Enabled = model ~= nil
			end

			if section.subscriptionModelDropDown then
				local tooltip = tostring(GetConfigTooltip(subscriptionKeys.model) or "")
				local description = model and tostring(model.description or "") or ""
				if description ~= "" then
					tooltip = tooltip ~= "" and (tooltip .. "\n\n" .. description) or description
				end
				section.subscriptionModelDropDown.ToolTip = tooltip
			end
			subscriptionSelectionUpdating = false
		end

		local function PopulateSubscriptionModels(provider)
			if not subscriptionKeys or not section.subscriptionModelDropDown then return end
			local modelsJson = provider and provider.GetModelsJson and provider.GetModelsJson() or ""
			local ok, parsed = pcall(json.parse, tostring(modelsJson or ""))
			section.subscriptionModels = ok and parsed and type(parsed.data) == "table" and parsed.data or {}

			local dropDown = section.subscriptionModelDropDown
			dropDown.ClearChildren()
			local defaultModel = FindSubscriptionModel("")
			local defaultName = defaultModel and tostring(defaultModel.displayName or defaultModel.model or defaultModel.id or "") or ""
			dropDown.AddItem(defaultName ~= "" and ("ChatGPT default (" .. defaultName .. ")") or "ChatGPT default", "")

			local available = {}
			for _, model in ipairs(section.subscriptionModels) do
				local modelId = tostring(model.id or model.model or "")
				if modelId ~= "" then
					available[modelId] = true
					dropDown.AddItem(tostring(model.displayName or model.model or modelId), modelId)
				end
			end

			local selectedModel = tostring(TemporaryConfigCopy[subscriptionKeys.model] or "")
			if selectedModel ~= "" and not available[selectedModel] then
				dropDown.AddItem(selectedModel .. " (not currently available)", selectedModel)
			end
			subscriptionSelectionUpdating = true
			pcall(function() dropDown.SelectItem(selectedModel) end)
			subscriptionSelectionUpdating = false
			dropDown.Enabled = #section.subscriptionModels > 0
			PopulateSubscriptionTuning()
		end

		local function LoadSubscriptionModels(forceRefresh)
			if not subscriptionKeys then return end
			local provider = AI_Providers.ChatGPTSubscription
			if not provider or type(provider.RefreshModels) ~= "function" then
				if section.subscriptionStatusText then section.subscriptionStatusText.Text = "ChatGPT bridge unavailable." end
				return
			end

			if not forceRefresh and tostring(provider.GetModelsJson() or "") ~= "" then
				if section.subscriptionStatusText then
					section.subscriptionStatusText.Text = tostring(provider.GetStatusText()) .. " " .. tostring(provider.GetModelStatusText())
				end
				PopulateSubscriptionModels(provider)
				return
			end
			if subscriptionModelsLoading then return end

			subscriptionModelsLoading = true
			if section.subscriptionStatusText then section.subscriptionStatusText.Text = "Checking ChatGPT account and models..." end
			provider.RefreshModels(function()
				subscriptionModelsLoading = false
				if section.subscriptionStatusText then
					section.subscriptionStatusText.Text = tostring(provider.GetStatusText()) .. " " .. tostring(provider.GetModelStatusText())
				end
				PopulateSubscriptionModels(provider)
			end)
		end

		local function DestroyOpenRouterPicker()
			if section.orDropDown and section.orDropDown.RectTransform then section.orDropDown.RectTransform.Parent = nil end
			if section.orFreeOnly and section.orFreeOnly.RectTransform then section.orFreeOnly.RectTransform.Parent = nil end
			if section.orRefresh and section.orRefresh.RectTransform then section.orRefresh.RectTransform.Parent = nil end
			section.orDropDown = nil
			section.orFreeOnly = nil
			section.orRefresh = nil
			if section.modelTextBox and section.modelTextBox.RectTransform then
				section.modelTextBox.RectTransform.RelativeSize = Vector2(1, 1)
			end
		end

		local function PopulateOpenRouterModelDropDown()
			if not section.orDropDown then return end
			section.orDropDown.ClearChildren()

			local any = false
			for _, model in ipairs(AI_NPC.Globals.CachedModels or {}) do
				local isFree = model.pricing and model.pricing.prompt == "0" and model.pricing.completion == "0"
				if (not section.orFreeOnly.Selected) or isFree then
					section.orDropDown.AddItem(model.name, model.name)
					any = true
				end
			end

			section.orDropDown.Enabled = any
			section.orDropDown.Text = any and "Select a model." or "No models (filter?)"
		end

		local function EnsureOpenRouterPicker()
			if not section.modelRow or section.orDropDown then return end

			-- shrink model textbox to make room for picker widgets
			if section.modelTextBox and section.modelTextBox.RectTransform then
				section.modelTextBox.RectTransform.RelativeSize = Vector2(0.35, 1)
			end

			section.orDropDown = GUI.DropDown(
				GUI.RectTransform(Vector2(0.35, 1), section.modelRow.RectTransform),
				"Loading models...",
				12,
				nil,
				false
			)
			section.orDropDown.MustSelectAtLeastOne = true
			section.orDropDown.Enabled = false

			section.orFreeOnly = GUI.TickBox(GUI.RectTransform(Vector2(0.10, 1), section.modelRow.RectTransform), "Free only?")
			section.orFreeOnly.Selected = true
			section.orFreeOnly.OnSelected = function() PopulateOpenRouterModelDropDown() end

			section.orRefresh = GUI.Button(GUI.RectTransform(Vector2(0.20, 1), section.modelRow.RectTransform), "Reload", GUI.Alignment.Center, "GUIButton")
			section.orRefresh.Visible = false
			section.orRefresh.OnClicked = function()
				AI_NPC.Globals.CachedModels = {}
				EnsureOpenRouterModelsLoaded(function(ok)
					if ok then PopulateOpenRouterModelDropDown() end
				end)
			end

			section.orDropDown.OnSelected = function(_, selectedName)
				for _, model in ipairs(AI_NPC.Globals.CachedModels or {}) do
					if model.name == selectedName then
						TemporaryConfigCopy[modelKey] = model.id
						if section.modelTextBox then section.modelTextBox.Text = model.id end
						if opts.onSettingsChanged then opts.onSettingsChanged(section) end

						-- Show OpenRouter helper link (chat-only)
						if linkButton then
							linkButton.Visible = true
							linkButton.Enabled = true
						end

						-- Render model info.
						if section.modelInfoText then
							local prompt = model.pricing and model.pricing.prompt or "0"
							local completion = model.pricing and model.pricing.completion or "0"
							local promptN = tonumber(prompt) or 0
							local completionN = tonumber(completion) or 0
							local promptPrice = (promptN == 0 and "Free") or string.format("$%.4f per 10k tokens", promptN * 10000)
							local completionPrice = (completionN == 0 and "Free") or string.format("$%.4f per 10k tokens", completionN * 10000)

							local ctx = model.context_length or "N/A"
							local moderated = (model.top_provider and model.top_provider.is_moderated ~= nil) and tostring(model.top_provider.is_moderated) or "N/A"

							section.modelInfoText.Visible = true
							section.modelInfoText.Text = string.format(
								"%s\nContext: %s tokens\nPrompt: %s\nCompletion: %s\nModerated: %s",
								tostring(model.description or "No description provided."),
								tostring(ctx),
								tostring(promptPrice),
								tostring(completionPrice),
								tostring(moderated)
							)
						end
						break
					end
				end
			end

			EnsureOpenRouterModelsLoaded(function(ok)
				if ok then PopulateOpenRouterModelDropDown() end
			end)
		end

		local function GetTTSOutputFormats(meta)
			local formats = {}
			for _, entry in ipairs(meta and meta.ttsOutputFormats or {}) do
				local id
				local name
				if type(entry) == "table" then
					id = tostring(entry.id or entry.value or entry.format or "")
					name = tostring(entry.name or entry.label or id)
				else
					id = tostring(entry or "")
					name = id
				end
				if id ~= "" then table.insert(formats, { id = id, name = name }) end
			end
			return formats
		end

		-- Rebuild nested TTS controls from provider metadata whenever the provider changes.
		local function ApplyTTSProviderControls(providerId, meta)
			if purpose ~= "tts" then return end
			local profile = GetProviderProfile(providerId, true)
			if not profile then return end
			local formats = GetTTSOutputFormats(meta)
			local showFormats = #formats > 0

			if section.ttsOutputFormatTitle then section.ttsOutputFormatTitle.Visible = showFormats end
			if section.ttsOutputFormatRow then section.ttsOutputFormatRow.Visible = showFormats end
			if section.ttsOutputFormatDropDown and showFormats then
				ttsSettingsUpdating = true
				section.ttsOutputFormatDropDown.ClearChildren()
				local supported = {}
				for _, format in ipairs(formats) do
					supported[format.id] = true
					section.ttsOutputFormatDropDown.AddItem(format.name, format.id)
				end

				local selected = tostring(profile.outputFormat or "")
				if selected == "" or not supported[selected] then
					selected = tostring((meta and meta.defaultTTSOutputFormat) or formats[1].id)
					if not supported[selected] then selected = formats[1].id end
				end
				profile.outputFormat = selected
				section.ttsOutputFormatValue = selected
				pcall(function() section.ttsOutputFormatDropDown.SelectItem(selected) end)
				ttsSettingsUpdating = false
			else
				section.ttsOutputFormatValue = ""
			end

			local voiceSettings = meta and meta.ttsVoiceSettings or {}
			local ttsControls = meta and meta.ttsControls or {}
			local showVoicesEndpoint = voiceSettings.voicesEndpoint == true or
				ttsControls.voicesEndpoint == true
			local showCustomVoices = voiceSettings.customVoices == true or
				ttsControls.customVoices == true
			if section.ttsVoicesEndpointTitle then section.ttsVoicesEndpointTitle.Visible = showVoicesEndpoint end
			if section.ttsVoicesEndpointRow then section.ttsVoicesEndpointRow.Visible = showVoicesEndpoint end
			if section.ttsCustomVoicesTitle then section.ttsCustomVoicesTitle.Visible = showCustomVoices end
			if section.ttsCustomVoicesRow then section.ttsCustomVoicesRow.Visible = showCustomVoices end

			ttsSettingsUpdating = true
			if section.ttsVoicesEndpointTextBox then
				section.ttsVoicesEndpointTextBox.Text = tostring(
					ProfileValueOrAlias(profile, "voicesEndpoint", "voiceEndpoint") or "")
			end
			if section.ttsCustomVoicesTextBox then
				section.ttsCustomVoicesTextBox.Text = CustomVoicesToText(
					ProfileValueOrAlias(profile, "customVoices", "voices"))
			end
			ttsSettingsUpdating = false
		end

		local function ApplySectionUI(providerId, meta, applyDefaults)
			section.providerId = providerId
			section.providerMeta = meta

			-- ---- API key policy ----
			local forcedUseApiKey = nil
			if meta and meta.defaults and meta.defaults.useApiKey ~= nil then
				forcedUseApiKey = meta.defaults.useApiKey
			end

			-- chat-only "UseAPIKey" checkbox behavior
			--[[if purpose == "chat" and apiKeyCheckbox then
				if forcedUseApiKey == true or forcedUseApiKey == false then
					TemporaryConfigCopy["UseAPIKey"] = forcedUseApiKey
					apiKeyCheckbox.Selected = forcedUseApiKey
					apiKeyCheckbox.Visible = false
					apiKeyCheckbox.Enabled = false
				else
					apiKeyCheckbox.Visible = true
					apiKeyCheckbox.Enabled = true
					apiKeyCheckbox.Selected = TemporaryConfigCopy["UseAPIKey"] or false
				end
			end]]--

			local wantApiKeyBox = (forcedUseApiKey == true) or (forcedUseApiKey == nil and (providerId == "OpenAICompatible"))

			if apiKeyKey then
				if forcedUseApiKey == false then
					wantApiKeyBox = false
				elseif purpose == "chat" and forcedUseApiKey == nil then
    				wantApiKeyBox = (providerId == "OpenAICompatible")
				else
					-- required OR optional -> show
					wantApiKeyBox = true
				end
			end

			if purpose == "stt" and providerId == BUNDLED_STT_PROVIDER_ID then
				wantApiKeyBox = false
			end

			if section.apiKeyRow then
				section.apiKeyRow.Visible = wantApiKeyBox
				section.apiKeyRow.Enabled = wantApiKeyBox
			end
			if section.apiKeyTitle then
				section.apiKeyTitle.Visible = wantApiKeyBox
				section.apiKeyTitle.Enabled = wantApiKeyBox
			end
			-- OpenRouter helper link, chat onl.
			if purpose == "chat" and linkButton and section.apiKeyTextBox then
				local showLink = (providerId == "OpenRouter") and wantApiKeyBox
				linkButton.Visible = showLink
				linkButton.Enabled = showLink
				if showLink then
					section.apiKeyTextBox.RectTransform.RelativeSize = Vector2(0.65, 1)
					linkButton.RectTransform.RelativeSize = Vector2(0.35, 1)
				else
					section.apiKeyTextBox.RectTransform.RelativeSize = Vector2(1, 1)
					linkButton.RectTransform.RelativeSize = Vector2(0.001, 1)
				end
				pcall(function() section.apiKeyRow:Recalculate() end)
			end

			-- ---- Model policy ----
			local forcedUseModel = meta and meta.defaults and meta.defaults.useModel
			local wantModel = (modelKey ~= nil) and (forcedUseModel ~= false) and
				not (purpose == "stt" and providerId == BUNDLED_STT_PROVIDER_ID)

			if section.modelRowTitle then section.modelRowTitle.Visible = wantModel end
			if section.modelRow then
				section.modelRow.Visible = wantModel
				section.modelRow.Enabled = wantModel
			end
			if not wantModel and modelKey then
				DestroyOpenRouterPicker()
				if section.modelInfoText then section.modelInfoText.Visible = false end
			end

			local showSubscriptionStatus = providerId == "ChatGPTSubscription"
			if section.subscriptionStatusRow then
				section.subscriptionStatusRow.Visible = showSubscriptionStatus
				section.subscriptionStatusRow.Enabled = showSubscriptionStatus
			end
			SetSubscriptionControlsVisible(showSubscriptionStatus)
			if showSubscriptionStatus and section.subscriptionStatusText then
				local provider = AI_Providers.ChatGPTSubscription
				section.subscriptionStatusText.Text = provider and provider.GetStatusText
					and tostring(provider.GetStatusText()) or "ChatGPT bridge unavailable."
				LoadSubscriptionModels(false)
			end

			-- ---- OpenRouter special: model dropdown + OpenRouter link (chat row) ----
			local isOpenRouter = (providerId == "OpenRouter")
			if isOpenRouter and wantModel then
				EnsureOpenRouterPicker()
				if section.modelInfoText then section.modelInfoText.Visible = true end
			else
				DestroyOpenRouterPicker()
				if section.modelInfoText then section.modelInfoText.Visible = false end
			end

			-- ---- Moderation (chat-only, OpenAI-only) ----
			if purpose == "chat" and moderationCheckbox then
				local showModeration = (providerId == "OpenAI")
				-- Hide/show the whole moderation row based on provider.
				if section.moderationRow then
					section.moderationRow.Visible = showModeration
					section.moderationRow.Enabled = showModeration
				end
				moderationCheckbox.Visible = showModeration
				moderationCheckbox.Enabled = showModeration

				if not showModeration then
					TemporaryConfigCopy["Moderation"] = false
					moderationCheckbox.Selected = false
				else
					if applyDefaults and meta and meta.defaults and meta.defaults.moderation ~= nil then
						TemporaryConfigCopy["Moderation"] = meta.defaults.moderation
					end
					moderationCheckbox.Selected = TemporaryConfigCopy["Moderation"] or false
				end

				-- Remove the separate header unless moderation is enabled.
				if section.moderationTitle then
					section.moderationTitle.Visible = showModeration
					section.moderationTitle.Enabled = showModeration
				end
			end

			ApplyPlayer2InstanceUI(providerId)
			ApplyTTSProviderControls(providerId, meta)
			section.SetExternalEnabled(section.ExternalEnabled)
		end

		-- Provider selector row.
		section.providerState = AddProviderSelector(endpointKey, purpose, {
			usesDedicatedEndpointEditor = function(providerId)
				return SupportsPlayer2InstancePicker() and providerId == "Player2"
			end,
			onProviderChanging = function(providerId, _meta, state)
				local endpoint = providerId == "Player2" and section.player2BaseTextBox and
					section.player2BaseTextBox.Text or
					(state and state.endpointTextBox and state.endpointTextBox.Text or TemporaryConfigCopy[endpointKey])
				StoreProviderProfile(providerId, endpoint)
			end,
			getEndpointForProvider = function(providerId, currentEndpoint)
				local profile = GetProviderProfile(providerId, false)
				if profile and profile.endpoint ~= nil then
					if providerId == "Player2" and SupportsPlayer2InstancePicker() then
						return TryNormalizePlayer2Base(profile.endpoint) or tostring(profile.endpoint)
					end
					return profile.endpoint
				end
				if providerId == "Player2" and SupportsPlayer2InstancePicker() then
					return GetDefaultPlayer2Base()
				end
				local meta = GetProviderMeta(providerId)
				local providerDefault = meta and meta.endpoints and meta.endpoints[purpose]
				if providerDefault ~= nil then return tostring(providerDefault) end
				local fallback = AI_NPC.DefaultConfig and AI_NPC.DefaultConfig[endpointKey]
				return fallback ~= nil and fallback or currentEndpoint
			end,
			onEndpointChanged = function(providerId, endpoint)
				if providerProfileUpdating or providerId == "ChatGPTSubscription" then return end
				local profile = GetProviderProfile(providerId, true)
				if providerId == "Player2" and SupportsPlayer2InstancePicker() then
					local normalized = TryNormalizePlayer2Base(endpoint)
					if normalized then profile.endpoint = normalized end
				else
					profile.endpoint = tostring(endpoint or "")
				end
				if opts.onSettingsChanged then opts.onSettingsChanged(section) end
			end,
			onProviderChanged = function(providerId, meta, applyDefaults, _state)
				local usesBundledSTT = purpose == "stt" and providerId == BUNDLED_STT_PROVIDER_ID
				if not usesBundledSTT then
					RestoreProviderProfile(providerId)
				end
				ApplySectionUI(providerId, meta, applyDefaults)
				if purpose == "stt" then
					-- Bundled Whisper hides remote-only fields, but the selector stays
					-- interactive so the player can switch providers.
					section.SetExternalEnabled(true)
					local providerState = section.providerState or _state
					if providerState then
						providerState.title.Enabled = true
						providerState.row.Enabled = true
						providerState.dropdown.Enabled = true
						providerState.dropdown.ButtonEnabled = true
					end
				end
				if opts.onProviderChanged then opts.onProviderChanged(providerId, meta, applyDefaults, section) end
				if opts.onSettingsChanged then opts.onSettingsChanged(section) end
			end
		})

		if SupportsPlayer2InstancePicker() then
			section.player2InstanceTitle = GUI.TextBlock(
				GUI.RectTransform(Vector2(0.55, 0.04), menuList.Content.RectTransform),
				"Player2 instance",
				nil, nil, GUI.Alignment.BottomLeft)
			section.player2InstanceTitle.CanBeFocused = false

			section.player2InstanceRow = GUI.LayoutGroup(
				GUI.RectTransform(Vector2(1, 0.052), menuList.Content.RectTransform), nil)
			section.player2InstanceRow.isHorizontal = true
			section.player2InstanceRow.AbsoluteSpacing = 6
			section.player2InstanceDropDown = GUI.DropDown(
				GUI.RectTransform(Vector2(0.43, 1), section.player2InstanceRow.RectTransform),
				"Select Player2 instance", 12, nil, false)
			section.player2InstanceDropDown.MustSelectAtLeastOne = true
			section.player2RefreshButton = GUI.Button(
				GUI.RectTransform(Vector2(0.17, 1), section.player2InstanceRow.RectTransform),
				"Refresh", GUI.Alignment.Center, "GUIButton")
			section.player2StatusText = GUI.TextBlock(
				GUI.RectTransform(Vector2(0.40, 1), section.player2InstanceRow.RectTransform),
				"", nil, nil, GUI.Alignment.CenterLeft)
			section.player2StatusText.CanBeFocused = false
			section.player2StatusText.Wrap = true

			section.player2BaseTitle = GUI.TextBlock(
				GUI.RectTransform(Vector2(0.55, 0.04), menuList.Content.RectTransform),
				"Player2 base URL",
				nil, nil, GUI.Alignment.BottomLeft)
			section.player2BaseTitle.CanBeFocused = false
			section.player2BaseRow = GUI.LayoutGroup(
				GUI.RectTransform(Vector2(1, 0.045), menuList.Content.RectTransform), nil)
			section.player2BaseRow.isHorizontal = true
			section.player2BaseTextBox = GUI.TextBox(
				GUI.RectTransform(Vector2(1, 1), section.player2BaseRow.RectTransform),
				"", nil, nil, GUI.Alignment.CenterLeft)

			local player2Tooltip =
				"Choose a discovered Player2 profile or enter a base URL. Chat also supplies vision requests. Discovery never overwrites saved settings."
			for _, component in ipairs({
				section.player2InstanceTitle,
				section.player2InstanceRow,
				section.player2InstanceDropDown,
				section.player2RefreshButton,
				section.player2StatusText,
				section.player2BaseTitle,
				section.player2BaseRow,
				section.player2BaseTextBox
			}) do
				SetTooltip(component, player2Tooltip)
			end

			section.player2InstanceDropDown.OnSelected = function(_, selectionKey)
				if player2SelectionUpdating or section.providerId ~= "Player2" then return end
				local profile = GetProviderProfile("Player2", true)
				local discovered = section.player2SelectionMap[tostring(selectionKey or "")]
				if discovered then
					profile.player2ProfileId = discovered.id ~= "" and discovered.id or nil
					profile.player2ProfileName = discovered.name ~= "" and discovered.name or nil
					SetPlayer2EndpointValue(discovered.base_url, true)
					SetPlayer2Status("Using discovered Player2 instance: " .. discovered.name)
				elseif selectionKey == PLAYER2_DEFAULT_SELECTION then
					profile.player2ProfileId = nil
					profile.player2ProfileName = nil
					SetPlayer2EndpointValue(GetDefaultPlayer2Base(), true)
					SetPlayer2Status("Using the default local Player2 instance.")
				elseif selectionKey == PLAYER2_MANUAL_SELECTION then
					profile.player2ProfileId = nil
					profile.player2ProfileName = nil
					SetPlayer2Status("Manual Player2 base URL; edit the field below.")
				elseif selectionKey == PLAYER2_UNAVAILABLE_SELECTION then
					SetPlayer2Status("Saved Player2 profile is unavailable; its URL is preserved.")
				end
				if opts.onSettingsChanged then opts.onSettingsChanged(section) end
			end

			section.player2BaseTextBox.OnTextChangedDelegate = function(component)
				if player2EndpointUpdating or section.providerId ~= "Player2" then return end
				local raw = Utils.TrimSurroundingWhitespace(tostring(component.Text or ""))
				if section.providerState and section.providerState.SetEndpointValue then
					section.providerState.SetEndpointValue(raw)
				else
					TemporaryConfigCopy[endpointKey] = raw
				end
				local profile = GetProviderProfile("Player2", true)
				profile.player2ProfileId = nil
				profile.player2ProfileName = nil
				player2SelectionUpdating = true
				pcall(function()
					section.player2InstanceDropDown.SelectItem(PLAYER2_MANUAL_SELECTION)
				end)
				player2SelectionUpdating = false
				SetPlayer2Status("Manual Player2 base URL; it will be normalized when applied.")
				if opts.onSettingsChanged then opts.onSettingsChanged(section) end
			end

			section.player2RefreshButton.OnClicked = function()
				LoadPlayer2Profiles(true)
				return true
			end

			SetPlayer2ControlsVisible(false)
		end

		-- UseAPIKey checkbox, chat only.
		--[[if purpose == "chat" then
			apiKeyCheckbox = GUI.TickBox(GUI.RectTransform(Vector2(0.2, 1), section.providerState.row.RectTransform), GetSettingLabel("UseAPIKey") .. "?")
			apiKeyCheckbox.Selected = TemporaryConfigCopy["UseAPIKey"] or false
			apiKeyCheckbox.OnSelected = function()
				TemporaryConfigCopy["UseAPIKey"] = apiKeyCheckbox.Selected
				if not apiKeyCheckbox.Selected and apiKeyKey then
					TemporaryConfigCopy[apiKeyKey] = ""
				end
				-- re-apply current provider UI
				local pid = section.providerState.providerId or GetConfiguredProviderId(
					TemporaryConfigCopy, purpose, TemporaryConfigCopy[endpointKey] or "") or "OpenAICompatible"
				ApplySectionUI(pid, GetProviderMeta(pid), false)
			end
		end]]--

		-- Model controls.
		if modelKey then
			section.modelRowTitle = AddSettingLabel(modelKey)

			section.modelRow = GUI.LayoutGroup(GUI.RectTransform(Vector2(1, 0.045), menuList.Content.RectTransform), nil)
			section.modelRow.isHorizontal = true
			SetConfigTooltip(section.modelRow, modelKey)

			section.modelTextBox = GUI.TextBox(
				GUI.RectTransform(Vector2(1, 1), section.modelRow.RectTransform),
				tostring(TemporaryConfigCopy[modelKey] or ""),
				nil, nil, GUI.Alignment.CenterLeft
			)
			SetConfigTooltip(section.modelTextBox, modelKey)
			section.modelTextBox.OnTextChangedDelegate = function(comp)
				TemporaryConfigCopy[modelKey] = Utils.TrimSurroundingWhitespace(comp.Text)
				if not providerProfileUpdating then
					local providerId = section.providerState and section.providerState.providerId
					if providerId and providerId ~= "ChatGPTSubscription" then
						GetProviderProfile(providerId, true).model = TemporaryConfigCopy[modelKey]
					end
				end
				if opts.onSettingsChanged then opts.onSettingsChanged(section) end
			end

			section.modelInfoText = GUI.TextBlock(
				GUI.RectTransform(Vector2(1, 0.08), menuList.Content.RectTransform),
				"",
				nil, nil, GUI.Alignment.TopLeft
			)
			section.modelInfoText.Visible = false
			section.modelInfoText.CanBeFocused = false
			section.modelInfoText.Wrap = true
		end

		-- API Key controls.
		if apiKeyKey then
			section.apiKeyTitle = AddSettingLabel(apiKeyKey)

			section.apiKeyRow = GUI.LayoutGroup(GUI.RectTransform(Vector2(1, 0.045), menuList.Content.RectTransform), nil)
			section.apiKeyRow.isHorizontal = true
			SetConfigTooltip(section.apiKeyRow, apiKeyKey)

			section.apiKeyTextBox = GUI.TextBox(
				GUI.RectTransform(Vector2(1, 1), section.apiKeyRow.RectTransform),
				tostring(TemporaryConfigCopy[apiKeyKey] or ""),
				nil, nil, GUI.Alignment.CenterLeft
			)
			SetConfigTooltip(section.apiKeyTextBox, apiKeyKey)
			section.apiKeyTextBox.OnTextChangedDelegate = function(comp)
				TemporaryConfigCopy[apiKeyKey] = Utils.TrimSurroundingWhitespace(comp.Text)
				if not providerProfileUpdating then
					local providerId = section.providerState and section.providerState.providerId
					if providerId and providerId ~= "ChatGPTSubscription" then
						GetProviderProfile(providerId, true).apiKey = TemporaryConfigCopy[apiKeyKey]
					end
				end
			end

			-- OpenRouter key helper link, chat only.
			if purpose == "chat" then
				linkButton = GUI.Button(GUI.RectTransform(Vector2(0.001, 1), section.apiKeyRow.RectTransform), "", GUI.Alignment.CenterLeft, nil)
				linkButton.Text = ""
				linkButton.CanBeFocused = true
				linkButton.Color = Color.Transparent
				linkButton.HoverColor = Color.Transparent
				linkButton.PressedColor = Color.Transparent
				linkButton.Visible = false

				local linkText = GUI.TextBlock(GUI.RectTransform(Vector2(1, 1), linkButton.RectTransform), "Click here to get your API key from OpenRouter.ai!", nil, nil, GUI.Alignment.Left)
				linkText.CanBeFocused = false
				linkText.TextColor = Color(100, 180, 255)
				linkText.HoverTextColor = Color(140, 220, 255)

				linkButton.OnClicked = function()
					local msg = GameMain.ShowOpenUriPrompt(
						"https://openrouter.ai/docs/quickstart",
						"Do you want to open OpenRouter.ai in your browser to create an account and get your API key?")
					msg.DrawOnTop = true
					return true
				end
			end
		end

		-- Optional TTS settings are declared by provider metadata and saved inside
		-- that provider's profile, so switching providers preserves each setup.
		if purpose == "tts" then
			section.ttsOutputFormatTitle = AddSettingLabel("TTSOutputFormat")
			section.ttsOutputFormatRow = GUI.LayoutGroup(
				GUI.RectTransform(Vector2(1, 0.045), menuList.Content.RectTransform), nil)
			section.ttsOutputFormatRow.isHorizontal = true
			section.ttsOutputFormatDropDown = GUI.DropDown(
				GUI.RectTransform(Vector2(0.5, 1), section.ttsOutputFormatRow.RectTransform),
				"Audio format", 8, nil, false)
			section.ttsOutputFormatDropDown.MustSelectAtLeastOne = true
			local outputFormatTooltip =
				"Audio container requested from this TTS provider. Choose WAV when a local server does not support Opus."
			SetTooltip(section.ttsOutputFormatTitle, outputFormatTooltip)
			SetTooltip(section.ttsOutputFormatRow, outputFormatTooltip)
			SetTooltip(section.ttsOutputFormatDropDown, outputFormatTooltip)
			section.ttsOutputFormatDropDown.OnSelected = function(_, value)
				if ttsSettingsUpdating then return end
				value = tostring(value or "")
				section.ttsOutputFormatValue = value
				local providerId = section.providerState and section.providerState.providerId
				if providerId and providerId ~= "" then
					GetProviderProfile(providerId, true).outputFormat = value
				end
			end

			section.ttsVoicesEndpointTitle = AddSettingLabel("TTSVoicesEndpoint")
			section.ttsVoicesEndpointRow = GUI.LayoutGroup(
				GUI.RectTransform(Vector2(1, 0.045), menuList.Content.RectTransform), nil)
			section.ttsVoicesEndpointRow.isHorizontal = true
			section.ttsVoicesEndpointTextBox = GUI.TextBox(
				GUI.RectTransform(Vector2(1, 1), section.ttsVoicesEndpointRow.RectTransform),
				"", nil, nil, GUI.Alignment.CenterLeft)
			local voicesEndpointTooltip =
				"Optional voice-list endpoint override. Leave blank to derive it from the speech endpoint."
			SetTooltip(section.ttsVoicesEndpointTitle, voicesEndpointTooltip)
			SetTooltip(section.ttsVoicesEndpointRow, voicesEndpointTooltip)
			SetTooltip(section.ttsVoicesEndpointTextBox, voicesEndpointTooltip)
			section.ttsVoicesEndpointTextBox.OnTextChangedDelegate = function(component)
				if ttsSettingsUpdating then return end
				local providerId = section.providerState and section.providerState.providerId
				if providerId and providerId ~= "" then
					GetProviderProfile(providerId, true).voicesEndpoint =
						Utils.TrimSurroundingWhitespace(component.Text or "")
				end
			end

			section.ttsCustomVoicesTitle = AddSettingLabel("TTSCustomVoices")
			section.ttsCustomVoicesRow = GUI.LayoutGroup(
				GUI.RectTransform(Vector2(1, 0.045), menuList.Content.RectTransform), nil)
			section.ttsCustomVoicesRow.isHorizontal = true
			section.ttsCustomVoicesTextBox = GUI.TextBox(
				GUI.RectTransform(Vector2(1, 1), section.ttsCustomVoicesRow.RectTransform),
				"", nil, nil, GUI.Alignment.CenterLeft)
			local customVoicesTooltip =
				"Optional comma-separated voice IDs to add when the server cannot enumerate every voice."
			SetTooltip(section.ttsCustomVoicesTitle, customVoicesTooltip)
			SetTooltip(section.ttsCustomVoicesRow, customVoicesTooltip)
			SetTooltip(section.ttsCustomVoicesTextBox, customVoicesTooltip)
			section.ttsCustomVoicesTextBox.OnTextChangedDelegate = function(component)
				if ttsSettingsUpdating then return end
				local providerId = section.providerState and section.providerState.providerId
				if providerId and providerId ~= "" then
					GetProviderProfile(providerId, true).customVoices = tostring(component.Text or "")
				end
			end

			for _, component in ipairs({
				section.ttsOutputFormatTitle, section.ttsOutputFormatRow,
				section.ttsVoicesEndpointTitle, section.ttsVoicesEndpointRow,
				section.ttsCustomVoicesTitle, section.ttsCustomVoicesRow
			}) do
				component.Visible = false
				component.Enabled = false
			end
		end

		if subscriptionKeys then
			section.subscriptionModelTitle = AddSettingLabel(subscriptionKeys.model)
			section.subscriptionModelRow = GUI.LayoutGroup(GUI.RectTransform(Vector2(1, 0.045), menuList.Content.RectTransform), nil)
			section.subscriptionModelRow.isHorizontal = true
			SetConfigTooltip(section.subscriptionModelRow, subscriptionKeys.model)
			section.subscriptionModelDropDown = GUI.DropDown(
				GUI.RectTransform(Vector2(0.6, 1), section.subscriptionModelRow.RectTransform),
				"Loading models...",
				20,
				nil,
				false)
			section.subscriptionModelDropDown.MustSelectAtLeastOne = true
			section.subscriptionModelDropDown.Enabled = false
			SetConfigTooltip(section.subscriptionModelDropDown, subscriptionKeys.model)
			section.subscriptionModelDropDown.OnSelected = function(_, selectedModel)
				if subscriptionSelectionUpdating then return end
				TemporaryConfigCopy[subscriptionKeys.model] = tostring(selectedModel or "")
				PopulateSubscriptionTuning()
				if opts.onSettingsChanged then opts.onSettingsChanged(section) end
			end

			section.subscriptionEffortTitle = AddSettingLabel(subscriptionKeys.effort)
			section.subscriptionEffortRow = GUI.LayoutGroup(GUI.RectTransform(Vector2(1, 0.045), menuList.Content.RectTransform), nil)
			section.subscriptionEffortRow.isHorizontal = true
			SetConfigTooltip(section.subscriptionEffortRow, subscriptionKeys.effort)
			section.subscriptionEffortDropDown = GUI.DropDown(
				GUI.RectTransform(Vector2(0.35, 1), section.subscriptionEffortRow.RectTransform),
				"Model default",
				10,
				nil,
				false)
			section.subscriptionEffortDropDown.MustSelectAtLeastOne = true
			SetConfigTooltip(section.subscriptionEffortDropDown, subscriptionKeys.effort)
			section.subscriptionEffortDropDown.OnSelected = function(_, selectedEffort)
				if subscriptionSelectionUpdating then return end
				TemporaryConfigCopy[subscriptionKeys.effort] = tostring(selectedEffort or "")
			end

			section.subscriptionServiceTierTitle = AddSettingLabel(subscriptionKeys.serviceTier)
			section.subscriptionServiceTierRow = GUI.LayoutGroup(GUI.RectTransform(Vector2(1, 0.045), menuList.Content.RectTransform), nil)
			section.subscriptionServiceTierRow.isHorizontal = true
			SetConfigTooltip(section.subscriptionServiceTierRow, subscriptionKeys.serviceTier)
			section.subscriptionServiceTierDropDown = GUI.DropDown(
				GUI.RectTransform(Vector2(0.35, 1), section.subscriptionServiceTierRow.RectTransform),
				"Default",
				8,
				nil,
				false)
			section.subscriptionServiceTierDropDown.MustSelectAtLeastOne = true
			SetConfigTooltip(section.subscriptionServiceTierDropDown, subscriptionKeys.serviceTier)
			section.subscriptionServiceTierDropDown.OnSelected = function(_, selectedTier)
				if subscriptionSelectionUpdating then return end
				TemporaryConfigCopy[subscriptionKeys.serviceTier] = tostring(selectedTier or "")
			end
		end

		section.subscriptionStatusRow = GUI.LayoutGroup(GUI.RectTransform(Vector2(1, 0.052), menuList.Content.RectTransform), nil)
		section.subscriptionStatusRow.isHorizontal = true
		section.subscriptionStatusRow.AbsoluteSpacing = 6
		section.subscriptionStatusText = GUI.TextBlock(
			GUI.RectTransform(Vector2(0.78, 1), section.subscriptionStatusRow.RectTransform),
			"",
			nil, nil, GUI.Alignment.CenterLeft
		)
		section.subscriptionStatusText.CanBeFocused = false
		section.subscriptionRefreshButton = GUI.Button(
			GUI.RectTransform(Vector2(0.22, 1), section.subscriptionStatusRow.RectTransform),
			"Refresh",
			GUI.Alignment.Center,
			"GUIButton"
		)
		section.subscriptionRefreshButton.OnClicked = function()
			local provider = AI_Providers.ChatGPTSubscription
			if not provider or type(provider.RefreshModels) ~= "function" then
				section.subscriptionStatusText.Text = "ChatGPT bridge unavailable."
				return true
			end
			LoadSubscriptionModels(true)
			return true
		end
		local subscriptionTooltip = "ChatGPT Codex uses the server's signed-in ChatGPT account in multiplayer. Switching providers preserves saved API keys and model settings."
		section.subscriptionStatusRow.ToolTip = subscriptionTooltip
		section.subscriptionStatusText.ToolTip = subscriptionTooltip
		section.subscriptionRefreshButton.ToolTip = subscriptionTooltip
		section.subscriptionStatusRow.Visible = false
		section.subscriptionStatusRow.Enabled = false

		-- Moderation, chat only.
		if purpose == "chat" then
			section.moderationTitle = AddSettingLabel("Moderation")

			section.moderationRow = GUI.LayoutGroup(GUI.RectTransform(Vector2(1, 0.052), menuList.Content.RectTransform), nil)
			section.moderationRow.isHorizontal = true

			moderationCheckbox = GUI.TickBox(GUI.RectTransform(Vector2(0.3, 1), section.moderationRow.RectTransform), "Enable Moderation")
			SetConfigTooltip(moderationCheckbox, "Moderation")
			moderationCheckbox.Selected = TemporaryConfigCopy["Moderation"] or false
			moderationCheckbox.Visible = false
			moderationCheckbox.Enabled = false
			moderationCheckbox.OnSelected = function()
				TemporaryConfigCopy["Moderation"] = moderationCheckbox.Selected
				-- Re-apply to refresh header visibility.
				local pid = section.providerState and section.providerState.providerId or GetConfiguredProviderId(
					TemporaryConfigCopy, purpose, TemporaryConfigCopy[endpointKey] or "") or "OpenAICompatible"
				ApplySectionUI(pid, GetProviderMeta(pid), false)
			end
		end

		-- Initial apply for visibility and special controls.
		do
			local pid = section.providerState.providerId or GetConfiguredProviderId(
				TemporaryConfigCopy, purpose, TemporaryConfigCopy[endpointKey] or "") or "OpenAICompatible"
			ApplySectionUI(pid, GetProviderMeta(pid), false)
		end

		section.CaptureCurrentProfile = function()
			local providerId = section.providerState and section.providerState.providerId
			if purpose == "stt" and providerId == BUNDLED_STT_PROVIDER_ID then
				TemporaryConfigCopy.UseLocalSpeechToText = true
				return
			end
			local endpoint = providerId == "Player2" and section.player2BaseTextBox and
				section.player2BaseTextBox.Text or
				(section.providerState and section.providerState.endpointTextBox and
					section.providerState.endpointTextBox.Text)
			SetConfiguredProviderId(TemporaryConfigCopy, purpose, providerId)
			StoreProviderProfile(providerId, endpoint)
		end

		return section
	end

	-- Displays friendly key labels but stores the Keys.cs ID.
	local function AddKeySelector(configSetting, configValue)
		AddSettingLabel(configSetting)

		local row = GUI.LayoutGroup(GUI.RectTransform(Vector2(1, 0.045), menuList.Content.RectTransform), nil)
		row.isHorizontal = true
		row.AbsoluteSpacing = 6
		SetConfigTooltip(row, configSetting)

		if configSetting == "BestiaryShortcutKey" then
			local modifierDropdown = GUI.DropDown(
				GUI.RectTransform(Vector2(0.16, 1), row.RectTransform),
				"",
				4,
				nil,
				false
			)
			modifierDropdown.MustSelectAtLeastOne = true
			SetConfigTooltip(modifierDropdown, "BestiaryShortcutModifier")
			for _, modifier in ipairs({
				{ "No modifier", "None" },
				{ "Ctrl", "Ctrl" },
				{ "Shift", "Shift" },
				{ "Alt", "Alt" }
			}) do
				modifierDropdown.AddItem(modifier[1], modifier[2])
			end
			modifierDropdown.OnSelected = function(_, modifierId)
				TemporaryConfigCopy.BestiaryShortcutModifier = modifierId
			end
			local currentModifier = tostring(TemporaryConfigCopy.BestiaryShortcutModifier or "None")
			pcall(function() modifierDropdown.SelectItem(currentModifier) end)
		end

		local dropdown = GUI.DropDown(
			GUI.RectTransform(Vector2(0.25, 1), row.RectTransform),
			"",
			30,
			nil,
			false
		)
		dropdown.MustSelectAtLeastOne = true
		SetConfigTooltip(dropdown, configSetting)

		-- Common standalone keys that are practical for mod shortcuts.
		local keyChoices = {
			{ "Disabled", "None" },

			{ "` / ~ (Backtick / Tilde)", "OemTilde" },
			{ "- / _", "OemMinus" },
			{ "= / +", "OemPlus" },
			{ "[ / {", "OemOpenBrackets" },
			{ "] / }", "OemCloseBrackets" },
			{ "\\ / |", "OemPipe" },
			{ "; / :", "OemSemicolon" },
			{ "' / \"", "OemQuotes" },
			{ ", / <", "OemComma" },
			{ ". / >", "OemPeriod" },
			{ "/ / ?", "OemQuestion" },

			{ "V", "V" },
			{ "B", "B" },
			{ "N", "N" },
			{ "T", "T" },
			{ "G", "G" },
			{ "C", "C" },
			{ "X", "X" },
			{ "Z", "Z" },

			{ "Space", "Space" },
			{ "Tab", "Tab" },
			{ "Caps Lock", "CapsLock" },

			{ "Left Shift", "LeftShift" },
			{ "Left Ctrl", "LeftControl" },
			{ "Left Alt", "LeftAlt" },
			{ "Right Shift", "RightShift" },
			{ "Right Ctrl", "RightControl" },
			{ "Right Alt", "RightAlt" },

			{ "F1", "F1" },
			{ "F2", "F2" },
			{ "F3", "F3" },
			{ "F4", "F4" },
			{ "F5", "F5" },
			{ "F6", "F6" },
			{ "F7", "F7" },
			{ "F8", "F8" },
			{ "F9", "F9" },
			{ "F10", "F10" },
			{ "F11", "F11" },
			{ "F12", "F12" },

			{ "1", "D1" },
			{ "2", "D2" },
			{ "3", "D3" },
			{ "4", "D4" },
			{ "5", "D5" },
			{ "6", "D6" },
			{ "7", "D7" },
			{ "8", "D8" },
			{ "9", "D9" },
			{ "0", "D0" },
		}

		for _, item in ipairs(keyChoices) do
			dropdown.AddItem(item[1], item[2])
		end

		dropdown.OnSelected = function(_, keyId)
			TemporaryConfigCopy[configSetting] = keyId
		end

		local currentValue = tostring(configValue or TemporaryConfigCopy[configSetting] or "None")
		if currentValue == "" then currentValue = "None" end
		pcall(function() dropdown.SelectItem(currentValue) end)
	end

	if not AI_NPC.ConfigType or not AI_NPC.ConfigDescription or not AI_NPC.DefaultConfig then
		Utils.PrintErrorText("OptionsScreen: config metadata was missing; reloading default config metadata.")
		local defaultConfig, defaultConfigDescription, defaultConfigType = dofile(AI_NPC.Path .. "/Lua/defaultconfig.lua")
		AI_NPC.DefaultConfig = AI_NPC.DefaultConfig or defaultConfig
		AI_NPC.ConfigDescription = AI_NPC.ConfigDescription or defaultConfigDescription
		AI_NPC.ConfigType = AI_NPC.ConfigType or defaultConfigType
	end

	local function AddSectionHeader(title, addSpacer, tooltip)
		if addSpacer ~= false then
			local spacer = GUI.TextBlock(GUI.RectTransform(Vector2(1, 0.03), menuList.Content.RectTransform), "", nil, nil, GUI.Alignment.CenterLeft)
			spacer.CanBeFocused = false
		end

		local headerFont = GUIStyle and GUIStyle.SubHeadingFont or nil
		local frame = GUI.Frame(
			GUI.RectTransform(Vector2(1, 0.048), menuList.Content.RectTransform),
			"GUIFrame"
		)
		frame.CanBeFocused = false
		SetTooltip(frame, tooltip)

		local header = GUI.TextBlock(
			GUI.RectTransform(Vector2(1, 1), frame.RectTransform),
			string.upper(title),
			nil, headerFont, GUI.Alignment.Center
		)
		header.CanBeFocused = false
		header.textScale = headerFont and 1.0 or 1.35
		header.TextColor = Color(255, 255, 255)
		SetTooltip(header, tooltip)
		return frame
	end

	local function AddCrewRosterControls()
		local availabilityText = canCustomizeCrewmates and
			"Select a crewmate to open their customization settings." or
			"Only available in singleplayer or to the multiplayer server host."
		AddHintStrip(availabilityText)

		local crewmates = {}
		for character in Character.CharacterList do
			-- Include the entire human player-team crew, whether controlled by AI or a player.
			if character.IsHuman and character.IsOnPlayerTeam then
				table.insert(crewmates, character)
			end
		end
		table.sort(crewmates, function(left, right)
			return string.lower(tostring(left.Name)) < string.lower(tostring(right.Name))
		end)

		if #crewmates == 0 then
			local emptyText = GUI.TextBlock(
				GUI.RectTransform(Vector2(1, 0.075), menuList.Content.RectTransform),
				"No crewmates are currently available.",
				nil,
				nil,
				GUI.Alignment.Center
			)
			emptyText.CanBeFocused = false
			return
		end

		for _, character in ipairs(crewmates) do
			local selectedCharacter = character
			local characterButton = GUI.Button(
				GUI.RectTransform(Vector2(1, 0.075), menuList.Content.RectTransform),
				tostring(selectedCharacter.Name),
				GUI.Alignment.Center,
				"GUIButton"
			)
			characterButton.RectTransform.MinSize = Point(0, 42)
			characterButton.RectTransform.MaxSize = Point(100000, 42)
			characterButton.Enabled = canCustomizeCrewmates
			characterButton.ToolTip = availabilityText
			characterButton.OnClicked = function()
				OpenCustomizeScreen(selectedCharacter)
				return true
			end
		end
	end

	local renderedKeys = {}
	local builtProviderSections = {}
	local naturalOrderSpeechInput = nil
	local firstWordMatchingInput = nil
	local addressedCrewResolverInput = nil
	local closestCrewAddressingInput = nil
	local updatingCrewAddressingInputs = false
	local bestiaryVisionInput = nil
	local bestiaryTargetingInput = nil
	local bestiaryStatusText = nil
	local bestiaryOpenButton = nil
	local bestiaryRetryButton = nil
	local canEditCrewAddressing = not Game.IsMultiplayer or Game.Client.IsServerOwner
	local visionTestStatusText = nil
	local visionTestDefaultTextColor = nil
	local chatTestButton = nil
	local visionTestButton = nil
	local chatTestRunning = false
	local visionTestRunning = false
	local ordersTestButton = nil
	local ordersTestStatusText = nil
	local ordersTestDefaultTextColor = nil
	local ordersTestRunning = false
	local sttTestButton = nil
	local sttTestStatusText = nil
	local sttTestDefaultTextColor = nil
	local sttTestRunning = false
	local RefreshSTTTestControls = nil
	local ttsConnectionTestButton = nil
	local ttsConnectionStatusText = nil
	local ttsConnectionDefaultTextColor = nil
	local ttsConnectionTestRunning = false
	local ttsConnectionTestSequence = 0
	local RefreshTTSConnectionTestControls = nil
	local embeddingTestButton = nil
	local embeddingTestStatusText = nil
	local embeddingTestDefaultTextColor = nil
	local embeddingTestRunning = false
	local embeddingTestSequence = 0
	local RefreshEmbeddingTestControls = nil
	local crewConversationTestButton = nil
	local crewConversationTestRow = nil
	local RefreshCrewConversationTestControls = nil
	local legacyConversationHistoryLineInput = nil

	local function RefreshLegacyConversationHistoryAvailability()
		if legacyConversationHistoryLineInput then
			legacyConversationHistoryLineInput.Enabled =
				TemporaryConfigCopy.EnableLegacyConversationHistory == true
		end
	end

	local function RefreshNaturalOrderSpeechAvailability()
		if naturalOrderSpeechInput then
			naturalOrderSpeechInput.Enabled = TemporaryConfigCopy.EnableOrderReportSpeech ~= false
		end
	end

	local function RefreshCrewAddressingAvailability()
		if firstWordMatchingInput then
			firstWordMatchingInput.Enabled =
				canEditCrewAddressing and
				TemporaryConfigCopy.ResolveAddressedCrewThroughLLM ~= true
		end
		if addressedCrewResolverInput then
			addressedCrewResolverInput.Enabled =
				canEditCrewAddressing and
				TemporaryConfigCopy.FirstWordMatching ~= true
		end
		if closestCrewAddressingInput then
			closestCrewAddressingInput.Enabled = true
		end
	end

	local function RefreshSpeechToTextProviderAvailability()
		local sttSection = builtProviderSections.stt
		if sttSection and sttSection.SetExternalEnabled then
			-- Bundled Whisper hides remote-only fields through its provider policy;
			-- it must not disable the STT selector or remaining controls.
			sttSection.SetExternalEnabled(true)
			local providerState = sttSection.providerState
			if providerState then
				providerState.title.Enabled = true
				providerState.row.Enabled = true
				providerState.dropdown.Enabled = true
				providerState.dropdown.ButtonEnabled = true
			end
		end
		if RefreshSTTTestControls then RefreshSTTTestControls() end
	end

	local function RefreshBestiaryControls()
		local discoveryEnabled = TemporaryConfigCopy.EnableAutomaticBestiaryExpansion ~= false
		local apiEnabled = TemporaryConfigCopy.EnableAPI ~= false
		if bestiaryVisionInput then bestiaryVisionInput.Enabled = discoveryEnabled and apiEnabled end
		if bestiaryTargetingInput then
			bestiaryTargetingInput.Enabled = discoveryEnabled and apiEnabled and
				TemporaryConfigCopy.EnableBestiaryVisionDescriptions ~= false
		end
		if bestiaryOpenButton then bestiaryOpenButton.Enabled = BestiaryScreen ~= nil end
		if bestiaryRetryButton then
			local failed = BestiaryStatus and tonumber(BestiaryStatus.Failed) or 0
			bestiaryRetryButton.Enabled = BestiaryService ~= nil and discoveryEnabled and apiEnabled and
				TemporaryConfigCopy.EnableBestiaryVisionDescriptions ~= false and failed > 0
		end
		if bestiaryStatusText then
			if BestiaryStatus and BestiaryStatus.Error then
				bestiaryStatusText.Text = tostring(BestiaryStatus.Error)
			else
				local status = BestiaryStatus or {}
				bestiaryStatusText.Text = string.format(
					"Known: %d curated | %d discovered | %d pending | %d failed",
					tonumber(status.Curated) or 0,
					tonumber(status.Generated) or 0,
					tonumber(status.Pending) or 0,
					tonumber(status.Failed) or 0
				)
			end
		end
	end

	local function RefreshVisionTestControls()
		if not visionTestStatusText or not chatTestButton or not visionTestButton then return end
		if visionTestDefaultTextColor then
			visionTestStatusText.TextColor = visionTestDefaultTextColor
		end
		local pendingFingerprint = AI_Providers.GetVisionConfigFingerprint(TemporaryConfigCopy)
		local activeFingerprint = AI_Providers.GetVisionConfigFingerprint(AI_NPC.Config)
		local status = AI_Providers.GetCachedVisionCapability(TemporaryConfigCopy)
		local chatStatus = ChatTestStatus and ChatTestStatus.Fingerprint == pendingFingerprint
			and ChatTestStatus or nil
		if VisionCapabilityStatus and VisionCapabilityStatus.Fingerprint == pendingFingerprint then
			status = VisionCapabilityStatus
		end

		local canRun = TemporaryConfigCopy.EnableAPI ~= false and
			pendingFingerprint == activeFingerprint and not chatTestRunning and
			not visionTestRunning and status.Result ~= "testing" and
			(not chatStatus or chatStatus.Result ~= "testing")
		chatTestButton.Enabled = canRun
		visionTestButton.Enabled = canRun
		if pendingFingerprint ~= activeFingerprint then
			visionTestStatusText.Text = "Tests: apply the Chat LLM changes before testing."
		elseif TemporaryConfigCopy.EnableAPI == false then
			visionTestStatusText.Text = "Tests: enable API calls before testing."
		elseif chatTestRunning or (chatStatus and chatStatus.Result == "testing") then
			visionTestStatusText.Text = "Chat test: waiting for the active Chat model to answer..."
		elseif chatStatus and chatStatus.Result == "success" then
			visionTestStatusText.Text = "Chat test passed in " ..
				tostring(chatStatus.ResponseTimeMs or 0) .. " ms. Answer: " ..
				tostring(chatStatus.Message or "")
			visionTestStatusText.TextColor = Color(100, 220, 120)
		elseif chatStatus and chatStatus.Result == "error" then
			visionTestStatusText.Text = "Chat test: " .. tostring(chatStatus.Message or "The test could not run.")
		elseif visionTestRunning or status.Result == "testing" then
			visionTestStatusText.Text = "Vision test: testing the active Chat model..."
		elseif status.Result == "supported" then
			local responseTime = tonumber(status.ResponseTimeMs)
			visionTestStatusText.Text = "Vision test passed" ..
				(responseTime and " in " .. tostring(math.floor(responseTime + 0.5)) .. " ms" or "") ..
				". This Chat model can read images."
			visionTestStatusText.TextColor = Color(100, 220, 120)
		elseif status.Result == "unsupported" then
			visionTestStatusText.Text = "Vision test: failed. " .. tostring(status.Message or "The model did not identify the image.")
		elseif status.Result == "error" or status.Result == "unavailable" or status.Result == "busy" then
			visionTestStatusText.Text = "Vision test: " .. tostring(status.Message or "The test could not run.")
		else
			visionTestStatusText.Text = "Vision test: not tested for this Chat model."
		end
	end

	local function GetOrdersTestFingerprint(config)
		config = config or {}
		local providerId = AI_Providers.GetConfiguredProviderId("orders", config)
		local endpoint = config.OrdersAPIEndpoint
		if providerId == "Player2" and AI_Providers.Player2 and
			type(AI_Providers.Player2.GetConfiguredBaseUrl) == "function" then
			local endpointOk, value = pcall(AI_Providers.Player2.GetConfiguredBaseUrl, "orders", config)
			if endpointOk then endpoint = value end
		end
		local model = providerId == "ChatGPTSubscription"
			and config.ChatGPTSubscriptionOrdersModel or config.OrdersModel
		local effort = providerId == "ChatGPTSubscription"
			and config.ChatGPTSubscriptionOrdersReasoningEffort or ""
		local serviceTier = providerId == "ChatGPTSubscription"
			and config.ChatGPTSubscriptionOrdersServiceTier or ""
		return table.concat({
			"orders-test-v1",
			tostring(providerId or ""),
			tostring(endpoint or ""),
			tostring(config.OrdersAPIKey or ""),
			tostring(model or ""),
			tostring(effort or ""),
			tostring(serviceTier or "")
		}, "|")
	end

	local function RefreshOrdersTestControls()
		if not ordersTestStatusText or not ordersTestButton then return end
		if ordersTestDefaultTextColor then
			ordersTestStatusText.TextColor = ordersTestDefaultTextColor
		end
		local pendingFingerprint = GetOrdersTestFingerprint(TemporaryConfigCopy)
		local activeFingerprint = GetOrdersTestFingerprint(AI_NPC.Config)
		local status = OrdersTestStatus and OrdersTestStatus.Fingerprint == pendingFingerprint
			and OrdersTestStatus or nil
		local canRun = TemporaryConfigCopy.EnableAPI ~= false and
			pendingFingerprint == activeFingerprint and not ordersTestRunning and
			(not status or status.Result ~= "testing")
		ordersTestButton.Enabled = canRun
		if pendingFingerprint ~= activeFingerprint then
			ordersTestStatusText.Text = "Orders test: apply the Orders LLM changes before testing."
		elseif TemporaryConfigCopy.EnableAPI == false then
			ordersTestStatusText.Text = "Orders test: enable API calls before testing."
		elseif ordersTestRunning or (status and status.Result == "testing") then
			ordersTestStatusText.Text = "Orders test: waiting for the active Orders model to answer..."
		elseif status and status.Result == "success" then
			ordersTestStatusText.Text = "Orders test passed in " ..
				tostring(status.ResponseTimeMs or 0) .. " ms. Answer: " ..
				tostring(status.Message or "")
			ordersTestStatusText.TextColor = Color(100, 220, 120)
		elseif status and status.Result == "error" then
			ordersTestStatusText.Text = "Orders test: " .. tostring(status.Message or "The test could not run.")
		else
			ordersTestStatusText.Text = "Orders test: not tested for this Orders model."
		end
	end

	local function GetSTTTestFingerprint(config)
		config = config or {}
		local usesBundledSTT = config.UseLocalSpeechToText == true or config.EnableAPI == false
		local providerId = usesBundledSTT and "BundledWhisper"
			or AI_Providers.GetConfiguredProviderId("stt", config)
		return table.concat({
			"stt-test-v1",
			tostring(usesBundledSTT),
			tostring(providerId or ""),
			tostring(config.SpeechToTextAPIEndpoint or ""),
			tostring(config.SpeechToTextAPIKey or ""),
			tostring(config.SpeechToTextModel or ""),
			tostring(config.LocalSpeechToTextBeamSize or "")
		}, "|")
	end

	RefreshSTTTestControls = function()
		if not sttTestStatusText or not sttTestButton then return end
		if sttTestDefaultTextColor then sttTestStatusText.TextColor = sttTestDefaultTextColor end
		local pendingFingerprint = GetSTTTestFingerprint(TemporaryConfigCopy)
		local activeFingerprint = GetSTTTestFingerprint(AI_NPC.Config)
		local status = STTTestStatus and STTTestStatus.Fingerprint == pendingFingerprint
			and STTTestStatus or nil
		local sttSection = builtProviderSections.stt
		local selectedProvider = sttSection and sttSection.providerState and
			sttSection.providerState.providerId or ""
		local unsupportedLocalFileProvider = TemporaryConfigCopy.UseLocalSpeechToText ~= true and
			TemporaryConfigCopy.EnableAPI ~= false and selectedProvider == "Player2"
		local canRun = pendingFingerprint == activeFingerprint and not sttTestRunning and
			(not status or status.Result ~= "testing") and not unsupportedLocalFileProvider
		sttTestButton.Enabled = canRun

		if pendingFingerprint ~= activeFingerprint then
			sttTestStatusText.Text = "STT test: apply the Speech To Text changes before testing."
		elseif unsupportedLocalFileProvider then
			sttTestStatusText.Text = "STT test: Player2 records through a remote start/stop endpoint and cannot accept the local test WAV."
		elseif sttTestRunning or (status and status.Result == "testing") then
			sttTestStatusText.Text = "STT test: transcribing Whisper/test.wav..."
		elseif status and status.Result == "success" then
			sttTestStatusText.Text = "STT test passed in " ..
				tostring(status.ResponseTimeMs or 0) .. " ms. Transcript: " ..
				tostring(status.Message or "")
			sttTestStatusText.TextColor = Color(100, 220, 120)
		elseif status and status.Result == "language" then
			sttTestStatusText.Text = "STT responded in " ..
				tostring(status.ResponseTimeMs or 0) .. " ms: \"" ..
				tostring(status.Message or "") ..
				"\". Expected \"Hey Captain!\"; the speech model may be trained or configured for another language."
			sttTestStatusText.TextColor = Color(235, 190, 80)
		elseif status and status.Result == "error" then
			sttTestStatusText.Text = "STT test: " .. tostring(status.Message or "The test could not run.")
		else
			sttTestStatusText.Text = "STT test: not tested. Expected transcript: Hey Captain!"
		end
	end

	local function GetTTSConnectionTestFingerprint(config)
		config = config or {}
		local providerId = AI_Providers.GetConfiguredProviderId("tts", config)
		local profiles = type(config.ProviderProfiles) == "table" and config.ProviderProfiles or {}
		local profile = type(profiles[providerId]) == "table" and profiles[providerId] or {}
		local customVoices = profile.customVoices or profile.voices or ""
		if type(customVoices) == "table" then
			local ok, serialized = pcall(json.serialize, customVoices)
			customVoices = ok and serialized or tostring(customVoices)
		end
		return table.concat({
			"tts-connection-v1",
			tostring(config.EnableAPI ~= false),
			tostring(config.EnableTextToSpeech ~= false),
			tostring(providerId or ""),
			tostring(config.TextToSpeechAPIEndpoint or ""),
			tostring(config.TextToSpeechAPIKey or ""),
			tostring(config.TextToSpeechModel or ""),
			tostring(profile.endpoint or ""),
			tostring(profile.apiKey or ""),
			tostring(profile.model or ""),
			tostring(profile.outputFormat or ""),
			tostring(profile.voicesEndpoint or profile.voiceEndpoint or ""),
			tostring(customVoices or "")
		}, "|")
	end

	RefreshTTSConnectionTestControls = function()
		if not ttsConnectionStatusText or not ttsConnectionTestButton then return end
		if ttsConnectionDefaultTextColor then
			ttsConnectionStatusText.TextColor = ttsConnectionDefaultTextColor
		end
		local pendingFingerprint = GetTTSConnectionTestFingerprint(TemporaryConfigCopy)
		local activeFingerprint = GetTTSConnectionTestFingerprint(AI_NPC.Config)
		local status = TTSConnectionTestStatus and
			TTSConnectionTestStatus.Fingerprint == pendingFingerprint and
			TTSConnectionTestStatus or nil
		local canRun = pendingFingerprint == activeFingerprint and
			TemporaryConfigCopy.EnableAPI ~= false and
			TemporaryConfigCopy.EnableTextToSpeech ~= false and
			not ttsConnectionTestRunning and
			(not status or status.Result ~= "testing")
		ttsConnectionTestButton.Enabled = canRun

		if pendingFingerprint ~= activeFingerprint then
			ttsConnectionStatusText.Text = "TTS connection: apply the Text To Speech changes before testing."
		elseif TemporaryConfigCopy.EnableAPI == false then
			ttsConnectionStatusText.Text = "TTS connection: enable API calls before testing."
		elseif TemporaryConfigCopy.EnableTextToSpeech == false then
			ttsConnectionStatusText.Text = "TTS connection: enable Text To Speech before testing."
		elseif ttsConnectionTestRunning or (status and status.Result == "testing") then
			ttsConnectionStatusText.Text = "TTS connection: refreshing voices and requesting test speech..."
		elseif status and status.Result == "success" then
			local count = math.max(0, tonumber(status.VoiceCount) or 0)
			ttsConnectionStatusText.Text = tostring(status.ProviderName or "TTS") ..
				": connection established in " .. tostring(status.ResponseTimeMs or 0) ..
				" ms. " .. tostring(count) .. (count == 1 and " voice available." or " voices available.")
			ttsConnectionStatusText.TextColor = Color(100, 220, 120)
		elseif status and (status.Result == "error" or status.Result == "busy") then
			local count = math.max(0, tonumber(status.VoiceCount) or 0)
			local prefix = count > 0 and (tostring(count) ..
				(count == 1 and " voice found, but " or " voices found, but ")) or ""
			ttsConnectionStatusText.Text = "TTS connection: " .. prefix ..
				tostring(status.Message or "The check could not run.")
		else
			ttsConnectionStatusText.Text = "TTS connection: not checked."
		end
	end

	local function GetEmbeddingTestFingerprint(config)
		config = config or {}
		local providerId = AI_Providers.GetConfiguredProviderId("embeddings", config)
		local profile = nil
		if type(AI_Providers.GetProviderProfile) == "function" then
			profile = AI_Providers.GetProviderProfile("embeddings", providerId, config, false)
		end
		profile = type(profile) == "table" and profile or {}
		return table.concat({
			"embedding-test-v1",
			tostring(providerId or ""),
			tostring(config.MemoryAPIEndpoint or ""),
			tostring(config.MemoryAPIKey or ""),
			tostring(config.MemoryEmbeddingModel or ""),
			tostring(config.MemoryVectorDimensions or ""),
			tostring(profile.endpoint or ""),
			tostring(profile.apiKey or ""),
			tostring(profile.model or "")
		}, "|")
	end

	RefreshEmbeddingTestControls = function()
		if not embeddingTestStatusText or not embeddingTestButton then return end
		if embeddingTestDefaultTextColor then
			embeddingTestStatusText.TextColor = embeddingTestDefaultTextColor
		end
		local pendingFingerprint = GetEmbeddingTestFingerprint(TemporaryConfigCopy)
		local activeFingerprint = GetEmbeddingTestFingerprint(AI_NPC.Config)
		local status = EmbeddingTestStatus and
			EmbeddingTestStatus.Fingerprint == pendingFingerprint and EmbeddingTestStatus or nil
		local canRun = TemporaryConfigCopy.EnableAPI ~= false and
			pendingFingerprint == activeFingerprint and not embeddingTestRunning and
			(not status or status.Result ~= "testing")
		embeddingTestButton.Enabled = canRun

		if pendingFingerprint ~= activeFingerprint then
			embeddingTestStatusText.Text = "Embedding test: apply the Memories changes before testing."
		elseif TemporaryConfigCopy.EnableAPI == false then
			embeddingTestStatusText.Text = "Embedding test: enable API calls before testing."
		elseif embeddingTestRunning or (status and status.Result == "testing") then
			embeddingTestStatusText.Text = "Embedding test: requesting a vector from the active provider..."
		elseif status and status.Result == "success" then
			local dimensions = math.max(0, tonumber(status.Dimensions) or 0)
			local requestedDimensions = tostring(TemporaryConfigCopy.MemoryVectorDimensions or "")
			local detail = "Received " .. tostring(dimensions) .. " dimensions"
			if requestedDimensions ~= "" and requestedDimensions ~= tostring(dimensions) then
				detail = detail .. " (" .. requestedDimensions .. " requested)"
			end
			embeddingTestStatusText.Text = tostring(status.ProviderName or "Embedding provider") ..
				": embedding test passed in " .. tostring(status.ResponseTimeMs or 0) ..
				" ms. " .. detail .. "."
			embeddingTestStatusText.TextColor = Color(100, 220, 120)
		elseif status and (status.Result == "error" or status.Result == "busy") then
			embeddingTestStatusText.Text = "Embedding test: " ..
				tostring(status.Message or "The test could not run.")
		else
			embeddingTestStatusText.Text = "Embedding test: not tested."
		end
	end

	local function MarkRenderedKey(configSetting)
		if configSetting then renderedKeys[configSetting] = true end
	end

	local function ConfigHasSetting(configSetting)
		return configSetting and TemporaryConfigCopy[configSetting] ~= nil and AI_NPC.ConfigType[configSetting] ~= nil
	end

	local NumberSliderOptions = {
		OrderScannerItemsPerFrame = { min = 10, max = 1000, step = 10, default = 40, suffix = " items/frame" },
		OrderReportFlushWindowMs = { min = 150, max = 2000, step = 50, default = 250, suffix = " ms" },
		TTSOutputGain = { min = 0.5, max = 8.0, step = 0.1, default = 3.0, decimals = 1, suffix = "x" }
	}

	local function ClampSteppedSliderValue(value, options)
		value = tonumber(value) or options.default
		value = options.min + math.floor(((value - options.min) / options.step) + 0.5) * options.step
		if value < options.min then value = options.min end
		if value > options.max then value = options.max end
		return value
	end

	local function AddSteppedNumberSlider(configSetting, configValue, options)
		local minValue = options.min
		local maxValue = options.max
		local stepValue = options.step
		local steps = math.floor(((maxValue - minValue) / stepValue) + 0.5) + 1
		local function FormatValue(value)
			if options.decimals then
				return string.format("%." .. tostring(options.decimals) .. "f", value) .. tostring(options.suffix or "")
			end
			return tostring(value) .. tostring(options.suffix or "")
		end

		configValue = ClampSteppedSliderValue(configValue, options)
		TemporaryConfigCopy[configSetting] = configValue

		AddSettingLabel(configSetting)

		local row = GUI.LayoutGroup(GUI.RectTransform(Vector2(1, 0.052), menuList.Content.RectTransform), nil)
		row.isHorizontal = true
		SetConfigTooltip(row, configSetting)

		local slider = GUI.ScrollBar(
			GUI.RectTransform(Vector2(0.3, 1), row.RectTransform),
			1.0 / steps,
			nil,
			"GUISlider",
			true
		)
		slider.Range = Vector2(minValue, maxValue)
		slider.StepValue = stepValue
		slider.BarScrollValue = configValue
		SetConfigTooltip(slider, configSetting)

		local valueText = GUI.TextBlock(
			GUI.RectTransform(Vector2(0.12, 1), row.RectTransform),
			FormatValue(configValue),
			nil, nil, GUI.Alignment.Center
		)
		valueText.CanBeFocused = false
		SetConfigTooltip(valueText, configSetting)

		slider.OnMoved = function(scrollBar, _)
			local value = ClampSteppedSliderValue(scrollBar.BarScrollValue, options)
			TemporaryConfigCopy[configSetting] = value
			valueText.Text = FormatValue(value)
			if scrollBar.BarScrollValue ~= value then
				scrollBar.BarScrollValue = value
			end
			return true
		end

		slider.OnReleased = function(scrollBar, _)
			local value = ClampSteppedSliderValue(scrollBar.BarScrollValue, options)
			TemporaryConfigCopy[configSetting] = value
			valueText.Text = FormatValue(value)
			if scrollBar.BarScrollValue ~= value then
				scrollBar.BarScrollValue = value
			end
			return true
		end
	end

	local function RenderProviderSection(purpose)
		if not purpose or builtProviderSections[purpose] then return end
		local providerOptions = nil
		if purpose == "chat" then
			providerOptions = { onSettingsChanged = RefreshVisionTestControls }
		elseif purpose == "stt" then
			providerOptions = {
				onSettingsChanged = function()
					RefreshSpeechToTextProviderAvailability()
				end
			}
		elseif purpose == "tts" then
			providerOptions = { onSettingsChanged = RefreshTTSConnectionTestControls }
		elseif purpose == "embeddings" then
			providerOptions = { onSettingsChanged = RefreshEmbeddingTestControls }
		end
		builtProviderSections[purpose] = AddPurposeProviderSection(purpose, providerOptions)
		MarkRenderedKey(AI_Providers.GetEndpointConfigKeyForPurpose(purpose))
		MarkRenderedKey(AI_Providers.GetApiKeyConfigKeyForPurpose(purpose))
		MarkRenderedKey(AI_Providers.GetModelConfigKeyForPurpose(purpose))
		if purpose == "stt" then MarkRenderedKey("UseLocalSpeechToText") end
		if purpose == "chat" then MarkRenderedKey("Moderation") end
	end

	local function RenderConfigSetting(configSetting)
		if not ConfigHasSetting(configSetting) or renderedKeys[configSetting] then return false end
		local configValue = TemporaryConfigCopy[configSetting]
		MarkRenderedKey(configSetting)

		if IsEndpointConfigKey(configSetting) then
			local purpose = CONFIGKEY_TO_PURPOSE[configSetting]
			RenderProviderSection(purpose)
		elseif SKIP_KEYS[configSetting] then
			-- handled by the provider sections
		elseif AI_NPC.ConfigType[configSetting] == "string" then

			if type(TemporaryConfigCopy[configSetting]) ~= "string" then
				Utils.PrintErrorText("Invalid value for " .. configSetting .. ", reverting to default.")
				TemporaryConfigCopy[configSetting] = AI_NPC.DefaultConfig[configSetting]
			end
			if configSetting == "SpeechToTextKey" or configSetting == "BestiaryShortcutKey" then
				AddKeySelector(configSetting, configValue)
			else
				AddSettingLabel(configSetting)
			
				local row = GUI.LayoutGroup(GUI.RectTransform(Vector2(1, 0.045), menuList.Content.RectTransform), nil)
				row.isHorizontal = true
				SetConfigTooltip(row, configSetting)
				local buttonSize = 0.13
			
				-- Textbox for strings.
				local input = GUI.TextBox(GUI.RectTransform(Vector2(1 - buttonSize, 1), row.RectTransform), tostring(configValue), nil, nil, GUI.Alignment.CenterLeft)
				SetConfigTooltip(input, configSetting)
				input.OnTextChangedDelegate = function (guiComponent)
					local value = guiComponent.Text
					TemporaryConfigCopy[configSetting] = Utils.TrimSurroundingWhitespace(value)
				end
			end
		elseif AI_NPC.ConfigType[configSetting] == "multiline-string" then
		
			if type(TemporaryConfigCopy[configSetting]) ~= "string" then
				Utils.PrintErrorText("Invalid value for " .. configSetting .. ", reverting to default.")
				TemporaryConfigCopy[configSetting] = AI_NPC.DefaultConfig[configSetting]
			end
		
			AddSettingLabel(configSetting)
				
			-- Textbox for multi-line strings.
			local input, refreshInputLayout = AI_NPC.MultiLineTextBox(
				menuList.Content.RectTransform, tostring(configValue), 0.2)
			input.OnTextChangedDelegate = function (guiComponent)
				local value = guiComponent.Text
				TemporaryConfigCopy[configSetting] = Utils.TrimSurroundingWhitespace(value)
				if type(refreshInputLayout) == "function" then refreshInputLayout() end
				return true
			end
			if configSetting == "OrderInstructions" then
				AddOrderInstructionsHintStrip(input, refreshInputLayout)
			elseif configSetting == "PromptInstructions" or configSetting == "CustomInstructions" then
				AddSettingHintStrip(configSetting)
			end
		elseif AI_NPC.ConfigType[configSetting] == "number" then
		
			if type(TemporaryConfigCopy[configSetting]) ~= "number" then
				Utils.PrintErrorText("Invalid value for " .. configSetting .. ", reverting to default.")
				TemporaryConfigCopy[configSetting] = AI_NPC.DefaultConfig[configSetting]
			end

			local sliderOptions = NumberSliderOptions[configSetting]
			if sliderOptions then
				AddSteppedNumberSlider(configSetting, configValue, sliderOptions)
				return
			end
		
			AddSettingLabel(configSetting)
			
			local row = GUI.LayoutGroup(GUI.RectTransform(Vector2(1, 0.045), menuList.Content.RectTransform), nil)
			row.isHorizontal = true
			SetConfigTooltip(row, configSetting)
			
			-- Number box for numbers.
			local input = GUI.NumberInput(GUI.RectTransform(Vector2(0.25, 1), row.RectTransform), NumberType.Int, "", GUI.Alignment.CenterLeft)-- tostring(configValue), nil, nil, GUI.Alignment.CenterLeft)
			SetConfigTooltip(input, configSetting)
			
			-- Max Values
			if configSetting == "ChanceForNPCSpeech" then
				input.MaxValueInt = 100
			elseif configSetting == "LocalSpeechToTextBeamSize" then
				input.MaxValueInt = 5
			end
			
			-- Min Values
			if configSetting == "SessionTokenCap" or configSetting == "ResponseChunkSize" then
				input.MinValueInt = -1
			elseif configSetting == "LocalSpeechToTextBeamSize" then
				input.MinValueInt = 1
			else
				input.MinValueInt = 0
			end
			
			input.IntValue = tonumber(configValue)
			if configSetting == "ConversationHistoryToUse" then
				legacyConversationHistoryLineInput = input
				RefreshLegacyConversationHistoryAvailability()
			end
			
			input.OnValueChanged = function (guiComponent)
				TemporaryConfigCopy[configSetting] = input.IntValue
			end
		elseif AI_NPC.ConfigType[configSetting] == "boolean" then
		
			if type(TemporaryConfigCopy[configSetting]) ~= "boolean" then
				Utils.PrintErrorText("Invalid value for " .. configSetting .. ", reverting to default.")
				TemporaryConfigCopy[configSetting] = AI_NPC.DefaultConfig[configSetting]
			end
		
			local row = GUI.LayoutGroup(GUI.RectTransform(Vector2(1, 0.052), menuList.Content.RectTransform), nil)
			row.isHorizontal = true
			SetConfigTooltip(row, configSetting)
			
			-- Checkbox for booleans.
			local input = GUI.TickBox(GUI.RectTransform(Vector2(0.3, 1), row.RectTransform), GetSettingLabel(configSetting))
			SetConfigTooltip(input, configSetting)
			--input.RectTransform.AbsoluteOffset = Point(25, 55)
			input.Selected = configValue
			if configSetting == "EnableAutonomousCrewConversations" then
				crewConversationTestRow = row
			end
			if configSetting == "EnableNaturalSpeechInOrderReports" then
				naturalOrderSpeechInput = input
			elseif configSetting == "FirstWordMatching" then
				firstWordMatchingInput = input
			elseif configSetting == "ResolveAddressedCrewThroughLLM" then
				addressedCrewResolverInput = input
			elseif configSetting == "AddressClosestCrewWhenUnaddressed" then
				closestCrewAddressingInput = input
			elseif configSetting == "EnableBestiaryVisionDescriptions" then
				bestiaryVisionInput = input
			elseif configSetting == "EnableBestiaryTargetingAdvice" then
				bestiaryTargetingInput = input
			end
			input.OnSelected = function ()
				if updatingCrewAddressingInputs then return end
				TemporaryConfigCopy[configSetting] = input.Selected
				if input.Selected and
					(configSetting == "FirstWordMatching" or
					configSetting == "ResolveAddressedCrewThroughLLM")
				then
					local otherSetting = configSetting == "FirstWordMatching"
						and "ResolveAddressedCrewThroughLLM"
						or "FirstWordMatching"
					local otherInput = configSetting == "FirstWordMatching"
						and addressedCrewResolverInput
						or firstWordMatchingInput
					TemporaryConfigCopy[otherSetting] = false
					if otherInput then
						updatingCrewAddressingInputs = true
						otherInput.Selected = false
						updatingCrewAddressingInputs = false
					end
				end
				if configSetting == "EnableOrderReportSpeech" then
					RefreshNaturalOrderSpeechAvailability()
				end
				if configSetting == "EnableLegacyConversationHistory" then
					RefreshLegacyConversationHistoryAvailability()
				end
				if configSetting == "UseLocalSpeechToText" then
					RefreshSpeechToTextProviderAvailability()
				end
				if configSetting == "EnableAPI" or
					configSetting == "EnableAutomaticBestiaryExpansion" or
					configSetting == "EnableBestiaryVisionDescriptions" or
					configSetting == "EnableBestiaryTargetingAdvice" then
					RefreshBestiaryControls()
				end
				if configSetting == "EnableAPI" or configSetting == "EnableTextToSpeech" then
					if RefreshTTSConnectionTestControls then RefreshTTSConnectionTestControls() end
				end
				if configSetting == "EnableAPI" and RefreshEmbeddingTestControls then
					RefreshEmbeddingTestControls()
				end
				if configSetting == "EnableAPI" or configSetting == "EnableChat" or
					configSetting == "EnableVanillaRandomConversations" or
					configSetting == "EnableAutonomousCrewConversations"
				then
					if RefreshCrewConversationTestControls then RefreshCrewConversationTestControls() end
				end
				RefreshCrewAddressingAvailability()
			end
			RefreshNaturalOrderSpeechAvailability()
			RefreshLegacyConversationHistoryAvailability()
			RefreshCrewAddressingAvailability()
			RefreshBestiaryControls()
			if RefreshTTSConnectionTestControls then RefreshTTSConnectionTestControls() end
		elseif AI_NPC.ConfigType[configSetting] and string.find(AI_NPC.ConfigType[configSetting], "dropdown") then
			-- Get the items for the dropdown list.
			local dropDownItems = {}
			-- Using string.gmatch to iterate over the substrings separated by commas
			for substring in AI_NPC.ConfigType[configSetting]:gmatch("([^:,]+)") do
				-- Skip the first substring (dropdown:)
				if substring ~= "dropdown" then
					table.insert(dropDownItems, substring)
				end
			end
		
			-- If there's no items to display, something is wrong with the setup so don't display anything.
			if #dropDownItems == 0 then
				return
			end
			
			if type(TemporaryConfigCopy[configSetting]) ~= "string" then
				Utils.PrintErrorText("Invalid value for " .. configSetting .. ", reverting to default.")
				TemporaryConfigCopy[configSetting] = AI_NPC.DefaultConfig[configSetting]
			end
			
			AddSettingLabel(configSetting)
		
			local row = GUI.LayoutGroup(GUI.RectTransform(Vector2(1, 0.045), menuList.Content.RectTransform), nil)
			row.isHorizontal = true
			SetConfigTooltip(row, configSetting)

			local dropdown = GUI.DropDown(GUI.RectTransform(Vector2(0.2175, 1), row.RectTransform), AI_NPC.Config[configSetting], #dropDownItems, nil, false)
			dropdown.MustSelectAtLeastOne = true
			SetConfigTooltip(dropdown, configSetting)
			--dropdown.ButtonTextColor = Color(169, 212, 187)
			
			-- Add the dropdown list items.
			for item in dropDownItems do
				dropdown.AddItem(tostring(item),item)
			end
			
			dropdown.OnSelected = function (guiComponent, object)
				TemporaryConfigCopy[configSetting] = object
				if configSetting == "MemoryVectorDimensions" and RefreshEmbeddingTestControls then
					RefreshEmbeddingTestControls()
				end
			end
		end
		return true
	end

	local BANTER_TOPIC_CONTROLS = {
		{ label = "Memories", enabled = "EnableBanterTopicMemory", weight = "BanterTopicMemoryWeight" },
		{ label = "Recent Conversation History", enabled = "EnableBanterTopicRecentHistory", weight = "BanterTopicRecentHistoryWeight" },
		{ label = "Profile Questions", enabled = "EnableBanterTopicProfileQuestions", weight = "BanterTopicProfileQuestionsWeight" },
		{ label = "Personality Questions", enabled = "EnableBanterTopicPersonalityQuestions", weight = "BanterTopicPersonalityQuestionsWeight" },
		{ label = "Work", enabled = "EnableBanterTopicWork", weight = "BanterTopicWorkWeight" },
		{ label = "Combat", enabled = "EnableBanterTopicCombat", weight = "BanterTopicCombatWeight" },
		{ label = "Relationships", enabled = "EnableBanterTopicRelationships", weight = "BanterTopicRelationshipsWeight" },
		{ label = "Crew Life", enabled = "EnableBanterTopicCrewLife", weight = "BanterTopicCrewLifeWeight" },
		{ label = "Surroundings", enabled = "EnableBanterTopicSurroundings", weight = "BanterTopicSurroundingsWeight" },
		{ label = "Discovered Creatures", enabled = "EnableBanterTopicCreatures", weight = "BanterTopicCreaturesWeight" },
		{ label = "World Lore", enabled = "EnableBanterTopicWorldLore", weight = "BanterTopicWorldLoreWeight" },
		{ label = "Room Vision", enabled = "EnableBanterTopicVision", weight = "BanterTopicVisionWeight" },
		{ label = "Haiku", enabled = "EnableBanterTopicHaiku", weight = "BanterTopicHaikuWeight" },
		{ label = "Short Poetry", enabled = "EnableBanterTopicPoetry", weight = "BanterTopicPoetryWeight" }
	}

	local function ConversationTestSettingsAreApplied()
		for _, key in ipairs({
			"EnableVanillaRandomConversations",
			"EnableAutonomousCrewConversations",
			"EnableChat",
			"EnableAPI"
		}) do
			if TemporaryConfigCopy[key] ~= AI_NPC.Config[key] then return false end
		end
		return true
	end

	local function IsCrewConversationTestHost()
		if not Game.IsMultiplayer then return true end
		local ok, isOwner = pcall(function() return Game.Client.IsServerOwner == true end)
		return ok and isOwner == true
	end

	RefreshCrewConversationTestControls = function()
		if not crewConversationTestButton then return end

		local status = CrewConversationTestStatus or { Result = "idle" }
		local running = status.Result == "countdown"
		local host = IsCrewConversationTestHost()
		local applied = ConversationTestSettingsAreApplied()
		local available, unavailableReason = CanTriggerCrewConversationTest(AI_NPC.Config)
		local timerAvailable = Timer and type(Timer.Wait) == "function"
		crewConversationTestButton.Enabled = host and applied and available and
			timerAvailable and not running

		if running then
			local remaining = math.max(0, math.floor(tonumber(status.Remaining) or 0))
			crewConversationTestButton.TextBlock.Text = remaining > 0 and
				("Starting in " .. tostring(remaining) .. "...") or "Triggering..."
		elseif not host then
			crewConversationTestButton.TextBlock.Text = "Test conversation"
		elseif not applied then
			crewConversationTestButton.TextBlock.Text = "Test conversation"
		elseif not available then
			crewConversationTestButton.TextBlock.Text = "Test conversation"
		elseif not timerAvailable then
			crewConversationTestButton.TextBlock.Text = "Test conversation"
		elseif status.Result == "success" then
			crewConversationTestButton.TextBlock.Text = "Test conversation"
		elseif status.Result == "error" then
			crewConversationTestButton.TextBlock.Text = "Test conversation"
		else
			crewConversationTestButton.TextBlock.Text = "Test conversation"
		end
	end

	local function BeginCrewConversationTestCountdown()
		CrewConversationTestRequestSequence = CrewConversationTestRequestSequence + 1
		local requestId = tostring(CrewConversationTestRequestSequence)
		CrewConversationTestExpectedRequestId = requestId
		SetCrewConversationTestStatus({
			RequestId = requestId,
			Result = "countdown",
			Remaining = 5
		})

		-- Update the visible countdown locally. In multiplayer the server owns the
		-- matching five-second timer and alone invokes CrewManager.
		for elapsed = 1, 5 do
			local capturedElapsed = elapsed
			Timer.Wait(function()
				local status = CrewConversationTestStatus
				if not status or status.Result ~= "countdown" or
					tostring(status.RequestId or "") ~= requestId
				then
					return
				end
				SetCrewConversationTestStatus({
					RequestId = requestId,
					Result = "countdown",
					Remaining = 5 - capturedElapsed
				})
			end, capturedElapsed * 1000)
		end

		if Game.IsMultiplayer then
			local message = Networking.Start(CREW_CONVERSATION_TEST_REQUEST)
			message.WriteString(requestId)
			Networking.Send(message)
		else
			Timer.Wait(function()
				local status = CrewConversationTestStatus
				if not status or status.Result ~= "countdown" or
					tostring(status.RequestId or "") ~= requestId
				then
					return
				end
				local started, resultMessage = TriggerCrewConversationTest()
				SetCrewConversationTestStatus({
					RequestId = requestId,
					Result = started and "success" or "error",
					Message = resultMessage
				})
			end, CREW_CONVERSATION_TEST_DELAY_MS)
		end
	end

	local function AddBanterTopicControls()
		local testTooltip = "Starts a five-second countdown, then asks the game to begin a random crew conversation using the applied settings."
		if not crewConversationTestRow then
			Utils.PrintErrorText("OptionsScreen: missing Enable AI Crew Banter row for conversation test button.")
			return
		end
		-- Match the fixed 24 px parent used by Load Default Prompt and the LLM test
		-- buttons, while overlaying it on the right side of the checkbox row.
		local testButtonHost = GUI.Frame(
			GUI.RectTransform(Vector2(1, 1), crewConversationTestRow.RectTransform, GUI.Anchor.CenterRight), nil)
		testButtonHost.IgnoreLayoutGroups = true
		testButtonHost.RectTransform.MinSize = Point(0, 24)
		testButtonHost.RectTransform.MaxSize = Point(100000, 24)
		testButtonHost.CanBeFocused = false
		crewConversationTestRow.Recalculate()

		crewConversationTestButton = GUI.Button(
			GUI.RectTransform(Vector2(0.24, 1), testButtonHost.RectTransform, GUI.Anchor.CenterRight),
			"Test conversation", GUI.Alignment.Center, "GUIButtonSmall")
		crewConversationTestButton.RectTransform.MinSize = Point(220, 0)
		crewConversationTestButton.RectTransform.MaxSize = Point(360, 100000)
		pcall(function() crewConversationTestButton.TextBlock.SetTextPos() end)
		crewConversationTestButton.TextBlock.TextOffset = Vector2(0, -2)
		SetTooltip(crewConversationTestButton, testTooltip)
		crewConversationTestButton.OnClicked = function()
			if crewConversationTestButton.Enabled then BeginCrewConversationTestCountdown() end
			return true
		end

		CrewConversationTestStatusChanged = function()
			if RefreshCrewConversationTestControls then RefreshCrewConversationTestControls() end
		end
		RefreshCrewConversationTestControls()

		local headerTooltip = "Choose which kinds of AI crew banter can occur and how often they are picked. Higher weights make a topic more likely; 00 removes it from normal random selection."
		AddSectionHeader("Crew Banter Topics", true, headerTooltip)

		local columnHeader = GUI.LayoutGroup(
			GUI.RectTransform(Vector2(1, 0.04), menuList.Content.RectTransform), nil)
		columnHeader.isHorizontal = true
		local topicHeader = GUI.TextBlock(
			GUI.RectTransform(Vector2(0.72, 1), columnHeader.RectTransform),
			"Conversation type", nil, nil, GUI.Alignment.CenterLeft)
		topicHeader.CanBeFocused = false
		topicHeader.TextColor = Color(169, 212, 187)
		local weightHeader = GUI.TextBlock(
			GUI.RectTransform(Vector2(0.26, 1), columnHeader.RectTransform),
			"Weight", nil, nil, GUI.Alignment.Center)
		weightHeader.CanBeFocused = false
		weightHeader.TextColor = Color(169, 212, 187)

		local function AddTopicRow(topic)
			if not ConfigHasSetting(topic.enabled) or not ConfigHasSetting(topic.weight) then return end
			MarkRenderedKey(topic.enabled)
			MarkRenderedKey(topic.weight)

			if type(TemporaryConfigCopy[topic.enabled]) ~= "boolean" then
				TemporaryConfigCopy[topic.enabled] = AI_NPC.DefaultConfig[topic.enabled] ~= false
			end
			local weight = math.floor((tonumber(TemporaryConfigCopy[topic.weight]) or
				tonumber(AI_NPC.DefaultConfig[topic.weight]) or 0) + 0.5)
			if weight < 0 then weight = 0 end
			if weight > 99 then weight = 99 end
			TemporaryConfigCopy[topic.weight] = weight

			local tooltip = GetConfigTooltip(topic.enabled) or ""
			if tooltip ~= "" then
				tooltip = tooltip .. "\n\nWeight 00-99 controls how often it is picked relative to other enabled topics."
			end
			local row = GUI.LayoutGroup(
				GUI.RectTransform(Vector2(1, 0.052), menuList.Content.RectTransform), nil)
			row.isHorizontal = true
			row.AbsoluteSpacing = 6
			SetTooltip(row, tooltip)

			local toggle = GUI.TickBox(
				GUI.RectTransform(Vector2(0.72, 1), row.RectTransform), topic.label)
			toggle.Selected = TemporaryConfigCopy[topic.enabled]
			SetTooltip(toggle, tooltip)

			local weightLabel = GUI.TextBlock(
				GUI.RectTransform(Vector2(0.14, 1), row.RectTransform),
				"Weight", nil, nil, GUI.Alignment.CenterRight)
			weightLabel.CanBeFocused = false
			SetTooltip(weightLabel, tooltip)

			-- Keep this deliberately narrow: topic weights are whole numbers from 00 to 99.
			local weightInput = GUI.NumberInput(
				GUI.RectTransform(Vector2(0.12, 1), row.RectTransform),
				NumberType.Int, "", GUI.Alignment.Center)
			weightInput.MinValueInt = 0
			weightInput.MaxValueInt = 99
			weightInput.IntValue = weight
			weightInput.Enabled = toggle.Selected
			SetTooltip(weightInput, tooltip)
			weightInput.OnValueChanged = function()
				TemporaryConfigCopy[topic.weight] = weightInput.IntValue
			end
			toggle.OnSelected = function()
				TemporaryConfigCopy[topic.enabled] = toggle.Selected
				weightInput.Enabled = toggle.Selected
			end
		end

		for _, topic in ipairs(BANTER_TOPIC_CONTROLS) do AddTopicRow(topic) end
	end

	local function CompactLLMTestMessage(value)
		local message = tostring(value or ""):gsub("%s+", " "):match("^%s*(.-)%s*$") or ""
		return #message > 240 and message:sub(1, 237) .. "..." or message
	end

	local function ReadLLMTestResponseError(raw)
		local ok, value = pcall(json.parse, tostring(raw or ""))
		if not ok or type(value) ~= "table" then return nil end
		if value.ai_npc_bridge_error then return CompactLLMTestMessage(value.ai_npc_bridge_error) end
		if type(value.error) == "string" then return CompactLLMTestMessage(value.error) end
		if type(value.error) == "table" then
			return CompactLLMTestMessage(value.error.message or value.error.type or value.error.code)
		end
		return nil
	end

	local function RunLLMTextTest(purpose, displayName, onFinished)
		local startedAt = Timer.GetTime()
		local completed = false
		local function Finish(result, message)
			if completed then return end
			completed = true
			local responseTimeMs = math.max(0,
				math.floor((Timer.GetTime() - startedAt) * 1000 + 0.5))
			onFinished(result, CompactLLMTestMessage(message), responseTimeMs)
		end

		local prompt = "Reply exactly with: " .. displayName .. " test successful."
		local fileStem = tostring(displayName):gsub("[^%w]", "") .. "Test"
		pcall(function() File.Write(AI_NPC.Path .. "/Last_Prompt_" .. fileStem .. ".txt", prompt) end)
		local providerOk, provider = pcall(function()
			return AI_Providers.CreateForPurpose(purpose)
		end)
		if not providerOk or not provider then
			Finish("error", providerOk and "The " .. displayName .. " provider is unavailable." or tostring(provider))
			return
		end

		local prepareOk, request, requestError = pcall(function()
			return provider:PrepareRequest({
				text = prompt,
				temperature = 0,
				local_execution = true
			})
		end)
		if not prepareOk or not request then
			Finish("error", prepareOk
				and tostring(requestError or displayName .. " request preparation failed.")
				or tostring(request))
			return
		end

		local savePath = AI_NPC.Path .. "/HTTP_Response_" .. fileStem .. ".txt"
		local sendOk, started = pcall(function()
			if File.Exists(savePath) then File.Delete(savePath) end
			return AI_Providers.SendRequest(request, function(raw, statusCode)
				if completed then return end
				local responseError = ReadLLMTestResponseError(raw)
				-- The ChatGPT bridge substitutes an empty completion after reporting an
				-- error, but preserves the original error payload in the debug file.
				if not responseError and File.Exists(savePath) then
					local readOk, savedResponse = pcall(function() return File.Read(savePath) end)
					if readOk then responseError = ReadLLMTestResponseError(savedResponse) end
				end
				local numericStatus = tonumber(statusCode)
				if not responseError and numericStatus and
					(numericStatus < 200 or numericStatus >= 300) then
					responseError = "Request failed (HTTP " .. tostring(numericStatus) .. ")."
				end
				if responseError then
					Finish("error", responseError)
					return
				end

				local parseOk, answer, parseError = pcall(function()
					return provider:ParseResponse(raw)
				end)
				answer = CompactLLMTestMessage(answer)
				if not parseOk or answer == "" then
					Finish("error", parseOk
						and tostring(parseError or "The provider returned no usable answer.")
						or tostring(answer))
					return
				end
				Finish("success", answer)
			end, savePath)
		end)
		if (not sendOk or started == false) and not completed then
			Finish("error", sendOk
				and displayName .. " test request could not start."
				or tostring(started))
			return
		end

		Timer.Wait(function()
			Finish("error", displayName .. " test timed out after 10 seconds.")
		end, 10000)
	end

	local function FitLLMTestButton(button)
		local buttonWidth = 112
		pcall(function()
			buttonWidth = math.ceil(button.TextBlock.Font.MeasureString(button.Text).X + 32)
		end)
		button.RectTransform.MinSize = Point(buttonWidth, 0)
		button.RectTransform.MaxSize = Point(buttonWidth, 100000)
		pcall(function() button.TextBlock.SetTextPos() end)
		-- The small-button font baseline sits low, so nudge this label up by two pixels.
		button.TextBlock.TextOffset = Vector2(0, -2)
	end

	local function AddChatVisionTestControls()

		-- Keep this block clear of taller provider buttons when relative rows shrink at low resolutions.
		local topSpacer = GUI.TextBlock(
			GUI.RectTransform(Vector2(1, 0.02), menuList.Content.RectTransform),
			"",
			nil, nil, GUI.Alignment.CenterLeft
		)
		topSpacer.CanBeFocused = false
		local topPadding = 12
		topSpacer.RectTransform.MinSize = Point(0, topPadding)
		topSpacer.RectTransform.MaxSize = Point(100000, topPadding)

		local buttonRow = GUI.LayoutGroup(
			GUI.RectTransform(Vector2(1, 0.052), menuList.Content.RectTransform),
			true,
			GUI.Anchor.CenterRight
		)
		local buttonHeight = 24
		buttonRow.RectTransform.MinSize = Point(0, buttonHeight)
		buttonRow.RectTransform.MaxSize = Point(100000, buttonHeight)
		buttonRow.AbsoluteSpacing = 6
		buttonRow.Recalculate()
		chatTestButton = GUI.Button(
			GUI.RectTransform(Vector2(0.12, 1), buttonRow.RectTransform),
			"Test Chat",
			GUI.Alignment.Center,
			"GUIButtonSmall"
		)
		visionTestButton = GUI.Button(
			GUI.RectTransform(Vector2(0.12, 1), buttonRow.RectTransform),
			"Test Vision",
			GUI.Alignment.Center,
			"GUIButtonSmall"
		)
		FitLLMTestButton(chatTestButton)
		FitLLMTestButton(visionTestButton)
		buttonRow.Recalculate()
		SetTooltip(chatTestButton, "Sends a short prompt to the active Chat LLM and displays its parsed answer below. Apply provider, endpoint, model, or API-key changes before testing.")
		SetTooltip(visionTestButton, "Sends a small randomized image to the active Chat LLM and verifies that the model can identify it. The result is saved until the Chat provider, endpoint, or model changes.")

		visionTestStatusText = GUI.TextBlock(
			GUI.RectTransform(Vector2(1, 0.055), menuList.Content.RectTransform),
			"",
			nil, nil, GUI.Alignment.CenterRight
		)
		visionTestStatusText.CanBeFocused = false
		visionTestStatusText.Wrap = true
		visionTestDefaultTextColor = visionTestStatusText.TextColor
		chatTestButton.OnClicked = function()
			local pendingFingerprint = AI_Providers.GetVisionConfigFingerprint(TemporaryConfigCopy)
			local activeFingerprint = AI_Providers.GetVisionConfigFingerprint(AI_NPC.Config)
			if pendingFingerprint ~= activeFingerprint then
				RefreshVisionTestControls()
				return true
			end

			chatTestRunning = true
			SetChatTestStatus({
				Fingerprint = pendingFingerprint,
				Result = "testing",
				Message = ""
			})

			RunLLMTextTest("chat", "Chat", function(result, message, responseTimeMs)
				chatTestRunning = false
				SetChatTestStatus({
					Fingerprint = pendingFingerprint,
					Result = result,
					Message = message,
					ResponseTimeMs = responseTimeMs
				})
			end)
			return true
		end

		visionTestButton.OnClicked = function()
			local pendingFingerprint = AI_Providers.GetVisionConfigFingerprint(TemporaryConfigCopy)
			local activeFingerprint = AI_Providers.GetVisionConfigFingerprint(AI_NPC.Config)
			if pendingFingerprint ~= activeFingerprint then
				RefreshVisionTestControls()
				return true
			end
			ChatTestStatus = nil
			visionTestRunning = true
			VisionCapabilityStatus = {
				Fingerprint = pendingFingerprint,
				Result = "testing",
				Message = ""
			}
			RefreshVisionTestControls()
			local bestiary = AI_NPC.Bestiary
			if not bestiary or type(bestiary.TestVisionCapability) ~= "function" then
				visionTestRunning = false
				SetVisionCapabilityStatus({
					Fingerprint = pendingFingerprint,
					Result = "unavailable",
					Message = "The local bestiary vision tester is unavailable."
				})
				return true
			end
			local ok, error = pcall(function()
				bestiary.TestVisionCapability(function(status)
					SetVisionCapabilityStatus(status)
				end, true)
			end)
			if not ok then
				visionTestRunning = false
				SetVisionCapabilityStatus({
					Fingerprint = pendingFingerprint,
					Result = "unavailable",
					Message = tostring(error)
				})
			end
			return true
		end

		VisionCapabilityStatusChanged = function()
			visionTestRunning = false
			RefreshVisionTestControls()
		end
		ChatTestStatusChanged = function()
			chatTestRunning = ChatTestStatus and ChatTestStatus.Result == "testing" or false
			RefreshVisionTestControls()
		end
		RefreshVisionTestControls()
	end

	local function AddOrdersLLMTestControls()
		local topSpacer = GUI.TextBlock(
			GUI.RectTransform(Vector2(1, 0.02), menuList.Content.RectTransform),
			"", nil, nil, GUI.Alignment.CenterLeft)
		topSpacer.CanBeFocused = false
		topSpacer.RectTransform.MinSize = Point(0, 12)
		topSpacer.RectTransform.MaxSize = Point(100000, 12)

		local buttonRow = GUI.LayoutGroup(
			GUI.RectTransform(Vector2(1, 0.052), menuList.Content.RectTransform),
			true,
			GUI.Anchor.CenterRight
		)
		buttonRow.RectTransform.MinSize = Point(0, 24)
		buttonRow.RectTransform.MaxSize = Point(100000, 24)
		buttonRow.Recalculate()
		ordersTestButton = GUI.Button(
			GUI.RectTransform(Vector2(0.12, 1), buttonRow.RectTransform),
			"Test Orders",
			GUI.Alignment.Center,
			"GUIButtonSmall"
		)
		FitLLMTestButton(ordersTestButton)
		buttonRow.Recalculate()
		SetTooltip(ordersTestButton,
			"Sends a short prompt to the active Orders LLM and displays its parsed answer below. Apply provider, endpoint, model, or API-key changes before testing.")

		ordersTestStatusText = GUI.TextBlock(
			GUI.RectTransform(Vector2(1, 0.055), menuList.Content.RectTransform),
			"", nil, nil, GUI.Alignment.CenterRight)
		ordersTestStatusText.CanBeFocused = false
		ordersTestStatusText.Wrap = true
		ordersTestDefaultTextColor = ordersTestStatusText.TextColor
		ordersTestButton.OnClicked = function()
			local pendingFingerprint = GetOrdersTestFingerprint(TemporaryConfigCopy)
			local activeFingerprint = GetOrdersTestFingerprint(AI_NPC.Config)
			if pendingFingerprint ~= activeFingerprint then
				RefreshOrdersTestControls()
				return true
			end

			ordersTestRunning = true
			SetOrdersTestStatus({
				Fingerprint = pendingFingerprint,
				Result = "testing",
				Message = ""
			})
			RunLLMTextTest("orders", "Orders", function(result, message, responseTimeMs)
				ordersTestRunning = false
				SetOrdersTestStatus({
					Fingerprint = pendingFingerprint,
					Result = result,
					Message = message,
					ResponseTimeMs = responseTimeMs
				})
			end)
			return true
		end

		OrdersTestStatusChanged = function()
			ordersTestRunning = OrdersTestStatus and OrdersTestStatus.Result == "testing" or false
			RefreshOrdersTestControls()
		end
		RefreshOrdersTestControls()
	end

	local function AddSTTTestControls()
		RefreshSpeechToTextProviderAvailability()

		local topSpacer = GUI.TextBlock(
			GUI.RectTransform(Vector2(1, 0.02), menuList.Content.RectTransform),
			"", nil, nil, GUI.Alignment.CenterLeft)
		topSpacer.CanBeFocused = false
		topSpacer.RectTransform.MinSize = Point(0, 12)
		topSpacer.RectTransform.MaxSize = Point(100000, 12)

		local buttonRow = GUI.LayoutGroup(
			GUI.RectTransform(Vector2(1, 0.052), menuList.Content.RectTransform),
			true,
			GUI.Anchor.CenterRight)
		buttonRow.RectTransform.MinSize = Point(0, 24)
		buttonRow.RectTransform.MaxSize = Point(100000, 24)
		buttonRow.Recalculate()
		sttTestButton = GUI.Button(
			GUI.RectTransform(Vector2(0.12, 1), buttonRow.RectTransform),
			"Test STT",
			GUI.Alignment.Center,
			"GUIButtonSmall")
		FitLLMTestButton(sttTestButton)
		buttonRow.Recalculate()
		SetTooltip(sttTestButton,
			"Feeds Whisper/test.wav to the active Speech To Text model. A correct result is 'Hey Captain!'. Apply provider, endpoint, model, API-key, or bundled-Whisper changes before testing.")

		sttTestStatusText = GUI.TextBlock(
			GUI.RectTransform(Vector2(1, 0.07), menuList.Content.RectTransform),
			"", nil, nil, GUI.Alignment.CenterRight)
		sttTestStatusText.CanBeFocused = false
		sttTestStatusText.Wrap = true
		sttTestDefaultTextColor = sttTestStatusText.TextColor

		local function FinishSTTTest(fingerprint, result, message, startedAt)
			sttTestRunning = false
			local responseTimeMs = math.max(0,
				math.floor((Timer.GetTime() - startedAt) * 1000 + 0.5))
			SetSTTTestStatus({
				Fingerprint = fingerprint,
				Result = result,
				Message = CompactLLMTestMessage(message),
				ResponseTimeMs = responseTimeMs
			})
		end

		sttTestButton.OnClicked = function()
			local pendingFingerprint = GetSTTTestFingerprint(TemporaryConfigCopy)
			local activeFingerprint = GetSTTTestFingerprint(AI_NPC.Config)
			if pendingFingerprint ~= activeFingerprint then
				RefreshSTTTestControls()
				return true
			end

			local startedAt = Timer.GetTime()
			sttTestRunning = true
			SetSTTTestStatus({
				Fingerprint = pendingFingerprint,
				Result = "testing",
				Message = ""
			})

			local speechToText = AI_NPC.SpeechToText
			local bridge = speechToText and speechToText.PushToTalkSTT
			if not bridge or type(speechToText.SerializeRequestSpec) ~= "function" then
				FinishSTTTest(pendingFingerprint, "error",
					"The local STT test bridge is unavailable. Reload the mod and try again.", startedAt)
				return true
			end

			local usesBundledSTT = AI_NPC.Config.UseLocalSpeechToText == true or
				AI_NPC.Config.EnableAPI == false
			local requestSpecText = ""
			if not usesBundledSTT then
				local providerOk, provider = pcall(function()
					return AI_Providers.CreateForPurpose("stt")
				end)
				if not providerOk or not provider then
					FinishSTTTest(pendingFingerprint, "error",
						providerOk and "The STT provider is unavailable." or tostring(provider), startedAt)
					return true
				end
				if provider.Meta and provider.Meta.sttMode == "remote_start_stop" then
					FinishSTTTest(pendingFingerprint, "error",
						"This STT provider cannot accept a local WAV test file.", startedAt)
					return true
				end

				local languageCode = ""
				if type(speechToText.GetCurrentLanguageCode) == "function" then
					languageCode = speechToText.GetCurrentLanguageCode()
				end
				local prepareOk, request, requestError = pcall(function()
					return provider:PrepareRequest({ language = languageCode })
				end)
				if not prepareOk or not request then
					FinishSTTTest(pendingFingerprint, "error",
						prepareOk and tostring(requestError or "STT request preparation failed.")
							or tostring(request), startedAt)
					return true
				end

				local serializeOk, serialized = pcall(speechToText.SerializeRequestSpec, request)
				if not serializeOk or tostring(serialized or "") == "" then
					FinishSTTTest(pendingFingerprint, "error",
						serializeOk and "STT request serialization failed." or tostring(serialized), startedAt)
					return true
				end
				requestSpecText = tostring(serialized)
			end

			local testAudioPath = AI_NPC.Path .. "/Whisper/test.wav"
			local resultPath = AI_NPC.Path .. "/Whisper/stt_test_result.txt"
			pcall(function()
				if File.Exists(resultPath) then File.Delete(resultPath) end
			end)
			local startOk, started = pcall(function()
				return bridge.StartTestTranscription(
					requestSpecText,
					testAudioPath,
					resultPath,
					usesBundledSTT,
					tonumber(AI_NPC.Config.LocalSpeechToTextBeamSize) or 1,
					AI_NPC.Config.DebugSTT == true)
			end)
			if not startOk or started == false then
				FinishSTTTest(pendingFingerprint, "error",
					startOk and "Another STT test is already running." or tostring(started), startedAt)
				return true
			end

			local completed = false
			local function PollSTTResult()
				if completed then return end
				if File.Exists(resultPath) then
					completed = true
					local readOk, raw = pcall(function() return File.Read(resultPath) end)
					pcall(function() File.Delete(resultPath) end)
					if not readOk then
						FinishSTTTest(pendingFingerprint, "error", tostring(raw), startedAt)
						return
					end

					local resultKind, transcript = tostring(raw or ""):match("^([^\r\n]+)[\r\n]+(.*)$")
					transcript = CompactLLMTestMessage(transcript)
					if resultKind ~= "SUCCESS" then
						FinishSTTTest(pendingFingerprint, "error",
							transcript ~= "" and transcript or "The STT request failed.", startedAt)
						return
					end
					if transcript == "" then
						FinishSTTTest(pendingFingerprint, "error", "The model returned no transcript.", startedAt)
						return
					end

					local normalized = string.lower(transcript)
						:gsub("[^%w%s]", " ")
						:gsub("%s+", " ")
						:match("^%s*(.-)%s*$") or ""
					if normalized == "hey captain" then
						FinishSTTTest(pendingFingerprint, "success", transcript, startedAt)
					else
						FinishSTTTest(pendingFingerprint, "language", transcript, startedAt)
					end
					return
				end

				if (Timer.GetTime() - startedAt) >= 11 then
					completed = true
					FinishSTTTest(pendingFingerprint, "error",
						"STT test timed out after 10 seconds.", startedAt)
					return
				end
				Timer.Wait(PollSTTResult, 100)
			end
			Timer.Wait(PollSTTResult, 100)
			return true
		end

		STTTestStatusChanged = function()
			sttTestRunning = STTTestStatus and STTTestStatus.Result == "testing" or false
			RefreshSTTTestControls()
		end
		RefreshSTTTestControls()
	end

	local function AddTTSConnectionTestControls()
		local topSpacer = GUI.TextBlock(
			GUI.RectTransform(Vector2(1, 0.02), menuList.Content.RectTransform),
			"", nil, nil, GUI.Alignment.CenterLeft)
		topSpacer.CanBeFocused = false
		topSpacer.RectTransform.MinSize = Point(0, 12)
		topSpacer.RectTransform.MaxSize = Point(100000, 12)

		local buttonRow = GUI.LayoutGroup(
			GUI.RectTransform(Vector2(1, 0.052), menuList.Content.RectTransform),
			true,
			GUI.Anchor.CenterRight)
		buttonRow.RectTransform.MinSize = Point(0, 24)
		buttonRow.RectTransform.MaxSize = Point(100000, 24)
		buttonRow.Recalculate()
		ttsConnectionTestButton = GUI.Button(
			GUI.RectTransform(Vector2(0.12, 1), buttonRow.RectTransform),
			"Check Connection",
			GUI.Alignment.Center,
			"GUIButtonSmall")
		FitLLMTestButton(ttsConnectionTestButton)
		buttonRow.Recalculate()
		SetTooltip(ttsConnectionTestButton,
			"Refreshes voices from the active TTS provider, reports how many are available, and says 'Connection established' with the first available voice. Apply TTS changes before testing.")

		ttsConnectionStatusText = GUI.TextBlock(
			GUI.RectTransform(Vector2(1, 0.07), menuList.Content.RectTransform),
			"", nil, nil, GUI.Alignment.CenterRight)
		ttsConnectionStatusText.CanBeFocused = false
		ttsConnectionStatusText.Wrap = true
		ttsConnectionDefaultTextColor = ttsConnectionStatusText.TextColor

		local function FinishLocal(status, fingerprint, requestId)
			status = type(status) == "table" and status or {
				Result = "error",
				Message = "The TTS connection check returned no status."
			}
			status.Fingerprint = fingerprint
			status.RequestId = requestId
			SetTTSConnectionTestStatus(status)
		end

		ttsConnectionTestButton.OnClicked = function()
			local pendingFingerprint = GetTTSConnectionTestFingerprint(TemporaryConfigCopy)
			local activeFingerprint = GetTTSConnectionTestFingerprint(AI_NPC.Config)
			if pendingFingerprint ~= activeFingerprint then
				RefreshTTSConnectionTestControls()
				return true
			end

			ttsConnectionTestSequence = ttsConnectionTestSequence + 1
			local requestId = tostring(ttsConnectionTestSequence) .. "-" ..
				tostring(math.floor(Timer.GetTime() * 1000 + 0.5))
			TTSConnectionExpectedRequestId = requestId
			ttsConnectionTestRunning = true
			SetTTSConnectionTestStatus({
				Fingerprint = pendingFingerprint,
				RequestId = requestId,
				Result = "testing",
				Message = ""
			})

			if Game.IsMultiplayer then
				if not Game.Client or not Game.Client.IsServerOwner then
					FinishLocal({
						Result = "error",
						Message = "Only the server owner can check the TTS connection."
					}, pendingFingerprint, requestId)
					return true
				end
				local sendOk, sendError = pcall(function()
					local request = Networking.Start(TTS_CONNECTION_TEST_REQUEST)
					request.WriteString(pendingFingerprint)
					request.WriteString(requestId)
					Networking.Send(request)
				end)
				if not sendOk then
					FinishLocal({ Result = "error", Message = tostring(sendError) },
						pendingFingerprint, requestId)
					return true
				end
			else
				local textToSpeech = AI_NPC.TextToSpeech
				local character = (Game.Client and Game.Client.Character) or
					(Character and Character.Controlled) or nil
				if not textToSpeech or type(textToSpeech.CheckConnectionAsync) ~= "function" then
					FinishLocal({
						Result = "error",
						Message = "The local TTS connection tester is unavailable."
					}, pendingFingerprint, requestId)
					return true
				end
				local callbackEntered = false
				local ok, started = pcall(textToSpeech.CheckConnectionAsync, character, function(status)
					callbackEntered = true
					FinishLocal(status, pendingFingerprint, requestId)
				end)
				if not ok then
					FinishLocal({ Result = "error", Message = tostring(started) },
						pendingFingerprint, requestId)
				elseif started == false and not callbackEntered then
					FinishLocal({
						Result = "error",
						Message = "The TTS connection check could not start."
					}, pendingFingerprint, requestId)
				end
			end

			Timer.Wait(function()
				local status = TTSConnectionTestStatus
				if TTSConnectionExpectedRequestId ~= requestId or
					not status or tostring(status.RequestId or "") ~= requestId or
					status.Result ~= "testing" then return end
				FinishLocal({
					Result = "error",
					Message = "The TTS connection check timed out."
				}, pendingFingerprint, requestId)
			end, 21000)
			return true
		end

		TTSConnectionTestStatusChanged = function()
			ttsConnectionTestRunning = TTSConnectionTestStatus and
				TTSConnectionTestStatus.Result == "testing" or false
			RefreshTTSConnectionTestControls()
		end
		RefreshTTSConnectionTestControls()
	end

	local function AddEmbeddingTestControls()
		local topSpacer = GUI.TextBlock(
			GUI.RectTransform(Vector2(1, 0.02), menuList.Content.RectTransform),
			"", nil, nil, GUI.Alignment.CenterLeft)
		topSpacer.CanBeFocused = false
		topSpacer.RectTransform.MinSize = Point(0, 12)
		topSpacer.RectTransform.MaxSize = Point(100000, 12)

		local buttonRow = GUI.LayoutGroup(
			GUI.RectTransform(Vector2(1, 0.052), menuList.Content.RectTransform),
			true,
			GUI.Anchor.CenterRight)
		buttonRow.RectTransform.MinSize = Point(0, 24)
		buttonRow.RectTransform.MaxSize = Point(100000, 24)
		buttonRow.Recalculate()
		embeddingTestButton = GUI.Button(
			GUI.RectTransform(Vector2(0.12, 1), buttonRow.RectTransform),
			"Test Embedding",
			GUI.Alignment.Center,
			"GUIButtonSmall")
		FitLLMTestButton(embeddingTestButton)
		buttonRow.Recalculate()
		SetTooltip(embeddingTestButton,
			"Checks whether the selected memory service is working. It does not add or change any crewmate memories. Apply connection or memory-size changes before testing.")

		embeddingTestStatusText = GUI.TextBlock(
			GUI.RectTransform(Vector2(1, 0.07), menuList.Content.RectTransform),
			"", nil, nil, GUI.Alignment.CenterRight)
		embeddingTestStatusText.CanBeFocused = false
		embeddingTestStatusText.Wrap = true
		embeddingTestDefaultTextColor = embeddingTestStatusText.TextColor

		local function FinishLocal(status, fingerprint, requestId)
			status = type(status) == "table" and status or {
				Result = "error",
				Message = "The embedding test returned no status."
			}
			status.Fingerprint = fingerprint
			status.RequestId = requestId
			SetEmbeddingTestStatus(status)
		end

		embeddingTestButton.OnClicked = function()
			local pendingFingerprint = GetEmbeddingTestFingerprint(TemporaryConfigCopy)
			local activeFingerprint = GetEmbeddingTestFingerprint(AI_NPC.Config)
			if pendingFingerprint ~= activeFingerprint then
				RefreshEmbeddingTestControls()
				return true
			end

			embeddingTestSequence = embeddingTestSequence + 1
			local requestId = tostring(embeddingTestSequence) .. "-" ..
				tostring(math.floor(Timer.GetTime() * 1000 + 0.5))
			EmbeddingTestExpectedRequestId = requestId
			embeddingTestRunning = true
			SetEmbeddingTestStatus({
				Fingerprint = pendingFingerprint,
				RequestId = requestId,
				Result = "testing",
				Message = ""
			})

			if Game.IsMultiplayer then
				if not Game.Client or not Game.Client.IsServerOwner then
					FinishLocal({
						Result = "error",
						Message = "Only the server owner can test the embedding provider."
					}, pendingFingerprint, requestId)
					return true
				end
				local sendOk, sendError = pcall(function()
					local request = Networking.Start(EMBEDDING_TEST_REQUEST)
					request.WriteString(pendingFingerprint)
					request.WriteString(requestId)
					Networking.Send(request)
				end)
				if not sendOk then
					FinishLocal({ Result = "error", Message = tostring(sendError) },
						pendingFingerprint, requestId)
					return true
				end
			else
				local memories = AI_NPC.Memories
				if not memories or type(memories.TestEmbeddingAsync) ~= "function" then
					FinishLocal({
						Result = "error",
						Message = "The local embedding tester is unavailable."
					}, pendingFingerprint, requestId)
					return true
				end
				local callbackEntered = false
				local ok, started = pcall(memories.TestEmbeddingAsync, function(status)
					callbackEntered = true
					FinishLocal(status, pendingFingerprint, requestId)
				end)
				if not ok then
					FinishLocal({ Result = "error", Message = tostring(started) },
						pendingFingerprint, requestId)
				elseif started == false and not callbackEntered then
					FinishLocal({
						Result = "error",
						Message = "The embedding test could not start."
					}, pendingFingerprint, requestId)
				end
			end

			Timer.Wait(function()
				local status = EmbeddingTestStatus
				if EmbeddingTestExpectedRequestId ~= requestId or
					not status or tostring(status.RequestId or "") ~= requestId or
					status.Result ~= "testing" then return end
				FinishLocal({
					Result = "error",
					Message = "Embedding test timed out after 10 seconds."
				}, pendingFingerprint, requestId)
			end, 10000)
			return true
		end

		EmbeddingTestStatusChanged = function()
			embeddingTestRunning = EmbeddingTestStatus and
				EmbeddingTestStatus.Result == "testing" or false
			RefreshEmbeddingTestControls()
		end
		RefreshEmbeddingTestControls()

		-- Keep the established memory toggles, embedding provider, dimensions,
		-- and connection test at the top. Management tools are appended only
		-- after the complete existing service block.
		if AI_NPC.MemoryManagementControls and
			type(AI_NPC.MemoryManagementControls.Build) == "function" then
			AI_NPC.MemoryManagementControls.Build(
				menuList.Content.RectTransform,
				AddSectionHeader,
				AddHintStrip,
				SetTooltip)
		end
	end

	local function AddBestiaryManagementControls()
		bestiaryStatusText = GUI.TextBlock(
			GUI.RectTransform(Vector2(1, 0.045), menuList.Content.RectTransform),
			"Loading bestiary status...",
			nil, nil, GUI.Alignment.CenterLeft
		)
		bestiaryStatusText.CanBeFocused = false
		bestiaryStatusText.TextColor = Color(169, 212, 187)
		SetTooltip(bestiaryStatusText, "Counts curated and discovered creature cards stored on this machine.")

		local buttonRow = GUI.LayoutGroup(GUI.RectTransform(Vector2(1, 0.058), menuList.Content.RectTransform), nil)
		buttonRow.isHorizontal = true
		buttonRow.AbsoluteSpacing = 6

		bestiaryOpenButton = GUI.Button(
			GUI.RectTransform(Vector2(0.5, 1), buttonRow.RectTransform),
			"Open Bestiary",
			GUI.Alignment.Center,
			"GUIButton"
		)
		SetTooltip(bestiaryOpenButton, "Opens the local field guide. Multiplayer discovery numbers come from the server; portraits, edits, and descriptions remain on this machine.")
		bestiaryOpenButton.OnClicked = function()
			local ok, error = OpenBestiary()
			if not ok and bestiaryStatusText then
				bestiaryStatusText.Text = "Could not open bestiary: " .. tostring(error)
			end
			return true
		end

		bestiaryRetryButton = GUI.Button(
			GUI.RectTransform(Vector2(0.5, 1), buttonRow.RectTransform),
			"Retry Failed Descriptions",
			GUI.Alignment.Center,
			"GUIButton"
		)
		SetTooltip(bestiaryRetryButton, "Retries failed local portrait generation for creatures still present, then queues failed or outdated descriptions through this machine's Chat LLM.")
		bestiaryRetryButton.OnClicked = function()
			if BestiaryService then pcall(function() BestiaryService.RetryFailedVisionJobs() end) end
			RequestBestiaryStatus()
			return true
		end

		BestiaryStatusChanged = function()
			RefreshBestiaryControls()
		end
		RefreshBestiaryControls()
		RequestBestiaryStatus()
	end

	local sectionPages = {}
	local sectionButtons = {}
	local firstSectionId = nil

	local function SelectSettingsSection(sectionId)
		if not sectionPages[sectionId] then sectionId = firstSectionId end
		if not sectionId or not sectionPages[sectionId] then return false end

		for existingId, page in pairs(sectionPages) do
			local selected = existingId == sectionId
			page.frame.Visible = selected
			if sectionButtons[existingId] then
				sectionButtons[existingId].Selected = selected
			end
		end

		selectedConfigSectionId = sectionId
		return true
	end

	local function BeginSettingsSection(
		sectionId, title, tooltip, pinToBottom, pinAboveBottom, customBuilder)
		if not firstSectionId then firstSectionId = sectionId end
		local navigationParent = sectionNavigationList.Content.RectTransform
		if pinToBottom then
			navigationParent = pinnedNavigationFrame.RectTransform
		elseif pinAboveBottom then
			navigationParent = helpNavigationFrame.RectTransform
		end
		local navigationSize = (pinToBottom or pinAboveBottom) and Vector2(1, 1) or Vector2(1, 0.085)

		local navigationButton = GUI.Button(
			GUI.RectTransform(navigationSize, navigationParent),
			title,
			GUI.Alignment.Center,
			"GUIButton"
		)
		navigationButton.RectTransform.MinSize = Point(0, 42)
		navigationButton.RectTransform.MaxSize = Point(100000, 42)
		navigationButton.ToolTip = tooltip or title
		navigationButton.TextBlock.Wrap = true
		pcall(function() navigationButton.TextBlock.SetTextPos() end)
		navigationButton.TextBlock.TextOffset = Vector2(0, -3)
		navigationButton.OnClicked = function()
			SelectSettingsSection(sectionId)
			return true
		end

		local pageFrame = GUI.Frame(
			GUI.RectTransform(Vector2(1, 1), sectionContentBackground.RectTransform), nil)
		pageFrame.CanBeFocused = false

		sectionButtons[sectionId] = navigationButton
		if customBuilder then
			local pageHost = GUI.Frame(
				GUI.RectTransform(Vector2(0.96, 0.96), pageFrame.RectTransform, GUI.Anchor.Center), nil)
			pageHost.CanBeFocused = false
			sectionPages[sectionId] = {
				frame = pageFrame,
				host = pageHost
			}
			local buildOk, buildError = pcall(customBuilder, pageHost.RectTransform)
			if not buildOk then
				local errorText = GUI.TextBlock(
					GUI.RectTransform(Vector2(0.96, 0.96), pageHost.RectTransform, GUI.Anchor.Center),
					"This settings page could not be built.\n\n" .. tostring(buildError),
					nil, nil, GUI.Alignment.TopLeft)
				errorText.CanBeFocused = false
				errorText.Wrap = true
				errorText.AutoScaleHorizontal = false
				errorText.AutoScaleVertical = false
				errorText.TextColor = Color(255, 150, 130)
			end
			return nil
		end

		local pageList = GUI.ListBox(
			GUI.RectTransform(Vector2(0.96, 0.96), pageFrame.RectTransform, GUI.Anchor.Center))
		pageList.ContentBackground.Color = Color(0, 0, 0, 0)
		sectionPages[sectionId] = {
			frame = pageFrame,
			list = pageList
		}
		SetSettingsContentList(pageList)
		AddSectionHeader(title, false, tooltip)
		return pageList
	end

	local sections = {
		{
			id = "general_chat",
			title = "General Chat",
			keys = {
				"EnableChat",
				"EnableAPI",
				"Language",
				"PromptInstructions",
				"CustomInstructions",
				"EnableUnpromptedChat",
				"ChanceForNPCSpeech",
				"UseForCharacterIssues",
				"UseCharacterProfiles",
				"ResponseChunkSize",
				"IncludeAppearanceInfo",
				"IncludeFullInventoryInfo",
				"FirstWordMatching",
				"ResolveAddressedCrewThroughLLM",
				"AddressClosestCrewWhenUnaddressed"
			},
			hintsBefore = {
				FirstWordMatching = "Crew addressing mode"
			}
		},
		{
			id = "chat_llm",
			title = "Chat LLM",
			providerPurpose = "chat",
			renderExtra = AddChatVisionTestControls
		},
		{
			id = "order_interpretation",
			title = "Order Interpretation",
			keys = {
				"EnableOrders",
				"OrderScannerItemsPerFrame",
				"OrderReportFlushWindowMs",
				"OrderInstructions",
				"GetIngredientsBeforeFabricating",
				"EnableStoreInventoryExpansion",
				"EnableOrderReportSpeech",
				"EnableNaturalSpeechInOrderReports"
			}
		},
		{
			id = "orders_llm",
			title = "Orders LLM",
			providerPurpose = "orders",
			renderExtra = AddOrdersLLMTestControls
		},
		{
			id = "speech_to_text",
			title = "Speech To Text",
			providerPurpose = "stt",
			keys = {
				"EnableSpeechToText",
				"LocalSpeechToTextBeamSize",
				"SpeechToTextMode",
				"SpeechToTextKey"
			},
			renderExtra = AddSTTTestControls
		},
		{
			id = "text_to_speech",
			title = "Text To Speech",
			providerPurpose = "tts",
			keys = {
				"EnableTextToSpeech",
				"TTSOutputGain",
				"EnableTTSIntensityModifiers",
				"EnableTextToSoundEffects"
			},
			renderExtra = AddTTSConnectionTestControls
		},
		{
			id = "vision_reactions",
			title = "Vision And Reactions",
			keys = {
				"EnableVision",
				"EnableReactions"
			}
		},
		{
			id = "bestiary",
			title = "Bestiary",
			keys = {
				"EnableBestiaryContext",
				"EnableAutomaticBestiaryExpansion",
				"EnableBestiaryVisionDescriptions",
				"EnableBestiaryTargetingAdvice",
				"BestiaryShortcutKey"
			},
			renderExtra = AddBestiaryManagementControls
		},
		{
			id = "memories",
			title = "Memories",
			providerPurpose = "embeddings",
			keys = {
				"EnableNPCMemories",
				"EnableMemoryReflections",
				"MemoryVectorDimensions"
			},
			renderExtra = AddEmbeddingTestControls
		},
		{
			id = "crew_conversations",
			title = "Crew Conversations",
			keys = {
				"EnableConversationSessionMemory",
				"EnableLegacyConversationHistory",
				"ConversationHistoryToUse",
				"EnableVanillaRandomConversations",
				"EnableAutonomousCrewConversations"
			},
			renderExtra = AddBanterTopicControls
		},
		{
			id = "customize_crewmates",
			title = "Customize Crewmates",
			tooltip = "Choose a crewmate to customize.",
			renderExtra = AddCrewRosterControls
		},
		{
			id = "help",
			title = "Help",
			tooltip = "Read guides explaining how to set up and use the mod.",
			pinAboveBottom = true,
			renderPage = MarkdownHelp.Build
		},
		{
			id = "debugging",
			title = "Debugging",
			pinToBottom = true,
			keys = {
				"DebugChat",
				"DebugTTS",
				"DebugSTT",
				"DebugVision",
				"DebugBestiary",
				"DebugOrders",
				"DebugCombatOrders",
				"DebugHelmNavigationOverlay",
				"DebugTerrainRouteGenerationThrottle",
				"DebugFlipXPathFinderCacheInvalidationPatch",
				"DebugPathNodeLiveWaypointPositionPatch",
				"DebugMemories"
			}
		}
	}

	for _, section in ipairs(sections) do
		BeginSettingsSection(
			section.id, section.title, section.tooltip, section.pinToBottom,
			section.pinAboveBottom, section.renderPage)
		if not section.renderPage then
			for _, configSetting in ipairs(section.keys or {}) do
				if section.hintsBefore and section.hintsBefore[configSetting] then
					AddHintStrip(section.hintsBefore[configSetting])
				end
				RenderConfigSetting(configSetting)
			end
			if section.providerPurpose then RenderProviderSection(section.providerPurpose) end
			if section.renderExtra then section.renderExtra() end
		end
	end

	local otherKeys = {}
	for configSetting, _ in pairs(TemporaryConfigCopy) do
		if not renderedKeys[configSetting] and not SKIP_KEYS[configSetting] and
			ConfigHasSetting(configSetting) then
			table.insert(otherKeys, configSetting)
		end
	end
	table.sort(otherKeys, function(a, b) return FormatConfigLabel(a) < FormatConfigLabel(b) end)
	if #otherKeys > 0 then
		BeginSettingsSection("other", "Other")
		for _, configSetting in ipairs(otherKeys) do
			RenderConfigSetting(configSetting)
		end
	end
	SelectSettingsSection(selectedConfigSectionId)

	-- Reset to default button.
	local button = GUI.Button(GUI.RectTransform(Vector2(0.34, 1),  buttonRow.RectTransform), "Reset to Defaults", GUI.Alignment.Center, "GUIButton")
	button.OnClicked = function ()
		-- Reset only the editor state. The active config, config file, and multiplayer
		-- server are changed exclusively by the Apply button. Credentials and custom
		-- OpenAI-compatible Chat/Orders/Embeddings profiles are intentionally retained.
		TemporaryConfigCopy = BuildDefaultConfigPreservingCredentials(
			TemporaryConfigCopy, AI_NPC.DefaultConfig)
		RecreateConfigMenu()
		return true
	end
	button.TextColor = Color(255, 100, 100)
	button.HoverTextColor = Color(255, 150, 150)
	button.SelectedTextColor = Color(200, 0, 0)
	button.Color = Color(255, 100, 100)
	button.HoverColor = Color(255, 150, 150)
	button.PressedColor = Color(200, 50, 50)

	-- Apply Button.
	local applyButton = GUI.Button(GUI.RectTransform(Vector2(0.33, 1), buttonRow.RectTransform), "Apply", GUI.Alignment.Center, "GUIButton")
	applyButton.OnClicked = function ()
		local previousConfig = AI_NPC.Config
		for _, section in pairs(builtProviderSections) do
			if section and section.CaptureCurrentProfile then section.CaptureCurrentProfile() end
		end
		if AI_NPC.Globals.NormalizeCrewAddressingConfig then
			AI_NPC.Globals.NormalizeCrewAddressingConfig(TemporaryConfigCopy)
		end
		if Game.IsMultiplayer and Game.Client.IsServerOwner then
			CaptureLocalClientConfig(TemporaryConfigCopy)
			AI_NPC.Config = DeepCopyTable(TemporaryConfigCopy)
			File.Write(AI_NPC.ConfigPath, json.serialize(AI_NPC.Config))

			-- Send an updated config string to the server.
			local message = Networking.Start("loadConfigFromClient")
			message.WriteString(json.serialize(
				BuildServerConfig(TemporaryConfigCopy)))
			Networking.Send(message)

			message = Networking.Start("clientOpenedOptionsScreen")
			Networking.Send(message)
		else
			File.Write(AI_NPC.ConfigPath, json.serialize(TemporaryConfigCopy))
			AI_NPC.Config = DeepCopyTable(TemporaryConfigCopy)
			CaptureLocalClientConfig(AI_NPC.Config)
			NotifyConversationSessionSettingChanged(previousConfig, AI_NPC.Config)
		end
		-- Re-evaluate every test button against the newly applied active settings.
		RefreshVisionTestControls()
		RefreshOrdersTestControls()
		RefreshSTTTestControls()
		RefreshTTSConnectionTestControls()
		RefreshEmbeddingTestControls()
		RefreshCrewConversationTestControls()
		if AI_NPC.MemoryManagementControls and
			type(AI_NPC.MemoryManagementControls.Refresh) == "function" then
			AI_NPC.MemoryManagementControls.Refresh()
		end
		pcall(function()
			if AI_NPC.Bestiary and AI_NPC.Bestiary.RefreshDebugLogging then
				AI_NPC.Bestiary.RefreshDebugLogging()
			end
		end)

		-- Reconcile health loops after provider/profile changes without duplicating timers.
		AI_Providers.Player2:RefreshHealthPings()
	end

	-- Close Button.
	local closeButton = GUI.Button(GUI.RectTransform(Vector2(0.33, 1), buttonRow.RectTransform), "Close", GUI.Alignment.Center, "GUIButton")
	closeButton.OnClicked = function ()
		menu.Visible = not menu.Visible
	end
end

-- Show button to open menu
Hook.Patch("Barotrauma.GUI", "TogglePauseMenu", {}, function ()
    --if not Game.IsMultiplayer or (Game.IsMultiplayer and Game.Client.IsServerOwner) then
        if GUI.GUI.PauseMenuOpen then
            local pauseMenu = GUI.GUI.PauseMenu
            local buttonContainer = GetChildren(GetChildren(pauseMenu)[2])[1]

            -- Check if the button already exists in the container (by text, for example)
            local exists = false
            for child in buttonContainer.Children do
                if child.Text == "AI NPCs Options" then
                    exists = true
                    break
                end
            end

            if not exists then
                local button = GUI.Button(GUI.RectTransform(Vector2(1, 0.1), buttonContainer.RectTransform), 'AI NPCs Options', GUI.Alignment.Center, "GUIButton")

                button.OnClicked = function ()
                    if Game.IsMultiplayer and Game.Client.IsServerOwner then
						CaptureLocalClientConfig(AI_NPC.Config)
                        local message = Networking.Start("clientOpenedOptionsScreen")
                        Networking.Send(message)
                    else
						TemporaryConfigCopy = DeepCopyTable(AI_NPC.Config)
						RecreateConfigMenu()
                    end
                end
            end
        end
    --end
end, Hook.HookMethodType.After)

Hook.Patch("Barotrauma.Character", "ControlLocalPlayer", function()
	local keyId = tostring(AI_NPC.Config.BestiaryShortcutKey or "None")
	if keyId == "None" or not Keys[keyId] then return end
	if not GameMain.WindowActive or GUI.Screen.Selected ~= GameMain.GameScreen then return end
	if GUI.KeyboardDispatcher.Subscriber ~= nil then return end

	local modifier = tostring(AI_NPC.Config.BestiaryShortcutModifier or "None")
	if modifier == "Ctrl" then
		if not PlayerInput.KeyDown(Keys.LeftControl) and not PlayerInput.KeyDown(Keys.RightControl) then return end
	elseif modifier == "Shift" then
		if not PlayerInput.KeyDown(Keys.LeftShift) and not PlayerInput.KeyDown(Keys.RightShift) then return end
	elseif modifier == "Alt" then
		if not PlayerInput.KeyDown(Keys.LeftAlt) and not PlayerInput.KeyDown(Keys.RightAlt) then return end
	elseif modifier ~= "None" then
		return
	end
	if not PlayerInput.KeyHit(Keys[keyId]) then return end

	if BestiaryScreen and BestiaryScreen.IsOpen then
		BestiaryScreen.Close()
		return
	end

	local ok, error = OpenBestiary()
	if not ok then
		print("[AI_NPC Bestiary/FAIL] shortcut could not open bestiary: " .. tostring(error))
	end
end, Hook.HookMethodType.After)

if Game.IsMultiplayer then
	-- After receiving configuration from server, launch the Options screen.
	Networking.Receive("receiveConfigFromServer", function (message)
		local config = message.ReadString()
		local success, info = pcall(json.parse, config)
		if not success then return end

		if AI_NPC.Globals.NormalizeCrewAddressingConfig then
			AI_NPC.Globals.NormalizeCrewAddressingConfig(info)
		end
		ApplyLocalClientConfig(info)
		TemporaryConfigCopy = info
		File.Write(AI_NPC.ConfigPath, json.serialize(TemporaryConfigCopy))
		AI_NPC.Config = DeepCopyTable(TemporaryConfigCopy)
		pcall(function()
			if AI_NPC.Bestiary and AI_NPC.Bestiary.RefreshDebugLogging then
				AI_NPC.Bestiary.RefreshDebugLogging()
			end
		end)
		AI_Providers.Player2:RefreshHealthPings()

		RecreateConfigMenu()
	end)
end
