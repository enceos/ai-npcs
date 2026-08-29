--[[
	Memories - System for storing and retrieving memories using embeddings from an API.
--]]

AI_NPC.Memories = AI_NPC.Memories or {}

-- Lets this run if on the server-side, if it's multiplayer, doesn't let it run on the client, and if it's singleplayer, lets it run on the client.
if CLIENT and Game.IsMultiplayer then return end

local Utils = AI_NPC.Utils
local SaveData = AI_NPC.SaveData
local AI_Providers = AI_NPC.AI_Providers

-- More verbose console output for memory debug mode.
local function PrintMemoryDebugInfo(msg)
	if AI_NPC.Config.DebugMemories then
		print("[Memory] " .. msg)
	end
end

local MemoryService = nil
do
	local ok = pcall(function()
		LuaUserData.RegisterType("AI_NPCs.Shared.Memory.AIMemoryService")
		MemoryService = LuaUserData.CreateStatic("AI_NPCs.Shared.Memory.AIMemoryService", true)
	end)
	if not ok then MemoryService = nil end
end

local MemoryTelemetryService = nil
do
	local ok = pcall(function()
		LuaUserData.RegisterType("AI_NPCs.Shared.Memory.MemoryTelemetryService")
		MemoryTelemetryService = LuaUserData.CreateStatic(
			"AI_NPCs.Shared.Memory.MemoryTelemetryService", true)
	end)
	if not ok then MemoryTelemetryService = nil end
end

local CPRSettingsService = nil
do
	local ok = pcall(function()
		LuaUserData.RegisterType("Barotrauma.CPRSettings")
		CPRSettingsService = LuaUserData.CreateStatic("Barotrauma.CPRSettings", true)
	end)
	if not ok then CPRSettingsService = nil end
end

local EnemyAIControllerService = nil
do
	local ok = pcall(function()
		LuaUserData.RegisterType("Barotrauma.EnemyAIController")
		EnemyAIControllerService = LuaUserData.CreateStatic(
			"Barotrauma.EnemyAIController", true)
	end)
	if not ok then EnemyAIControllerService = nil end
end

local HealingCooldownService = nil
do
	local ok = pcall(function()
		LuaUserData.RegisterType("Barotrauma.HealingCooldown")
		HealingCooldownService = LuaUserData.CreateStatic("Barotrauma.HealingCooldown", true)
	end)
	if not ok then HealingCooldownService = nil end
end

local embeddingPumpBusy = false
local embeddingTestBusy = false
local recoveredInterruptedJobs = false
local activeOrders = {}
local orderReportContextStacks = {}
local combatDeathOrdinals = {}
local handledCombatDeathKeys = {}
local cprRelationshipSessions = {}
local pendingCPRPumps = {}
local temporaryCleanupDirectory = ""
local campaignDecisionObserved = false
local episodeStarted = false
local episodeAwaitingSave = false
local reflectionQueue = {}
local reflectionQueuedKeys = {}
local reflectionQueueRoundId = ""
local reflectionPumpBusy = false
local reflectionTransportToken = 0
local reflectionMemoryStore = ""
local reflectionQueueStats = nil
local pendingReflectionRoundId = ""
local pendingReflectionVoiceContexts = {}
local ReflectionRequestTimeoutMs = 185000
local MaxReflectionJobsPerRound = 8
local ReflectionQueueLifetimeMs = ReflectionRequestTimeoutMs * 3
local PumpReflectionQueue

local function MemoryReflectionsEnabled()
	return AI_NPC.Config.EnableAPI == true
		and AI_NPC.Config.EnableNPCMemories == true
		and AI_NPC.Config.EnableMemoryReflections == true
end

local function ResetReflectionTransport()
	reflectionTransportToken = reflectionTransportToken + 1
	reflectionQueue = {}
	reflectionQueuedKeys = {}
	reflectionQueueRoundId = ""
	reflectionPumpBusy = false
	reflectionQueueStats = nil
	pendingReflectionRoundId = ""
	pendingReflectionVoiceContexts = {}
end

local function CurrentCampaignStep()
	return Game.GameSession and Game.GameSession.Campaign and Game.GameSession.Campaign.TotalPassedLevels or 0
end

local function CurrentRoundId()
	local levelSeed = "no-level"
	pcall(function()
		if Game.GameSession and Game.GameSession.Level and Game.GameSession.Level.Seed then
			levelSeed = tostring(Game.GameSession.Level.Seed)
		end
	end)
	return tostring(CurrentCampaignStep()) .. ":" .. levelSeed
end

local function SafeMemoryText(reader)
	local ok, value = pcall(reader)
	if not ok or value == nil then return "" end
	local text = tostring(value)
	return text ~= "nil" and text or ""
end

local function BuildMissionIds()
	local missionIds = {}
	local seen = {}
	pcall(function()
		if not (Game.GameSession and Game.GameSession.Missions) then return end
		for mission in Game.GameSession.Missions do
			if not mission.Completed and not mission.Failed then
				local missionId = SafeMemoryText(function()
					return mission.Prefab and mission.Prefab.Identifier and mission.Prefab.Identifier.Value
				end)
				if missionId == "" then
					missionId = SafeMemoryText(function()
						return mission.Prefab and mission.Prefab.Identifier
					end)
				end
				if missionId == "" then
					missionId = SafeMemoryText(function()
						return mission.Prefab and mission.Prefab.Name and mission.Prefab.Name.Value
					end)
				end
				if missionId == "" then
					missionId = SafeMemoryText(function()
						return mission.Prefab and mission.Prefab.Name
					end)
				end
				local key = string.lower(missionId)
				if missionId ~= "" and not seen[key] then
					seen[key] = true
					table.insert(missionIds, missionId)
				end
			end
		end
	end)
	table.sort(missionIds, function(left, right)
		return string.lower(left) < string.lower(right)
	end)
	return missionIds
end

local function BuildLocationSnapshot(character)
	local hull = nil
	local submarine = nil
	pcall(function() hull = character and character.CurrentHull or nil end)
	if hull then
		pcall(function() submarine = hull.Submarine end)
		if not submarine then
			pcall(function() submarine = character and character.Submarine or nil end)
		end
	end

	local submarineName = SafeMemoryText(function()
		return submarine and submarine.Info and submarine.Info.Name
	end)
	if submarineName == "" then
		submarineName = SafeMemoryText(function() return submarine and submarine.Name end)
	end

	local hullName = SafeMemoryText(function()
		return hull and hull.DisplayName and hull.DisplayName.Value
	end)
	if hullName == "" then
		hullName = SafeMemoryText(function() return hull and hull.DisplayName end)
	end
	if hullName == "" then
		hullName = SafeMemoryText(function() return hull and hull.RoomName and hull.RoomName.Value end)
	end
	if hullName == "" then
		hullName = SafeMemoryText(function() return hull and hull.RoomName end)
	end

	local biome = nil
	pcall(function()
		biome = Game.GameSession and Game.GameSession.LevelData and Game.GameSession.LevelData.Biome or nil
	end)
	local biomeId = SafeMemoryText(function()
		return biome and biome.Identifier and biome.Identifier.Value
	end)
	if biomeId == "" then
		biomeId = SafeMemoryText(function() return biome and biome.Identifier end)
	end
	if biomeId == "" then
		biomeId = SafeMemoryText(function() return biome and biome.DisplayName and biome.DisplayName.Value end)
	end
	if biomeId == "" then
		biomeId = SafeMemoryText(function() return biome and biome.DisplayName end)
	end

	local location = {
		SubmarineId = SafeMemoryText(function() return submarine and submarine.ID or "" end),
		SubmarineName = submarineName,
		HullName = hullName,
		BiomeId = biomeId,
		LevelSeed = SafeMemoryText(function()
			return Game.GameSession and Game.GameSession.Level and Game.GameSession.Level.Seed or ""
		end)
	}
	local missionIds = BuildMissionIds()
	if #missionIds > 0 then
		location.MissionIds = missionIds
	end
	return location
end

local function BuildEvidence(character, epistemicStatus, perception, outcomeCode, subjectIds, targetIds, sourceEventIds)
	local location = BuildLocationSnapshot(character)
	local evidence = {
		EpistemicStatus = epistemicStatus or "unspecified",
		Perception = perception or "unspecified",
		OutcomeCode = outcomeCode or "none",
		Location = location
	}
	if sourceEventIds and #sourceEventIds > 0 then
		evidence.SourceEventIds = sourceEventIds
	end
	if subjectIds and #subjectIds > 0 then
		evidence.SubjectIds = subjectIds
	end
	if targetIds and #targetIds > 0 then
		evidence.TargetIds = targetIds
	end
	return evidence
end

local function CharacterIdentity(character)
	if not character or not character.Info then return nil end
	local id = nil
	pcall(function() id = tostring(character.Info.GetIdentifierUsingOriginalName()) end)
	if not id or id == "" then id = tostring(character.ID or character.Name or "") end
	if id == "" then return nil end
	local name = tostring(character.Name or "")
	if name == "" then name = tostring(character.Info.OriginalName or id) end
	return {
		id = id,
		name = name,
		directory = SaveData.GetCharacterSaveDirectory(character) or ""
	}
end

local function ParseConversationHistoryLine(line)
	local speaker, message = tostring(line or ""):match('^(.-):%s*"(.*)"%s*$')
	if not speaker or not message then return nil, nil end
	speaker = speaker:gsub("^%s+", ""):gsub("%s+$", "")
	message = message:gsub("^%s+", ""):gsub("%s+$", "")
	if speaker == "" or message == "" then return nil, nil end
	return speaker, message
end

local BuildStructuredRecentDialogueExchanges

local function BuildRecentDialogueExchanges(character, source, conversationContext)
	local exchanges, structuredOccurrences = {}, {}
	local function NormalizeExchange(exchange)
		if type(exchange) ~= "table" then return end
		local speakerId = tostring(exchange.SpeakerId or exchange.speakerId or "")
		local speakerName = tostring(exchange.SpeakerName or exchange.speakerName or "")
		local playerClaim = tostring(exchange.PlayerClaim or exchange.playerClaim or "")
		local characterReply = tostring(exchange.CharacterReply or exchange.characterReply or "")
		if playerClaim == "" or characterReply == "" then return end
		return {
			SpeakerId = speakerId,
			SpeakerName = speakerName,
			PlayerClaim = playerClaim,
			CharacterReply = characterReply,
			OccurrenceToken = tostring(exchange.OccurrenceToken or exchange.occurrenceToken or ""),
			SessionId = tostring(exchange.SessionId or exchange.sessionId or "")
		}
	end
	local function TextKey(exchange)
		return string.lower(exchange.SpeakerName .. "\31" ..
			exchange.PlayerClaim .. "\31" .. exchange.CharacterReply):gsub("%s+", " ")
	end

	if AI_NPC.Config.EnableConversationSessionMemory == true then
		local structured = type(conversationContext) == "table" and
			conversationContext.recentDialogueExchanges or nil
		if type(structured) ~= "table" and BuildStructuredRecentDialogueExchanges then
			structured = BuildStructuredRecentDialogueExchanges(character, source)
		end
		for _, exchange in ipairs(type(structured) == "table" and structured or {}) do
			local normalized = NormalizeExchange(exchange)
			if normalized then
				exchanges[#exchanges + 1] = normalized
				local key = TextKey(normalized)
				structuredOccurrences[key] = (structuredOccurrences[key] or 0) + 1
			end
		end
	end

	if AI_NPC.Config.EnableLegacyConversationHistory ~= true then
		return #exchanges > 0 and exchanges or nil
	end
	local conversations = AI_NPC.Conversations
	local lineCount = math.max(0, math.floor(tonumber(AI_NPC.Config.ConversationHistoryToUse) or 0))
	if lineCount <= 0 or not conversations or not conversations.ReadConversationHistory then
		return #exchanges > 0 and exchanges or nil
	end

	local ok, history = pcall(function()
		return conversations.ReadConversationHistory(character, lineCount)
	end)
	if not ok or type(history) ~= "table" then
		return #exchanges > 0 and exchanges or nil
	end

	local overlapRemaining = {}
	for key, count in pairs(structuredOccurrences) do overlapRemaining[key] = count end
	for index = 1, #history - 1 do
		local speakerName, playerClaim = ParseConversationHistoryLine(history[index])
		local replySpeaker, characterReply = ParseConversationHistoryLine(history[index + 1])
		if speakerName and replySpeaker and string.lower(speakerName) ~= "you" and string.lower(replySpeaker) == "you" then
			local normalized = NormalizeExchange({
				SpeakerName = speakerName,
				PlayerClaim = playerClaim,
				CharacterReply = characterReply
			})
			if normalized then
				local key = TextKey(normalized)
				if (overlapRemaining[key] or 0) > 0 then
					overlapRemaining[key] = overlapRemaining[key] - 1
				else
					exchanges[#exchanges + 1] = normalized
				end
			end
			if #exchanges >= 16 then break end
		end
	end
	return #exchanges > 0 and exchanges or nil
end

local DefaultChatContextTokens = 4096
local MinimumChatContextTokens = 1024
local MaximumChatContextTokens = 2000000
local MinimumConversationPromptCharacters = 512
local MaximumConversationPromptCharacters = 4200
local MinimumMemoryPromptCharacters = 1024
local MaximumMemoryPromptCharacters = 4000

local function ClampNumber(value, minimum, maximum)
	return math.max(minimum, math.min(maximum, tonumber(value) or minimum))
end

local function ConfiguredChatModel()
	local providerId = ""
	if AI_Providers and type(AI_Providers.GetConfiguredProviderId) == "function" then
		local ok, value = pcall(AI_Providers.GetConfiguredProviderId, "chat", AI_NPC.Config)
		if ok then providerId = tostring(value or "") end
	end
	local model = providerId == "ChatGPTSubscription" and
		AI_NPC.Config.ChatGPTSubscriptionChatModel or AI_NPC.Config.Model
	if (model == nil or tostring(model) == "") and AI_Providers and
		type(AI_Providers.GetProviderProfile) == "function" and providerId ~= ""
	then
		local ok, profile = pcall(
			AI_Providers.GetProviderProfile, "chat", providerId, AI_NPC.Config, false)
		if ok and type(profile) == "table" then model = profile.model end
	end
	return providerId, tostring(model or ""):match("^%s*(.-)%s*$") or ""
end

local function ModelContextTokens(model)
	if type(model) ~= "table" then return nil end
	local fields = {
		"context_length", "contextLength", "context_window", "contextWindow",
		"max_context_length", "maxContextLength", "max_context_tokens", "maxContextTokens",
		"input_token_limit", "inputTokenLimit", "max_input_tokens", "maxInputTokens"
	}
	for _, field in ipairs(fields) do
		local value = tonumber(model[field])
		if value and value >= MinimumChatContextTokens then
			return math.floor(ClampNumber(value, MinimumChatContextTokens, MaximumChatContextTokens))
		end
	end
	for _, field in ipairs({ "top_provider", "topProvider", "limits", "capabilities" }) do
		local value = ModelContextTokens(model[field])
		if value then return value end
	end
	return nil
end

local function FindModelContextTokens(models, configuredModel)
	if type(models) ~= "table" then return nil end
	if type(models.data) == "table" then models = models.data end
	local wanted = string.lower(tostring(configuredModel or ""))
	local defaultContext = nil
	for _, model in pairs(models) do
		if type(model) == "table" then
			local id = tostring(model.id or model.Id or model.slug or model.name or model.model or "")
			local contextTokens = ModelContextTokens(model)
			if contextTokens and wanted ~= "" and string.lower(id) == wanted then
				return contextTokens
			end
			if contextTokens and wanted == "" and
				(model.isDefault == true or model.is_default == true or model.default == true)
			then
				defaultContext = contextTokens
			end
		end
	end
	return defaultContext
end

local function ResolveChatContextTokens()
	local providerId, configuredModel = ConfiguredChatModel()
	local globals = AI_NPC.Globals
	local cached = globals and globals.CachedModels or nil
	local contextTokens = FindModelContextTokens(cached, configuredModel)
	if contextTokens then return contextTokens, "cached_model_metadata", providerId, configuredModel end

	if providerId == "ChatGPTSubscription" and AI_Providers and
		AI_Providers.ChatGPTSubscription and
		type(AI_Providers.ChatGPTSubscription.GetModelsJson) == "function"
	then
		local ok, raw = pcall(AI_Providers.ChatGPTSubscription.GetModelsJson)
		if ok and raw and tostring(raw) ~= "" then
			local parsed, packet = pcall(json.parse, tostring(raw))
			if parsed then contextTokens = FindModelContextTokens(packet, configuredModel) end
		end
		if contextTokens then
			return contextTokens, "subscription_model_metadata", providerId, configuredModel
		end
	end
	return DefaultChatContextTokens, "conservative_fallback", providerId, configuredModel
end

local function BuildConversationPromptBudgets()
	local contextTokens, source, providerId, model = ResolveChatContextTokens()
	-- Hold back at least ten percent (and never less than 512 tokens) for the
	-- persona/system prompt, current turn, and generated answer. Conversation
	-- history receives ten percent of what remains; retrieved memories receive
	-- twenty-five percent. Four characters per token is only an estimate, so the
	-- hard C# caps remain the final guardrail.
	local usableTokens = math.max(512,
		contextTokens - math.max(512, math.floor(contextTokens * 0.10)))
	return {
		ContextWindowTokens = contextTokens,
		ConversationPromptCharacters = math.floor(ClampNumber(
			usableTokens * 0.10 * 4,
			MinimumConversationPromptCharacters,
			MaximumConversationPromptCharacters)),
		MemoryPromptCharacters = math.floor(ClampNumber(
			usableTokens * 0.25 * 4,
			MinimumMemoryPromptCharacters,
			MaximumMemoryPromptCharacters)),
		Source = source,
		ProviderId = providerId,
		Model = model
	}
end

function AI_NPC.Memories.GetConversationPromptBudgets()
	return BuildConversationPromptBudgets()
end

local function BuildRetrievalContext(character, source, conversationContext)
	local location = BuildLocationSnapshot(character)
	local speaker = CharacterIdentity(source)
	local budgets = BuildConversationPromptBudgets()
	return {
		SpeakerId = speaker and speaker.id or "",
		SpeakerName = speaker and speaker.name or "",
		SubmarineId = location.SubmarineId,
		SubmarineName = location.SubmarineName,
		HullName = location.HullName,
		BiomeId = location.BiomeId,
		LevelSeed = location.LevelSeed,
		MissionIds = location.MissionIds,
		MemoryPromptBudgetCharacters = budgets.MemoryPromptCharacters,
		ChatContextWindowTokens = budgets.ContextWindowTokens,
		PromptBudgetSource = budgets.Source,
		RecentDialogueExchanges = BuildRecentDialogueExchanges(character, source, conversationContext)
	}
end

local function RegisterCharacter(character)
	local identity = CharacterIdentity(character)
	if not identity or not MemoryService then return nil end
	local ok, registered = pcall(function()
		return MemoryService.RegisterOwner(identity.id, identity.name, identity.directory)
	end)
	return ok and registered ~= false and identity or nil
end

local function BuildReflectionVoiceContext(character)
	if not character or not character.Info then return nil end
	if not character.IsHuman or not character.IsBot or not character.IsOnPlayerTeam or character.IsDead then return nil end

	local owner = RegisterCharacter(character)
	if not owner then return nil end
	local role = SafeMemoryText(function()
		local resolvedRole = Utils.GetRole(character)
		return resolvedRole
	end)
	local personality = SafeMemoryText(function()
		return character.Info.PersonalityTrait
			and character.Info.PersonalityTrait.DisplayName
			and character.Info.PersonalityTrait.DisplayName.Value
	end)
	local profileDescription = ""
	local profileStyle = ""
	pcall(function()
		local profile = AI_NPC.Profiles
			and AI_NPC.Profiles.GetCharacterProfile
			and AI_NPC.Profiles.GetCharacterProfile(character)
		if profile then
			profileDescription = tostring(profile.Description or "")
			profileStyle = tostring(profile.Style or "")
		end
	end)
	local language = SafeMemoryText(function()
		return GameSettings.CurrentConfig.Language
	end)

	return {
		OwnerId = owner.id,
		OwnerName = owner.name,
		Role = role,
		Personality = personality,
		Profile = profileDescription,
		Style = profileStyle,
		Language = language
	}
end

local function CaptureReflectionVoiceContexts()
	if not MemoryReflectionsEnabled() then return {} end
	local contexts = {}
	for character in Character.CharacterList do
		local context = BuildReflectionVoiceContext(character)
		if context then table.insert(contexts, context) end
	end
	return contexts
end

local function ConfigureMemoryService()
	if not MemoryService or not SaveData.CurrentSaveDirectory or SaveData.CurrentSaveDirectory == "" then return false end
	local currentStore = tostring(SaveData.CurrentSaveDirectory)
	if reflectionMemoryStore ~= currentStore then
		ResetReflectionTransport()
		reflectionMemoryStore = currentStore
	end
	local ok, result = pcall(function()
		return MemoryService.Configure(
			SaveData.CurrentSaveDirectory,
			tostring(AI_NPC.Config.MemoryEmbeddingModel or ""),
			tonumber(AI_NPC.Config.MemoryVectorDimensions) or 0,
			AI_NPC.Config.DebugMemories == true)
	end)
	if not ok then
		Utils.PrintErrorText("MemoryV2 configuration failed: " .. tostring(result))
		return false
	end
	if result ~= false and not recoveredInterruptedJobs then
		recoveredInterruptedJobs = true
		pcall(function() MemoryService.RecoverInterruptedEmbeddingJobs() end)
	end
	return result ~= false
end

BuildStructuredRecentDialogueExchanges = function(character, source)
	if AI_NPC.Config.EnableConversationSessionMemory ~= true or not source or
		not ConfigureMemoryService()
	then
		return nil
	end
	local owner = RegisterCharacter(character)
	local speaker = CharacterIdentity(source)
	if not owner or not speaker then return nil end
	local ok, raw = pcall(function()
		return MemoryService.GetRecentConversationDialogueExchangesJson(
			owner.id, owner.name, speaker.id, speaker.name, 16)
	end)
	if not ok or not raw then return nil end
	local parsed, exchanges = pcall(json.parse, tostring(raw))
	return parsed and type(exchanges) == "table" and exchanges or nil
end

function AI_NPC.Memories.BeginConversationExchange(character, source, text)
	if AI_NPC.Config.EnableConversationSessionMemory ~= true or not source or
		not ConfigureMemoryService()
	then
		return nil
	end
	local owner = RegisterCharacter(character)
	local speaker = CharacterIdentity(source)
	if not owner or not speaker then return nil end
	local kind = source.IsBot == true and "npc_exchange" or "direct"
	local budgets = BuildConversationPromptBudgets()
	local ok, raw = pcall(function()
		return MemoryService.BeginDirectConversationExchangeJson(
			owner.id, owner.name, speaker.id, speaker.name, tostring(text or ""),
			CurrentCampaignStep(), CurrentRoundId(), kind,
			budgets.ConversationPromptCharacters)
	end)
	-- Retain compatibility with an older C# assembly during a partial hot reload.
	if not ok then
		ok, raw = pcall(function()
			return MemoryService.BeginDirectConversationExchangeJson(
				owner.id, owner.name, speaker.id, speaker.name, tostring(text or ""),
				CurrentCampaignStep(), CurrentRoundId(), kind)
		end)
	end
	if not ok or not raw then return nil end
	local parsed, context = pcall(json.parse, tostring(raw))
	if not parsed or type(context) ~= "table" or context.available ~= true then return nil end
	context.turns = type(context.turns) == "table" and context.turns or {}
	context.recentDialogueExchanges = type(context.recentDialogueExchanges) == "table" and
		context.recentDialogueExchanges or {}
	return context
end

function AI_NPC.Memories.CompleteConversationExchange(context, replyText, sourceEventIds)
	if type(context) ~= "table" or not MemoryService then return false end
	local ok, result = pcall(function()
		return MemoryService.CompleteDirectConversationExchangeJson(
			tostring(context.sessionId or ""), tostring(context.exchangeToken or ""),
			tostring(replyText or ""),
			json.serialize(type(sourceEventIds) == "table" and sourceEventIds or {}))
	end)
	return ok and result == true
end

function AI_NPC.Memories.AbandonConversationExchange(context, reason)
	if type(context) ~= "table" or not MemoryService then return false end
	local ok, result = pcall(function()
		return MemoryService.AbandonDirectConversationExchange(
			tostring(context.sessionId or ""), tostring(context.exchangeToken or ""),
			tostring(reason or "request_abandoned"))
	end)
	return ok and result == true
end

function AI_NPC.Memories.IsConversationExchangeCurrent(context)
	if type(context) ~= "table" or not MemoryService or
		AI_NPC.Config.EnableConversationSessionMemory ~= true
	then
		return false
	end
	local ok, result = pcall(function()
		return MemoryService.IsDirectConversationExchangeCurrent(
			tostring(context.sessionId or ""), tostring(context.exchangeToken or ""))
	end)
	return ok and result == true
end

function AI_NPC.Memories.CloseDirectConversation(character, source, reason)
	if not MemoryService or not ConfigureMemoryService() then return 0 end
	local owner = CharacterIdentity(character)
	local speaker = CharacterIdentity(source)
	if not owner then return 0 end
	local ok, result = pcall(function()
		return MemoryService.CloseDirectConversationSessions(
			owner.id, speaker and speaker.id or "", tostring(reason or "interrupted"))
	end)
	return ok and tonumber(result) or 0
end

function AI_NPC.Memories.OnConversationSessionMemorySettingChanged(enabled)
	if enabled == true or not MemoryService or not ConfigureMemoryService() then return false end
	local ok, result = pcall(function()
		return MemoryService.CloseAllConversationSessions("feature_disabled")
	end)
	return ok and (tonumber(result) or 0) >= 0
end

function AI_NPC.Memories.BeginAutonomousConversationSession(externalSessionId, characters, metadata)
	if AI_NPC.Config.EnableConversationSessionMemory ~= true or type(characters) ~= "table" or
		not ConfigureMemoryService()
	then
		return nil
	end
	local participants, seen = {}, {}
	for _, character in ipairs(characters) do
		local identity = RegisterCharacter(character)
		if identity and not seen[identity.id] then
			seen[identity.id] = true
			participants[#participants + 1] = {
				id = identity.id,
				name = identity.name,
				actorKind = "bot"
			}
		end
	end
	if #participants < 2 then return nil end
	local ok, raw = pcall(function()
		return MemoryService.BeginAutonomousConversationSessionJson(
			tostring(externalSessionId or ""), json.serialize(participants),
			CurrentCampaignStep(), CurrentRoundId(), json.serialize(type(metadata) == "table" and metadata or {}))
	end)
	if not ok or not raw then return nil end
	local parsed, packet = pcall(json.parse, tostring(raw))
	if not parsed or type(packet) ~= "table" or packet.available ~= true then return nil end
	return tostring(packet.sessionId or "") ~= "" and tostring(packet.sessionId) or nil
end

function AI_NPC.Memories.RecordConversationSessionUtterance(sessionId, payload)
	if AI_NPC.Config.EnableConversationSessionMemory ~= true or not MemoryService or
		type(payload) ~= "table"
	then
		return false
	end
	local ok, result = pcall(function()
		return MemoryService.RecordConversationSessionUtteranceJson(
			tostring(sessionId or ""), json.serialize(payload))
	end)
	return ok and result == true
end

function AI_NPC.Memories.CloseConversationSession(sessionId, completed, reason)
	if not MemoryService or not sessionId then return false end
	local ok, result = pcall(function()
		return MemoryService.CloseConversationSession(
			tostring(sessionId), completed == true and "completed" or "interrupted",
			tostring(reason or "ended"))
	end)
	return ok and result == true
end

function AI_NPC.Memories.ReadSharedConversationSessionHistory(characters, lineCount, maxCharacters)
	if AI_NPC.Config.EnableConversationSessionMemory ~= true or type(characters) ~= "table" or
		not ConfigureMemoryService()
	then
		return {}
	end
	local ids, seen = {}, {}
	for _, character in ipairs(characters) do
		local identity = CharacterIdentity(character)
		if identity and not seen[identity.id] then
			seen[identity.id] = true
			ids[#ids + 1] = identity.id
		end
	end
	if #ids < 1 then return {} end
	local ok, raw = pcall(function()
		return MemoryService.BuildSharedConversationSessionHistoryJson(
			json.serialize(ids), math.max(1, math.floor(tonumber(lineCount) or 1)),
			math.max(256, math.floor(tonumber(maxCharacters) or 1100)))
	end)
	if not ok or not raw then return {} end
	local parsed, packet = pcall(json.parse, tostring(raw))
	if not parsed or type(packet) ~= "table" or type(packet.lines) ~= "table" then return {} end
	local lines = {}
	for _, line in ipairs(packet.lines) do
		local speaker = tostring(line.speakerName or "")
		local text = tostring(line.text or "")
		if speaker ~= "" and text ~= "" then
			lines[#lines + 1] = speaker .. ': "' .. text .. '"'
		end
	end
	local metadata = type(packet.session) == "table" and packet.session or {}
	metadata.sessionId = tostring(packet.sessionId or metadata.id or "")
	metadata.available = packet.available == true
	return lines, metadata
end

function AI_NPC.Memories.ClearConversationSessions(character)
	if not MemoryService or not ConfigureMemoryService() then return 0 end
	local identity = CharacterIdentity(character)
	-- A missing target must never become an implicit global delete request.
	if not identity or tostring(identity.id or "") == "" then return 0 end
	local ok, result = pcall(function()
		return MemoryService.ClearConversationSessions(identity.id)
	end)
	return ok and tonumber(result) or 0
end

local function GetEmbeddingAsync(text, callback)
	local provider = AI_Providers.CreateForPurpose("embeddings")
	local providerName = provider and provider.Meta and
		(provider.Meta.displayName or provider.Meta.id) or "Embedding provider"
	local completed = false
	local function finish(vector, error)
		if completed then return end
		completed = true
		callback(vector, error, providerName)
	end

	if not provider then
		local error = "Unable to create an embeddings provider."
		Utils.PrintErrorText(error)
		finish(nil, error)
		return false
	end

	local req, err = provider:PrepareRequest({ input = text })
	if not req then
		local error = tostring(err or "Unable to prepare embeddings request.")
		Utils.PrintErrorText(error)
		finish(nil, error)
		return false
	end

	local savePath = AI_NPC.Path .. "/HTTP_Memory_Embedding.txt"
	local started = AI_Providers.SendRequest(req, function(res, statusCode)
		local numericStatus = tonumber(statusCode)
		if numericStatus and (numericStatus < 200 or numericStatus >= 300) then
			local error = "Embedding request failed (HTTP " .. tostring(numericStatus) .. ")."
			Utils.PrintErrorText(error)
			finish(nil, error)
			return
		end

		local parseOk, vector, parseError = pcall(function()
			return provider:ParseResponse(res)
		end)
		if not parseOk then
			local error = "Unable to parse embeddings response: " .. tostring(vector)
			Utils.PrintErrorText(error)
			finish(nil, error)
			return
		end
		if not vector then
			local error = "Unable to parse embeddings response: " .. tostring(parseError or "unknown error")
			Utils.PrintErrorText(error)
			finish(nil, error)
			return
		end

		local providerId = provider.Meta and provider.Meta.id or "unknown"
		PrintMemoryDebugInfo(string.format("Received %d-dimensional embedding from %s.", #vector, providerId))
		finish(vector, nil)
	end, savePath)

	if not started then
		local error = "Unable to start embeddings request."
		Utils.PrintErrorText(error)
		finish(nil, error)
	end
	return started
end

local function ValidateEmbeddingVector(vector)
	if type(vector) ~= "table" then
		return false, 0, "The provider returned an invalid embedding vector."
	end

	local dimensions = #vector
	if dimensions < 1 then
		return false, 0, "The provider returned an empty embedding vector."
	end

	local hasNonZeroValue = false
	for index = 1, dimensions do
		local value = tonumber(vector[index])
		if not value then
			return false, dimensions, "The embedding contains a non-numeric value at dimension " .. tostring(index) .. "."
		end
		if value ~= value or value == math.huge or value == -math.huge then
			return false, dimensions, "The embedding contains a non-finite value at dimension " .. tostring(index) .. "."
		end
		if value ~= 0 then hasNonZeroValue = true end
	end

	if not hasNonZeroValue then
		return false, dimensions, "The provider returned an all-zero embedding vector."
	end
	return true, dimensions, nil
end

-- Tests the active embedding provider without creating a memory or touching the embedding queue.
function AI_NPC.Memories.TestEmbeddingAsync(callback)
	if type(callback) ~= "function" then return false end
	if embeddingTestBusy then
		pcall(callback, { Result = "busy", Message = "An embedding test is already running." })
		return false
	end

	embeddingTestBusy = true
	local startedAt = Timer.GetTime()
	local completed = false
	local function finish(status)
		if completed then return end
		completed = true
		embeddingTestBusy = false
		status = type(status) == "table" and status or {
			Result = "error",
			Message = "The embedding test returned no status."
		}
		status.ResponseTimeMs = math.floor((Timer.GetTime() - startedAt) * 1000 + 0.5)
		pcall(callback, status)
	end

	local started = GetEmbeddingAsync("AI NPCs embedding connection test.", function(vector, error, providerName)
		if not vector then
			finish({
				Result = "error",
				ProviderName = providerName,
				Message = tostring(error or "The embedding request failed.")
			})
			return
		end

		local valid, dimensions, validationError = ValidateEmbeddingVector(vector)
		if not valid then
			finish({
				Result = "error",
				ProviderName = providerName,
				Dimensions = dimensions,
				Message = validationError
			})
			return
		end

		finish({
			Result = "success",
			ProviderName = providerName,
			Dimensions = dimensions
		})
	end)

	if started == false and not completed then
		finish({ Result = "error", Message = "The embedding test request could not start." })
	end
	if not completed then
		Timer.Wait(function()
			finish({ Result = "error", Message = "Embedding test timed out after 10 seconds." })
		end, 10000)
	end
	return started
end

local function PumpEmbeddingQueue()
	if embeddingPumpBusy or not MemoryService or not AI_NPC.Config.EnableAPI or not AI_NPC.Config.EnableNPCMemories then return end
	if not ConfigureMemoryService() then return end

	local ok, payload = pcall(function() return MemoryService.GetNextEmbeddingJobPayload() end)
	if not ok then
		Utils.PrintErrorText("MemoryV2 embedding transport is unavailable; restart Barotrauma to compile the updated memory service.")
		return
	end
	local rawPayload = tostring(payload or "")
	if rawPayload == "" then return end
	local separator = rawPayload:find("\n", 1, true)
	local jobId = separator and rawPayload:sub(1, separator - 1) or ""
	local embeddingText = separator and rawPayload:sub(separator + 1) or ""
	if jobId == "" or embeddingText == "" then
		pcall(function() MemoryService.RecoverInterruptedEmbeddingJobs() end)
		Utils.PrintErrorText("MemoryV2 returned an invalid embedding payload: " .. rawPayload:sub(1, 500))
		return
	end

	embeddingPumpBusy = true
	GetEmbeddingAsync(tostring(embeddingText), function(vector)
		if vector then
			local completed, result = pcall(function()
				return MemoryService.CompleteEmbeddingJob(tostring(jobId), json.serialize(vector))
			end)
			if not completed or result == false then
				Utils.PrintErrorText("MemoryV2 could not complete embedding job " .. tostring(jobId) .. ".")
			end
		else
			pcall(function() MemoryService.FailEmbeddingJob(tostring(jobId), "embedding request failed") end)
		end
		embeddingPumpBusy = false
		Timer.Wait(PumpEmbeddingQueue, 1)
	end)
end

local function ParseReflectionServiceResult(raw)
	local ok, result = pcall(json.parse, tostring(raw or ""))
	if not ok or type(result) ~= "table" then
		return nil, "MemoryV2 returned an invalid reflection completion result."
	end
	return result, nil
end

local function FinishReflectionQueueSummary()
	if not reflectionQueueStats or reflectionQueueStats.summarized then return end
	reflectionQueueStats.summarized = true
	PrintMemoryDebugInfo(
		"Reflection queue complete for round " .. tostring(reflectionQueueStats.roundId or "") ..
		": eligible=" .. tostring(reflectionQueueStats.eligible or 0) ..
		" candidates=" .. tostring(reflectionQueueStats.candidates or 0) ..
		" capped=" .. tostring(reflectionQueueStats.capped or 0) ..
		" stored=" .. tostring(reflectionQueueStats.stored or 0) ..
		" rejected=" .. tostring(reflectionQueueStats.rejected or 0) ..
		" dropped=" .. tostring(reflectionQueueStats.dropped or 0) ..
		" retries=" .. tostring(reflectionQueueStats.retries or 0) .. ".")
end

local function ReflectionQueueExpired()
	if not reflectionQueueStats or reflectionQueueStats.summarized then return false end
	local startedAt = tonumber(reflectionQueueStats.startedAt) or 0
	return startedAt > 0 and (Timer.GetTime() - startedAt) * 1000 >= ReflectionQueueLifetimeMs
end

local function ExpireReflectionQueue(reason)
	if not reflectionQueueStats or reflectionQueueStats.summarized then return end
	local discarded = #reflectionQueue + (reflectionPumpBusy and 1 or 0)
	reflectionQueueStats.dropped = (reflectionQueueStats.dropped or 0) + discarded
	reflectionQueue = {}
	reflectionQueuedKeys = {}
	reflectionQueueRoundId = ""
	reflectionTransportToken = reflectionTransportToken + 1
	reflectionPumpBusy = false
	PrintMemoryDebugInfo("Reflection queue expired: " .. tostring(reason or "queue lifetime exceeded") ..
		"; discarded=" .. tostring(discarded) .. ".")
	FinishReflectionQueueSummary()
end

local function ScheduleNextReflection()
	local delay = 1
	if reflectionQueue[1] and reflectionQueue[1].retryBackoffPending then
		reflectionQueue[1].retryBackoffPending = false
		delay = 2000
	end
	Timer.Wait(function()
		if PumpReflectionQueue then PumpReflectionQueue() end
	end, delay)
end

local function RetryInvalidReflectionJob(job, reason, previousResponse, errorCode, offendingValue)
	if reflectionQueueRoundId ~= "" and tostring(job.roundId or "") ~= reflectionQueueRoundId then
		PrintMemoryDebugInfo("Discarded stale reflection retry for " ..
			tostring(job.ownerName or job.ownerId) .. " from round " .. tostring(job.roundId) .. ".")
		return false
	end
	if (tonumber(job.attempt) or 0) >= 1 then
		PrintMemoryDebugInfo("Reflection dropped after one retry for " ..
			tostring(job.ownerName or job.ownerId) .. ": " .. tostring(reason))
		return false
	end

	job.attempt = 1
	job.retryBackoffPending = true
	local correction = {
		"",
		"Correction required:",
		"- Validation code: " .. tostring(errorCode or "reflection_validation_failed"),
		"- Problem: " .. tostring(reason or "The previous response was invalid.")
	}
	if tostring(offendingValue or "") ~= "" then
		table.insert(correction, "- Offending value: " .. tostring(offendingValue))
	end
	table.insert(correction, "Your rejected JSON was:")
	table.insert(correction, tostring(previousResponse or ""):sub(1, 2400))
	table.insert(correction, "Return one corrected JSON object only. Use only the listed S1-S8 references and the original schema.")
	job.prompt = tostring(job.basePrompt or job.prompt or "") .. table.concat(correction, "\n")
	table.insert(reflectionQueue, 1, job)
	if reflectionQueueStats then
		reflectionQueueStats.retries = (reflectionQueueStats.retries or 0) + 1
	end
	PrintMemoryDebugInfo("Reflection retry queued for " ..
		tostring(job.ownerName or job.ownerId) .. ": " .. tostring(reason) ..
		(tostring(offendingValue or "") ~= "" and (" offending=" .. tostring(offendingValue)) or ""))
	return true
end

PumpReflectionQueue = function()
	if reflectionPumpBusy then return end
	if not MemoryReflectionsEnabled() then
		reflectionQueue = {}
		reflectionQueuedKeys = {}
		reflectionQueueRoundId = ""
		reflectionQueueStats = nil
		return
	end
	if ReflectionQueueExpired() then
		ExpireReflectionQueue("maximum queue lifetime exceeded")
		return
	end
	if #reflectionQueue == 0 then
		FinishReflectionQueueSummary()
		return
	end

	local job = table.remove(reflectionQueue, 1)
	if not job or not job.ownerId or not job.roundId or not job.prompt then
		if reflectionQueueStats then
			reflectionQueueStats.dropped = (reflectionQueueStats.dropped or 0) + 1
		end
		ScheduleNextReflection()
		return
	end

	local providerOk, provider = pcall(function()
		return AI_Providers.CreateForPurpose("chat")
	end)
	if not providerOk or not provider then
		if reflectionQueueStats then
			reflectionQueueStats.dropped = (reflectionQueueStats.dropped or 0) + 1
		end
		PrintMemoryDebugInfo("Reflection dropped for " .. tostring(job.ownerName or job.ownerId) .. ": " ..
			(providerOk and "Chat provider is unavailable." or tostring(provider)))
		ScheduleNextReflection()
		return
	end

	local prepareOk, request, requestError = pcall(function()
		return provider:PrepareRequest({
			text = tostring(job.prompt),
			temperature = 0.35
		})
	end)
	if not prepareOk or not request then
		if reflectionQueueStats then
			reflectionQueueStats.dropped = (reflectionQueueStats.dropped or 0) + 1
		end
		PrintMemoryDebugInfo("Reflection dropped for " .. tostring(job.ownerName or job.ownerId) .. ": " ..
			(prepareOk and tostring(requestError or "Reflection request preparation failed.") or tostring(request)))
		ScheduleNextReflection()
		return
	end

	if AI_NPC.Config.DebugMemories then
		local debugOwnerId = tostring(job.ownerId or "unknown"):gsub("[^%w_%-]", "_")
		local debugAttempt = tostring(tonumber(job.attempt) or 0)
		pcall(function()
			File.Write(
				AI_NPC.Path .. "/Last_Prompt_MemoryReflection_" .. debugOwnerId .. "_attempt" .. debugAttempt .. ".txt",
				tostring(job.prompt))
		end)
	end

	reflectionPumpBusy = true
	reflectionTransportToken = reflectionTransportToken + 1
	local requestToken = reflectionTransportToken
	local completed = false
	local function FinishReflectionRequest(raw, forcedError)
		if completed or requestToken ~= reflectionTransportToken then return end
		completed = true
		if ReflectionQueueExpired() then
			ExpireReflectionQueue("maximum queue lifetime exceeded while a request was active")
			return
		end
		reflectionPumpBusy = false

		if not MemoryReflectionsEnabled() then
			if reflectionQueueStats then
				reflectionQueueStats.dropped = (reflectionQueueStats.dropped or 0) + 1
			end
			PrintMemoryDebugInfo("Reflection response discarded because reflections were disabled.")
			ScheduleNextReflection()
			return
		end
		if forcedError then
			if reflectionQueueStats then
				reflectionQueueStats.dropped = (reflectionQueueStats.dropped or 0) + 1
			end
			PrintMemoryDebugInfo("Reflection dropped for " ..
				tostring(job.ownerName or job.ownerId) .. ": " .. tostring(forcedError))
			ScheduleNextReflection()
			return
		end

		local parseOk, parsedText, parseError = pcall(function()
			return provider:ParseResponse(raw)
		end)
		if not parseOk or not parsedText or tostring(parsedText) == "" then
			if reflectionQueueStats then
				reflectionQueueStats.dropped = (reflectionQueueStats.dropped or 0) + 1
			end
			PrintMemoryDebugInfo("Reflection dropped for " .. tostring(job.ownerName or job.ownerId) .. ": " ..
				(parseOk and tostring(parseError or "The Chat provider returned an empty reflection.") or
					tostring(parsedText)))
			ScheduleNextReflection()
			return
		end

		local completionOk, completionRaw = pcall(function()
			return MemoryService.CompleteReflection(
				tostring(job.ownerId),
				tostring(job.roundId),
				tostring(parsedText),
				tonumber(job.attempt) or 0)
		end)
		if not completionOk then
			if reflectionQueueStats then
				reflectionQueueStats.dropped = (reflectionQueueStats.dropped or 0) + 1
			end
			PrintMemoryDebugInfo("Reflection dropped for " .. tostring(job.ownerName or job.ownerId) ..
				": MemoryV2 reflection validation failed: " .. tostring(completionRaw))
			ScheduleNextReflection()
			return
		end

		local result, resultError = ParseReflectionServiceResult(completionRaw)
		if not result then
			if reflectionQueueStats then
				reflectionQueueStats.dropped = (reflectionQueueStats.dropped or 0) + 1
			end
			PrintMemoryDebugInfo("Reflection dropped for " ..
				tostring(job.ownerName or job.ownerId) .. ": " .. tostring(resultError))
		elseif result.status == "retry" then
			RetryInvalidReflectionJob(
				job,
				tostring(result.error or "The reflection was invalid."),
				tostring(parsedText),
				tostring(result.errorCode or "reflection_validation_failed"),
				tostring(result.offendingValue or ""))
		elseif result.status == "stored" then
			if reflectionQueueStats then
				reflectionQueueStats.stored = (reflectionQueueStats.stored or 0) + 1
			end
			PrintMemoryDebugInfo("Stored expedition reflection for " ..
				tostring(job.ownerName or job.ownerId) .. " from round " .. tostring(job.roundId) .. ".")
			PumpEmbeddingQueue()
		else
			if reflectionQueueStats then
				reflectionQueueStats.rejected = (reflectionQueueStats.rejected or 0) + 1
			end
			PrintMemoryDebugInfo("Reflection rejected for " ..
				tostring(job.ownerName or job.ownerId) .. ": " .. tostring(result.error or "unknown validation error"))
		end
		ScheduleNextReflection()
	end

	local savePath = nil
	if AI_NPC.Config.DebugMemories then
		local debugOwnerId = tostring(job.ownerId or "unknown"):gsub("[^%w_%-]", "_")
		local debugAttempt = tostring(tonumber(job.attempt) or 0)
		savePath = AI_NPC.Path .. "/HTTP_Response_MemoryReflection_" ..
			debugOwnerId .. "_attempt" .. debugAttempt .. ".txt"
	end
	local sendOk, started = pcall(function()
		return AI_Providers.SendRequest(request, function(raw)
			FinishReflectionRequest(raw, nil)
		end, savePath)
	end)
	if not sendOk or started == false then
		FinishReflectionRequest(
			nil,
			sendOk and "Reflection request could not start." or tostring(started))
		return
	end
	if completed then return end

	PrintMemoryDebugInfo("Queued Chat LLM reflection request for " ..
		tostring(job.ownerName or job.ownerId) ..
		" attempt=" .. tostring(job.attempt or 0) ..
		" timeout=" .. tostring(ReflectionRequestTimeoutMs / 1000) .. "s.")
	Timer.Wait(function()
		FinishReflectionRequest(
			nil,
			"Reflection request timed out after " .. tostring(ReflectionRequestTimeoutMs / 1000) .. " seconds.")
	end, ReflectionRequestTimeoutMs)
end

local function QueueCommittedRoundReflections(roundId, voiceContexts)
	if not MemoryReflectionsEnabled() or not MemoryService then return false end
	roundId = tostring(roundId or "")
	if roundId == "" then return false end
	if reflectionQueueStats and tostring(reflectionQueueStats.roundId or "") == roundId then
		PrintMemoryDebugInfo("Ignored duplicate reflection queue request for round " .. roundId .. ".")
		return false
	end
	if reflectionQueueRoundId ~= "" and reflectionQueueRoundId ~= roundId then
		local discarded = #reflectionQueue + (reflectionPumpBusy and 1 or 0)
		if reflectionQueueStats and not reflectionQueueStats.summarized then
			reflectionQueueStats.dropped = (reflectionQueueStats.dropped or 0) + discarded
			PrintMemoryDebugInfo("Discarded " .. tostring(discarded) ..
				" stale reflection candidate(s) when round " .. roundId .. " committed.")
			FinishReflectionQueueSummary()
		end
		reflectionTransportToken = reflectionTransportToken + 1
		reflectionQueue = {}
		reflectionQueuedKeys = {}
		reflectionQueueRoundId = ""
		reflectionPumpBusy = false
		reflectionQueueStats = nil
	end
	local hasVoiceContexts = type(voiceContexts) == "table" and #voiceContexts > 0
	if hasVoiceContexts and not ConfigureMemoryService() then
		reflectionQueueRoundId = roundId
		return false
	end
	reflectionQueueRoundId = roundId
	if not hasVoiceContexts then return false end

	local ok, rawCandidates = pcall(function()
		return MemoryService.BuildReflectionCandidatesJson(
			roundId,
			json.serialize(voiceContexts))
	end)
	if not ok then
		PrintMemoryDebugInfo("Reflection candidate selection failed: " .. tostring(rawCandidates))
		return false
	end
	local parseOk, candidates = pcall(json.parse, tostring(rawCandidates or "[]"))
	if not parseOk or type(candidates) ~= "table" then
		PrintMemoryDebugInfo("MemoryV2 returned invalid reflection candidates.")
		return false
	end
	table.sort(candidates, function(left, right)
		local leftScore = tonumber(left and left.priorityScore) or 0
		local rightScore = tonumber(right and right.priorityScore) or 0
		if leftScore ~= rightScore then return leftScore > rightScore end
		return tostring(left and left.ownerId or "") < tostring(right and right.ownerId or "")
	end)

	local queued = 0
	for _, candidate in ipairs(candidates) do
		if queued >= MaxReflectionJobsPerRound then break end
		local ownerId = tostring(candidate.ownerId or "")
		local candidateRoundId = tostring(candidate.roundId or roundId or "")
		local prompt = tostring(candidate.prompt or "")
		local key = ownerId .. "|" .. candidateRoundId
		if ownerId ~= "" and candidateRoundId ~= "" and prompt ~= "" and not reflectionQueuedKeys[key] then
			reflectionQueuedKeys[key] = true
			table.insert(reflectionQueue, {
				ownerId = ownerId,
				ownerName = tostring(candidate.ownerName or ownerId),
				roundId = candidateRoundId,
				basePrompt = prompt,
				prompt = prompt,
				attempt = 0
			})
			queued = queued + 1
		end
	end
	if queued > 0 then
		reflectionQueueStats = {
			roundId = roundId,
			eligible = #candidates,
			candidates = queued,
			capped = math.max(0, #candidates - queued),
			stored = 0,
			rejected = 0,
			dropped = 0,
			retries = 0,
			summarized = false,
			startedAt = Timer.GetTime()
		}
		PrintMemoryDebugInfo("Queued " .. tostring(queued) ..
			" expedition reflection candidate(s) for round " .. tostring(roundId) ..
			"; eligible=" .. tostring(#candidates) ..
			" cap=" .. tostring(MaxReflectionJobsPerRound) .. ".")
		local deadlineRoundId = roundId
		Timer.Wait(function()
			if reflectionQueueStats and not reflectionQueueStats.summarized and
				tostring(reflectionQueueStats.roundId or "") == deadlineRoundId and
				ReflectionQueueExpired() then
				ExpireReflectionQueue("maximum queue lifetime exceeded")
			end
		end, ReflectionQueueLifetimeMs)
		ScheduleNextReflection()
	else
		PrintMemoryDebugInfo("No crew member had enough notable sources for an expedition reflection.")
	end
	return queued > 0
end

local function ImportanceValue(code)
	if code == "P" then return 1.0 end
	if code == "H" then return 0.8 end
	if code == "L" then return 0.3 end
	return 0.55
end

local function QueueCharacterMemory(character, text, importance, memoryType, eventType, provenance, tags, entities, evidence)
	if not AI_NPC.Config.EnableNPCMemories or not ConfigureMemoryService() then return false end
	local owner = RegisterCharacter(character)
	if not owner then return false end
	local code = importance or "M"
	local ok, eventId = pcall(function()
		return MemoryService.RecordMemory(
			owner.id, owner.name, tostring(text or ""),
			memoryType == "C" and "episodic" or "event",
			eventType or (memoryType == "C" and "conversation" or "manual_memory"),
			provenance or "system", 1.0, ImportanceValue(code), code == "P",
			CurrentCampaignStep(), CurrentRoundId(), json.serialize(tags or {}), json.serialize(entities or {}),
			json.serialize(evidence or BuildEvidence(character, "reported_claim", "direct_address", "none")))
	end)
	if not ok or not eventId or tostring(eventId) == "" then return false end
	PumpEmbeddingQueue()
	return true
end

function AI_NPC.Memories.AddMemoryAsync(character, text, importance, memoryType)
	return QueueCharacterMemory(character, text, importance, memoryType, nil, "system", {"manual"}, {},
		BuildEvidence(character, "reported_claim", "direct_address", "none"))
end

function AI_NPC.Memories.AddSharedMemoryAsync(characters, text, importance, memoryType, level, evidenceCharacter)
	if not AI_NPC.Config.EnableNPCMemories or not characters or #characters == 0 or not ConfigureMemoryService() then return false end
	local owners = {}
	for _, character in ipairs(characters) do
		local owner = RegisterCharacter(character)
		if owner then table.insert(owners, owner) end
	end
	if #owners == 0 then return false end
	local code = importance or "M"
	local ok, eventId = pcall(function()
		return MemoryService.RecordSharedMemory(
			json.serialize(owners), tostring(text or ""), memoryType == "C" and "episodic" or "event",
			"crew_death", "crew_announcement", 1.0, ImportanceValue(code), code == "P",
			level or CurrentCampaignStep(), CurrentRoundId(), json.serialize({"death", "crew"}), json.serialize({}),
			json.serialize(BuildEvidence(evidenceCharacter, "authoritative_telemetry", "crew_shared", "success")))
	end)
	if not ok or not eventId or tostring(eventId) == "" then return false end
	PumpEmbeddingQueue()
	return true
end

function AI_NPC.Memories.RecordConversationExchange(
	character, source, playerText, replyText, replySourceEventIds, conversationContext)
	if not AI_NPC.Config.EnableNPCMemories or not source or not ConfigureMemoryService() then return false end
	local owner = RegisterCharacter(character)
	local speaker = CharacterIdentity(source)
	if not owner or not speaker then return false end
	local occurrenceToken = type(conversationContext) == "table" and
		tostring(conversationContext.exchangeToken or "") or ""
	local evidenceJson = json.serialize(BuildEvidence(
		character, "recorded_dialogue", "direct_address", "none", {speaker.id}, {}))
	local replySourceIdsJson = json.serialize(
		type(replySourceEventIds) == "table" and replySourceEventIds or {})
	local ok, revision = pcall(function()
		return MemoryService.RecordConversationTurn(
			owner.id, owner.name, speaker.id, speaker.name, tostring(playerText or ""), tostring(replyText or ""),
			CurrentCampaignStep(), CurrentRoundId(),
			evidenceJson, replySourceIdsJson, occurrenceToken)
	end)
	-- Retain compatibility with an older C# assembly during a partial hot reload.
	if not ok then
		ok, revision = pcall(function()
			return MemoryService.RecordConversationTurn(
				owner.id, owner.name, speaker.id, speaker.name,
				tostring(playerText or ""), tostring(replyText or ""),
				CurrentCampaignStep(), CurrentRoundId(), evidenceJson, replySourceIdsJson)
		end)
	end
	if not ok then return false end
	revision = tonumber(revision) or 0
	if revision <= 0 then
		PumpEmbeddingQueue()
	else
		Timer.Wait(function()
			local flushed, result = pcall(function()
				return MemoryService.FlushConversation(owner.id, speaker.id, revision)
			end)
			if flushed and result == true then PumpEmbeddingQueue() end
		end, 12000)
	end
	return true
end

local function NormalizeOrderKeyPart(value)
	local text = string.lower(tostring(value or ""))
	text = text:gsub("[%s%p%c]+", " ")
	return text:gsub("^%s+", ""):gsub("%s+$", "")
end

local function ParsedOrderTarget(currentOrder, target, targetType)
	local orderTarget = nil
	if currentOrder then
		for _, field in ipairs({"query", "request_text", "store_plan_name"}) do
			local value = currentOrder[field]
			if value and tostring(value) ~= "" then
				orderTarget = tostring(value)
				break
			end
		end
	end
	if not orderTarget then
		local parts = {}
		if target and tostring(target) ~= "" then table.insert(parts, tostring(target)) end
		if targetType and tostring(targetType) ~= "" then table.insert(parts, tostring(targetType)) end
		orderTarget = table.concat(parts, " ")
	end
	local recipient = currentOrder and currentOrder.recipient
	if recipient and tostring(recipient) ~= "" then
		orderTarget = orderTarget .. " to " .. tostring(recipient)
	end
	return orderTarget
end

-- Memory policy is deliberately separate from order execution. These values
-- describe what kind of mission activity the command represents; they do not
-- claim that the activity must eventually succeed or fail.
local ActivityPolicyByCommand = {}

local function RegisterActivityPolicy(category, originKind, commands)
	for _, command in ipairs(commands) do
		ActivityPolicyByCommand[command] = {
			category = category,
			originKind = originKind or "player_instruction",
			record = true,
			endsCurrent = true
		}
	end
end

RegisterActivityPolicy("standing_duty", "player_instruction", {
	"FIGHT", "HUNT", "HOLD_POSITION", "GUARD", "FOLLOW", "WAIT", "RAGDOLL",
	"OPERATE", "LIE_IN_BED", "PLAY_MUSIC", "MAINTAIN_SUBMARINE_POSITION"
})
RegisterActivityPolicy("vanilla_duty", "vanilla_assignment", {
	"ASSAULT_ENEMY", "CLEAN_UP", "REPAIR_MECHANICAL", "REPAIR_ELECTRICAL",
	"RELOAD_TURRETS", "EXTINGUISH_FIRE", "DIVING_SUIT"
})
RegisterActivityPolicy("travel", "player_instruction", {
	"GOTO", "GO_TO_SUBMARINE", "DIVE", "DOCK", "UNDOCK", "EVASIVE_MANEUVERS",
	"FOLLOW_BOTTOM_TERRAIN", "FOLLOW_TOP_TERRAIN", "SWIM", "SWIM_TO_COORDINATES",
	"ENTER_BEACON", "ENTER_WRECK", "ENTER_DOCKED", "NAVIGATE_SUBMARINE_BACK",
	"NAVIGATE_SUBMARINE_DESTINATION", "MOVE_SUBMARINE", "MOVE_SUBMARINE_TO_COORDINATES",
	"MOVE_SUBMARINE_TO_TARGET", "ADVANCE_SUBMARINE"
})
RegisterActivityPolicy("work", "player_instruction", {
	"ARREST", "RELEASE", "REPAIR", "FIX_LEAKS", "FIX_HULL", "REFUEL_REACTOR",
	"GET", "LOOT", "LOOT_INTERIOR", "STORE_LOOT", "DROP", "GIVE_ME", "GIVE",
	"TAKE_FROM_ME", "CRAFT", "MINE_ORE", "GATHER", "STORE", "RESCUE", "CPR",
	"DECONSTRUCT", "WATER_PLANTS", "RECHARGE_BATTERIES", "REPLACE_OXYGEN_TANKS"
})
RegisterActivityPolicy("composite", "composite", {"BRING_ME"})

ActivityPolicyByCommand.RESUME_WORK = {
	category = "control", originKind = "player_instruction", record = false, endsCurrent = true
}
ActivityPolicyByCommand.HOW_MANY = {
	category = "observation", originKind = "player_instruction", record = false, endsCurrent = false
}

local function ActivityObservationKind(outcome)
	local code = string.lower(tostring(outcome and outcome.code or "unknown"))
	if code == "accepted" then return "accepted" end
	if code == "progress" then return "progress" end
	if code == "success" or code == "partial" then return "completion" end
	if code == "failure" then return "problem" end
	if code == "interrupted" or code == "cancelled" then return "handoff" end
	return "status"
end

local function ActivityResultCode(outcome)
	local code = string.lower(tostring(outcome and outcome.code or "unknown"))
	if code == "success" or code == "failure" or code == "partial" then return code end
	return "none"
end

local function ActivityEndReason(outcome, fallback)
	local code = string.lower(tostring(outcome and outcome.code or "unknown"))
	if code == "success" then return "completed" end
	if code == "partial" then return "completed_partial" end
	if code == "failure" then return "failed" end
	if code == "interrupted" then return "reassigned" end
	if code == "cancelled" then return "cancelled" end
	return tostring(fallback or "ended")
end

local function ActivityOutcomeEndsEpisode(outcome)
	if not outcome or outcome.terminal ~= true then return false end
	local code = string.lower(tostring(outcome.code or "unknown"))
	-- Assignment acceptance and progress are observations even when an older
	-- route marked them terminal because it had no completion monitor.
	return code ~= "accepted" and code ~= "progress"
end

local function NormalizeOrderOutcome(value)
	local outcome = {
		text = "",
		code = "unknown",
		terminal = false,
		workUnits = 0
	}
	if type(value) == "table" then
		outcome.text = tostring(value.text or "")
		outcome.code = string.lower(tostring(value.code or "unknown"))
		outcome.terminal = value.terminal == true
		outcome.workUnits = math.max(0, math.floor(tonumber(value.workUnits) or 0))
	else
		outcome.text = tostring(value or "")
	end
	if outcome.code == "" then outcome.code = "unknown" end
	return outcome
end

local function SameOrderOutcome(left, right)
	return left and right and
		left.text == right.text and
		left.code == right.code and
		left.terminal == right.terminal and
		left.workUnits == right.workUnits
end

local function RecordActivityObservationForContext(owner, character, key, outcome)
	if not owner or not key or not outcome or outcome.text == "" then return false end
	if not ConfigureMemoryService() then return false end
	local ok, result = pcall(function()
		return MemoryService.RecordActivityObservation(
			owner.id,
			key,
			outcome.text,
			ActivityObservationKind(outcome),
			outcome.workUnits,
			CurrentCampaignStep(),
			CurrentRoundId(),
			json.serialize(BuildEvidence(
				character,
				"observed_event",
				"direct_participant",
				"none",
				{owner.id},
				{})))
	end)
	-- An older C# assembly has no observation API. Keep the Lua-side latest
	-- observation and let the compatibility finish call persist it later.
	if not ok then return true end
	if result == true then PumpEmbeddingQueue() end
	return result == true
end

local function EndActivityForContext(owner, character, key, outcome, endReason)
	if not owner or not key or not ConfigureMemoryService() then return false end
	local normalized = outcome and NormalizeOrderOutcome(outcome) or NormalizeOrderOutcome(nil)
	local resultCode = ActivityResultCode(normalized)
	local resultText = resultCode ~= "none" and normalized.text or ""
	local finalReason = ActivityEndReason(normalized, endReason)
	local evidenceCode = resultCode ~= "none" and resultCode or "none"
	local ok, result = pcall(function()
		return MemoryService.EndActivityMemory(
			owner.id,
			key,
			finalReason,
			resultCode,
			resultText,
			normalized.workUnits,
			CurrentCampaignStep(),
			CurrentRoundId(),
			json.serialize(BuildEvidence(
				character,
				"observed_event",
				"direct_participant",
				evidenceCode,
				{owner.id},
				{})))
	end)
	if not ok then
		-- Hot-reload compatibility with an older C# assembly. This retains the
		-- old call shape until both halves of the mod have recompiled.
		local fallbackText = normalized.text
		if fallbackText == "" then
			fallbackText = "The activity ended because of " .. tostring(finalReason):gsub("_", " ") .. "."
		end
		ok, result = pcall(function()
			return MemoryService.FinishOrderMemory(
				owner.id,
				key,
				fallbackText,
				normalized.code,
				true,
				normalized.workUnits,
				CurrentCampaignStep(),
				CurrentRoundId(),
				json.serialize(BuildEvidence(
					character,
					"observed_event",
					"direct_participant",
					normalized.code,
					{owner.id},
					{})))
		end)
	end
	if ok and result == true then PumpEmbeddingQueue() end
	return ok and result == true
end

local function FinishActiveOrderByOwner(ownerId, outcome, endReason)
	local active = activeOrders[ownerId]
	if not active then return false end
	activeOrders[ownerId] = nil
	if not AI_NPC.Config.EnableNPCMemories then return false end
	local finalOutcome = outcome ~= nil and NormalizeOrderOutcome(outcome) or nil
	if not finalOutcome and not endReason and active.lastOutcome then
		local latest = NormalizeOrderOutcome(active.lastOutcome)
		if ActivityOutcomeEndsEpisode(latest) then finalOutcome = latest end
	end
	if finalOutcome and finalOutcome.text ~= "" and
		not SameOrderOutcome(active.lastPersistedOutcome, finalOutcome) then
		RecordActivityObservationForContext(active.owner, active.character, active.key, finalOutcome)
	end
	local result = EndActivityForContext(
		active.owner,
		active.character,
		active.key,
		finalOutcome,
		endReason or "ended")
	if result then
		PrintMemoryDebugInfo("Ended activity memory " .. tostring(active.command) ..
			" target=" .. tostring(active.target) .. " reason=" .. tostring(endReason or "ended") .. ".")
		return true
	end
	return false
end

function AI_NPC.Memories.FinishActiveOrder(character, outcome, endReason)
	local owner = CharacterIdentity(character)
	return owner and FinishActiveOrderByOwner(owner.id, outcome, endReason) or false
end

function AI_NPC.Memories.BeginParsedOrder(character, source, currentOrder, command, target, targetType, forceNewOccurrence)
	if not AI_NPC.Config.EnableNPCMemories or not currentOrder or not source then return false end
	if currentOrder.suppress_memory == true then return false end
	if not ConfigureMemoryService() then return false end
	command = string.upper(tostring(command or currentOrder.order or ""))
	local policy = ActivityPolicyByCommand[command]
	if not policy then return false end

	local owner = RegisterCharacter(character)
	local requester = CharacterIdentity(source)
	if not owner or not requester then return false end
	local active = activeOrders[owner.id]
	if policy.record ~= true then
		if policy.endsCurrent == true and active then
			FinishActiveOrderByOwner(owner.id, nil, "dismissed")
		end
		return false
	end

	local memoryCommand = command
	if tostring(currentOrder.origin_order or "") == "BRING_ME" then
		memoryCommand = "BRING_ME"
		policy = ActivityPolicyByCommand.BRING_ME
	end
	local orderTarget = ParsedOrderTarget(currentOrder, target, targetType)
	local key = table.concat({NormalizeOrderKeyPart(requester.id), NormalizeOrderKeyPart(memoryCommand), NormalizeOrderKeyPart(orderTarget)}, "|")
	if active and forceNewOccurrence == true then
		FinishActiveOrderByOwner(owner.id, nil, "reassigned")
		active = nil
	elseif active and active.key ~= key then
		FinishActiveOrderByOwner(owner.id, nil, "reassigned")
		active = nil
	end
	if active and active.key == key then
		active.currentCommand = command
		return key
	end

	-- STORE_LOOT now resolves one owner-scoped lifecycle whose terminal outcome
	-- is the complete item-to-container manifest; per-batch progress only updates
	-- this active occurrence and does not create separate canonical memories.
	local originalRequest = tostring(currentOrder.original_message or currentOrder.request_text or orderTarget)
	local evidenceJson = json.serialize(BuildEvidence(
		character, "observed_event", "direct_participant", "none", {owner.id}, {}))
	local ok, result = pcall(function()
		return MemoryService.BeginActivityMemory(
			owner.id, owner.name, requester.id, requester.name, key, memoryCommand, orderTarget,
			originalRequest, policy.category, policy.originKind,
			CurrentCampaignStep(), CurrentRoundId(), evidenceJson)
	end)
	if not ok then
		ok, result = pcall(function()
			return MemoryService.BeginOrderMemory(
				owner.id, owner.name, requester.id, requester.name, key, memoryCommand, orderTarget,
				originalRequest, CurrentCampaignStep(), CurrentRoundId(), evidenceJson)
		end)
	end
	if not ok or not result or tostring(result) == "" then return false end
	activeOrders[owner.id] = {
		owner = owner,
		key = key,
		command = memoryCommand,
		currentCommand = command,
		category = policy.category,
		target = orderTarget,
		lastReport = nil,
		lastOutcome = nil,
		character = character
	}
	PrintMemoryDebugInfo("Started activity memory " .. memoryCommand .. " target=" .. orderTarget .. ".")
	PumpEmbeddingQueue()
	return key
end

function AI_NPC.Memories.PushOrderReportContext(character, orderKey, stageCommand, suppress)
	if not orderKey or tostring(orderKey) == "" then return false end
	local owner = CharacterIdentity(character)
	if not owner then return false end
	local stack = orderReportContextStacks[owner.id] or {}
	table.insert(stack, {
		key = tostring(orderKey),
		stageCommand = string.upper(tostring(stageCommand or "")),
		suppress = suppress == true,
		lastReport = nil,
		lastOutcome = nil
	})
	orderReportContextStacks[owner.id] = stack
	return true
end

function AI_NPC.Memories.PopOrderReportContext(character)
	local owner = CharacterIdentity(character)
	local stack = owner and orderReportContextStacks[owner.id] or nil
	if not stack then return false end
	table.remove(stack)
	if #stack == 0 then orderReportContextStacks[owner.id] = nil end
	return true
end

function AI_NPC.Memories.RecordOrderOutcome(character, report)
	if not AI_NPC.Config.EnableNPCMemories or report == nil then return false end
	local outcome = NormalizeOrderOutcome(report)
	if outcome.text == "" then return false end
	local owner = CharacterIdentity(character)
	if not owner then return false end
	local active = activeOrders[owner.id]
	local stack = orderReportContextStacks[owner.id]
	local context = stack and stack[#stack] or nil
	if context and context.suppress == true then return true end
	local contextKey = context and context.key or nil
	local function NormalizeCompositeStage(value, stageCommand, activityCommand)
		if activityCommand ~= "BRING_ME" or stageCommand ~= "GET" then return value end
		if value.code == "success" then
			return {
				text = value.text,
				code = "progress",
				terminal = false,
				workUnits = value.workUnits
			}
		end
		return value
	end
	if active and (not contextKey or active.key == contextKey) then
		outcome = NormalizeCompositeStage(
			outcome,
			context and context.stageCommand or active.currentCommand,
			active.command)
		if SameOrderOutcome(active.lastOutcome, outcome) then return true end
		active.lastReport = outcome.text
		active.lastOutcome = outcome
		if context then
			context.lastReport = outcome.text
			context.lastOutcome = outcome
		end
		local recorded = RecordActivityObservationForContext(
			active.owner, active.character, active.key, outcome)
		active.lastPersistedOutcome = outcome
		if ActivityOutcomeEndsEpisode(outcome) then
			local ended = EndActivityForContext(
				active.owner,
				active.character,
				active.key,
				outcome,
				ActivityEndReason(outcome, "ended"))
			if ended then activeOrders[owner.id] = nil end
			return ended
		end
		return recorded
	end
	if not contextKey or not ConfigureMemoryService() then return false end
	if SameOrderOutcome(context.lastOutcome, outcome) then return true end
	context.lastReport = outcome.text
	context.lastOutcome = outcome
	local recorded = RecordActivityObservationForContext(owner, character, contextKey, outcome)
	if ActivityOutcomeEndsEpisode(outcome) then
		return EndActivityForContext(
			owner,
			character,
			contextKey,
			outcome,
			ActivityEndReason(outcome, "ended"))
	end
	return recorded
end

function AI_NPC.Memories.RecordCrewInteraction(
	actorCharacter,
	targetCharacter,
	interactionType,
	units,
	summary,
	significance,
	sourceEventIds)
	if not AI_NPC.Config.EnableNPCMemories or not actorCharacter or not targetCharacter then return false end
	if not ConfigureMemoryService() then return false end
	local actor = RegisterCharacter(actorCharacter)
	local target = RegisterCharacter(targetCharacter)
	if not actor or not target or actor.id == target.id then return false end
	local ok, eventId = pcall(function()
		return MemoryService.RecordCrewInteraction(
			actor.id,
			actor.name,
			target.id,
			target.name,
			tostring(interactionType or ""),
			math.max(1, math.floor(tonumber(units) or 1)),
			tostring(summary or ""),
			math.max(0, math.min(1, tonumber(significance) or 0)),
			CurrentCampaignStep(),
			CurrentRoundId(),
			json.serialize(BuildEvidence(
				actorCharacter,
				"authoritative_telemetry",
				"direct_participant",
				"success",
				{actor.id},
				{target.id},
				sourceEventIds)))
	end)
	if not ok or not eventId or tostring(eventId) == "" then return false end
	PrintMemoryDebugInfo("Recorded crew interaction " .. tostring(interactionType) ..
		" actor=" .. actor.name .. " target=" .. target.name .. " units=" .. tostring(units or 1) .. ".")
	return true
end

local function RelationshipIdentifierText(value)
	if value == nil then return "" end
	local text = ""
	pcall(function() text = tostring(value.Value or value) end)
	if text == "" then pcall(function() text = tostring(value) end) end
	return string.lower(text)
end

local function RelationshipCharacterName(character, fallback)
	local name = ""
	pcall(function() name = tostring(character and character.Name or "") end)
	return name ~= "" and name or tostring(fallback or "crewmate")
end

local function IsLivingCrewRelationshipCharacter(character)
	local eligible = false
	pcall(function()
		eligible = character ~= nil and character.IsHuman == true and
			character.IsOnPlayerTeam == true and character.IsDead ~= true and
			character.Removed ~= true and (character.IsBot == true or character.IsPlayer == true)
	end)
	return eligible
end

if MemoryTelemetryService then
	Hook.Patch(
		"Barotrauma.Item",
		"ApplyTreatment",
		{ "Barotrauma.Character", "Barotrauma.Character", "Barotrauma.Limb" },
		function(instance, ptable)
			if not AI_NPC.Config.EnableNPCMemories then return end
			local user = ptable["user"]
			local target = ptable["character"]
			local targetLimb = ptable["targetLimb"]
			if not instance or user == target or
			   not IsLivingCrewRelationshipCharacter(user) or
			   not IsLivingCrewRelationshipCharacter(target) then
				return
			end

			-- The singleplayer health UI may call ApplyTreatment while its local
			-- click cooldown is still active. The server has already passed its
			-- authoritative interaction checks before reaching this method.
			if HealingCooldownService and Character and user == Character.Controlled then
				local cooldownOk, onCooldown = pcall(function()
					return HealingCooldownService.IsOnCooldown
				end)
				if cooldownOk and onCooldown == true then return end
			end

			local classified, raw = pcall(function()
				return MemoryTelemetryService.ClassifyTreatmentJson(instance, user, target, targetLimb)
			end)
			if not classified or not raw then return end
			local parsed, packet = pcall(function() return json.parse(tostring(raw)) end)
			if not parsed or type(packet) ~= "table" then return end
			local classification = string.lower(tostring(packet.classification or "none"))
			if classification ~= "beneficial" and classification ~= "harmful" then return end

			local itemName = tostring(packet.itemName or "medicine")
			if itemName == "" then itemName = "medicine" end
			local userName = RelationshipCharacterName(user, "A crewmate")
			local targetName = RelationshipCharacterName(target, "another crewmate")
			local interactionType = classification == "beneficial" and
				"medicine_beneficial" or "medicine_harmful"
			local summary = classification == "beneficial" and
				string.format(
					"%s applied %s to %s; it was suitable for %s's condition.",
					userName, itemName, targetName, targetName) or
				string.format(
					"%s applied %s to %s, and it was harmful for %s's condition.",
					userName, itemName, targetName, targetName)
			AI_NPC.Memories.RecordCrewInteraction(
				user,
				target,
				interactionType,
				1,
				summary,
				classification == "beneficial" and 0.55 or 0.75)
		end,
		Hook.HookMethodType.Before)
end

local musicalBenefits = {
	inspiringtunes = {
		talent = "inspiringtunes",
		description = "inspired and temporarily sharpened the skills of"
	},
	psychosisimmunity = {
		talent = "steadytune",
		description = "steadied the nerves of"
	},
	melodicrespite = {
		talent = "melodicrespite",
		description = "gave a restorative musical respite to"
	}
}

Hook.Add("character.applyAffliction", "AI_NPC.MemoryV2MusicBenefit", function(
	characterHealth,
	limbHealth,
	newAffliction,
	allowStacking)
	if not AI_NPC.Config.EnableNPCMemories or not characterHealth or not newAffliction then return end
	local afflictionId = RelationshipIdentifierText(newAffliction.Identifier)
	local benefit = musicalBenefits[afflictionId]
	if not benefit then return end

	local recipient = nil
	local performer = nil
	pcall(function()
		recipient = characterHealth.Character
		performer = newAffliction.Source
	end)
	if not recipient or not performer or recipient == performer or
	   not IsLivingCrewRelationshipCharacter(recipient) or
	   not IsLivingCrewRelationshipCharacter(performer) then
		return
	end
	local ownsTalent = false
	pcall(function() ownsTalent = performer.HasTalent(benefit.talent) == true end)
	if not ownsTalent then return end

	local performerName = RelationshipCharacterName(performer, "A crewmate")
	local recipientName = RelationshipCharacterName(recipient, "another crewmate")
	local summary = string.format(
		"%s's music %s %s.",
		performerName,
		benefit.description,
		recipientName)
	AI_NPC.Memories.RecordCrewInteraction(
		performer,
		recipient,
		"music_benefit",
		1,
		summary,
		0.45)
end)

local function PrepareCPRPump(instance)
	if not AI_NPC.Config.EnableNPCMemories or not CPRSettingsService or not instance then return nil end
	local pumpTimer = nil
	local rescuer = nil
	local target = nil
	pcall(function()
		pumpTimer = tonumber(instance.cprPumpTimer)
		rescuer = instance.Character
		target = rescuer and rescuer.SelectedCharacter or nil
	end)
	if not pumpTimer or pumpTimer < 1 or not rescuer or not target or rescuer == target then return nil end
	if not IsLivingCrewRelationshipCharacter(rescuer) or
	   not IsLivingCrewRelationshipCharacter(target) then
		return nil
	end
	local hasTargetTorso = false
	pcall(function()
		hasTargetTorso = target.AnimController ~= nil and
			target.AnimController.GetLimb(LimbType.Torso) ~= nil
	end)
	if not hasTargetTorso then return nil end
	local needsCPR = false
	pcall(function() needsCPR = target.IsUnconscious == true or tonumber(target.Stun) > 0 end)
	if not needsCPR then return nil end

	local settings = nil
	pcall(function() settings = CPRSettingsService.Active end)
	if not settings then return nil end
	local threshold = nil
	local multiplier = nil
	local damageAfflictionId = ""
	pcall(function()
		threshold = tonumber(settings.DamageSkillThreshold)
		multiplier = tonumber(settings.DamageSkillMultiplier)
		damageAfflictionId = RelationshipIdentifierText(settings.InsufficientSkillAffliction.Identifier)
	end)
	if not threshold or not multiplier or damageAfflictionId == "" then return nil end

	local skill = nil
	pcall(function() skill = tonumber(rescuer.GetSkillLevel("medical")) end)
	if not skill then return nil end
	local configuredDamage = math.max(0, (threshold - skill) * multiplier)
	local quality = skill >= threshold and "cpr_skilled" or
		(configuredDamage > 0.001 and "cpr_hurt" or "")
	if quality == "" then return nil end

	local beforeStrength = 0
	pcall(function()
		beforeStrength = tonumber(target.CharacterHealth.GetAfflictionStrengthByIdentifier(
			damageAfflictionId, true)) or 0
	end)
	local now = Timer.GetTime()
	local rescuerId = tostring(rescuer.ID or RelationshipCharacterName(rescuer, "rescuer"))
	local targetId = tostring(target.ID or RelationshipCharacterName(target, "target"))
	local pairKey = rescuerId .. ":" .. targetId
	local animationTimer = 0
	pcall(function() animationTimer = tonumber(instance.cprAnimTimer) or 0 end)
	local approximateStart = now - animationTimer
	local session = cprRelationshipSessions[pairKey]
	if not session or math.abs((session.approximateStart or approximateStart) - approximateStart) > 0.5 then
		session = {
			approximateStart = approximateStart,
			recordedSkilled = false,
			recordedHurt = false
		}
		cprRelationshipSessions[pairKey] = session
	end
	session.lastSeen = now
	if quality == "cpr_skilled" and session.recordedSkilled then return nil end
	if quality == "cpr_hurt" and session.recordedHurt then return nil end

	return {
		rescuer = rescuer,
		target = target,
		quality = quality,
		damageAfflictionId = damageAfflictionId,
		beforeStrength = beforeStrength,
		session = session
	}
end

Hook.Patch(
	"Barotrauma.HumanoidAnimController",
	"UpdateCPR",
	{ "System.Single" },
	function(instance, ptable)
		pendingCPRPumps[instance] = PrepareCPRPump(instance)
	end,
	Hook.HookMethodType.Before)

Hook.Patch(
	"Barotrauma.HumanoidAnimController",
	"UpdateCPR",
	{ "System.Single" },
	function(instance, ptable)
		local pending = pendingCPRPumps[instance]
		pendingCPRPumps[instance] = nil
		if not pending then return end
		if pending.quality == "cpr_skilled" and pending.session.recordedSkilled then return end
		if pending.quality == "cpr_hurt" and pending.session.recordedHurt then return end

		if pending.quality == "cpr_hurt" then
			local afterStrength = pending.beforeStrength
			pcall(function()
				afterStrength = tonumber(
					pending.target.CharacterHealth.GetAfflictionStrengthByIdentifier(
						pending.damageAfflictionId, true)) or pending.beforeStrength
			end)
			-- Only remember painful CPR when the configured insufficient-skill
			-- affliction actually increased on the patient.
			if afterStrength <= pending.beforeStrength + 0.001 then return end
		end

		local rescuerName = RelationshipCharacterName(pending.rescuer, "A crewmate")
		local targetName = RelationshipCharacterName(pending.target, "another crewmate")
		local summary = pending.quality == "cpr_hurt" and
			string.format(
				"%s gave %s CPR that was meant to help, but the compressions caused internal damage.",
				rescuerName, targetName) or
			string.format(
				"%s gave %s skilled CPR without injuring them; %s was deeply grateful.",
				rescuerName, targetName, targetName)
		local recorded = AI_NPC.Memories.RecordCrewInteraction(
			pending.rescuer,
			pending.target,
			pending.quality,
			1,
			summary,
			pending.quality == "cpr_hurt" and 0.75 or 0.9)
		if recorded then
			if pending.quality == "cpr_hurt" then
				pending.session.recordedHurt = true
			else
				pending.session.recordedSkilled = true
			end
		end
	end,
	Hook.HookMethodType.After)

function AI_NPC.Memories.BuildMemoryPromptAsync(character, source, msg, conversationContext, callback)
	if type(conversationContext) == "function" then
		callback = conversationContext
		conversationContext = nil
	end
	callback = type(callback) == "function" and callback or function() end
	if not AI_NPC.Config.EnableNPCMemories or not ConfigureMemoryService() then callback("") return end
	local owner = RegisterCharacter(character)
	if not owner then callback("") return end
	local hasMemories = false
	pcall(function() hasMemories = MemoryService.HasMemories(owner.id) end)
	if not hasMemories then callback("") return end

	local query = tostring(msg or "")
	local retrievalContext = BuildRetrievalContext(character, source, conversationContext)
	local function build(vector)
		local ok, packetJson = pcall(function()
			return MemoryService.BuildPromptPacketJson(
				owner.id,
				query,
				vector and json.serialize(vector) or "[]",
				CurrentCampaignStep(),
				5,
				json.serialize(retrievalContext))
		end)
		if ok and packetJson and tostring(packetJson) ~= "" then
			local parsed, packet = pcall(json.parse, tostring(packetJson))
			if parsed and type(packet) == "table" then
				callback(tostring(packet.prompt or ""), {
					selectedMemoryIds = type(packet.selectedMemoryIds) == "table" and packet.selectedMemoryIds or {},
					selectedEventIds = type(packet.selectedEventIds) == "table" and packet.selectedEventIds or {},
					selectedConversationEventIds =
						type(packet.selectedConversationEventIds) == "table" and packet.selectedConversationEventIds or {},
					replySourceEventIds =
						type(packet.replySourceEventIds) == "table" and packet.replySourceEventIds or {},
					banterAnchor = type(packet.banterAnchor) == "table" and packet.banterAnchor or {
						available = false,
						class = "none",
						text = ""
					}
				})
				return
			end
		end

		local fallbackOk, packet = pcall(function()
			return MemoryService.BuildPromptPacket(
				owner.id,
				query,
				vector and json.serialize(vector) or "[]",
				CurrentCampaignStep(),
				5,
				json.serialize(retrievalContext))
		end)
		callback(fallbackOk and tostring(packet or "") or "", {
			selectedMemoryIds = {},
			selectedEventIds = {},
			selectedConversationEventIds = {},
			replySourceEventIds = {},
			banterAnchor = {
				available = fallbackOk and tostring(packet or ""):match("%S") ~= nil,
				class = fallbackOk and tostring(packet or ""):match("%S") and "legacy_prompt" or "none",
				text = fallbackOk and tostring(packet or "") or ""
			}
		})
	end

	local needsEmbedding = false
	pcall(function() needsEmbedding = MemoryService.NeedsQueryEmbedding(owner.id) end)
	if needsEmbedding and AI_NPC.Config.EnableAPI then
		GetEmbeddingAsync(query, function(vector) build(vector) end)
	else
		build(nil)
	end
end

-- Builds one shared, canonical Memory v3 episode for an autonomous exchange.
-- This path is intentionally synchronous: eligibility must be known before the
-- conversation manager applies pair cooldowns or reserves any speakers. It also
-- deliberately avoids a query embedding; the C# service performs its structured
-- notable-event / emitted-interaction passes from the registered participants.
function AI_NPC.Memories.BuildMemoryConversationEpisode(characters, options)
	local unavailable = {
		available = false,
		status = "unavailable",
		reason = "Memory v3 episode service is unavailable",
		sourcePass = "NONE",
		episode = nil
	}
	if not AI_NPC.Config.EnableNPCMemories or not ConfigureMemoryService() then
		return unavailable
	end
	if type(characters) ~= "table" then
		unavailable.reason = "participants must be supplied as a list"
		return unavailable
	end

	local participants, seen = {}, {}
	for _, character in ipairs(characters) do
		local owner = RegisterCharacter(character)
		if owner and not seen[owner.id] and #participants < 3 then
			seen[owner.id] = true
			participants[#participants + 1] = { id = owner.id, name = owner.name }
		end
	end
	if #participants < 2 then
		unavailable.reason = "fewer than two participants could be registered"
		return unavailable
	end

	local ok, raw = pcall(function()
		return MemoryService.BuildMemoryConversationEpisodeJson(
			json.serialize(participants),
			CurrentCampaignStep(),
			CurrentRoundId(),
			json.serialize(type(options) == "table" and options or {}))
	end)
	if not ok then
		unavailable.reason = "Memory v3 episode request failed: " .. tostring(raw)
		return unavailable
	end
	local parsedOk, packet = pcall(json.parse, tostring(raw or ""))
	if not parsedOk or type(packet) ~= "table" then
		unavailable.reason = "Memory v3 episode service returned an invalid packet"
		return unavailable
	end
	packet.available = packet.available == true and type(packet.episode) == "table"
	packet.status = tostring(packet.status or (packet.available and "eligible" or "unavailable"))
	packet.reason = tostring(packet.reason or "")
	packet.sourcePass = tostring(packet.sourcePass or "")
	if not packet.available then packet.episode = nil end
	return packet
end

-- The semantic validator receives the full canonical episode and deterministic
-- plan, but never the realizer prompt. A missing or malformed response is
-- reported distinctly so the caller can fail closed instead of emitting text.
function AI_NPC.Memories.ValidateMemoryConversationTurn(episode, plan, line)
	if not AI_NPC.Config.EnableNPCMemories or not ConfigureMemoryService() then
		return nil, "Memory v3 semantic validator is unavailable"
	end
	if type(episode) ~= "table" or type(plan) ~= "table" then
		return nil, "Memory v3 semantic validation input is incomplete"
	end
	local ok, raw = pcall(function()
		return MemoryService.ValidateMemoryConversationTurnJson(
			json.serialize(episode), json.serialize(plan), tostring(line or ""))
	end)
	if not ok then return nil, "Memory v3 semantic validator failed: " .. tostring(raw) end
	local parsedOk, result = pcall(json.parse, tostring(raw or ""))
	if not parsedOk then
		return nil, "Memory v3 semantic validator returned invalid JSON"
	end
	if type(result) == "boolean" then return { valid = result, errors = {} } end
	if type(result) ~= "table" or type(result.valid) ~= "boolean" then
		return nil, "Memory v3 semantic validator returned an invalid result"
	end
	result.errors = type(result.errors) == "table" and result.errors or
		(type(result.violations) == "table" and result.violations or {})
	return result
end

-- Persists only text that the autonomous emitter actually sanitized and spoke.
-- The C# service stores the utterance occurrence as authoritative while keeping
-- every factual claim inside it attributed-only. Embedding work, if any, stays
-- behind the normal durable queue.
function AI_NPC.Memories.RecordAutonomousConversation(payload)
	if not AI_NPC.Config.EnableNPCMemories or not ConfigureMemoryService() then return false end
	if type(payload) ~= "table" then return false end
	local storedPayload = {}
	for key, value in pairs(payload) do storedPayload[key] = value end
	storedPayload.campaignStep = CurrentCampaignStep()
	storedPayload.roundId = CurrentRoundId()
	local ok, result = pcall(function()
		return MemoryService.RecordAutonomousConversationJson(json.serialize(storedPayload))
	end)
	if not ok or result == false or result == nil or tostring(result) == "" then return false end
	local parsedOk, parsed = pcall(json.parse, tostring(result))
	if not parsedOk or type(parsed) ~= "table" or tostring(parsed.status or "") ~= "stored" then
		return false
	end
	PumpEmbeddingQueue()
	return true
end

-- Returns one structured combat packet for the whole conversation. This avoids
-- the repeated pairwise blocks that previously gave trio prompts contradictory
-- or duplicated evidence, and lets the conversation manager validate ownership.
function AI_NPC.Memories.BuildCombatBanterPacket(characters, query, activeSpeciesIds)
	if not AI_NPC.Config.EnableNPCMemories or not ConfigureMemoryService() then
		return { available = false, prompt = "", participants = {} }
	end
	if type(characters) ~= "table" then
		return { available = false, prompt = "", participants = {} }
	end

	local ownerIds = {}
	local seen = {}
	for _, character in ipairs(characters) do
		local owner = RegisterCharacter(character)
		if owner and not seen[owner.id] and #ownerIds < 3 then
			seen[owner.id] = true
			ownerIds[#ownerIds + 1] = owner.id
		end
	end
	if #ownerIds < 2 then
		return { available = false, prompt = "", participants = {} }
	end
	local speciesIds = {}
	local speciesSeen = {}
	for _, value in ipairs(type(activeSpeciesIds) == "table" and activeSpeciesIds or {}) do
		local id = tostring(value or "")
		if id ~= "" and not speciesSeen[id] and #speciesIds < 2 then
			speciesSeen[id] = true
			speciesIds[#speciesIds + 1] = id
		end
	end

	local ok, raw = pcall(function()
		return MemoryService.BuildCombatBanterPacketJson(
			json.serialize(ownerIds), json.serialize(speciesIds),
			tostring(query or ""), CurrentCampaignStep())
	end)
	if ok then
		local parsedOk, packet = pcall(json.parse, tostring(raw or ""))
		if parsedOk and type(packet) == "table" then return packet end
	end

	return { available = false, prompt = "", participants = {} }
end

function AI_NPC.Memories.WriteTraceAsync(character, source, msg, callback)
	callback = callback or function() end
	if not AI_NPC.Config.EnableNPCMemories or not ConfigureMemoryService() then
		callback(nil, "NPC memories are disabled or unavailable.")
		return
	end
	local owner = RegisterCharacter(character)
	if not owner then
		callback(nil, "Could not register the selected character.")
		return
	end

	local query = tostring(msg or "")
	local retrievalContext = BuildRetrievalContext(character, source)
	local function write(vector)
		local ok, result = pcall(function()
			return MemoryService.WriteMemoryTrace(
				owner.id,
				query,
				vector and json.serialize(vector) or "[]",
				CurrentCampaignStep(),
				5,
				json.serialize(retrievalContext))
		end)
		local path = ok and tostring(result or "") or ""
		if path == "" then
			callback(nil, ok and "The memory trace could not be written." or tostring(result))
			return
		end
		callback(path, nil)
	end

	local needsEmbedding = false
	pcall(function() needsEmbedding = MemoryService.NeedsQueryEmbedding(owner.id) end)
	if needsEmbedding and AI_NPC.Config.EnableAPI then
		GetEmbeddingAsync(query, function(vector) write(vector) end)
	else
		write(nil)
	end
end

function AI_NPC.Memories.WriteValidation(character)
	if not AI_NPC.Config.EnableNPCMemories or not ConfigureMemoryService() then
		return nil, "NPC memories are disabled or unavailable."
	end
	local ownerId = ""
	if character then
		local owner = RegisterCharacter(character)
		if not owner then return nil, "Could not register the selected character." end
		ownerId = owner.id
	end

	local ok, result = pcall(function()
		return MemoryService.WriteMemoryValidation(ownerId)
	end)
	local path = ok and tostring(result or "") or ""
	if path == "" then
		return nil, ok and "The memory validation report could not be written." or tostring(result)
	end
	return path, nil
end

function AI_NPC.Memories.BuildValidationPreview(character)
	if not AI_NPC.Config.EnableNPCMemories or not ConfigureMemoryService() then
		return nil, "NPC memories are disabled or unavailable."
	end
	local ownerId = ""
	if character then
		local owner = RegisterCharacter(character)
		if not owner then return nil, "Could not register the selected character." end
		ownerId = owner.id
	end

	-- The settings dashboard consumes the read-only report directly from C#.
	-- WriteValidation remains separate for the explicit console diagnostic.
	local ok, result = pcall(function()
		return MemoryService.ValidateMemoryStateJson(ownerId)
	end)
	local raw = ok and tostring(result or "") or ""
	if raw == "" then
		return nil, ok and "The memory validation returned no data." or tostring(result)
	end
	return raw, nil
end

function AI_NPC.Memories.WriteReflectionSelectionTrace(character)
	if not AI_NPC.Config.EnableNPCMemories or not ConfigureMemoryService() then
		return nil, "NPC memories are disabled or unavailable."
	end
	local owner = RegisterCharacter(character)
	if not owner then return nil, "Could not register the selected character." end

	local ok, result = pcall(function()
		return MemoryService.WriteReflectionSelectionTrace(owner.id, CurrentRoundId())
	end)
	local path = ok and tostring(result or "") or ""
	if path == "" then
		return nil, ok and "The reflection selection trace could not be written." or tostring(result)
	end
	return path, nil
end

function AI_NPC.Memories.BuildReflectionSelectionPreview(character)
	if not AI_NPC.Config.EnableNPCMemories or not ConfigureMemoryService() then
		return nil, "NPC memories are disabled or unavailable."
	end
	local owner = RegisterCharacter(character)
	if not owner then return nil, "Could not register the selected character." end

	-- This JSON string is returned directly from C# and parsed by the settings
	-- screen; unlike the diagnostic trace command, it never touches the save folder.
	local ok, result = pcall(function()
		return MemoryService.BuildReflectionSelectionPreviewJson(owner.id, CurrentRoundId())
	end)
	local raw = ok and tostring(result or "") or ""
	if raw == "" then
		return nil, ok and "The reflection preview returned no data." or tostring(result)
	end
	return raw, nil
end

function AI_NPC.Memories.RemoveMemories(character, level)
	if level ~= nil then return end
	local owner = CharacterIdentity(character)
	if owner then
		activeOrders[owner.id] = nil
		orderReportContextStacks[owner.id] = nil
	end
	if owner and MemoryService then pcall(function() MemoryService.RemoveOwner(owner.id) end) end
	local legacyPath = owner and owner.directory ~= "" and (owner.directory .. "/memories.json") or nil
	if legacyPath and File.Exists(legacyPath) then File.Delete(legacyPath) end
	PrintMemoryDebugInfo("Deleted all memories for " .. tostring(character.Name) .. ".")
end

function AI_NPC.Memories.GetStatus()
	if not MemoryService then return "MemoryV2 C# service is unavailable." end
	if not ConfigureMemoryService() then return "MemoryV2 is waiting for an active campaign or round." end
	local ok, status = pcall(function() return MemoryService.GetStatusJson() end)
	return ok and tostring(status or "") or ("MemoryV2 status failed: " .. tostring(status))
end

function AI_NPC.Memories.GetOwnerInspection(character, maxItems)
	if not MemoryService then return nil, "MemoryV2 C# service is unavailable." end
	if not ConfigureMemoryService() then
		return nil, "MemoryV2 is waiting for an active campaign or round."
	end
	-- Registration refreshes the display name before the dashboard reads this owner.
	local owner = RegisterCharacter(character)
	if not owner then return nil, "Could not identify the selected crewmate." end
	local ok, result = pcall(function()
		return MemoryService.GetOwnerMemoryInspectionJson(
			owner.id,
			math.max(1, math.min(100, math.floor(tonumber(maxItems) or 60))))
	end)
	local raw = ok and tostring(result or "") or ""
	if raw == "" then
		return nil, ok and "The memory inspection returned no data." or tostring(result)
	end
	return raw, nil
end

local function ClearRoundMemoryState()
	activeOrders = {}
	orderReportContextStacks = {}
	combatDeathOrdinals = {}
	handledCombatDeathKeys = {}
	cprRelationshipSessions = {}
	pendingCPRPumps = {}
	embeddingPumpBusy = false
end

function AI_NPC.Memories.ScheduleTemporarySessionCleanup(saveDirectory)
	local directory = tostring(saveDirectory or "")
	if directory == "" then return false end
	if temporaryCleanupDirectory == directory then return true end
	if not MemoryService then return false end
	local ok, handled = pcall(function()
		return MemoryService.ScheduleTemporarySessionCleanup(directory)
	end)
	if ok and handled == true then
		temporaryCleanupDirectory = directory
		return true
	end
	return false
end

local function FinishRoundOrders()
	local activeOwnerIds = {}
	for ownerId in pairs(activeOrders) do table.insert(activeOwnerIds, ownerId) end
	for _, ownerId in ipairs(activeOwnerIds) do
		FinishActiveOrderByOwner(ownerId, nil, "round_end")
	end
	orderReportContextStacks = {}
end

local function BeginCurrentEpisode()
	if AI_NPC.Config.EnableNPCMemories ~= true and
		AI_NPC.Config.EnableConversationSessionMemory ~= true
	then
		return false
	end
	if not ConfigureMemoryService() then return false end
	local ok, result = pcall(function()
		return MemoryService.BeginEpisode(CurrentRoundId())
	end)
	episodeStarted = ok and result == true
	if episodeStarted then
		episodeAwaitingSave = false
	end
	if not ok then
		Utils.PrintErrorText("MemoryV2 could not begin the current episode: " .. tostring(result))
	end
	return episodeStarted
end

local function IsAcceptedCampaignTransition(transitionType)
	local transitionName = tostring(transitionType or "")
	return transitionName ~= ""
		and transitionName ~= "0"
		and transitionName ~= "None"
		and not transitionName:match("%.None$")
end

local function RollbackCurrentEpisode(errorContext)
	ClearRoundMemoryState()
	pendingReflectionRoundId = ""
	pendingReflectionVoiceContexts = {}
	local ok, result = pcall(function() return MemoryService.RollbackEpisode() end)
	if not ok or result ~= true then
		Utils.PrintErrorText(errorContext .. ": " .. tostring(result))
	end
	episodeStarted = false
	episodeAwaitingSave = false
end

local function NormalizeSavePath(path)
	return string.lower(tostring(path or ""):gsub("\\", "/"):gsub("/+$", ""))
end

Hook.Patch(
	"Barotrauma.CampaignMode",
	"End",
	{ "Barotrauma.CampaignMode+TransitionType" },
	function(instance, ptable)
		if campaignDecisionObserved or not MemoryService or not episodeStarted then return end
		campaignDecisionObserved = true

		if IsAcceptedCampaignTransition(ptable["transitionType"]) then
			FinishRoundOrders()
			pcall(function() MemoryService.FlushAllConversationBuffers() end)
			if AI_NPC.Config.EnableNPCMemories then
				local advanced, result = pcall(function()
					return MemoryService.AdvanceCrewRelationshipsAfterMission(
						CurrentCampaignStep(),
						CurrentRoundId())
				end)
				if not advanced then
					Utils.PrintErrorText(
						"MemoryV2 could not advance mission relationship decay: " .. tostring(result))
				end
			end
			if MemoryReflectionsEnabled() then
				pendingReflectionRoundId = CurrentRoundId()
				pendingReflectionVoiceContexts = CaptureReflectionVoiceContexts()
			else
				pendingReflectionRoundId = ""
				pendingReflectionVoiceContexts = {}
			end
			episodeAwaitingSave = true
			PrintMemoryDebugInfo("Accepted episode is waiting for the campaign save.")
		else
			RollbackCurrentEpisode("MemoryV2 could not roll back the abandoned episode")
		end
	end,
	Hook.HookMethodType.Before)

Hook.Patch(
	"Barotrauma.SaveUtil",
	"CompressDirectory",
	{ "System.String", "System.String" },
	function(instance, ptable)
		if not episodeAwaitingSave or not episodeStarted or not MemoryService then return end
		if not (Game.GameSession and Game.GameSession.Campaign and Game.GameSession.DataPath) then return end

		local outputPath = NormalizeSavePath(ptable["sOutFile"])
		local campaignSavePath = NormalizeSavePath(SafeMemoryText(function()
			return Game.GameSession.DataPath.SavePath
		end))
		if outputPath == "" or campaignSavePath == "" or outputPath ~= campaignSavePath then return end

		local ok, result = pcall(function() return MemoryService.CommitEpisode() end)
		if not ok or result ~= true then
			Utils.PrintErrorText("MemoryV2 could not commit the saved episode: " .. tostring(result))
			return
		end

		episodeStarted = false
		episodeAwaitingSave = false
		PrintMemoryDebugInfo("Episode committed with the campaign save.")
		local reflectionRoundId = pendingReflectionRoundId
		local reflectionVoiceContexts = pendingReflectionVoiceContexts
		pendingReflectionRoundId = ""
		pendingReflectionVoiceContexts = {}
		if reflectionRoundId ~= "" then
			Timer.Wait(function()
				QueueCommittedRoundReflections(reflectionRoundId, reflectionVoiceContexts)
			end, 1)
		end
	end,
	Hook.HookMethodType.After)

Hook.Add("roundStart", "AI_NPC.MemoryV2RoundStart", function()
	if episodeStarted and MemoryService then
		RollbackCurrentEpisode("MemoryV2 could not roll back the previous unsaved episode")
	else
		ClearRoundMemoryState()
	end
	campaignDecisionObserved = false
	episodeStarted = false
	episodeAwaitingSave = false
	if BeginCurrentEpisode() then PumpEmbeddingQueue() end
end)

Hook.Add("roundEnd", "AI_NPC.MemoryV2RoundEnd", function()
	if not MemoryService then return end
	if not (Game.GameSession and Game.GameSession.Campaign) then
		local temporaryDirectory = SaveData.CurrentSaveDirectory
		ClearRoundMemoryState()
		AI_NPC.Memories.ScheduleTemporarySessionCleanup(temporaryDirectory)
		episodeStarted = false
		episodeAwaitingSave = false
		return
	end
end)

if Game.GameSession then
	if BeginCurrentEpisode() then PumpEmbeddingQueue() end
end

local function CombatEntityName(entity, fallback)
	local name = ""
	pcall(function() name = tostring(entity and entity.Name or "") end)
	if name == "" then name = tostring(fallback or "") end
	return name
end

local function CombatItemIdentity(item)
	if not item then return "unarmed", "unarmed" end
	local name = ""
	local identifier = ""
	pcall(function() name = tostring(item.Name or "") end)
	pcall(function()
		if name == "" and item.Prefab and item.Prefab.Name then name = tostring(item.Prefab.Name.Value or item.Prefab.Name) end
		if item.Prefab and item.Prefab.Identifier then identifier = tostring(item.Prefab.Identifier.Value or item.Prefab.Identifier) end
	end)
	if name == "" then name = "unarmed" end
	if identifier == "" then identifier = string.lower(name):gsub("[%s%p%c]+", "_") end
	return name, identifier
end

local function ResolveCombatWeapon(causeOfDeath)
	local damageSource = causeOfDeath and causeOfDeath.DamageSource or nil
	local weaponItem = nil
	local isItem = false
	if damageSource then
		pcall(function() isItem = LuaUserData.IsTargetType(damageSource, "Barotrauma.Item") end)
	end
	if isItem then
		weaponItem = damageSource
		pcall(function()
			local projectile = damageSource.GetComponent(Components.Projectile)
			if projectile and projectile.Launcher then weaponItem = projectile.Launcher end
		end)
	end

	local turretKill = false
	if weaponItem then
		pcall(function()
			if Components and Components.Turret then
				turretKill = weaponItem.GetComponent(Components.Turret) ~= nil
			end
		end)
	end
	local weaponName, weaponIdentifier = CombatItemIdentity(weaponItem)
	return weaponName, weaponIdentifier, turretKill
end

local function IsCombatWitness(witness, victim, killer, turretKill)
	local isCrewObserver = witness and (witness.IsBot == true or witness.IsPlayer == true)
	if not witness or witness == victim or not witness.IsHuman or not isCrewObserver or
	   not witness.IsOnPlayerTeam or witness.IsDead or witness.Removed then
		return false
	end
	local witnessPos = witness.WorldPosition
	local victimPos = victim and victim.WorldPosition or nil
	if not witnessPos or not victimPos then return false end
	local dx = witnessPos.X - victimPos.X
	local dy = witnessPos.Y - victimPos.Y
	if dx * dx + dy * dy > 6000 * 6000 then return false end

	local sameHull = witness.CurrentHull ~= nil and witness.CurrentHull == victim.CurrentHull
	if sameHull then return true end
	local sameTurretRoom = turretKill and killer and witness.CurrentHull ~= nil and
		witness.CurrentHull == killer.CurrentHull
	if sameTurretRoom then return true end
	local canSee = false
	pcall(function() canSee = witness.CanSeeTarget(victim) end)
	return canSee == true
end

local function IsRelationshipTargetType(value, typeName)
	if not value then return false end
	local ok, result = pcall(function()
		return LuaUserData.IsTargetType(value, typeName)
	end)
	return ok and result == true
end

local function ResolveCombatTargetCharacter(character)
	if not character or not character.AIController then return nil end
	local controller = character.AIController

	if IsRelationshipTargetType(controller, "Barotrauma.EnemyAIController") then
		if not EnemyAIControllerService then return nil end
		local selectedEntity = nil
		pcall(function()
			local selectedTarget = controller.SelectedAiTarget
			selectedEntity = selectedTarget and selectedTarget.Entity or nil
		end)
		if not selectedEntity then return nil end

		-- A selected target alone may be a passive point of interest or something
		-- the creature is fleeing. Vanilla's chase query is the authoritative
		-- distinction between those states and an actual armed-assistance case.
		local chased = false
		local chaseCheckOk = pcall(function()
			chased = EnemyAIControllerService.IsTargetBeingChasedBy(
				selectedEntity,
				character) == true
		end)
		return chaseCheckOk and chased and selectedEntity or nil
	end

	if not IsRelationshipTargetType(controller, "Barotrauma.HumanAIController") then return nil end

	-- Hostile human AI exposes the person it is attacking through an active
	-- AIObjectiveCombat. Walk the live subobjective chain, but do not interpret
	-- generic selected targets or noncombat objectives as aggression.
	local objective = nil
	pcall(function()
		objective = controller.ObjectiveManager.CurrentObjective
	end)
	for _ = 1, 6 do
		if not objective then break end
		if IsRelationshipTargetType(objective, "Barotrauma.AIObjectiveCombat") then
			local enemy = nil
			pcall(function() enemy = objective.Enemy end)
			if enemy then return enemy end
		end
		local child = nil
		pcall(function() child = objective.CurrentSubObjective end)
		if not child or child == objective then break end
		objective = child
	end
	return nil
end

local function CharacterHealthPercentage(character)
	local percentage = nil
	pcall(function() percentage = tonumber(character.HealthPercentage) end)
	if percentage then return percentage end
	local vitality = nil
	local maxVitality = nil
	pcall(function()
		vitality = tonumber(character.Vitality)
		maxVitality = tonumber(character.MaxVitality)
	end)
	if vitality and maxVitality and maxVitality > 0 then
		return vitality / maxVitality * 100
	end
	return nil
end

local function ResolveArmedAssistanceTarget(victim, killer)
	if not victim or not killer or victim == killer then return nil end
	if victim.IsOnPlayerTeam == true then return nil end
	if killer.IsHuman ~= true or killer.IsBot ~= true or killer.IsOnPlayerTeam ~= true then return nil end

	local assisted = ResolveCombatTargetCharacter(victim)
	if not assisted or assisted == killer or assisted == victim then return nil end
	local isEligibleBot = false
	pcall(function()
		isEligibleBot = assisted.IsHuman == true and assisted.IsBot == true and
			assisted.IsOnPlayerTeam == true and assisted.IsDead ~= true and assisted.Removed ~= true
	end)
	if not isEligibleBot then
		return nil
	end
	local healthPercentage = CharacterHealthPercentage(assisted)
	if not healthPercentage or healthPercentage >= 50 then return nil end
	return assisted
end

local function RecordCombatKillMemory(victim)
	if not AI_NPC.Config.EnableNPCMemories or not MemoryService or not victim then return false end
	local causeOfDeath = victim.CauseOfDeath
	local killer = causeOfDeath and causeOfDeath.Killer or nil
	if not killer or killer == victim then return false end
	local killerName = CombatEntityName(killer, "Unknown attacker")
	if killerName == "" then return false end

	local killerOwner = nil
	if killer.IsHuman and killer.IsOnPlayerTeam then killerOwner = RegisterCharacter(killer) end
	local weaponName, weaponIdentifier, turretKill = ResolveCombatWeapon(causeOfDeath)
	local assistedCharacter = ResolveArmedAssistanceTarget(victim, killer)
	local witnessOwners = {}
	local witnessOwnerIds = {}
	local function AddWitnessOwner(witness)
		local owner = RegisterCharacter(witness)
		if not owner or witnessOwnerIds[owner.id] or (killerOwner and owner.id == killerOwner.id) then return end
		witnessOwnerIds[owner.id] = true
		table.insert(witnessOwners, owner)
	end
	for witness in Character.CharacterList do
		if witness ~= killer and IsCombatWitness(witness, victim, killer, turretKill) then
			AddWitnessOwner(witness)
		end
	end
	-- The crewmate being saved is a direct participant and therefore receives
	-- the normal witnessed-kill combat update even if line of sight is lost at
	-- the exact death boundary.
	if assistedCharacter then AddWitnessOwner(assistedCharacter) end
	if not killerOwner and #witnessOwners == 0 then return false end

	local victimName = CombatEntityName(victim, "Unknown creature")
	local victimSpecies = ""
	pcall(function() victimSpecies = tostring(victim.SpeciesName.Value or victim.SpeciesName) end)
	if victimSpecies == "" then victimSpecies = string.lower(victimName):gsub("[%s%p%c]+", "_") end
	pcall(function()
		local entry = AI_NPC.Bestiary and AI_NPC.Bestiary.ResolveCharacter and
			AI_NPC.Bestiary.ResolveCharacter(victim)
		if entry and tostring(entry.Name or "") ~= "" then victimName = tostring(entry.Name) end
	end)
	local victimMaxVitality = 0
	pcall(function() victimMaxVitality = tonumber(victim.MaxVitality) or 0 end)
	local victimCombatStrength = 0
	pcall(function()
		if victim.AIController then
			victimCombatStrength = tonumber(victim.AIController.CombatStrength) or 0
		end
	end)

	local victimId = tostring(victim.ID or victimName)
	combatDeathOrdinals[victimId] = (combatDeathOrdinals[victimId] or 0) + 1
	local deathKey = CurrentRoundId() .. ":" .. victimId .. ":" .. tostring(combatDeathOrdinals[victimId])
	local ok, eventId = pcall(function()
		return MemoryService.RecordCombatKill(
			deathKey,
			killerOwner and killerOwner.id or "",
			killerName,
			json.serialize(witnessOwners),
			victimName,
			victimSpecies,
			weaponName,
			weaponIdentifier,
			turretKill,
			victimMaxVitality,
			victimCombatStrength,
			CurrentCampaignStep(),
			CurrentRoundId())
	end)
	if not ok then
		Utils.PrintErrorText("MemoryV2 combat kill recording failed: " .. tostring(eventId))
		return false
	end
	if not eventId or tostring(eventId) == "" then return false end
	PrintMemoryDebugInfo(string.format(
		"Recorded combat kill killer=%s victim=%s weapon=%s turret=%s health=%.1f combatStrength=%.1f witnesses=%d event=%s",
		killerName, victimName, weaponName, tostring(turretKill), victimMaxVitality,
		victimCombatStrength, #witnessOwners, tostring(eventId)))
	if assistedCharacter and killerOwner then
		local assistedName = CombatEntityName(assistedCharacter, "a badly injured crewmate")
		local assistanceSummary = string.format(
			"%s came to %s's armed assistance and killed %s, which was targeting %s while %s was badly injured.",
			killerName,
			assistedName,
			victimName,
			assistedName,
			assistedName)
		AI_NPC.Memories.RecordCrewInteraction(
			killer,
			assistedCharacter,
			"armed_assistance",
			1,
			assistanceSummary,
			0.9,
			{tostring(eventId)})
	end
	return tostring(eventId)
end

-- Builds a string containing information about a character's cause of death.
-- Note: May not work for custom afflictions if they don't follow similar format for their cause of death descriptions.
local function BuildDeathMemory(name, causeText, weaponName, killerName)

    -- All of the vanilla cause of death texts.
    --[[Died of internal injuries.
    Bled to death.
    Burned to death.
    Suffocated.
    Bled to death.
    Crushed by water pressure.
    Taken over by a husk parasite.
    Died of alcohol poisoning.
    Died of opiate withdrawal.
    Died of opiate overdose.
    Shot to death.
    Died of morbusine poisoning.
    Died of sufforin poisoning.
    Died of cyanide poisoning.
    Died of blunt force trauma.
    Died of lacerations.
    Mauled to death.
    Perished as a result of internal organ failure.
    Succumbed to deep tissue injuries.
    Choked on vomit.
    Stared to death by a Watcher.
    The Reaper took his toll.]]--

    if not causeText or causeText == "" then
        causeText = "died from unknown causes"
    end

    local cleaned = causeText:gsub("[%.%s]+$", "")
    local lower = cleaned:lower()

    local base

    if lower:match("^died of") or lower:match("^succumbed to") or lower:match("^perished") then
        -- Cause already has a suitable verb phrase.
        base = string.format("%s %s", name, lower)
    elseif lower:match(" to death$") or lower:match(" suffocated$") or lower:match("^choked ") or lower:match("^shot ") or lower:match("^stared ") or lower:match("^mauled ") then
        base = string.format("%s was %s", name, lower)
    elseif lower:match(" by ") or lower:match(" with ") or not lower:find(" ") then
        base = string.format("%s was %s", name, lower)
    else
        -- Fallback.
        base = string.format("%s died of %s", name, lower)
    end

    if weaponName and weaponName ~= "" then
        base = base .. string.format(" with a %s", weaponName)
    end

    if killerName and killerName ~= "" then
        base = base .. string.format(" by %s", killerName)
    end

    return base .. "."
end

-- Hook for recording character death memories.
local function CharacterDeathHookKey(character)
	return CurrentRoundId() .. ":" .. tostring(character and character.ID or "unknown")
end

Hook.Patch(
	"Barotrauma.Character",
	"Revive",
	{ "System.Boolean", "System.Boolean" },
	function(instance, ptable)
		-- A revived character may die legitimately again in the same round. Keep
		-- the per-character hook guard, but start a new death generation here;
		-- combatDeathOrdinals still gives the C# event its distinct idempotency key.
		handledCombatDeathKeys[CharacterDeathHookKey(instance)] = nil
	end,
	Hook.HookMethodType.After)

Hook.Add("character.death", "AI_NPC.SaveCharacterDeathMemory", function(character)
    if not AI_NPC.Config.EnableNPCMemories then return end
	local deathHookKey = CharacterDeathHookKey(character)
	if handledCombatDeathKeys[deathHookKey] then return end
	handledCombatDeathKeys[deathHookKey] = true
	RecordCombatKillMemory(character)
	local wasPlayerCrew = false
	pcall(function()
		wasPlayerCrew = character ~= nil and character.IsHuman == true and
			character.IsOnPlayerTeam == true and
			(character.IsBot == true or character.IsPlayer == true)
	end)
	if not wasPlayerCrew then return end

    local living_crew = {}
    for entity in Character.GetFriendlyCrew(character) do
        if entity ~= character and entity.IsHuman and entity.IsOnPlayerTeam and not entity.IsDead and
           not entity.Removed and (entity.IsBot == true or entity.IsPlayer == true) then
            table.insert(living_crew, entity)
        end
    end

    if #living_crew > 0 then
        local killername = ""
        if character.CauseOfDeath and character.CauseOfDeath.Killer and string.len(character.CauseOfDeath.Killer.Name) > 0 then
            killername = character.CauseOfDeath.Killer.Name
        end

        local weapon = ""
        local resolvedWeapon = ResolveCombatWeapon(character.CauseOfDeath)
        if resolvedWeapon and resolvedWeapon ~= "unarmed" then weapon = string.lower(resolvedWeapon) end

        local affliction_description = ""
        if character.CauseOfDeath and character.CauseOfDeath.Affliction and character.CauseOfDeath.Affliction.CauseOfDeathDescription 
          and string.len(character.CauseOfDeath.Affliction.CauseOfDeathDescription.Value) > 0 
          and character.CauseOfDeath.Affliction.Identifier ~= "reaperstax" then
            affliction_description = character.CauseOfDeath.Affliction.CauseOfDeathDescription.Value
        end

        local memory = BuildDeathMemory(character.Name, affliction_description, weapon, killername);
        local current_level = Game.GameSession and Game.GameSession.Campaign and Game.GameSession.Campaign.TotalPassedLevels or 0
        AI_NPC.Memories.AddSharedMemoryAsync(living_crew, memory, "P", "E", current_level, character)
    end
end)
