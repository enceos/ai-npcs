--[[
	AI NPC
--]]

-- Lets this run if on the server-side, if it's multiplayer, doesn't let it run on the client, and if it's singleplayer, lets it run on the client.
if CLIENT and Game.IsMultiplayer then return end

local Missions = AI_NPC.Missions
local Orders = AI_NPC.Orders
local Utils = AI_NPC.Utils
local SaveData = AI_NPC.SaveData
local Profiles = AI_NPC.Profiles
local Memories = AI_NPC.Memories
local TextToSpeech = AI_NPC.TextToSpeech
local Conversations = AI_NPC.Conversations
local Reactions = AI_NPC.Reactions
local AI_Providers = AI_NPC.AI_Providers

local RoleParser = AI_NPC.RoleParser

-- AI_NPC.lua loads before the autonomous manager, so every integration point
-- resolves it dynamically when traffic actually occurs.
local function NotifyAutonomousBanter(methodName)
	local manager = AI_NPC.AutonomousConversations
	local method = manager and manager[methodName] or nil
	if type(method) ~= "function" then return false end
	local ok, result = pcall(method)
	return ok and result ~= false
end

-- Register HumanPrefab so that SpawnPointTags can be accessed.
LuaUserData.RegisterType("Barotrauma.HumanPrefab")
-- Register NPCPersonalityTrait so that it can be read.
LuaUserData.RegisterType("Barotrauma.NPCPersonalityTrait")

-- Make private field prevAiChatMessages accessible to help regulate NPC speech.
LuaUserData.MakeFieldAccessible(Descriptors["Barotrauma.AICharacter"], "prevAiChatMessages")

-- For accessing conversation data and blocking random conversations.
LuaUserData.MakeMethodAccessible(Descriptors["Barotrauma.CrewManager"], "CreateRandomConversation")
-- Attempted to do it through Lua, but I could not get access to the methods to clear/modify the conversation.
--LuaUserData.MakeFieldAccessible(Descriptors["Barotrauma.CrewManager"], "pendingConversationLines")

-- For overriding character issues speech like "Help! I am bleeding!".
LuaUserData.MakeMethodAccessible(Descriptors["Barotrauma.HumanAIController"], "SpeakAboutIssues")

--LuaUserData.MakeFieldAccessible(Descriptors["Barotrauma.Location"], "loadedMissions")
LuaUserData.RegisterType("Barotrauma.ConversationAction")
LuaUserData.RegisterType("Barotrauma.MissionAction")

-- C# Class for taking screenshot of room, for including in Chat prompts.
-- Screenshot code only works client-side.
local RoomOnlyScreenshot = nil
if CLIENT then
	-- VisionCapture may already have registered this type earlier in the common
	-- client/server load path. Registration is best-effort; binding the existing
	-- static type is the operation that determines actual availability.
	pcall(LuaUserData.RegisterType, "AI_NPCs.RoomOnlyScreenshot")
	local screenshotBound, screenshotStaticOrError = pcall(
		LuaUserData.CreateStatic, "AI_NPCs.RoomOnlyScreenshot", true)
	if screenshotBound then
		RoomOnlyScreenshot = screenshotStaticOrError
		pcall(function()
			RoomOnlyScreenshot.DebugLog = AI_NPC.Config and AI_NPC.Config.DebugVision == true
		end)
	else
		-- Vision is optional; keep chat usable when the client C# type did not load.
		Utils.PrintDebugInfo("Room screenshot support unavailable: " .. tostring(screenshotStaticOrError), "DebugVision")
	end
end

-- For Crew/Friendly check.
local HumanAIController = LuaUserData.CreateStatic("Barotrauma.HumanAIController", false)

-- Table to store data about when each character last spoke through AI.
local CharacterSpeechInfo = {}
local LastSpeech = 0.0
local SpeechSkipDebugLastTime = {}
-- Session-wide audio queues are populated later in this file. The forward
-- predicate lets speaker reservation reject a bot whose prior recital audio is
-- still playing or waiting to play.
local AutonomousSpeechAudioQueues = {}
local HasPendingAutonomousSpeechAudio = function(_) return false end
local AutonomousSpeechAudioTokenSequence = 0
local AutonomousSpeechAudioJobSequence = 0

local function EnsureCharacterSpeechInfo(character)
	if not CharacterSpeechInfo[character.Name] then
		CharacterSpeechInfo[character.Name] = {
			IsSpeaking = false,
			LastSpeech = 0.0,
			AutonomousSessionId = nil
		}
	end
	return CharacterSpeechInfo[character.Name]
end

-- Autonomous conversations reserve both bots for the whole five-line exchange.
-- Normal player/order speech cancels the manager first, then uses these same
-- speech flags, so operational dialogue always has priority.
function AI_NPC.Globals.IsCharacterAvailableForAutonomousSpeech(character)
	if not character then return false end
	local info = EnsureCharacterSpeechInfo(character)
	local now = Timer.GetTime()
	return not info.IsSpeaking
		and not HasPendingAutonomousSpeechAudio(character)
		and now - (tonumber(info.LastSpeech) or 0) >= 5.0
		and now - LastSpeech >= 2.0
end

function AI_NPC.Globals.TryReserveAutonomousSpeakers(sessionId, characters)
	if not sessionId or type(characters) ~= "table" then return false end
	for _, character in ipairs(characters) do
		if not character then return false end
		local info = EnsureCharacterSpeechInfo(character)
		if HasPendingAutonomousSpeechAudio(character) or
			(info.IsSpeaking and info.AutonomousSessionId ~= sessionId)
		then
			return false
		end
	end
	for _, character in ipairs(characters) do
		local info = EnsureCharacterSpeechInfo(character)
		info.IsSpeaking = true
		info.AutonomousSessionId = sessionId
	end
	return true
end

function AI_NPC.Globals.ReleaseAutonomousSpeakers(sessionId, characters)
	if type(characters) ~= "table" then return end
	for _, character in ipairs(characters) do
		if character and CharacterSpeechInfo[character.Name] then
			local info = CharacterSpeechInfo[character.Name]
			if info.AutonomousSessionId == sessionId then
				info.IsSpeaking = false
				info.AutonomousSessionId = nil
			end
		end
	end
	-- A character can be renamed while an async request is pending. Clear any
	-- reservation carrying this session id even if its original name key is no
	-- longer reachable through the character object.
	for _, info in pairs(CharacterSpeechInfo) do
		if info.AutonomousSessionId == sessionId then
			info.IsSpeaking = false
			info.AutonomousSessionId = nil
		end
	end
end

local function SpeakPendingOrderReport(source, character, chatType)
	if not Orders or not Orders.ConsumeNaturalOrderReport then return false end
	local report = Orders.ConsumeNaturalOrderReport(character)
	if not report then return false end

	local speechInfo = EnsureCharacterSpeechInfo(character)
	speechInfo.IsSpeaking = false

	if not report.chatType then
		report.chatType = chatType
	end
	Orders.SpeakNaturalOrderReport(character, report, true, source)

	return true
end

local function HandleOrderResponse(source, character, msg, chatType, orderPrompt, png_b64)
	if SpeakPendingOrderReport(source, character, chatType) then
		-- A new order supersedes every pending direct exchange owned by this bot,
		-- even when another player started the older conversation.
		Memories.CloseDirectConversation(character, nil, "new_order")
		return
	end
	if orderPrompt and #orderPrompt > 0 then
		Memories.CloseDirectConversation(character, nil, "new_order")
		local speechInfo = EnsureCharacterSpeechInfo(character)
		speechInfo.IsSpeaking = false
		return
	end
	local conversationContext = Memories.BeginConversationExchange(character, source, msg)
	Memories.BuildMemoryPromptAsync(character, source, msg, conversationContext, function(memoryPrompt, memoryContext)
		-- Memory retrieval is asynchronous. A newer utterance may supersede this
		-- exchange before retrieval finishes, so do not even prepare/send its LLM
		-- request when the exchange token is no longer current.
		if type(conversationContext) == "table" and
			not Memories.IsConversationExchangeCurrent(conversationContext)
		then
			return
		end
		AI_NPC.Globals.ProcessPlayerSpeach(
			source, character, msg, chatType, 0, orderPrompt, memoryPrompt, png_b64,
			memoryContext, conversationContext)
	end)
end

-- Runs player input through OpenAI's moderation API first to check that it will not be flagged for violating OpenAI's usage policies.
-- Only used if endpoint is set to OpenAI and the Moderation configuration setting is enabled.
local function ModerateInput(source, msg, character, chatType, png_b64, orderMessage, forceNoOrderChat)
	-- Natural-address routing keeps the visible/chat text intact, but the
	-- Orders classifier receives the locally stripped command text.
	local ordersMsg = type(orderMessage) == "string" and orderMessage or msg
	local sameCrew = HumanAIController.IsFriendly(source, character, true) -- Checks only same team.
	if not sameCrew then
		if HumanAIController.IsFriendly(source, character, false) and character.HumanPrefab and character.HumanPrefab.Identifier == "hostage" then
			sameCrew = true
		end
	end
	local function ResolveOrderOrChat()
		if forceNoOrderChat then
			HandleOrderResponse(source, character, msg, chatType, "", png_b64)
			return
		end
		Orders.DetermineOrder(source, character, ordersMsg, chatType, function(orderPrompt)
			HandleOrderResponse(source, character, msg, chatType, orderPrompt, png_b64)
		end)
	end

	local ModerationProvider = AI_NPC.AI_Providers.CreateForPurpose("moderation")

	if AI_NPC.Config.Moderation and ModerationProvider.Meta and ModerationProvider.Meta.capabilities and ModerationProvider.Meta.capabilities["moderation"] then
		local params = { input = msg }
		local req, err = ModerationProvider:PrepareRequest(params)

		if not req then
			Utils.PrintErrorText(err or "Unable to prepare moderation request.")
			return
		end

		local savePath = AI_NPC.Path .. "/HTTP_Response_Moderation.txt" -- Save HTTP response to a file for debugging purposes.

		Networking.HttpPost(req.endpoint, 
			function(response)
				
				local success, info = pcall(json.parse, response)
				if not success then
					Utils.PrintErrorText("Error parsing moderation JSON: " .. info)
					Utils.PrintErrorText("Reason: " .. response)
					return
				end
				
				if info["error"] then
					Utils.PrintErrorText("Error received from moderation API: " .. info["error"]["message"])
					return
				end

				if not info["results"][1]["flagged"] then
					-- Send the prompt to API and process the output in MakeCharacterSpeak.
					CharacterSpeechInfo[character.Name].IsSpeaking = true

					-- Orders are only for the same team.
					if sameCrew then
						ResolveOrderOrChat()
					else
						if AI_NPC.Config.EnableReactions then
							Reactions.DetermineSpeechReaction(source, character, msg, chatType, Identifier("speaking"), 0)
						else 
							AI_NPC.Globals.ProcessPlayerSpeach(source, character, msg, chatType, 0, "", "", nil)
						end
						return
					end
				else
					local flags = {}
					for key, val in pairs(info["results"][1].categories) do
						if val then
							table.insert(flags, key)
						end
					end
				
					Utils.PrintErrorText(character.Name .. "'s message disallowed by OpenAI." )
					Utils.PrintErrorText("Message: " .. msg)
					Utils.PrintErrorText("Reasons: " .. table.concat(flags,", "))
				end
			end, req.body, req.content_type, req.headers, savePath)
		return
	else
		-- Send the prompt to API and process the output in MakeCharacterSpeak.
		CharacterSpeechInfo[character.Name].IsSpeaking = true

		-- Orders are only for the same team.
		if sameCrew then
			ResolveOrderOrChat()
		else
			if AI_NPC.Config.EnableReactions then
				Reactions.DetermineSpeechReaction(source, character, msg, chatType, Identifier("speaking"), 0)
			else 
				AI_NPC.Globals.ProcessPlayerSpeach(source, character, msg, chatType, 0, "", "", nil)
			end
			return
		end
	end
end

-- Prevents players from changing their character name to something that would be flagged by OpenAI.
Hook.Add("tryChangeClientName", "PreventDisallowedNameChanges", function(client, newName, newJob, newTeam)

	local ModerationProvider = AI_NPC.AI_Providers.CreateForPurpose("moderation")

	if AI_NPC.Config.Moderation and ModerationProvider.Meta and ModerationProvider.Meta.capabilities and ModerationProvider.Meta.capabilities["moderation"] then
	
		local oldName = client.Name
		
		local params = { input = newName }
		local req, err = ModerationProvider:PrepareRequest(params)

		if not req then
			Utils.PrintErrorText(err or "Unable to prepare moderation request.")
			return
		end

		Networking.HttpPost(req.endpoint, 
		function(response)
			local success, info = pcall(json.parse, response)
			if not success then
				Utils.PrintErrorText("Error parsing moderation JSON: " .. info)
				Utils.PrintErrorText("Reason: " .. response)
				return
			end
			
			if info["error"] then
				Utils.PrintErrorText("Error received from moderation API: " .. info["error"]["message"])
				return
			end
			
			if info["results"][1]["flagged"] then
				local chatMessage = ChatMessage.Create("Game", string.format("Name not allowed by OpenAI: %s", newName), ChatMessageType.MessageBox, nil, nil)
				chatMessage.Color = Color(255,0,0)
				Game.SendDirectChatMessage(chatMessage, client)
				client.Name = "BadName"
				Networking.LastClientListUpdateID = Networking.LastClientListUpdateID + 1
			end
		end, req.body, req.content_type, req.headers, nil)
	end
end)

-- Removes artifacts from the AI output.
local function SanitizeNPCSpeach(character, str)
	local message = str
	
	message = Utils.ExtractTextBetweenSecondQuotes(message)
	
	-- Removes the NPC name and colon that AI sometimes adds to start of a message.
	-- For example: "Roselle Jones:"
	local fullNameColon = character.Name .. ":"
	message = message:gsub(fullNameColon, "")
	
	-- Removes the NPC first name and colon that AI sometimes adds to start of a message.
	local firstNameColon = string.match(character.Name, "([^%s]+)") .. ":"
	message = message:gsub(firstNameColon, "")
	
	-- Removes You and colon that AI sometimes adds to start of a message.
	-- For example: "You:"
	local name_colon = "You:"
	message = message:gsub(name_colon, "")
	
	-- Remove line breaks.
	message = message:gsub("\n", "")
	
	-- Remove single slashes.
	message = message:gsub("\\", "")
	
	-- Replace percent symbols.
	message = message:gsub("%%", " percent")

	-- Remove double quotes and leading whitespace. Sometimes AI likes to wrap its responses in these.
	message = Utils.TrimLeadingWhitespace(Utils.RemoveQuotes(message))
	
	return message
end

local function IsCharacterStatusDialogueIdentifier(identifier)
	local identifier_string = identifier.ToString()
	if string.find(identifier_string, "CharacterIssues") then
		return true
	elseif string.find(identifier_string, "DialogLowOxygen") then
		return true
	elseif string.find(identifier_string, "DialogBleeding") then
		return true
	elseif string.find(identifier_string, "DialogInsufficientPressureProtection") then
		return true
	elseif string.find(identifier_string, "DialogPressure") then
		return true
	else
		return false
	end
end

Hook.Patch("Barotrauma.HumanAIController", "SpeakAboutIssues", function(instance, ptable)
	
	if AI_NPC.Config.UseForCharacterIssues == "off" then
		-- Use the vanilla SpeakAboutIssues function.
		ptable.PreventExecution = false
		return
	elseif AI_NPC.Config.UseForCharacterIssues == "full" then
		-- Always use this patch.
		ptable.PreventExecution = true
	elseif AI_NPC.Config.UseForCharacterIssues == "mixed" then
		-- Use has a chance to use this patch, based on ChanceForNPCSpeech configuration setting.
		if math.random(1, 100) <= AI_NPC.Config.ChanceForNPCSpeech then
			ptable.PreventExecution = true
		else
			ptable.PreventExecution = false
			return
		end	
	else
		-- Use the vanilla SpeakAboutIssues function.
		ptable.PreventExecution = false
		return
	end

	
	local character = instance.Character
	
	if not character.IsOnPlayerTeam then
		return
	end
	
	if character.SpeechImpediment >= 100 then
		return
	end
	
	-- Use radio if character has a radio.
	local chatType = ChatMessageType.Default
	if character.Inventory.GetItemInLimbSlot(InvSlotType.Headset) then
		chatType = ChatMessageType.Radio
	end
	
	local message = "I need help! "
	local SayMessage = false
	-- TODO: Combine all of these into one message.

	-- DialogLowOxygen
	if character.Oxygen < CharacterHealth.InsufficientOxygenThreshold then
		message = message .. "I am having trouble breathing because of a lack of oxygen. "
		SayMessage = true
	end
	
	-- DialogBleeding
	local bleedingPrefab = AfflictionPrefab.Prefabs["bleeding"]
	if character.Bleeding > bleedingPrefab.TreatmentThreshold and not character.IsMedic then
		message = message .. "I am bleeding! "
		SayMessage = true
	end
	
	if (character.CurrentHull == nil or character.CurrentHull.LethalPressure > 0) and not character.IsProtectedFromPressure then
		-- DialogInsufficientPressureProtection
		if character.PressureProtection > 0 then
			message = message .. "My diving suit can't handle this pressure!"
			SayMessage = true
		-- DialogPressure
		elseif character.CurrentHull then
			message = message .. "The room I am in, " .. character.CurrentHull.DisplayName.Value .. ", has dangerously high pressure!"
			SayMessage = true
		end
	end
	
	if SayMessage then
		character.Speak(message, chatType, 0.0, Identifier("CharacterIssues"), 60.0)
	end
	
end, Hook.HookMethodType.Before)

-- Some vanilla speech is very vague and does not generate good results with AI.
-- For example: "Target down!" and "I think I got it!"
-- This function adjusts it if possible.
-- Returns:
-- 1. A probability that it should be ran through AI. 80 = 80% chance.
-- 2. How long the character should wait before trying to say this message again. 60.0 = 60 seconds until the character tries to say this again.
-- 3. The adjusted message.
-- 4. Extra information to pass into the prompt.
local function GetAdjustedNPCSpeach(msg, identifier, delay, character)

	local identifier_string = identifier.ToString()

	-- killedtarget + ID
	-- Used when the NPC kills a target.
	-- Example: "Target down!"
	if string.find(identifier_string, "killedtarget") then
		-- Remove the killedtarget from the string to get the ID.
		local targetID = identifier_string:gsub("killedtarget", "")
		-- Convert the ID to a number, then use it to find the character.
		targetID = tonumber(targetID)
		if targetID then
			local target = Entity.FindEntityByID(targetID)
			if target then
				if target.IsHuman then
					return "I just killed " .. target.Name, ""
				else
					local message = ""
					local extrainfo = ""
					
					local bestiaryinfo = AI_NPC.Bestiary.ResolveCharacter(target)
					
					if bestiaryinfo then
						message = "I just killed " .. bestiaryinfo.Name .. "!"
						extrainfo = AI_NPC.Bestiary.FormatContext({ bestiaryinfo })
					else
						message = "I just killed a " .. target.SpeciesName.Value .. "!"
					end

					return 100, 20.0, message, extrainfo
				end
			end
		end
	end
	
	if string.find(identifier_string, "CharacterIssues") then
		--[[local bleedingPrefab = AfflictionPrefab.Prefabs["bleeding"]

		local message = ""
		--if not character.IsMedic then
		if character.Bleeding > bleedingPrefab.TreatmentThreshold then
			print("Custom SpeakAboutIssues")
			message = "I need help, I am bleeding!"
			return 100, 10.0, message, ""
		end
		--end
		return 0]]--
		return 100, delay, msg, ""
	end
	
	-- Used when a target is spotted.
	--[[if string.find(identifier, "fireturret") then
		-- TODO: Figure out what the target is and include details.
		if character.AIController then 
			print(character.AIController)
			if character.AIController.SelectedAiTarget then
				print(character.AIController.SelectedAiTarget)
				if character.AIController.SelectedAiTarget.Entity then
					print(character.AIController.SelectedAiTarget.Entity.SpeciesName)
				end
			end
		end
		--if character.AIController and character.AIController.SelectedAiTarget and character.AIController.SelectedAiTarget.Entity then
		--	print(character.AIController.SelectedAiTarget.Entity.SpeciesName)
		--end
		--print("   I spotted an enemy!")
		return "I am firing this turret!", ""
	end]]--
	
	-- Used when ice spire is spotted.
	if string.find(identifier_string, "icespirespotted") then
		return 100, 60.0, "I have spotted an ice spire, I will shoot it if we get any closer!", ""
	end
	
	-- leaksfixed doesn't need any changes.
	-- Example: "All leaks repaired in [roomname]!"
	if string.find(identifier_string, "leakfixed") then
		return 100, 20.0, msg, ""
	end
	
	-- Identifiers that should always be ignored go below here.
	-- They only return 0 because they are being ignored, the other values don't matter.
	
	-- Used for this script's AI messages. Ignore these.
	if string.find(identifier_string, "dialogaffirmative") then
		return 0
	end

	-- Used when an NPC can't get somewhere.
	-- Example: "Can't get there!"
	if string.find(identifier_string, "dialogcannotreachplace") then
		return 0
	end

	if string.find(identifier_string, "getdivinggear") then
		return 0
	end

	-- Spammed when NPC is firing a turret.
	-- Example: "Firing!"
	if string.find(identifier_string, "fireturret") then
		return 0
	end
	
	-- Handling all of these in SpeakAboutIssues patch.
	if string.find(identifier_string, "DialogLowOxygen") then
		return 0
	end
	
	if string.find(identifier_string, "DialogBleeding") then
		return 0
	end
	
	if string.find(identifier_string, "DialogInsufficientPressureProtection") then
		return 0
	end
	
	if string.find(identifier_string, "DialogPressure") then
		return 0
	end
	
	-- All other messages.
	return 100, 60.0, msg, ""
end

-- Tell the character what language it speaks.
local function BuildLanguagePrompt(character)
	local LanguagePrompt = ""
	
	if AI_NPC.Config.Language ~= "English" then
		LanguagePrompt = "You speak " .. AI_NPC.Config.Language .. "."
	end

	return LanguagePrompt
end

-- Tell the character the custom instructions.
local function BuildCustomInstructionsPrompt()
	return Utils.EscapeQuotes(AI_NPC.Config.CustomInstructions)
end

local SkillPromptForms = {
	helm = {
		domain = "helm operation",
		activity = "operating the helm",
		legendaryComplement = "at the helm"
	},
	electrical = {
		domain = "electrical engineering",
		activity = "designing and repairing electrical systems"
	},
	mechanical = {
		domain = "mechanical engineering",
		activity = "maintaining and repairing mechanical systems"
	},
	weapons = {
		domain = "weapon handling",
		activity = "handling weapons"
	},
	medical = {
		domain = "medicine",
		activity = "practicing medicine"
	}
}

local function BuildSkillProficiencyPrompt(character)
	if not character or not character.Info or not character.Info.Job then return "" end

	local entries = {}
	local sourceIndex = 0
	pcall(function ()
		for skill in character.Info.Job.GetSkills() do
			sourceIndex = sourceIndex + 1
			local ok, skillIdentifier, identifier, value = pcall(function ()
				return skill.Identifier, tostring(skill.Identifier or ""), tonumber(skill.Level)
			end)
			local effectiveOk, effectiveValue = pcall(function ()
				return tonumber(character.GetSkillLevel(skillIdentifier))
			end)
			if effectiveOk and effectiveValue then value = effectiveValue end
			if ok and identifier ~= "" and value and value == value and value ~= math.huge and value ~= -math.huge then
				value = math.max(0, value)
				local key = string.lower(identifier)
				local name = ""
				pcall(function ()
					name = tostring(TextManager.Get("skillname." .. identifier).Value or "")
				end)
				if name == "" or string.lower(name) == "skillname." .. key then
					name = identifier:gsub("_", " "):gsub("%-", " "):gsub("(%l)(%u)", "%1 %2")
					name = name:sub(1, 1):upper() .. name:sub(2)
				end
				table.insert(entries, {
					key = key,
					name = name,
					rank = math.min(10, math.floor(value / 10)),
					sourceIndex = sourceIndex
				})
			end
		end
	end)
	if #entries == 0 then return "" end

	table.sort(entries, function (a, b)
		if a.rank == b.rank then return a.sourceIndex < b.sourceIndex end
		return a.rank > b.rank
	end)

	local function JoinNaturalList(values)
		if #values == 0 then return "" end
		if #values == 1 then return values[1] end
		if #values == 2 then return values[1] .. " and " .. values[2] end
		return table.concat(values, ", ", 1, #values - 1) .. ", and " .. values[#values]
	end

	local positive, dabbling, untrained = {}, {}, {}
	for _, entry in ipairs(entries) do
		local forms = SkillPromptForms[entry.key]
		local domain = forms and forms.domain or entry.name
		local activity = forms and forms.activity or nil
		local legendaryComplement = forms and forms.legendaryComplement or nil
		local phrase

		if entry.rank >= 10 then
			phrase = legendaryComplement and ("legendary " .. legendaryComplement) or ("legendary in " .. domain)
		elseif entry.rank == 9 then
			phrase = "a master of " .. domain
		elseif entry.rank == 8 then
			phrase = "an expert in " .. domain
		elseif entry.rank == 7 then
			phrase = activity and ("adept at " .. activity) or ("adept in " .. domain)
		elseif entry.rank == 6 then
			phrase = "proficient in " .. domain
		elseif entry.rank == 5 then
			phrase = "skilled in " .. domain
		elseif entry.rank == 4 then
			phrase = "competent in " .. domain
		elseif entry.rank == 3 then
			phrase = "adequately versed in " .. domain
		elseif entry.rank == 2 then
			phrase = "a novice in " .. domain
		elseif entry.rank == 1 then
			table.insert(dabbling, domain)
		else
			table.insert(untrained, domain)
		end

		if phrase then table.insert(positive, phrase) end
	end

	local sentences = {}
	if #positive > 0 then
		table.insert(sentences, "You're " .. JoinNaturalList(positive) .. ".")
	end
	if #dabbling > 0 then
		local prefix = #positive > 0 and "You've also dabbled in " or "You've dabbled in "
		table.insert(sentences, prefix .. JoinNaturalList(dabbling) .. ".")
	end
	if #untrained > 0 then
		table.insert(sentences, "You have little practical training in " .. JoinNaturalList(untrained) .. ".")
	end
	table.insert(sentences, "Use this competence honestly: be confident within it, acknowledge uncertainty, and say when something is beyond your experience.")
	return table.concat(sentences, " ")
end

-- Tell the character about itself.
local function GetGenderPromptValue(character)
	if not character or not character.Info then return "" end
	if character.Info.IsMale then return "male" end
	if character.Info.IsFemale then return "female" end
	return ""
end

local function BuildDemographicsPrompt(character)
	local DemographicsPrompt = "Respond directly as <NPC_NAME>, a <PERSONALITY> <GENDER> <ROLE>, <SUBMARINE> in a region called <REGION>. <BROKEN_ENGLISH>"

	-- Tell the character its name.
	DemographicsPrompt = DemographicsPrompt:gsub("<NPC_NAME>", character.Name)
	
	-- Tell the character what gender it is.
	local gender = GetGenderPromptValue(character)
	DemographicsPrompt = DemographicsPrompt:gsub("<GENDER>", gender)

	-- Tell the character what their role is.
	local role = Utils.GetRole(character)
	DemographicsPrompt = DemographicsPrompt:gsub("<ROLE>", role)
	
	-- Tell the character the name of their submarine.
	local SubmarinePrompt = ""	
	local character_submarine = nil
	for submarine in Submarine.Loaded do
		if submarine.TeamID == character.TeamID then
			character_submarine = submarine
			break;
		end
	end

	if character_submarine and character_submarine.Info then
		if character.IsPrisoner then
			SubmarinePrompt = "imprisoned and being transported to " .. character_submarine.Info.Name
		elseif character.IsEscorted or character.IsVip then
			SubmarinePrompt = "being escorted to " .. character_submarine.Info.Name
		else
			if character_submarine.Info.IsPlayer then
				SubmarinePrompt = "serving on a " .. character_submarine.Info.Name .. " class submarine"
				--SubmarinePrompt = SubmarinePrompt .. " " .. math.floor(character_submarine.RealWorldDepth) .. " meters below the surface"
			elseif character_submarine.Info.IsOutpost then
				if string.len(character.Info.Title.Value) > 0 then
					-- Merchants, HR Manager, etc.
					SubmarinePrompt = "serving as the " .. character.Info.Title.Value .. " on an outpost named " .. character_submarine.Info.Name
				elseif character.HumanPrefab.SpawnPointTags == "admin" then
					SubmarinePrompt = "serving as the administrator of an outpost named " .. character_submarine.Info.Name
				else
					if role == "civilian" then
						SubmarinePrompt = "living on an outpost named " .. character_submarine.Info.Name
					elseif role == "researcher" or role == "miner" or role == "clown" then
						SubmarinePrompt = "working on an outpost named " .. character_submarine.Info.Name
					elseif role == "huskcultist" or role == "huskcultecclesiast" or role == "merchanthusk" then
						SubmarinePrompt = "worshipping on an outpost named " .. character_submarine.Info.Name
					else
						SubmarinePrompt = "serving on an outpost named " .. character_submarine.Info.Name
					end
				end
			elseif character_submarine.Info.IsBeacon then
				SubmarinePrompt = "serving on a beacon station"
			else
				-- No idea what this could be.
				SubmarinePrompt = "serving on " .. character_submarine.Info.Name .. " "
			end
		end
	end
	DemographicsPrompt = DemographicsPrompt:gsub("<SUBMARINE>", SubmarinePrompt)

	local PersonalityPrompt = ""
	local BrokenEnglishPrompt = ""

	-- Tell the character about their personality trait.
	if character.Info and character.Info.PersonalityTrait then
		local personalityKey = Profiles.GetPersonalityKey(character)
		local personality = Profiles.GetPersonalityDisplayName(character)
		
		if not character.IsPrisoner and character.IsVip then
			-- Wanted to make VIPs act more arrogant.
			-- Prisoners are also considered VIPs, did not want this to apply to them.
			DemographicsPrompt = DemographicsPrompt:gsub("<PERSONALITY>", " a snobby, arrogant<PERSONALITY> VIP")
		end

		-- Just putting "broken english" into the prompt doesn't work, have to expand on it more.
		if personalityKey == "brokenenglish" then
			local Profile = Profiles.GetCharacterProfile(character)

			-- If we're using profiles and the character doesn't have one with a style, use a default style.
			if not Profile or #Profile.Style == 0 then
				BrokenEnglishPrompt = " You speak in a jumbled, fragmented, unconventional, accented style."
			end
		elseif personality ~= "" then
			PersonalityPrompt = " " .. personality
		end
	end
	
	DemographicsPrompt = DemographicsPrompt:gsub("<PERSONALITY>", PersonalityPrompt)
	DemographicsPrompt = DemographicsPrompt:gsub("<BROKEN_ENGLISH>", BrokenEnglishPrompt)

	-- TODO: Move the region information elsewhere, maybe?
	-- Not technically character-related but I couldn't figure out how to fit it in location.
	local biomeDisplayName = Game.GameSession.LevelData.Biome.DisplayName.Value
	DemographicsPrompt = DemographicsPrompt:gsub("<REGION>", biomeDisplayName)

	return DemographicsPrompt
end

local function BuildCharacterProfilePrompt(character)
	if not AI_NPC.Config.UseCharacterProfiles or not character.Info then return "" end

	local CharacterProfile = Profiles.GetCharacterProfile(character)

	-- No profile for this character, create one.
	if not CharacterProfile then		
		CharacterProfile = Profiles.AssignProfile(character, false)
	end

	local CharacterProfilePrompt = ""
	
	if CharacterProfile and #CharacterProfile.Description > 0 then
		CharacterProfilePrompt = CharacterProfile.Description
		if #CharacterProfile.Style > 0 then
			CharacterProfilePrompt = CharacterProfilePrompt .. " You speak in a " .. CharacterProfile.Style .. " style."
		end
	end
	
	return CharacterProfilePrompt
end

local function GetOutpostInfo(location, default)	
	if not location or not location.Faction or location.Type then
		return default
	end
		
	local NameFormatString = string.lower(location.Type.Name.Value)
	return "a " .. location.Faction.Prefab.Name.Value .. " controlled " .. NameFormatString .. " named " .. default
end

-- Tell the character information about where they are.
local function BuildLocationPrompt(character)
	local LocationPrompt = ""

	-- Get the submarine (or outpost) associated with this character.
	local character_submarine = nil
	for submarine in Submarine.Loaded do
		if submarine.TeamID == character.TeamID then
			character_submarine = submarine
		end
	end
	
	-- TODO: Test unnamed hulls...
	if character.Submarine and character_submarine and character_submarine == character.Submarine then
		-- If the character is on their own submarine, just get the room information.
		if character.CurrentHull then
			LocationPrompt = "You are currently in the " .. string.lower(character.CurrentHull.DisplayName.Value) .. "."
		end
	elseif character.Submarine and character.Submarine.Info then
		-- If the character is not on their own submarine...
		local submarine = ""

		-- Get the submarine name.
		if character.Submarine.Info.IsOutpost and character.IsOnPlayerTeam then
			local outpostinfo = GetOutpostInfo(Game.GameSession.StartLocation, character.Submarine.Info.Name)
			submarine = "visiting " .. outpostinfo
		elseif character.Submarine.Info.IsOutpost then
			submarine = "onboard " .. GetOutpostInfo(Game.GameSession.StartLocation, character.Submarine.Info.Name)
		elseif character.Submarine.Info.IsBeacon then
			submarine = "onboard a beacon station"
		elseif character.Submarine.Info.IsWreck then
			submarine = "onboard a sunken and derelict " .. character.Submarine.Info.Name
		else
			submarine = "onboard a " .. character.Submarine.Info.Name
		end
			
		-- If there is a hull, get the name of that area.
		local room = ""
		if character.CurrentHull then
			room = " in the " .. string.lower(character.CurrentHull.DisplayName.Value)
		end
		
		LocationPrompt = "You are currently " .. submarine .. room .. "."
	end


	if #LocationPrompt == 0 and not character.CurrentHull then
		-- If they aren't on any submarine, then they must be in the ocean.
		LocationPrompt = "You are currently swimming outside, in the Europan sea."
	end
	
	return LocationPrompt
end

local function GetInventoryPromptItemName(item)
	if not item or not item.Prefab then return nil end

	local ok, name = pcall(function() return item.Prefab.Name.Value end)
	if not ok or not name or name == "" then
		ok, name = pcall(function() return item.Name end)
	end
	if not ok or not name or name == "" then
		ok, name = pcall(function() return item.Prefab.Identifier.Value end)
	end
	if not ok or not name or name == "" then return nil end

	return string.lower(tostring(name))
end

local function InventoryPromptItemRemoved(item)
	local ok, removed = pcall(function() return item.Removed end)
	return ok and removed == true
end

local function InventoryPromptItemHasTag(item, tag)
	local ok, result = pcall(function() return item.HasTag(tag) end)
	return ok and result == true
end

local function InventoryPromptCollectItemsFromInventory(inventory, callback, seenItems, seenInventories, depth)
	if not inventory or not callback or (tonumber(depth) or 0) > 6 then return end
	seenItems = seenItems or {}
	seenInventories = seenInventories or {}

	local invKey = inventory
	if seenInventories[invKey] then return end
	seenInventories[invKey] = true

	local ok, allItems = pcall(function() return inventory.AllItems end)
	if not ok or not allItems then return end

	for item in allItems do
		if item and not seenItems[item] then
			seenItems[item] = true
			callback(item)

			local ownInventory = nil
			ok, ownInventory = pcall(function() return item.OwnInventory end)
			if ok and ownInventory then
				InventoryPromptCollectItemsFromInventory(ownInventory, callback, seenItems, seenInventories, (depth or 0) + 1)
			end
		end
	end
end

local function InventoryPromptCollectCharacterItems(character, callback)
	if not character or not character.Inventory or not callback then return end

	local seenItems = {}
	InventoryPromptCollectItemsFromInventory(character.Inventory, callback, seenItems, {}, 0)

	local handSlots = { InvSlotType.LeftHand, InvSlotType.RightHand }
	for _, slot in ipairs(handSlots) do
		local ok, item = pcall(function() return character.Inventory.GetItemInLimbSlot(slot) end)
		if ok and item and not seenItems[item] then
			seenItems[item] = true
			callback(item)
		end
	end
end

local function InventoryPromptAddItem(counts, order, item, fullInventory)
	if not item or InventoryPromptItemRemoved(item) then return end
	if not fullInventory then
		local isWeapon = InventoryPromptItemHasTag(item, "weapon")
		local isTool = InventoryPromptItemHasTag(item, "tool")
		local isMobileContainer = InventoryPromptItemHasTag(item, "mobilecontainer")
		if not (isWeapon or (isTool and not isMobileContainer)) then return end
	end

	local name = GetInventoryPromptItemName(item)
	if not name then return end

	if not counts[name] then
		counts[name] = 1
		table.insert(order, name)
	else
		counts[name] = counts[name] + 1
	end
end

local function InventoryPromptFormatCounts(counts, order, includeQuantities)
	local result = {}
	for _, name in ipairs(order) do
		local count = counts[name] or 0
		if includeQuantities then
			table.insert(result, name .. " (x" .. tostring(count) .. ")")
		else
			table.insert(result, name)
		end
	end
	return result
end

-- Tell the character what they're carrying and wearing.
local function BuildInventoryPrompt(character, includeInventoryItems)
	local InventoryPrompt = ""

	if includeInventoryItems ~= false then
		local includeFullInventory = AI_NPC.Config.IncludeFullInventoryInfo == true
		local inventoryCounts = {}
		local inventoryOrder = {}
		InventoryPromptCollectCharacterItems(character, function(item)
			InventoryPromptAddItem(inventoryCounts, inventoryOrder, item, includeFullInventory)
		end)

		local inventoryItems = InventoryPromptFormatCounts(inventoryCounts, inventoryOrder, includeFullInventory)
		if #inventoryItems > 0 then
			if includeFullInventory then
				InventoryPrompt = "You have these inventory items: " .. table.concat(inventoryItems, ", ") .. "."
			else
				InventoryPrompt = "You have these items: " .. table.concat(inventoryItems, ", ") .. "."
			end
		else
			if includeFullInventory then
				InventoryPrompt = "You have no items in your inventory."
			else
				InventoryPrompt = "You have no tools or weapons."
			end
		end
	end
	
	local ClothingPrompt = ""

	-- Tell the character they're handcuffed.
	if character.LockHands then
		ClothingPrompt = "You are are handcuffed. "
	end
	
	-- Tell the character if they're wearing a diving suit or body armor.
	local OuterClothing = character.Inventory.GetItemInLimbSlot(InvSlotType.OuterClothes)
	if OuterClothing then
		if string.lower(OuterClothing.Prefab.Identifier.Value) == "exosuit" then
			ClothingPrompt = ClothingPrompt .. "You are wearing a large, bulky, heavy, well-armored, nuclear powered, mechanical exosuit."
		else
			ClothingPrompt = ClothingPrompt .. "You are wearing " .. OuterClothing.Prefab.Name.Value .. "."
		end
	end

	-- TODO: Role-based additions?
	-- Medical supplies for medics?
	-- Probably too much extra text for too little benefit.

	return InventoryPrompt .. " " .. ClothingPrompt
end

-- Tell the character their currently assigned orders.
local function BuildOrdersPrompt(character)
	local OrdersPrompt = ""
	
	local important_orders = {}
	for order in character.CurrentOrders do
		if order.identifier ~= "chat_commands" then
			table.insert(important_orders, order.Name.Value)
		end
	end
	
	-- Only use this prompt if orders were found.
	if #important_orders > 0 then	
		 OrdersPrompt = "Your current duties in order of priority are: " .. table.concat(important_orders, ", ") .. "."
	end
	
	-- Tell the character if they are sitting or laying down.
	local CurrentActionsPrompt = ""
	if character.SelectedSecondaryItem then
		local secondaryName = string.lower(character.SelectedSecondaryItem.Prefab.Identifier.Value)

		local action = nil
		if character.SelectedSecondaryItem.HasTag("chair") then
			action = "sitting"
		elseif string.find(secondaryName, "bed") or string.find(secondaryName, "bunk") then
			action = "laying down"
		end
		
		if action then
			local actionText = "You are " .. action .. " in a " .. secondaryName .. ". "
			CurrentActionsPrompt = CurrentActionsPrompt .. actionText
		end
	end

	-- Tell the character what it is doing.
	if character.IsOnPlayerTeam and LuaUserData.IsTargetType(character.AIController.ObjectiveManager.CurrentObjective, "Barotrauma.AIObjectiveIdle") then
		CurrentActionsPrompt = CurrentActionsPrompt .. "You are idle, not doing anything important. "
	else
		local TurretTypes = {
			["chaingun"] = "fast-firing chain gun",
			["coilgun"] = "standard coil gun",
			["doublecoilgun"] = "burst-fire double coil gun",
			["flakcannon"] = "flak cannon",
			["pulselaser"] = "pulse laser",
			["railgun"] = "rail gun" }

		
		if character.SelectedItem then
			if character.SelectedItem.HasTag("junctionbox") then
				-- If their selected item is a junction box, they're repairing it.
				CurrentActionsPrompt = CurrentActionsPrompt .. "You are currently repairing a junction box."
			elseif character.SelectedItem.HasTag("pump") then
				CurrentActionsPrompt = CurrentActionsPrompt .. "You are currently repairing a pump."
			elseif character.SelectedItem.HasTag("periscope") then
				-- If the character is currently manning a turret.
				for turret in character.SelectedItem.GetConnectedComponents(Components.Turret) do
					if turret.Item then

						local turretId = turret.Item.Prefab.Identifier.Value
						local turretDescription = TurretTypes[turretId] or string.lower(turret.Item.Prefab.Name.Value)

						CurrentActionsPrompt = CurrentActionsPrompt .. "You are currently stationed at the " .. turretDescription .. " turret"
						
						local foundAmmo = false
						-- Get the ammo it's loaded with.
						for loader in turret.Item.linkedTo do
							if loader and loader.OwnInventory then
								local ammobox = loader.OwnInventory.FirstOrDefault()
								if ammobox then
									local ammobox_name = string.lower(ammobox.Prefab.Name.Value):gsub(" box", "")
									CurrentActionsPrompt = CurrentActionsPrompt .. " loaded with " .. ammobox_name .. ", scanning the water for threats."
									foundAmmo = true
									break
								end
							end
						end
						
						if not foundAmmo then
							CurrentActionsPrompt = CurrentActionsPrompt .. ", scanning the water for threats."
						end
						
						-- Only look at the first turret since vanilla subs only have 1 turret per periscope.
						break
					end
				end
			end
		end
	end

	return OrdersPrompt .. " " .. CurrentActionsPrompt
end

-- Tell the character the current missions.
local function BuildMissionsPrompt(character)

	local DestinationPrompt = ""
	if not Game.GameSession.Level.IsLoadedOutpost and Game.GameSession.Level.EndLocation then
		-- Get the destination name.
		DestinationPrompt = "Your crew is enroute to " .. Game.GameSession.Level.EndLocation.DisplayName.Value .. "."
	end

	local MissionsPrompt = ""
	-- If the character is not on a player team, it won't have a mission.
	if character.IsOnPlayerTeam then
		-- Read live mission state so completed objectives stop appearing as current work immediately.
		MissionsPrompt = Missions.BuildPromptText()
	end
	-- TODO: Experimental, let station administrator tell you the jobs he has available. May need to moved into a different location in the prompt.
	-- Currenly gives this text: "You have given this crew the following assignments: Mining outpost material transport, Killing a large crawler, Mining Uranium Ore.""
	--LuaUserData.RegisterType("System.Collections.Immutable.ImmutableDictionary`2[[System.UInt32,mscorlib],[Barotrauma.MissionPrefab,Barotrauma]]")
	--LuaUserData.RegisterType("System.Collections.Immutable.ImmutableDictionary`2+Builder[[System.UInt32,mscorlib],[Barotrauma.MissionPrefab,Barotrauma]]")
	--LuaUserData.RegisterType("System.Collections.Generic.KeyValuePair`2[[System.UInt32,mscorlib],[Barotrauma.MissionPrefab,Barotrauma]]")
	--[[elseif character.HumanPrefab.SpawnPointTags == "admin" then
		for event in Game.GameSession.EventManager.activeEvents do
			local identifier = tostring(event.Prefab.Identifier)

			if string.find(identifier, "missionevent") then
				local firstAction = event.Actions[1]

				if firstAction and tostring(firstAction) == "Barotrauma.ConversationAction" and firstAction.SpeakerTag and tostring(firstAction.SpeakerTag) == "outpostmanager" then
					local missionAction = event.Actions[2]
					if missionAction and tostring(missionAction) == "Barotrauma.MissionAction" then
						local missionId = missionAction.MissionIdentifier
						local missionTag = missionAction.MissionTag

						for prefab in MissionPrefab.Prefabs do
							for tag in prefab.Tags do
								if tag == missionTag then
									print("Matching mission tag:", tostring(missionTag))
									print(" - Identifier:", tostring(prefab.Identifier))
									print(" - Name:", prefab.Name.Value)
									print(" - Type:", tostring(prefab.Type)) -- e.g., Cargo, Salvage, Combat
									print(" - Description:", prefab.Description.Value)
									print(" - Reward (base):", prefab.Reward)
								end
							end
						end
					end
				end
			end
		end]]--
		--[[local availableMissions = {}
		for mission in Game.GameSession.GameMode.Map.CurrentLocation.AvailableMissions do
		--print(Game.GameSession.GameMode.Map.CurrentLocation.loadedMissions)
		--for mission in Game.GameSession.GameMode.Map.CurrentLocation.loadedMissions do
			table.insert(availableMissions, mission.Name.ToString())
		end
		
		if #availableMissions > 0 then
			 MissionsPrompt = "You have given this crew the following assignments: " .. table.concat(availableMissions, ", ") .. "."
		end]]--
	
	return DestinationPrompt .. " " .. MissionsPrompt
end

-- Tell the character what crew members are nearby.
local function BuildNearbyCrewPrompt(character)
	local NearbyCrewPrompt = ""

	local nearby_crew = {}
	for other in Character.GetFriendlyCrew(character) do
		if other ~= character and other.IsInSameRoomAs(character) then
			table.insert(nearby_crew, other.Name)
		end
	end

	-- Only use this prompt if there are crew nearby.
	if #nearby_crew > 0 then
		 NearbyCrewPrompt = "You are in the same area as: " .. table.concat(nearby_crew, ", ") .. "."
	end

	return NearbyCrewPrompt
end

-- Tell the character about its health status.
local function BuildHealthPrompt(character)

	local function GetAfflictionText(character, affliction, strength)

		local valid_afflictions = {"gunshotwound", "blunttrauma", "lacerations", "bitewounds", "organdamage", "explosiondamage", "bleeding", "burn", "acidburn", "oxygenlow", 
									"concussion", "bloodloss", "stun", "huskinfection", "opiatewithdrawal", "opiateoverdose", "radiationsickness", 
									"morbusinepoisoning", "sufforinpoisoning", "deliriuminepoisoning", "paralysis", "nausea", "watchersgaze"}
		
		if Utils.FindStringInTable(valid_afflictions, affliction.Identifier) then
			local affliction_name = affliction.GetStrengthText().Value .. " " .. affliction.Prefab.Name.Value
			if affliction.Source and affliction.Source ~= character then
					affliction_name = affliction_name .. ", caused by " .. affliction.Source.Name
			end
			affliction_name = "(" .. affliction_name .. ") "
			return affliction_name .. affliction.Prefab.GetDescription(strength, affliction.Prefab.Description.TargetType.Self).Value
			--return " (" .. affliction.Prefab.Name.Value .. ") " .. affliction.Prefab.GetDescription(strength, affliction.Prefab.Description.TargetType.Self).Value
		else
			return nil
		end
	end

	local function SortAfflictionsBySeverity(afflictions, excludeBuffs, excludeZero, filterDuplicates, amount)
		local always_add = {"huskinfection"}
		local never_add = {"psychosis"}
		
		local filteredAfflictions = {}
		local afflictionNames = {}

		for affliction in afflictions do
			if (not excludeBuffs or not affliction.Prefab.IsBuff) and
			   (not excludeZero or affliction.Strength > 0) and
			   (affliction.Prefab.Name.Value ~= "") or 
			   Utils.FindStringInTable(always_add, affliction.Identifier) and not Utils.FindStringInTable(never_add, affliction.Identifier) then
				if not filterDuplicates or not Utils.FindStringInTable(afflictionNames, affliction.Identifier) then
					table.insert(filteredAfflictions, affliction)
					table.insert(afflictionNames, affliction.Identifier)
				else
					-- If duplicates are not allowed, replace the existing one with the more damaging one.
					for j, existingAffliction in ipairs(filteredAfflictions) do
						if existingAffliction.Prefab.Name.Value == affliction.Prefab.Name.Value then
							if affliction.DamagePerSecond > existingAffliction.DamagePerSecond or
							   (affliction.DamagePerSecond == existingAffliction.DamagePerSecond and
								(affliction.Strength / affliction.Prefab.MaxStrength) > (existingAffliction.Strength / existingAffliction.Prefab.MaxStrength)) then
								filteredAfflictions[j] = affliction
							end
							break
						end
					end
				end
			end
		end
		
		-- Sort the afflictions by DamagePerSecond and then by Strength / MaxStrength.
		table.sort(filteredAfflictions, function(a, b)
			if a.DamagePerSecond == b.DamagePerSecond then
				return (a.Strength / a.Prefab.MaxStrength) > (b.Strength / b.Prefab.MaxStrength)
			else
				return a.DamagePerSecond > b.DamagePerSecond
			end
		end)

		-- Limit the number of afflictions returned based on amount.
		if amount and amount > 0 then
			local limitedAfflictions = {}
			for i = 1, math.min(amount + 1, #filteredAfflictions) do
				table.insert(limitedAfflictions, filteredAfflictions[i])
			end
			return limitedAfflictions
		else
			return filteredAfflictions
		end
	end

	-- Tell the character its vitality, if injured.
	local healthLevels = {"You are seriously injured, close to death.", "You are badly injured.", "You are very injured.", "You are slightly injured.", ""}
	local HealthLevelPrompt = healthLevels[math.floor(character.HealthPercentage / 25) + 1] or ""

	-- Tell the character if it has psychosis.
	local PsychosisPrompt = ""
	local PsychosisStrength = character.CharacterHealth.GetAfflictionStrengthByIdentifier("psychosis")

	if PsychosisStrength <= 10 then
		PsychosisPrompt = ""
	elseif PsychosisStrength > 10 and PsychosisStrength <= 25 then
		PsychosisPrompt = "You are hallucinating slightly."
	else
		if PsychosisStrength > 25 and PsychosisStrength <= 50 then
			PsychosisPrompt = "You are moderately hallucinating."
		elseif PsychosisStrength > 50 and PsychosisStrength <= 75 then
			PsychosisPrompt = "You are severely hallucinating."
		elseif PsychosisStrength > 75 then
			PsychosisPrompt = "You are severely hallucinating, but aren't aware of it. You don't know what's real or illusion."
		end

		-- Calculate the probability factor based on the strength of psychosis.
		local probabilityFactor = math.max(10, PsychosisStrength - 10)

		-- Add random hallucinations based on the psychosis strength.
		if math.random(1, 100) <= probabilityFactor then
			PsychosisPrompt = PsychosisPrompt .. " You can hear the reactor melting down."
		end

		if math.random(1, 100) <= probabilityFactor * 1.5 then
			if math.random(1, 100) <= 50 then
				PsychosisPrompt = PsychosisPrompt .. " You can see a fire."
			else
				PsychosisPrompt = PsychosisPrompt .. " The room you are in is flooded."
			end
		end

		if math.random(1, 100) <= 50 then
			PsychosisPrompt = PsychosisPrompt .. " You can see some broken devices that need repair."
		end

		if math.random(1, 100) <= probabilityFactor then
			if math.random(1, 100) <= 50 then
				PsychosisPrompt = PsychosisPrompt .. " You hear a growling and chewing at the hull."
			else
				PsychosisPrompt = PsychosisPrompt .. " Someone is honking a clown horn."
			end
		end
	end

	-- TODO: Add drunk status.
	
	-- Tell the character if it has a concussion.
	--[[local ConcussionPrompt = ""
	local ConcussionStrength = character.CharacterHealth.GetAfflictionStrengthByIdentifier("concussion")
	if ConcussionStrength > 5 then
		ConcussionPrompt = "A concussion is causing your vision to be blurred, nausea, and a pounding headache."
	end]]--
	
	local sorted_afflictions = SortAfflictionsBySeverity(character.CharacterHealth.GetAllAfflictions(function(a) end), true, true, true, 4)

	local AfflictionDescriptions = ""
	-- List any afflictions.
	local serious_afflictions = {}
	for affliction in sorted_afflictions do
		local description = GetAfflictionText(character, affliction, affliction.Strength)
		
		if description then
			if #AfflictionDescriptions == 0 then
				AfflictionDescriptions = description
			else
				AfflictionDescriptions = AfflictionDescriptions .. ", " .. description
			end
		end
	end

	local AfflictionDescriptionPrompt = ""
	if #AfflictionDescriptions > 0 then
		AfflictionDescriptionPrompt = "Here is information about your current ailments: " .. AfflictionDescriptions
	end

	return HealthLevelPrompt .. " " .. PsychosisPrompt .. " " .. " " .. AfflictionDescriptionPrompt
end

-- Tell the character who is speaking to it.
local function BuildSourcePrompt(source, character)
	local SourcePrompt = "Speaking to you is <CREW> <NAME>, a <PERSONALITY> <GENDER> <ROLE><SKILL><APPEARANCE>. <CLOTHING> <CARRYING>"

	-- Tell the character if the source is part of their crew.
	if source.TeamID == character.TeamID then
		SourcePrompt = SourcePrompt:gsub("<CREW>", "a crewmate named")
	else
		local disposition = ""

		-- Tell the character if the source is friendly.
		if character.IsFriendly(source) then
			if character.HumanPrefab and character.HumanPrefab.Identifier == "hostage" then
				disposition = "your rescuer, "
			else
				disposition = "a stranger "
			end
		else
			-- Tell the character if the source is an enemy.
			disposition = "an unknown hostile enemy "
		end
		SourcePrompt = SourcePrompt:gsub("<CREW>", disposition .. " named")
	end

	-- Tell the character the source's name.
	SourcePrompt = SourcePrompt:gsub("<NAME>", source.Name)

	-- Use the speaker's stable trait key for logic and display name for prose.
	local sourcePersonalityKey = Profiles.GetPersonalityKey(source)
	local sourcePersonality = Profiles.GetPersonalityDisplayName(source)
	if sourcePersonalityKey ~= "brokenenglish" and sourcePersonality ~= "" then
		SourcePrompt = SourcePrompt:gsub("<PERSONALITY>", " " .. sourcePersonality)
	else
		SourcePrompt = SourcePrompt:gsub("<PERSONALITY>", "")
	end

	-- Tell the character what gender the source is.
	local gender = GetGenderPromptValue(source)
	SourcePrompt = SourcePrompt:gsub("<GENDER>", gender)
	
	-- Tell the character what role the source is.
	local role, use_skill = Utils.GetRole(source)
	SourcePrompt = SourcePrompt:gsub("<ROLE>", role)
	
	-- Tell the character the skill level of the source at their primary job.
	-- Assistants might not have primary jobs.
	if role ~= "" and use_skill and source.Info and source.Info.Job and source.Info.Job.PrimarySkill then
		local skillLevel = source.GetSkillLevel(source.Info.Job.PrimarySkill.Identifier)

		local skillLevels = {"novice", "mediocre", "average", "expert", "legendary"}
		local skill = skillLevels[math.floor(skillLevel / 25) + 1] or "novice"
				
		SourcePrompt = SourcePrompt:gsub("<SKILL>", " of " .. skill .. " skill")
	else
		SourcePrompt = SourcePrompt:gsub("<SKILL>", "")
	end
	
	-- Tell the character what the source looks like.
	local appearance = ""
	if AI_NPC.Config.IncludeAppearanceInfo and source.Info and source.Info.Head then
		local hair_description = ""
		local hair = source.Info.Head.HairIndex

		if hair == 0 then
			hair_description = "bald"
		elseif hair == 1 then
			hair_description = "shaved"
		end
		
		local face_description = ""
		local faceattachment = source.Info.Head.FaceAttachmentIndex

		if faceattachment == 1 then
			face_description = "a face with scarred slash marks"
		elseif faceattachment == 3 then
			face_description = "a scarred face"
		elseif faceattachment == 2 or faceattachment == 4 then
			face_description = "a dirty face"
		elseif faceattachment >= 5 and faceattachment <= 8 then
			face_description = "a tattooed face"
		elseif faceattachment >= 9 and faceattachment <= 11 then
			face_description = "a pierced face"
		elseif faceattachment == 12 then
			face_description = "sunglasses"
		elseif faceattachment == 13 or faceattachment == 14 then
			face_description = "a bandaged face"
		elseif faceattachment == 15 then
			face_description = "an eyepatch"
		end
		
		if #hair_description > 0 and #face_description > 0 then
			appearance = ", with a " .. hair_description .. " head and " .. face_description
		elseif #hair_description > 0 then
			appearance = ", with a " .. hair_description .. " head"
		elseif #face_description > 0 then
			appearance = ", with " .. face_description
		end
	end

	SourcePrompt = SourcePrompt:gsub("<APPEARANCE>", appearance)

	-- Tell the character if the source is in an exosuit.
	local clothing = ""
	local OuterClothing = source.Inventory.GetItemInLimbSlot(InvSlotType.OuterClothes)
	if OuterClothing then
		if string.lower(OuterClothing.Prefab.Identifier.Value) == "exosuit" then
			clothing = "They are wearing a large, bulky, heavy, well-armored, nuclear powered, mechanical exosuit."
		--else
		--	clothing = "They are wearing " .. OuterClothing.Name .. "."
		end
	end

	SourcePrompt = SourcePrompt:gsub("<CLOTHING>", clothing)

	-- Tell the character the items that the source is carrying in their hands, and on their back if it's a weapon.
	local carrying = ""

	-- Get the items in their hands.
	local heldList = {}
	for item in source.HeldItems do
		table.insert(heldList, string.lower(item.Prefab.Name.Value))
	end

	if #heldList == 1 then
		carrying = "They are holding a " .. heldList[1]
	elseif #heldList == 2 then
		if heldList[1] == heldList[2] then
			carrying = "They are holding a " .. heldList[1] .. " in each hand"
		else
			carrying = "They are holding a " .. heldList[1] .. " and a " .. heldList[2]
		end
	end

	-- Get the item on their back.
	local BackItem = source.Inventory.GetItemInLimbSlot(InvSlotType.Bag)
	if BackItem and BackItem.HasTag("weapon") then
		if #carrying == 0 then
			carrying = "They have a " .. string.lower(BackItem.Prefab.Name.Value) .. " on their back"
		else
			carrying = carrying .. ", with a " .. string.lower(BackItem.Prefab.Name.Value) .. " on their back"
		end
	end

	if #carrying > 0 then
		carrying = carrying .. "."
	end

	SourcePrompt = SourcePrompt:gsub("<CARRYING>", carrying)

	return "\\n\\n" .. SourcePrompt
end

-- Tell the character about their submarine's state.
local function BuildSubmarineStatePrompt(character)

	-- Ignore this for NPCs that aren't on a player's crew.
	if not character.IsOnPlayerTeam then
		return ""
	end

	-- If they have strong psychosis, don't give accurate information about the sub's state.
	local PsychosisStrength = character.CharacterHealth.GetAfflictionStrengthByIdentifier("psychosis")
	if PsychosisStrength >= 50 then
		return
	end

	local isMechanic = character.IsMechanic
	local isEngineer = character.IsEngineer
	-- If they have a handheld status monitor, they can see damaged hulls, 
	-- mechanical devices, and electrical devices even if they aren't on the submarine.
	local hasStatusMonitor = false

	-- Determine if character has a status monitor.
	for item in character.Inventory.AllItems do
		if item.Prefab.Identifier.Value == "handheldstatusmonitor" then
			isMechanic = true
			isEngineer = true
			hasStatusMonitor = true
			break
		end
	end

	-- Get the submarine (or outpost) associated with this character.
	local character_submarine = nil
	for submarine in Submarine.Loaded do
		if submarine.TeamID == character.TeamID then
			character_submarine = submarine
			break
		end
	end

	-- If the character is not on the submarine and doesn't have a status monitor, it shouldn't know anything about the state of the submarine.
	if not character_submarine or (character_submarine ~= character.Submarine and not hasStatusMonitor) then
		return ""
	end

	-- Get a list of damaged rooms.
	local damaged_hulls = {}
	for gap in character_submarine.GetGaps(false) do
		-- Determine if it's a leak in the outer hull.
		if gap.FlowTargetHull and gap.open > 0.0 and (gap.ConnectedDoor == nil) and not gap.IsRoomToRoom then
			-- No duplicates and limit to 5 to keep the list short on massive subs.
			if not Utils.FindStringInTable(damaged_hulls, gap.FlowTargetHull.DisplayName.Value) and not (#damaged_hulls > 5) then
				table.insert(damaged_hulls, gap.FlowTargetHull.DisplayName.Value)
			end
		end
	end
	
	-- Get a list of flooded rooms and fires.
	local TotalNonWetRooms = 0
	local TotalFires = 0
	
	local flooded_rooms = {}
	local flaming_devices = {}
	--local holeCount = 0;
	for hull in character_submarine.GetHulls(false) do
		
		for firesource in hull.FireSources do
			if firesource.Size.X > 0 then
				TotalFires = TotalFires + 1
			end
		end
		
		if not hull.IsWetRoom then
			TotalNonWetRooms = TotalNonWetRooms + 1
			if hull.WaterPercentage > 25 and not Utils.FindStringInTable(flooded_rooms, hull.DisplayName.Value) then
				table.insert(flooded_rooms, hull.DisplayName.Value)
			end

			--[[for gap in hull.ConnectedGaps do
				if not gap.IsRoomToRoom then
					holeCount += 1--gap.Open
				end
			end]]--
		end
	end
	
	local TotalElectricalRepairables = 0
	local TotalDamagedElectricalRepairables = 0
	local damaged_electric_repairables = {}
		
	local TotalMechanicalRepairables = 0
	local TotalDamagedMechanicaRepairables = 0
	local damaged_machine_repairables = {}
		
	-- Get a list of devices that need repair, keep a running count of devices of the same type.
	for repairable in Item.RepairableItems do
		if repairable.Submarine == character_submarine and not repairable.HasTag("door") then
			-- Determine the type of repairable: electrical or mechanical.
			local electric = false
			local machine = false
			local repairable_component = repairable.GetComponent(Components.Repairable)
			for skill in repairable_component.RequiredSkills do
				if skill.Identifier == "mechanical" then
					machine = true
				end
				if skill.Identifier == "electrical" then
					electric = true
				end
			end

			-- Can't duplicate it in both lists... In vanilla devices aren't both anyway.
			if electric then
				TotalElectricalRepairables = TotalElectricalRepairables + 1
			elseif machine then
				TotalMechanicalRepairables = TotalMechanicalRepairables + 1
			end

			if repairable.ConditionPercentage < 25.0 then
				-- Navigation Terminal, Junction Box, Small Pump, Status Monitor
				local repairable_name = string.lower(repairable.Prefab.Name.Value)
				
				if electric then
					TotalDamagedElectricalRepairables = TotalDamagedElectricalRepairables + 1
					if damaged_electric_repairables[repairable_name] then
						damaged_electric_repairables[repairable_name] = damaged_electric_repairables[repairable_name] + 1
					else
						damaged_electric_repairables[repairable_name] = 1
					end
				elseif machine then
					TotalDamagedMechanicaRepairables = TotalDamagedMechanicaRepairables + 1
					if damaged_machine_repairables[repairable_name] then
						damaged_machine_repairables[repairable_name] = damaged_machine_repairables[repairable_name] + 1
					else
						damaged_machine_repairables[repairable_name] = 1
					end
				end
			end
		end
	end

	-- Everyone knows if the sub is breached, mechanics know specific details.
	local OuterHullStatus = ""
	if #damaged_hulls > 0 then
		if isMechanic then
			OuterHullStatus = OuterHullStatus .. "The outer hull is breached in the following areas: " .. table.concat(damaged_hulls, ", ") .. "."
		else
			OuterHullStatus = OuterHullStatus .. "The outer hull is breached."
		end
	end
	
	-- Everyone knows if the sub is on fire.
	local FireStatus = ""
	if TotalFires == 1 then
		FireStatus = FireStatus .. "There is a fire."
	elseif TotalFires > 1 then
		FireStatus = FireStatus .. "There are multiple fires."
	end
	
	-- Everyone knows if the sub is flooded, engineers know specific details.
	local FloodedStatus = ""
	if #flooded_rooms > 0 then
		local PercentageDescriptor = {"very slightly flooded", "slightly flooded", "significantly flooded", "severely flooded", "completely flooded"}
		local PercentFlooded = math.floor(#flooded_rooms / TotalNonWetRooms * 100)
		local FloodedIndex = math.min(math.floor(PercentFlooded / 25), 4) + 1
		
		if isMechanic then
			if PercentFlooded >= 75 then
				-- If the submarine is 75% to 100% flooded, there's no point in listing almost every room.
				FloodedStatus = FloodedStatus .. "The submarine is " .. PercentageDescriptor[FloodedIndex] .. "."
			else
				FloodedStatus = FloodedStatus .. "The submarine is " .. PercentageDescriptor[FloodedIndex] .. ", including these rooms: " .. table.concat(flooded_rooms, ", ") .. "."
			end
		else
			FloodedStatus = FloodedStatus .. "The submarine is " .. PercentageDescriptor[FloodedIndex] .. "."
		end
	end

	-- Engineers know how damaged the electrical systems are.
	local ElectricStatus = ""
	if TotalDamagedElectricalRepairables > 0 and isEngineer then
		local PercentageDescriptor = {"A minor amount", "Several", "Half", "Most", "All"}
		local PercentBroken = math.floor(TotalDamagedElectricalRepairables / TotalElectricalRepairables * 100)
		local BrokenIndex = math.min(math.floor(PercentBroken / 25), 4) + 1

		local listOfRepairables = {}
		local counter = 0
		for repairable, number in pairs(damaged_electric_repairables) do
			-- Limit this list to 5 devices.
			if counter >= 5 then
				break
			end
		
			if number == 1 then
				table.insert(listOfRepairables, repairable)
			else
				table.insert(listOfRepairables, string.format("%s (x%d)", repairable, number))
			end
			counter = counter + 1
		end
		
		-- If 75% to 100% of the devices are broken, there's no point in listing all of them.
		if PercentBroken >= 75 then
			ElectricStatus = ElectricStatus .. PercentageDescriptor[BrokenIndex] .. " of the electrical systems on the submarine are damaged."
		else
			ElectricStatus = ElectricStatus .. PercentageDescriptor[BrokenIndex] .. " of the electrical systems on the submarine are damaged, including: " .. table.concat(listOfRepairables, ", ") .. "."
		end
	end
	
	-- Mechanics know how damaged the machines are.
	local MechanicalStatus = ""
	if TotalDamagedMechanicaRepairables > 0 and isMechanic then
		local PercentageDescriptor = {"A minor amount", "Several", "Half", "Most", "All"}
		local PercentBroken = math.floor(TotalDamagedMechanicaRepairables / TotalMechanicalRepairables * 100)
		local BrokenIndex = math.min(math.floor(PercentBroken / 25), 4) + 1

		local listOfRepairables = {}
		local counter = 0
		for repairable, number in pairs(damaged_machine_repairables) do
			-- Limit this list to 5 devices.
			if counter > 5 then
				break
			end
		
			if number == 1 then
				table.insert(listOfRepairables, repairable)
			else
				table.insert(listOfRepairables, string.format("%s (x%d)", repairable, number))
			end
			counter = counter + 1
		end
		
		-- If 75% to 100% of the devices are broken, there's no point in listing all of them.
		if PercentBroken >= 75 then
			MechanicalStatus = MechanicalStatus .. PercentageDescriptor[BrokenIndex] .. " of the machines in the submarine are damaged."
		else
			MechanicalStatus = MechanicalStatus .. PercentageDescriptor[BrokenIndex] .. " of the machines in the submarine are damaged, including: " .. table.concat(listOfRepairables, ", ") .. "."
		end
	end
	
	return FireStatus .. " " .. OuterHullStatus .. " " .. FloodedStatus .. " " .. ElectricStatus .. " " .. MechanicalStatus
end

-- Tell the character its previous conversation history.
local function BuildConversationHistoryPrompt(character, source, conversationContext)
	if Conversations and type(Conversations.BuildConversationContextPrompt) == "function" then
		return Conversations.BuildConversationContextPrompt(character, source, conversationContext)
	end
	return ""
end

-- Split the prompt into different parts, as recommended by the OpenAI API.
-- Example:
--[[messages=[
	{"role": "system", "content": "You are a helpful assistant."},
	{"role": "user", "content": "Knock knock."},
	{"role": "assistant", "content": "Who's there?"},
	{"role": "user", "content": "Orange."},
],--]]
local function BuildJSONMessages(prompt_header, character, source, msg, conversationContext)
	local messages = {
		{ role = "system", content = tostring(prompt_header or "") }
	}
	if Conversations and type(Conversations.BuildDirectConversationMessages) == "function" then
		for _, previous in ipairs(Conversations.BuildDirectConversationMessages(
			character, source, conversationContext))
		do
			messages[#messages + 1] = {
				role = previous.role,
				content = previous.content,
			}
		end
	end

	-- The current input is a real final dialogue turn, not text embedded in the
	-- system instructions. Character-originated callbacks retain assistant role.
	messages[#messages + 1] = {
		role = character == source and "assistant" or "user",
		content = tostring(msg or ""),
	}
	return messages
end

-- Make the character walk toward the speaker.
local function MoveTowardSpeaker(character, speaker)
	local manager = character.AIController.ObjectiveManager
	local gotoObjective = AIObjectiveGoTo(speaker, character, manager)
	gotoObjective.SpeakIfFails = false
	gotoObjective.DebugLogWhenFails = false
	gotoObjective.AllowGoingOutside = false
	gotoObjective.CloseEnoughMultiplier = 1.5

	manager.AddObjective(gotoObjective)
end

local function NPCSpeakGuardAllows(responseGuard)
	if type(responseGuard) ~= "function" then return true end
	local ok, allowed = pcall(responseGuard)
	return ok and allowed == true
end

-- Make the character speak the data from API.
local function MakeCharacterSpeak(source, msg, character, str, identifier, delay, chatType,
	add_to_history, memoryContext, conversationContext, response_guard)
	if not NPCSpeakGuardAllows(response_guard) then return nil, 0 end
	local ChatProvider = AI_NPC.AI_Providers.CreateForPurpose("chat")
	local speech = ChatProvider:ParseResponse(str)
	if identifier == nil then
		identifier = Identifier.Empty
	end
	
	if speech and string.len(speech) > 0 then
	
		speech = SanitizeNPCSpeach(character, speech)
		local replySourceEventIds =
			type(memoryContext) == "table" and
				(memoryContext.replySourceEventIds or memoryContext.selectedEventIds) or {}
	
		if add_to_history then
			if source and source ~= character and msg and #msg > 0 then

				local sanitized_msg = SanitizeNPCSpeach(character, msg)

				-- Add the original message from the player to the NPC's conversation log.
				Conversations.AddToConversationHistoryNew(source, character, sanitized_msg)

				if AI_NPC.Config.EnableNPCMemories then
					Memories.RecordConversationExchange(
						character, source, msg, speech, replySourceEventIds, conversationContext)
				end
			end
		
			-- Add this line from the NPC to the player to the NPC's conversation history.
			Conversations.AddToConversationHistoryNew(character, source, speech)
		end

		local character_radio = character and character.Inventory and character.Inventory.GetItemInLimbSlot(InvSlotType.Headset) or nil
		local source_radio  = source and source.Inventory and source.Inventory.GetItemInLimbSlot(InvSlotType.Headset) or nil

		if chatType == ChatMessageType.Radio then
			if source then
				if not (character_radio and source_radio) then
					chatType = ChatMessageType.Default
				end
			else
				if not character_radio then
					chatType = ChatMessageType.Default
				end
			end
		else
			chatType = ChatMessageType.Default
		end

		-- Guarded speech is the interruption farewell. Emit its one short line now;
		-- a delayed Character.Speak call cannot be revoked if a newer interaction
		-- makes the farewell token stale during that delay.
		local guardedSpeech = type(response_guard) == "function"
		local delay_time = guardedSpeech and 0.0 or 1.0
		if not NPCSpeakGuardAllows(response_guard) then return nil, 0 end
		if guardedSpeech then
			character.Speak(speech, chatType, 0.0, identifier, delay)
		elseif(AI_NPC.Config.ResponseChunkSize > 0) then
			-- Split response into chunks.
			local messages = Utils.SplitBySentences(speech, AI_NPC.Config.ResponseChunkSize)

			-- Send each chunk with a delay based on its index.
			-- So first chunk is sent after 1 second, second chunk is sent after 2 seconds, etc.
			-- Adding a little extra delay after the first message to make longer messages less spammy: (index-1 * 0.5)
			-- First = 1 second, Second = 2.5 seconds, Third = 4 seconds, Fourth = 5.5 seconds
			for index, message in ipairs(messages) do
				delay_time = index + (index - 1) * 2 --1.5
				local chunkIdentifier = identifier
				if #messages > 1 and identifier ~= Identifier.Empty then
					chunkIdentifier = Identifier(identifier.ToString() .. "_chunk_" .. tostring(index))
				end
				character.Speak(message, chatType, delay_time, chunkIdentifier, delay)
			end
		else
			-- Send the entire message at once.
			character.Speak(speech, chatType, 1.0, identifier, delay)
		end

		if add_to_history and type(conversationContext) == "table" then
			Memories.CompleteConversationExchange(conversationContext, speech, replySourceEventIds)
		end

		local profile = Profiles.GetCharacterProfile(character)
		if profile and AI_NPC.Config.EnableTextToSpeech then
			local voice = profile.Voice
			local voice_speed = profile.VoiceSpeed
			local voice_instructions = profile.VoiceInstructions
			TextToSpeech.GenerateSpeechAndPlayAsync(
				speech, character, voice, voice_speed, voice_instructions,
				(chatType == ChatMessageType.Radio),
				guardedSpeech and { isCurrent = response_guard } or nil)
		end

		-- Make the character face the direction of the speaker if it's not moving they are in the same room.
		Conversations.MakeCharacterFaceOther(source, character)

		-- 50% chance for an idle character to walk toward speaker when using local chat.
		if source and source ~= character and not character.SelectedSecondaryItem and (math.random(1, 100) <= 50) and character.IsOnFriendlyTeam(source) and chatType == ChatMessageType.Default 
		and character.AIController and LuaUserData.IsTargetType(character.AIController, "Barotrauma.HumanAIController") 
		and LuaUserData.IsTargetType(character.AIController.ObjectiveManager.CurrentObjective, "Barotrauma.AIObjectiveIdle") then
			MoveTowardSpeaker(character, source)
		end

		return speech, delay_time
	end
	
	CharacterSpeechInfo[character.Name].IsSpeaking = false
	if type(conversationContext) == "table" then
		Memories.AbandonConversationExchange(conversationContext, "empty_or_invalid_response")
	end
	return nil, 0
end

local function ShouldSuppressInventoryPromptForNPCSpeak(identifier_string)
	identifier_string = tostring(identifier_string or "")
	return identifier_string:sub(1, 7) == "orders_"
end

-- Requests parsed Chat LLM text without speaking it. The autonomous manager
-- validates its session token between this callback and emission, which is the
-- critical boundary that prevents late HTTP callbacks from speaking after an
-- interruption or round transition.
function AI_NPC.Globals.RequestAutonomousCompletion(character, prompt, options, callback)
	options = options or {}
	if not character or type(prompt) ~= "string" or type(callback) ~= "function" then return false end
	if not AI_NPC.Config.EnableAPI or not AI_NPC.Config.EnableChat then
		callback(nil, "Chat/API is disabled")
		return false
	end

	local speechInfo = EnsureCharacterSpeechInfo(character)
	if speechInfo.AutonomousSessionId ~= options.sessionId then
		callback(nil, "speaker reservation is no longer current")
		return false
	end

	local imageBase64 = options.imageBase64 or options.image_b64
	local hasImage = type(imageBase64) == "string" and imageBase64 ~= ""
	-- Route image-bearing banter through the same model/provider fingerprint that
	-- passed the server's vision test. Text-only turns continue using Chat.
	local providerPurpose = hasImage and "vision" or "chat"
	local providerOk, ChatProvider = pcall(AI_NPC.AI_Providers.CreateForPurpose, providerPurpose)
	if not providerOk or not ChatProvider then
		callback(nil, "Unable to create the " .. providerPurpose .. " LLM provider: " .. tostring(ChatProvider))
		return false
	end

	pcall(File.Write, AI_NPC.Path .. "/Last_Prompt_Banter.txt", prompt)
	local requestPayload = { text = prompt }
	if type(options.responseFormat) == "table" then
		requestPayload.response_format = options.responseFormat
	end
	if tonumber(options.temperature) then
		requestPayload.temperature = tonumber(options.temperature)
	end
	if hasImage then
		requestPayload.image_b64 = imageBase64
		requestPayload.image_mime = options.imageMime or options.image_mime or "image/png"
	end
	local prepareOk, req, prepareError = pcall(function()
		local request, err = ChatProvider:PrepareRequest(requestPayload)
		return request, err
	end)
	if not prepareOk or not req then
		callback(nil, tostring(prepareError or req or "Unable to prepare autonomous chat request."))
		return false
	end

	local completed = false
	local function Finish(raw, err)
		if completed then return end
		completed = true

		local current = true
		if type(options.isCurrent) == "function" then
			local ok, result = pcall(options.isCurrent)
			current = ok and result == true
		end
		if not current then
			callback(nil, err or "autonomous request became stale")
			return
		end
		if raw == nil then
			callback(nil, err or "autonomous chat request returned no response")
			return
		end

		local parseOk, speech, parseError = pcall(function()
			local parsed, parseErr = ChatProvider:ParseResponse(raw)
			return parsed, parseErr
		end)
		if not parseOk or not speech or tostring(speech):match("^%s*$") then
			callback(nil, tostring(parseError or speech or "Unable to parse autonomous chat response."))
			return
		end
		callback(tostring(speech), nil)
	end

	local timeoutMs = req.transport == "chatgpt_app_server" and 190000 or 60000
	if not Timer or type(Timer.Wait) ~= "function" then
		Finish(nil, "autonomous chat request timeout scheduler is unavailable")
		return false
	end
	local timeoutOk, timeoutError = pcall(Timer.Wait, function()
		Finish(nil, "autonomous chat request timed out")
	end, timeoutMs)
	if not timeoutOk then
		Finish(nil, "unable to schedule autonomous chat timeout: " .. tostring(timeoutError))
		return false
	end

	local responsePath = AI_NPC.Path .. "/HTTP_Response_Banter.txt"
	local sendOk, started = pcall(AI_NPC.AI_Providers.SendRequest, req,
		function(raw) Finish(raw, nil) end, responsePath)
	if not sendOk then
		Finish(nil, "Unable to send autonomous chat request: " .. tostring(started))
		return false
	end
	-- Some bridge failures invoke the callback synchronously and still return
	-- false. The completed guard keeps that path from firing twice.
	if started == false and not completed then
		Finish(nil, "Autonomous chat request could not start")
		return false
	end
	return started ~= false
end

-- Emits one already-parsed line. This intentionally bypasses response
-- chunking, movement, short-history writes, and Memory V2 capture; the manager
-- records exactly one short-history entry after a successful emission.
local function SanitizeAutonomousSpeech(character, text, listener, otherListeners)
	local speech = tostring(text or "")
	speech = speech:gsub("^%s*```[%w_-]*%s*", ""):gsub("%s*```%s*$", "")
	-- One provider completion owns one turn. If a model ignores the one-line
	-- instruction and writes a miniature transcript, keep only its first line.
	speech = speech:gsub("^%s+", "")
	speech = speech:match("^[^\r\n]*") or speech
	speech = speech:gsub("\\", "")
	speech = speech:gsub("%%", " percent")

	local function EscapePattern(value)
		return tostring(value or ""):gsub("([^%w])", "%%%1")
	end
	local function StripOuterQuotePair(value)
		value = tostring(value or ""):match("^%s*(.-)%s*$") or ""
		local pairs = { { '"', '"' }, { "'", "'" }, { "“", "”" }, { "‘", "’" } }
		for _, pair in ipairs(pairs) do
			local opening, closing = pair[1], pair[2]
			if #value >= #opening + #closing and value:sub(1, #opening) == opening and
				value:sub(-#closing) == closing
			then
				return value:sub(#opening + 1, #value - #closing)
			end
		end
		return value
	end
	local fullName = EscapePattern(character.Name)
	local rawFirstName = tostring(character.Name):match("^(%S+)") or ""
	local firstName = EscapePattern(rawFirstName)
	local listeners = {}
	if type(listener) == "table" and listener.Name == nil and listener.ID == nil then
		for _, candidate in ipairs(listener) do listeners[#listeners + 1] = candidate end
	elseif listener then
		listeners[1] = listener
	end
	for _, candidate in ipairs(type(otherListeners) == "table" and otherListeners or {}) do
		local alreadyIncluded = false
		for _, existing in ipairs(listeners) do
			if existing == candidate then alreadyIncluded = true break end
		end
		if not alreadyIncluded then listeners[#listeners + 1] = candidate end
	end
	-- A response beginning with any other participant's label belongs to the
	-- wrong bot; reject it. Natural vocatives later in a sentence
	-- ("You know, Beta: ...") remain intact.
	for _, other in ipairs(listeners) do
		if other ~= character then
			local rawListenerName = tostring(other and other.Name or "")
			local listenerName = EscapePattern(rawListenerName)
			local rawListenerFirstName = rawListenerName:match("^(%S+)") or ""
			local listenerFirstName = EscapePattern(rawListenerFirstName)
			if (listenerName ~= "" and speech:match("^%s*" .. listenerName .. "%s*:")) or
				(listenerFirstName ~= "" and
					string.lower(rawListenerFirstName) ~= string.lower(rawFirstName) and
					speech:match("^%s*" .. listenerFirstName .. "%s*:"))
			then
				return ""
			end
		end
	end
	if fullName ~= "" then speech = speech:gsub("^%s*" .. fullName .. "%s*:%s*", "") end
	if firstName ~= "" then speech = speech:gsub("^%s*" .. firstName .. "%s*:%s*", "") end
	speech = speech:gsub("^%s*You%s*:%s*", "")
	-- Remove only a provider-added wrapper. Internal quotations are legitimate
	-- dialogue content and deleting them made callbacks and quoted phrases break.
	speech = Utils.TrimLeadingWhitespace(StripOuterQuotePair(speech))
	speech = speech:match("^%s*(.-)%s*$") or ""
	if #speech > 480 then speech = speech:sub(1, 477) .. "..." end
	return speech
end

-- Autonomous TTS is serialized across the whole conversation, not separately
-- per bot. Native playback owns the final ordering; this Lua queue may prepare
-- the next clip while the current one is still audible so TTS does not lag a
-- full turn behind the text conversation.
local PumpAutonomousSpeechAudio

local function HasAutonomousRadio(character)
	if not character then return false end
	local ok, radio = pcall(function()
		return character.Inventory and
			character.Inventory.GetItemInLimbSlot(InvSlotType.Headset)
	end)
	return ok and radio ~= nil
end

local function CanPlayAutonomousAudio(character)
	return character and not character.Removed and not character.IsDead and
		not character.IsUnconscious and HasAutonomousRadio(character)
end

local function EstimateAutonomousAudioMs(entry)
	local speed = math.max(0.5, tonumber(entry.voiceSpeed) or 1.0)
	local words = 0
	for _ in tostring(entry.text or ""):gmatch("%S+") do words = words + 1 end
	-- Use the slower of a character and word estimate. This is deliberately
	-- conservative on a server, where only each client knows the exact decoded
	-- OGG duration; client-side C# queuing provides the final ordering guarantee.
	local characterEstimate = #entry.text * 70 + 700
	local wordEstimate = words * 480 + 700
	return math.max(1400, math.min(30000,
		math.floor(math.max(characterEstimate, wordEstimate) / speed)))
end

local function RemoveAudioEntry(state, entry)
	for index, queued in ipairs(state.items) do
		if queued == entry then
			table.remove(state.items, index)
			return
		end
	end
end

local function RemovePlayingAudioEntry(state, entry)
	for index, playing in ipairs(state.playingEntries or {}) do
		if playing == entry then
			table.remove(state.playingEntries, index)
			return
		end
	end
end

local function ReleaseAudioStateIfEmpty(state)
	if not state or state.active or #state.items > 0 or
		#(state.playingEntries or {}) > 0 then return end
	if AutonomousSpeechAudioQueues[state.sessionId] == state then
		AutonomousSpeechAudioQueues[state.sessionId] = nil
	end
end

-- The native callback occurs at the instant the decoded clip starts. Use the
-- real duration reported by the sound handle and notify the conversation
-- manager at 70% playback, which is early enough to prepare the reply without
-- allowing the text exchange to race ahead of its voice audio.
local function ScheduleAutonomousAudioHandoff(state, entry, played)
	if entry.handoffResolved then return end
	entry.handoffResolved = true
	local callback = entry.onPlaybackHandoff
	if type(callback) ~= "function" then return end

	local durationMs = tonumber(entry.playbackDurationMs) or 0
	if played and durationMs > 0 and Timer and type(Timer.Wait) == "function" then
		local handoffMs = math.max(1, math.floor(durationMs * 0.70 + 0.5))
		Timer.Wait(function()
			if entry.handoffDelivered then return end
			entry.handoffDelivered = true
			if AutonomousSpeechAudioQueues[state.sessionId] ~= state or
				entry.cancelled then return end
			pcall(callback, true, durationMs)
		end, handoffMs)
	else
		-- TTS-disabled/failure paths fall back to the manager's bounded text
		-- delay instead of stalling the autonomous session indefinitely.
		pcall(callback, false, durationMs)
	end
end

local function FinishAutonomousAudio(state, entry, played)
	if state.active ~= entry then return end
	state.active = nil
	RemoveAudioEntry(state, entry)
	ScheduleAutonomousAudioHandoff(state, entry, played)

	local measuredDuration = tonumber(entry.playbackDurationMs) or 0
	local retentionMs = played and math.max(measuredDuration,
		EstimateAutonomousAudioMs(entry)) or 0
	if retentionMs > 0 and Timer and type(Timer.Wait) == "function" then
		state.playingEntries[#state.playingEntries + 1] = entry
		Timer.Wait(function()
			if AutonomousSpeechAudioQueues[state.sessionId] ~= state then return end
			RemovePlayingAudioEntry(state, entry)
			ReleaseAudioStateIfEmpty(state)
		end, retentionMs)
	end

	-- Native singleplayer/client queues prevent overlap. Once playback starts,
	-- conversion of a newly generated follow-up may safely begin in parallel.
	PumpAutonomousSpeechAudio(state)
	ReleaseAudioStateIfEmpty(state)
end

PumpAutonomousSpeechAudio = function(state)
	if not state or state.active then return end
	while state.items[1] and
		(state.items[1].cancelled or not CanPlayAutonomousAudio(state.items[1].character)) do
		local rejected = table.remove(state.items, 1)
		ScheduleAutonomousAudioHandoff(state, rejected, false)
	end
	local entry = state.items[1]
	if not entry then
		ReleaseAudioStateIfEmpty(state)
		return
	end

	local character = entry.character
	state.active = entry
	AutonomousSpeechAudioJobSequence = AutonomousSpeechAudioJobSequence + 1
	entry.jobToken = AutonomousSpeechAudioJobSequence
	local estimatedDurationMs = EstimateAutonomousAudioMs(entry)
	local options = {
		timeoutMs = 60000,
		conversionTimeoutMs = 150000,
		autonomousSessionToken = state.audioToken,
		autonomousJobToken = entry.jobToken,
		estimatedDurationMs = estimatedDurationMs,
		isCurrent = function()
			return AutonomousSpeechAudioQueues[state.sessionId] == state and
				state.active == entry and not entry.cancelled and
				CanPlayAutonomousAudio(character) and
				AI_NPC.Config.EnableAPI and AI_NPC.Config.EnableTextToSpeech
		end,
		onComplete = function(played, _, durationMilliseconds)
			entry.playbackDurationMs = tonumber(durationMilliseconds) or 0
			FinishAutonomousAudio(state, entry, played == true)
		end
	}
	local ok, started = pcall(TextToSpeech.GenerateSpeechAndPlayAsync,
		entry.text, character, entry.voice, entry.voiceSpeed,
		-- Autonomous banter is always a radio exchange. Keep synthesized audio
		-- on the same channel/effect path as the visible chat line.
		entry.voiceInstructions, true, options)
	if (not ok or started == false) and state.active == entry then
		FinishAutonomousAudio(state, entry, false)
	end
end

local function AddAutonomousAudioParticipant(state, character)
	if not state or not character then return end
	for _, existing in ipairs(state.participants or {}) do
		if existing == character then return end
	end
	state.participants = state.participants or {}
	state.participants[#state.participants + 1] = character
end

local function QueueAutonomousSpeechAudio(character, speech, profile, sessionId,
	onPlaybackHandoff, participants)
	local state = AutonomousSpeechAudioQueues[sessionId]
	if not state then
		AutonomousSpeechAudioTokenSequence = AutonomousSpeechAudioTokenSequence + 1
		state = {
			sessionId = sessionId,
			audioToken = AutonomousSpeechAudioTokenSequence,
			items = {},
			active = nil,
			playingEntries = {},
			participants = {}
		}
		AutonomousSpeechAudioQueues[sessionId] = state
	end
	AddAutonomousAudioParticipant(state, character)
	for _, participant in ipairs(type(participants) == "table" and participants or {}) do
		AddAutonomousAudioParticipant(state, participant)
	end
	state.items[#state.items + 1] = {
		character = character,
		text = speech,
		voice = profile.Voice,
		voiceSpeed = profile.VoiceSpeed,
		voiceInstructions = profile.VoiceInstructions,
		sessionId = sessionId,
		onPlaybackHandoff = onPlaybackHandoff,
		handoffResolved = false,
		cancelled = false
	}
	PumpAutonomousSpeechAudio(state)
	return true
end

local function CancelAutonomousAudioState(state)
	if not state then return false end
	if TextToSpeech and type(TextToSpeech.CancelAutonomousSpeech) == "function" then
		pcall(TextToSpeech.CancelAutonomousSpeech, state.audioToken)
	end
	for _, entry in ipairs(state.items) do entry.cancelled = true end
	for _, entry in ipairs(state.playingEntries or {}) do entry.cancelled = true end
	-- Pending entries can be dropped now. The active HTTP request remains until
	-- its guarded callback/timeout completes, at which point it cannot play.
	for index = #state.items, 1, -1 do
		local entry = state.items[index]
		if entry ~= state.active then table.remove(state.items, index) end
	end
	AutonomousSpeechAudioQueues[state.sessionId] = nil
	return true
end

HasPendingAutonomousSpeechAudio = function(character)
	for _, state in pairs(AutonomousSpeechAudioQueues) do
		for _, participant in ipairs(state.participants or {}) do
			if participant == character then return true end
		end
		if state.active and state.active.character == character then return true end
		for _, entry in ipairs(state.items) do
			if not entry.cancelled and entry.character == character then return true end
		end
		for _, entry in ipairs(state.playingEntries or {}) do
			if not entry.cancelled and entry.character == character then return true end
		end
	end
	return false
end

function AI_NPC.Globals.HasPendingAutonomousSpeechAudio(character)
	if character then return HasPendingAutonomousSpeechAudio(character) end
	return next(AutonomousSpeechAudioQueues) ~= nil
end

function AI_NPC.Globals.CancelAutonomousSpeechAudio(sessionId)
	if not sessionId then return false end
	return CancelAutonomousAudioState(AutonomousSpeechAudioQueues[sessionId])
end

function AI_NPC.Globals.CancelAutonomousSpeechAudioForCharacter(character)
	if not character then return false end
	local cancelled = false
	for _, state in pairs(AutonomousSpeechAudioQueues) do
		local includesCharacter = false
		for _, participant in ipairs(state.participants or {}) do
			if participant == character then includesCharacter = true break end
		end
		if not includesCharacter then
			includesCharacter = state.active and state.active.character == character
		end
		if not includesCharacter then
			for _, entry in ipairs(state.items) do
				if entry.character == character then includesCharacter = true break end
			end
		end
		if not includesCharacter then
			for _, entry in ipairs(state.playingEntries or {}) do
				if entry.character == character then includesCharacter = true break end
			end
		end
		if includesCharacter then
			cancelled = CancelAutonomousAudioState(state) or cancelled
		end
	end
	return cancelled
end

function AI_NPC.Globals.CancelAllAutonomousSpeechAudio()
	local cancelled = false
	for _, state in pairs(AutonomousSpeechAudioQueues) do
		cancelled = CancelAutonomousAudioState(state) or cancelled
	end
	if TextToSpeech and type(TextToSpeech.CancelAllAutonomousSpeech) == "function" then
		local ok, result = pcall(TextToSpeech.CancelAllAutonomousSpeech)
		cancelled = (ok and result == true) or cancelled
	end
	return cancelled
end

function AI_NPC.Globals.EmitAutonomousSpeech(character, text, identifier, sessionId,
	listener, onPlaybackHandoff, otherListeners)
	if not character then return nil, 0 end
	local speechInfo = EnsureCharacterSpeechInfo(character)
	if speechInfo.AutonomousSessionId ~= sessionId then return nil, 0 end
	-- Fail closed when the headset is removed between the manager's last
	-- eligibility check and emission. Banter must never fall back to local chat.
	if not HasAutonomousRadio(character) then return nil, 0 end

	local speech = SanitizeAutonomousSpeech(character, text, listener, otherListeners)
	if not speech or speech:match("^%s*$") then return nil, 0 end

	local speechIdentifier = Identifier(tostring(identifier or "ai_autonomous"))
	character.Speak(speech, ChatMessageType.Radio, 0.0, speechIdentifier, 0.0)

	local now = Timer.GetTime()
	speechInfo.LastSpeech = now
	LastSpeech = now

	local profile = Profiles.GetCharacterProfile(character)
	local audioQueued = false
	if profile and AI_NPC.Config.EnableTextToSpeech and
		TextToSpeech.SupportsCancellableAutonomousPlayback == true
	then
		local audioParticipants = {}
		if type(listener) == "table" and listener.Name == nil and listener.ID == nil then
			for _, candidate in ipairs(listener) do audioParticipants[#audioParticipants + 1] = candidate end
		elseif listener then
			audioParticipants[1] = listener
		end
		for _, candidate in ipairs(type(otherListeners) == "table" and otherListeners or {}) do
			audioParticipants[#audioParticipants + 1] = candidate
		end
		audioQueued = QueueAutonomousSpeechAudio(character, speech, profile,
			sessionId, onPlaybackHandoff, audioParticipants) == true
	end

	return speech, 1.0, audioQueued
end

-- Used to refine canned speech from NPCs with AI.
function AI_NPC.Globals.NPCSpeak(character, messageType, message, identifier, delay, extrainfo, add_to_history, speak_to, paced_order_report, bypass_speech_pacing, response_guard)
	-- A stale farewell must not cancel a newer autonomous session or reserve its
	-- former speaker while an LLM request is being prepared.
	if not NPCSpeakGuardAllows(response_guard) then return false end
	if AI_NPC.AutonomousConversations and AI_NPC.AutonomousConversations.CancelForCharacter then
		AI_NPC.AutonomousConversations.CancelForCharacter(character, "higher-priority NPC speech")
	end
	if AI_NPC.Globals.CancelAutonomousSpeechAudioForCharacter then
		AI_NPC.Globals.CancelAutonomousSpeechAudioForCharacter(character)
	end

	-- Resolve an explicitly addressed bot before spam/provider gates. Even if the
	-- new line is later skipped, direct operational speech takes priority over
	-- that target's active or still-draining autonomous audio.
	local target = nil
	local reply = false
	if speak_to then
		reply = true
		print("\"" .. speak_to .. "\"")
		target = Utils.FindBestBotToSpeakTo(character, speak_to)
		if target then
			if AI_NPC.AutonomousConversations and AI_NPC.AutonomousConversations.CancelForCharacter then
				AI_NPC.AutonomousConversations.CancelForCharacter(target, "addressed by higher-priority NPC speech")
			end
			if AI_NPC.Globals.CancelAutonomousSpeechAudioForCharacter then
				AI_NPC.Globals.CancelAutonomousSpeechAudioForCharacter(target)
			end
		end
	end

	if not AI_NPC.Config.EnableChat then
		return
	end

	-- Prevent spam. TODO: Test this.
	local identifier_string = identifier.ToString()
	if #identifier_string >= 3 and identifier_string:sub(1, 3) == "ai_" then
		Utils.PrintDebugInfo("   AI speech detected: " .. identifier_string)
		return false
	end

	for ident, ftime in pairs(character.prevAiChatMessages) do
		if string.find(ident.ToString(), identifier_string) and ftime >= Timer.GetTime() - delay then
			Utils.PrintDebugInfo("   Character already said this: " .. ident.ToString())
			return false
		end
	end

	if CharacterSpeechInfo[character.Name] then
	
		if CharacterSpeechInfo[character.Name].LastSpeech then
			Utils.PrintDebugInfo("   Seconds since last speech: " .. Timer.GetTime() - CharacterSpeechInfo[character.Name].LastSpeech)
		end
		
		-- Already waiting on a response from this character.
		if CharacterSpeechInfo[character.Name].IsSpeaking then
			Utils.PrintDebugInfo("   Character is already speaking.")
			
			-- However, we've been waiting 30 seconds already so something probably went wrong.
			if (Timer.GetTime() - CharacterSpeechInfo[character.Name].LastSpeech) > 30.0 then
				-- Reset the IsSpeaking flag so that it doesn't stay stuck.
				CharacterSpeechInfo[character.Name].IsSpeaking = false
			else
				-- If it has been less than 30 seconds, maybe it's just slow.
				return false
			end
		end
		
		-- Order reports apply their own per-character full/compact/skip pacing.
		if not paced_order_report and not bypass_speech_pacing and
			(Timer.GetTime() - CharacterSpeechInfo[character.Name].LastSpeech) < 5.0
		then
			Utils.PrintDebugInfo("   Blocked to prevent spam.")
			return false
		end
		
		-- Keep a small crew-wide gap between paced reports so simultaneous orders do not overlap.
		local minimumGlobalSpeechInterval = paced_order_report and 0.75 or 5.0
		if not bypass_speech_pacing and
			(Timer.GetTime() - LastSpeech) < minimumGlobalSpeechInterval
		then
			Utils.PrintDebugInfo("   Blocked to prevent spam, globally.")
			return false
		end
	else
		CharacterSpeechInfo[character.Name] = {IsSpeaking = false, LastSpeech = 0.0}
	end

	Utils.PrintDebugInfo("   Building prompt.")
	
	local prompt_header = AI_NPC.Config.PromptInstructions
	prompt_header = prompt_header .. " <CUSTOM_INSTRUCTIONS>\\n\\n"
	prompt_header = prompt_header .. "<LANGUAGE> <DEMOGRAPHICS> <PROFILE> <SKILLS> <MISSIONS> <LOCATION> <ORDERS> <SUBMARINE> <INVENTORY> <HEALTH> <MEMORY> <BESTIARY> <CONVERSATION_HISTORY> <EXTRA_INFO> "
	
	local CustomInstructionsPrompt = BuildCustomInstructionsPrompt()
	prompt_header = prompt_header:gsub("<CUSTOM_INSTRUCTIONS>", CustomInstructionsPrompt)
	
	local LanguagePrompt = BuildLanguagePrompt(character)
	prompt_header = prompt_header:gsub("<LANGUAGE>", LanguagePrompt)
	
	local CharacterProfilePrompt = BuildCharacterProfilePrompt(character)
	prompt_header = prompt_header:gsub("<PROFILE>", CharacterProfilePrompt)

	local SkillProficiencyPrompt = BuildSkillProficiencyPrompt(character)
	prompt_header = prompt_header:gsub("<SKILLS>", SkillProficiencyPrompt)
	
	local DemographicsPrompt = BuildDemographicsPrompt(character)
	prompt_header = prompt_header:gsub("<DEMOGRAPHICS>", DemographicsPrompt)
	
	local LocationPrompt = BuildLocationPrompt(character)
	prompt_header = prompt_header:gsub("<LOCATION>", LocationPrompt)
	
	local SubmarinePrompt = BuildSubmarineStatePrompt(character)
	prompt_header = prompt_header:gsub("<SUBMARINE>", SubmarinePrompt)
	
	local InventoryPrompt = BuildInventoryPrompt(character, not ShouldSuppressInventoryPromptForNPCSpeak(identifier_string))
	prompt_header = prompt_header:gsub("<INVENTORY>", InventoryPrompt)
	
	local OrdersPrompt = BuildOrdersPrompt(character)
	prompt_header = prompt_header:gsub("<ORDERS>", OrdersPrompt)
	
	local MissionsPrompt = paced_order_report and "" or BuildMissionsPrompt(character)
	prompt_header = prompt_header:gsub("<MISSIONS>", MissionsPrompt)

	local HealthPrompt = BuildHealthPrompt(character)
	prompt_header = prompt_header:gsub("<HEALTH>", HealthPrompt)

	local ExtraInfoPrompt = tostring(extrainfo or "")
	local BestiaryPrompt = AI_NPC.Bestiary.BuildContext(message, ExtraInfoPrompt, 3)
	if ExtraInfoPrompt:find("[BESTIARY KNOWLEDGE]", 1, true) then
		BestiaryPrompt = ExtraInfoPrompt
		ExtraInfoPrompt = ""
	end
	if target and math.random(1, 100) > 90 then
		reply = false
		print(reply)
		ExtraInfoPrompt = ExtraInfoPrompt .. " Your response should be a statement, not a question, and should not expect a reply. "
	end
	prompt_header = prompt_header:gsub("<BESTIARY>", function()
		return BestiaryPrompt
	end)
	prompt_header = prompt_header:gsub("<EXTRA_INFO>", ExtraInfoPrompt)

	prompt_header = prompt_header:gsub("<MEMORY>", "")

	prompt_header = Utils.EscapeQuotes(prompt_header)

	local ConversationHistoryPrompt = BuildConversationHistoryPrompt(character, nil, nil)
	prompt_header = prompt_header:gsub("<CONVERSATION_HISTORY>", function()
		return ConversationHistoryPrompt
	end)

	prompt_header = prompt_header .. "\\n\\nConvey meaning: "

	-- Save some tokens by replacing consecutive spaces with a single space.
	prompt_header = prompt_header:gsub("%s+", " ")

	-- Concatenate the header prompt with the player message.
	prompt_header = prompt_header .. "\\\"" .. message .. "\\\""

	-- Write the full prompt to a file for debugging purposes.
	File.Write(AI_NPC.Path .. "/Last_Prompt.txt", prompt_header)
	
	local ChatProvider = AI_NPC.AI_Providers.CreateForPurpose("chat")
	local params = { text = prompt_header }
	local req, err = ChatProvider:PrepareRequest(params)

	if not req then
		Utils.PrintErrorText(err or "Unable to prepare chat request.")
		return false
	end
	-- Generic NPC speech that survives the pacing/provider gates supersedes a
	-- farewell scheduled by its earlier banter cancellation. Order reports have
	-- already entered the coalesced NoteOrderSpeech path, and a farewell carries
	-- its own response guard, so neither should invalidate its current token.
	if response_guard == nil and paced_order_report ~= true then
		local manager = AI_NPC.AutonomousConversations
		if manager and type(manager.BeginPriorityInteraction) == "function" then
			pcall(manager.BeginPriorityInteraction, "higher-priority NPC speech request")
		end
	end

	local savePath = AI_NPC.Path .. "/HTTP_Response.txt" -- Save HTTP response to a file for debugging purposes.

	-- Send the prompt to API and process the output in MakeCharacterSpeak.
	-- Comment this line out to test prompt formation without sending to API.
	CharacterSpeechInfo[character.Name].IsSpeaking = true
	CharacterSpeechInfo[character.Name].LastSpeech = Timer.GetTime()
	LastSpeech = CharacterSpeechInfo[character.Name].LastSpeech
	AI_NPC.AI_Providers.SendRequest(req,
		function(res)
			-- Recheck after the asynchronous provider call. If another priority
			-- interaction or banter session advanced the token, emit nothing.
			if not NPCSpeakGuardAllows(response_guard) then
				if CharacterSpeechInfo[character.Name] then
					CharacterSpeechInfo[character.Name].IsSpeaking = false
				end
				return
			end
			if target and reply then add_to_history = false end
			local msg, delay_reply = MakeCharacterSpeak(
				nil, nil, character, res, Identifier("ai_" .. identifier_string),
				delay, messageType, add_to_history, nil, nil, response_guard)
			if CharacterSpeechInfo[character.Name] then
				CharacterSpeechInfo[character.Name].IsSpeaking = false
			end
			if target and reply and msg and delay_reply then
				--CharacterSpeechInfo[character.Name] = {IsSpeaking = false, LastSpeech = 0.0}
				CharacterSpeechInfo[target.Name] = {IsSpeaking = false, LastSpeech = 0.0}
				Conversations.MakeCharacterFaceOther(character, target)
				AI_NPC.Globals.ProcessPlayerSpeach(character, target, msg, messageType, delay_reply, "", "", nil)
			end
		end, savePath)
	return true
end

-- Patch to the Speak function to allow for NPCs to talk through AI without the player explicitly commanding them.
-- Used in SP for NPC speech and Player orders, but not Player speech.
-- Used in MP for NPC speech only.
Hook.Patch('Barotrauma.Character', 'Speak', function(instance, ptable) 
	ptable.PreventExecution = false

	-- Any operational/vanilla line interrupts banter. Autonomous emissions are
	-- the sole exception; their ai_autonomous_ identifier also bypasses the
	-- generic unprompted-speech transformation below.
	local incomingIdentifier = ptable and ptable['identifier'] or nil
	local incomingIdentifierString = ""
	if incomingIdentifier and incomingIdentifier ~= Identifier.Empty then
		local ok, value = pcall(function() return incomingIdentifier.ToString() end)
		if ok then incomingIdentifierString = tostring(value or "") end
	end
	-- Renew the quiet window at actual emission time as well as request time.
	-- Slow order/dialogue LLM calls can outlive the original 40 seconds.
	if incomingIdentifierString == "ai_orderreport" or
		incomingIdentifierString:sub(1, 10) == "ai_orders_"
	then
		NotifyAutonomousBanter("NoteOrderSpeech")
	elseif incomingIdentifierString == "ai_dialogaffirmative" then
		NotifyAutonomousBanter("NoteDirectDialogue")
	end
	if incomingIdentifierString:sub(1, 14) ~= "ai_autonomous_" then
		if AI_NPC.AutonomousConversations and AI_NPC.AutonomousConversations.CancelForCharacter then
			AI_NPC.AutonomousConversations.CancelForCharacter(instance, "higher-priority character speech")
		end
		if AI_NPC.Globals.CancelAutonomousSpeechAudioForCharacter then
			AI_NPC.Globals.CancelAutonomousSpeechAudioForCharacter(instance)
		end
	end

	-- RepairTool emits these vanilla identifiers at the instant a gap closes.
	-- While our foreign-interior FIX_LEAKS task owns the bot, replace that
	-- vanilla emission with the same localized text routed through
	-- OrderStageSpeak. This keeps progress under order-report settings, pacing,
	-- and optional NPCSpeak naturalization instead of unprompted-chat chance.
	if (incomingIdentifierString == "leakfixed" or
		incomingIdentifierString == "leaksfixed") and
		instance and instance.IsBot and instance.IsOnPlayerTeam and
		AI_NPC.Orders and
		type(AI_NPC.Orders.TryRouteOffHomeFixLeaksProgressReport) == "function"
	then
		local routedOk, routed = pcall(
			AI_NPC.Orders.TryRouteOffHomeFixLeaksProgressReport,
			instance,
			incomingIdentifierString,
			ptable and ptable['message'] or nil)
		if routedOk and routed == true then
			-- Prevent Character.Speak from also queueing the original vanilla line.
			ptable['message'] = ""
			return
		end
	end

	-- Check if configuration setting for this feature is turned on.
	if not AI_NPC.Config.EnableUnpromptedChat or not AI_NPC.Config.EnableChat then
		return
	end
	
	-- Only use this for bots.
	-- This prevents it from running whenever the player assigns an order.
	if not instance.IsBot then
		return
	end

	-- Exclude NPCs not on a player team.
	-- This will exclude outpost chatter.
	if not instance.IsOnPlayerTeam then
		return
	end
	
	-- Skip empty identifiers.
	-- Just let anything with no identifier through, it doesn't work well with AI.
	-- Examples: random NPC conversations and positive/negative response to orders like "Yes, sir!"
	if not ptable['identifier'] or ptable['identifier'] == Identifier.Empty then
		--PrintDebugInfo("Non-AI speech detected: '" .. ptable['message'] .. "', EMPTY IDENTIFIER")
		return
	end
				
	local identifier = ptable['identifier']
	local identifier_string = identifier.ToString()
			
	-- Ignore speech already ran through AI.
	if #identifier_string >= 3 and identifier_string:sub(1, 3) == "ai_" then
		Utils.PrintDebugInfo("AI speech detected: " .. identifier_string)
		return
	elseif CharacterSpeechInfo[instance.Name] and CharacterSpeechInfo[instance.Name].IsSpeaking then
		local now = Timer.GetTime()
		local key = tostring(instance.Name)
		if not SpeechSkipDebugLastTime[key] or now - SpeechSkipDebugLastTime[key] >= 10.0 then
			SpeechSkipDebugLastTime[key] = now
			Utils.PrintDebugInfo("Skipping because character is currently saying something with AI.")
		end
		ptable['message'] = ""
		return
	end

	-- Skip identifiers that should be ignored.
	--if IsIgnoredSpeach(identifier) then
	--	return
	--end

	--if string.find(identifier, "CharacterIssues") then
	--	ptable['message'] = ""
	--end

	-- At this point we are at speech that can be processed via AI.
	Utils.PrintDebugInfo("Non-AI speech detected: '" .. identifier_string .. ", " .. ptable['message'])	
				
	-- Determine if something similar has already been said by this NPC.
	-- Once an NPC says something with an identifier, Barotrauma holds it in prevAiChatMessages until the minimum delay has been reached.
	-- So if the identifier itself or the ai_ prefixed identifier are in the prevAiChatMessages queue, this has already been said recently.
	for ident, ftime in pairs(instance.prevAiChatMessages) do
		if IsCharacterStatusDialogueIdentifier(identifier) or string.find(ident.ToString(), identifier_string) then --ident == ptable['identifier'] then
			Utils.PrintDebugInfo("   " .. tostring(ident) .. ", " .. tostring(ftime))--tostring(string.find(ident.ToString(), ptable['identifier'].ToString())))
			Utils.PrintDebugInfo("   " .. Timer.GetTime() .. " - " .. ptable['minDurationBetweenSimilar'] .. " = " .. tostring(Timer.GetTime() - ptable['minDurationBetweenSimilar']))
			if (ftime >= Timer.GetTime() - ptable['minDurationBetweenSimilar']) then
				Utils.PrintDebugInfo("   Already said this.")
				
				if string.find(identifier_string, "CharacterIssues") then
					ptable['message'] = ""
				end
				
				return
			else
				Utils.PrintDebugInfo("   Can say this.")
			end
		--elseif IsCharacterStatusDialogueIdentifier(ident) and IsCharacterStatusDialogueIdentifier(identifier) then
		--	PrintDebugInfo("   Already said this.")
		--	ptable['message'] = ""
		--	return
		end
	end

	-- Random chance as determined from the ChanceForNPCSpeech configuration setting.
	-- Just to reduce token use, if desired.	
	if math.random(1, 100) >= AI_NPC.Config.ChanceForNPCSpeech then
		Utils.PrintDebugInfo("   Skipping because of random chance.")
		if string.find(identifier_string, "CharacterIssues") then
			ptable['message'] = ""
		end
		return
	end
	--if (not string.find(identifier, "CharacterIssues")) and math.random(1, 100) >= AI_NPC.Config.ChanceForNPCSpeech then
	--	PrintDebugInfo("   Skipping because of random chance.")
		--if string.find(identifier, "CharacterIssues") then
	--		ptable['message'] = ""
		--end
	--	return
	--end
	
	local probability, delay, msg, extrainfo = GetAdjustedNPCSpeach(ptable['message'], identifier, ptable['minDurationBetweenSimilar'], instance)
	if math.random(1, 100) >= probability then
		Utils.PrintDebugInfo("   Skipping because of low probability.")
		if string.find(identifier_string, "CharacterIssues") then
			ptable['message'] = ""
		end
		return
	end
	
	local addToHistory = true
	if IsCharacterStatusDialogueIdentifier(identifier) then
		addToHistory = false
	end

	-- Send the message to AI for transformation.
	-- If it returns true, it means the NPC chat has been sent to AI. Once the response has been received, that response function will call this Speak hook again
	-- with the identifier starting with "ai_", which will be ignored by this function.
	Utils.PrintDebugInfo("   Attempting to run through AI.")
	--  ptable['messageType']
	local spoke =  AI_NPC.Globals.NPCSpeak(instance, ChatMessageType.Radio, msg, identifier, delay, extrainfo, addToHistory)
	
	-- This prevents the original message from being processed by the Barotrauma.Character.Speak() function.
	-- So it won't be spoken or added to the character's prevAiChatMessageQueue.
	ptable['message'] = ""

end, Hook.HookMethodType.Before)

-- The original C# Speak function, for reference in the hook above.
-- This runs after the hook.
--[[
public void Speak(string message, ChatMessageType? messageType = null, float delay = 0.0f, Identifier identifier = default, float minDurationBetweenSimilar = 0.0f)
{
	if (GameMain.NetworkMember != null && GameMain.NetworkMember.IsClient) { return; }
	if (string.IsNullOrEmpty(message)) { return; }

	if (SpeechImpediment >= 100.0f) { return; }

	if (prevAiChatMessages.ContainsKey(identifier) && 
		prevAiChatMessages[identifier] < Timing.TotalTime - minDurationBetweenSimilar) 
	{ 
		prevAiChatMessages.Remove(identifier);                 
	}

	//already sent a similar message a moment ago
	if (identifier != Identifier.Empty && minDurationBetweenSimilar > 0.0f &&
		(aiChatMessageQueue.Any(m => m.Identifier == identifier) || prevAiChatMessages.ContainsKey(identifier)))
	{
		return;
	}
	aiChatMessageQueue.Add(new AIChatMessage(message, messageType, identifier, delay));
}--]]

local function BuildPlayerPrompt(source, character, msg, orderInfo, memoryInfo, has_image, conversationContext)
	orderInfo = tostring(orderInfo or "")
	memoryInfo = tostring(memoryInfo or "")
	msg = tostring(msg or "")
	local prompt_header = tostring(AI_NPC.Config.PromptInstructions or "")

	if(has_image) then
		prompt_header = prompt_header .. "\n\nYou are receiving an image that represents your current vision. "
		prompt_header = prompt_header .. "In your spoken dialogue, naturally reference visible objects/people/rooms/items from the image. "
		prompt_header = prompt_header .. "Never say 'in the image' or 'I see an image.' Treat it as real.\n\n"
	end

	prompt_header = prompt_header .. " <CUSTOM_INSTRUCTIONS>\n\n"
	prompt_header = prompt_header .. "<LANGUAGE> <DEMOGRAPHICS> <PROFILE> <SKILLS> <MISSIONS> <LOCATION> <ORDERS> <SUBMARINE> <INVENTORY> <HEALTH> <MEMORY> <BESTIARY> <SOURCE>"

	local CustomInstructionsPrompt = BuildCustomInstructionsPrompt()
	prompt_header = prompt_header:gsub("<CUSTOM_INSTRUCTIONS>", CustomInstructionsPrompt)

	local LanguagePrompt = BuildLanguagePrompt(character)
	prompt_header = prompt_header:gsub("<LANGUAGE>", LanguagePrompt)
	
	local CharacterProfilePrompt = BuildCharacterProfilePrompt(character)
	prompt_header = prompt_header:gsub("<PROFILE>", CharacterProfilePrompt)

	local SkillProficiencyPrompt = BuildSkillProficiencyPrompt(character)
	prompt_header = prompt_header:gsub("<SKILLS>", SkillProficiencyPrompt)
	
	local DemographicsPrompt = BuildDemographicsPrompt(character)
	prompt_header = prompt_header:gsub("<DEMOGRAPHICS>", DemographicsPrompt)
	
	local LocationPrompt = BuildLocationPrompt(character)
	prompt_header = prompt_header:gsub("<LOCATION>", LocationPrompt)
	
	local SubmarinePrompt = BuildSubmarineStatePrompt(character)
	prompt_header = prompt_header:gsub("<SUBMARINE>", SubmarinePrompt)
	
	local InventoryPrompt = BuildInventoryPrompt(character)
	prompt_header = prompt_header:gsub("<INVENTORY>", InventoryPrompt)
	
	if #orderInfo > 0 then
		prompt_header = prompt_header:gsub("<ORDERS>", "")
	else
		local OrdersPrompt = BuildOrdersPrompt(character)
		prompt_header = prompt_header:gsub("<ORDERS>", OrdersPrompt)
	end
	
	local MissionsPrompt = BuildMissionsPrompt(character)
	prompt_header = prompt_header:gsub("<MISSIONS>", MissionsPrompt)

	local HealthPrompt = BuildHealthPrompt(character)
	prompt_header = prompt_header:gsub("<HEALTH>", HealthPrompt)

	local SourcePrompt = BuildSourcePrompt(source, character)
	prompt_header = prompt_header:gsub("<SOURCE>", SourcePrompt)

	if AI_NPC.Config.EnableNPCMemories and #memoryInfo > 0 then
		prompt_header = prompt_header:gsub("<MEMORY>", memoryInfo)
	else
		prompt_header = prompt_header:gsub("<MEMORY>", "")
	end

	local BestiaryPrompt = AI_NPC.Bestiary.BuildContext(msg, memoryInfo, 3)
	prompt_header = prompt_header:gsub("<BESTIARY>", function()
		return BestiaryPrompt
	end)

	-- Conversation turns are supplied separately with their native roles. Clear
	-- a user-supplied legacy placeholder instead of injecting transcript text
	-- into the system message.
	prompt_header = prompt_header:gsub("<CONVERSATION_HISTORY>", "")
	prompt_header = prompt_header .. "\n\nRespond to the final dialogue message" .. orderInfo .. "."

	-- Some older context builders emit the two literal characters "\\n" for the
	-- single-string JSON path. Convert those to real line breaks here.
	prompt_header = prompt_header:gsub("\\n", "\n")
	prompt_header = prompt_header:gsub("[ \t]+", " ")
	prompt_header = prompt_header:gsub(" *\n *", "\n")
	prompt_header = prompt_header:gsub("\n\n\n+", "\n\n")
	
	return prompt_header
end

function AI_NPC.Globals.ProcessPlayerSpeach(source, character, msg, chatType, delay, orderInfo, memoryInfo, png_b64, memoryContext, conversationContext)
	if source and source.IsBot ~= true then
		NotifyAutonomousBanter("NoteDirectDialogue")
	end
	if AI_NPC.AutonomousConversations and AI_NPC.AutonomousConversations.CancelForCharacter then
		AI_NPC.AutonomousConversations.CancelForCharacter(character, "direct dialogue")
	end
	if AI_NPC.Globals.CancelAutonomousSpeechAudioForCharacter then
		AI_NPC.Globals.CancelAutonomousSpeechAudioForCharacter(character)
	end
	if type(conversationContext) ~= "table" then
		conversationContext = Memories.BeginConversationExchange(character, source, msg)
	end
	local has_image = (png_b64 ~= nil and png_b64 ~= "")
	local systemPrompt = BuildPlayerPrompt(
		source, character, msg, orderInfo, memoryInfo, has_image, conversationContext)
	local messages = BuildJSONMessages(systemPrompt, character, source, msg, conversationContext)
	local debugPrompt = Conversations and type(Conversations.RenderMessagesForDebug) == "function" and
		Conversations.RenderMessagesForDebug(messages, has_image) or systemPrompt
	File.Write(AI_NPC.Path .. "/Last_Prompt.txt", debugPrompt)
	
	-- Send the prompt to API and process the output in MakeCharacterSpeak.
	if AI_NPC.Config.EnableChat then
		Conversations.MakeCharacterFaceOther(character, source)
		local speechInfo = EnsureCharacterSpeechInfo(character)
		speechInfo.IsSpeaking = true

		local ChatProvider = AI_NPC.AI_Providers.CreateForPurpose("chat")
		-- `text` remains a compatibility fallback for any future provider that has
		-- not adopted messages yet; current chat providers prefer the role array.
		local params = { text = debugPrompt, messages = messages, png_b64 = png_b64 }
		local req, err = ChatProvider:PrepareRequest(params)

		if not req then
			Utils.PrintErrorText(err or "Unable to prepare chat request.")
			speechInfo.IsSpeaking = false
			Memories.AbandonConversationExchange(conversationContext, "request_preparation_failed")
			return
		end

		local savePath = AI_NPC.Path .. "/HTTP_Response.txt" -- Save HTTP response to a file for debugging purposes.
		local finished = false
		local function FinishResponse(res)
			if finished then return end
			finished = true
			Timer.Wait(function()
				if type(conversationContext) == "table" and
					not Memories.IsConversationExchangeCurrent(conversationContext)
				then
					if CharacterSpeechInfo[character.Name] then
						CharacterSpeechInfo[character.Name].IsSpeaking = false
					end
					return
				end
				if source and source.IsBot ~= true then
					-- A slow model response may arrive after the original 40-second
					-- window. Start it again as the bot rejoins the player conversation.
					NotifyAutonomousBanter("NoteDirectDialogue")
				end
				MakeCharacterSpeak(
					source, msg, character, res, Identifier("ai_dialogaffirmative"),
					0.0, chatType, true, memoryContext, conversationContext)
				if CharacterSpeechInfo[character.Name] then
					CharacterSpeechInfo[character.Name].IsSpeaking = false
				end
			end, delay * 1000)
		end
		local started = AI_NPC.AI_Providers.SendRequest(req, FinishResponse, savePath)
		if started == false and not finished then
			speechInfo.IsSpeaking = false
			Memories.AbandonConversationExchange(conversationContext, "request_send_failed")
			Utils.PrintErrorText("Unable to send chat request.")
			return
		end
		local timeoutMs = req.transport == "chatgpt_app_server" and 190000 or 60000
		Timer.Wait(function()
			if finished then return end
			finished = true
			if CharacterSpeechInfo[character.Name] then
				CharacterSpeechInfo[character.Name].IsSpeaking = false
			end
			Memories.AbandonConversationExchange(conversationContext, "request_timeout")
			Utils.PrintErrorText("Chat request timed out for " .. tostring(character.Name) .. ".")
		end, timeoutMs)
	else
		Memories.AbandonConversationExchange(conversationContext, "chat_disabled")
	end
end

local BotInputCooldownSeconds = 3.0
local LastBotInputTime = {}

function AI_NPC.Globals.TryAcquireBotInputSlot(character)
	if not character then return false end

	local key = character.ID or character.Name
	if key == nil then return false end

	local now = Timer.GetTime()
	local lastInput = LastBotInputTime[key]
	if lastInput and now >= lastInput
		and now - lastInput < BotInputCooldownSeconds
	then
		return false
	end

	LastBotInputTime[key] = now
	return true
end

-- The autonomous manager invokes this only after it has invalidated the old
-- session and released every speaker reservation. It still goes through
-- NPCSpeak so the short farewell uses the bot's configured voice and normal
-- radio/TTS path; only the usual post-banter spacing is bypassed.
function AI_NPC.Globals.SpeakBanterInterruptionFarewell(character, _reason, farewellToken)
	if not character then return false end
	local function FarewellIsCurrent()
		local manager = AI_NPC.AutonomousConversations
		return manager and type(manager.IsInterruptionFarewellTokenCurrent) == "function" and
			manager.IsInterruptionFarewellTokenCurrent(farewellToken) == true
	end
	if farewellToken ~= nil and not FarewellIsCurrent() then return false end
	return AI_NPC.Globals.NPCSpeak(
		character,
		ChatMessageType.Radio,
		"We'll talk later.",
		Identifier("banter_interruption_farewell"),
		0.0,
		"Say exactly \"We'll talk later.\" Use no other words.",
		false,
		nil,
		true,
		true,
		farewellToken ~= nil and FarewellIsCurrent or nil)
end

function AI_NPC.Globals.DispatchPlayerMessage(
	client, character, msg, chattype, source, png_b64, orderMessage, forceNoOrderChat)
	if AI_NPC.AutonomousConversations and AI_NPC.AutonomousConversations.CancelForCharacter then
		AI_NPC.AutonomousConversations.CancelForCharacter(character, "player addressed this bot")
	end
	if AI_NPC.Globals.CancelAutonomousSpeechAudioForCharacter then
		AI_NPC.Globals.CancelAutonomousSpeechAudioForCharacter(character)
	end
	if not CharacterSpeechInfo[character.Name] then
		CharacterSpeechInfo[character.Name] = {IsSpeaking = false, LastSpeech = 0.0}
	end

	ModerateInput(source, msg, character, chattype, png_b64, orderMessage, forceNoOrderChat);
	return true
end

function AI_NPC.Globals.SendPlayerMessage(
	client, character, msg, chattype, source, png_b64, originalPlayerBubbleVisible)
	AI_NPC.Globals.DispatchPlayerMessage(client, character, msg, chattype, source, png_b64)

	-- Make the chat message prettier in the chatbox.
	if SERVER then
		local firstName = string.match(character.Name, "%S+")
		Game.SendMessage(firstName .. ', ' .. msg, chattype, client, source)
		return true
	elseif Game.IsSingleplayer then
		local firstName = string.match(character.Name, "%S+")
		local chat_message = ChatMessage.Create(source.Name, firstName .. ', ' .. msg, chattype, client)
		Game.GameSession.CrewManager.AddSinglePlayerChatMessage(chat_message)
		-- Prefixless typed messages already have the game's original speech
		-- bubble. Only synthesize one when that original is absent/suppressed.
		if GameSettings.CurrentConfig.ChatSpeechBubbles
			and not originalPlayerBubbleVisible
		then
			source.ShowSpeechBubble(ChatMessage.MessageColor[chattype+1], chat_message.Text)
		end
		return true;
	end
	
	return false
end

function AI_NPC.Globals.SendRoleMessage(
	client, amount, role, roleAlias, msg, chattype, source,
	originalPlayerBubbleVisible, bypassInputCooldown)
	if AI_NPC.AddresseeResolver then
		AI_NPC.AddresseeResolver.Invalidate(source)
	end

	--[[if not CharacterSpeechInfo[character.Name] then
		CharacterSpeechInfo[character.Name] = {IsSpeaking = false, LastSpeech = 0.0}
	end]]--

	--ModerateInput(source, msg, character, chattype, png_b64);
	if amount == "one" then
		local character = Utils.FindCrewBotToOrder(source, role)
		if character then
			return AI_NPC.Globals.TakeScreenshot(
				client, character, msg, chattype, source, false, nil,
				originalPlayerBubbleVisible, bypassInputCooldown)
		else
			--return false
		end
	elseif amount == "all" then
		AI_NPC.Orders.DetermineRoleOrder(
			source, role, msg, chattype, function(res) end,
			bypassInputCooldown)
		--return false
	else
		return false
	end

	-- Make the chat message prettier in the chatbox.
	if SERVER then
		Game.SendMessage(AI_NPC.Utils.CapitalizeFirstLetter(roleAlias) .. ', ' .. msg, chattype, client, source)
		return true
	elseif Game.IsSingleplayer then
		local chat_message = ChatMessage.Create(source.Name, AI_NPC.Utils.CapitalizeFirstLetter(roleAlias) .. ', ' .. msg, chattype, client)
		Game.GameSession.CrewManager.AddSinglePlayerChatMessage(chat_message)
		-- Prefixless typed messages already have the game's original speech
		-- bubble. Only synthesize one when that original is absent/suppressed.
		if GameSettings.CurrentConfig.ChatSpeechBubbles
			and not originalPlayerBubbleVisible
		then
			source.ShowSpeechBubble(ChatMessage.MessageColor[chattype+1], chat_message.Text)
		end
		return true;
	end
	
	return false
end

-- RoomOnlyScreenshot exposes its latest result through static fields, so only
-- one capture may be in flight at a time. This shared bridge gives both player
-- messages and autonomous visual banter the same once-only/stale-safe boundary.
local RoomCaptureBusy = false
local ROOM_CAPTURE_TIMEOUT_MS = 3000

function AI_NPC.Globals.CanCaptureRoomScreenshot()
	return Game and Game.IsSingleplayer == true and
		AI_NPC.Config and AI_NPC.Config.EnableVision == true and
		RoomOnlyScreenshot ~= nil
end

function AI_NPC.Globals.CaptureRoomScreenshot(character, options, callback)
	options = options or {}
	if type(callback) ~= "function" then return false end

	local completed = false
	local rendererFinished = false
	local ownsCapture = false
	local function ReleaseRenderer()
		if rendererFinished then return end
		rendererFinished = true
		if ownsCapture then
			RoomCaptureBusy = false
			ownsCapture = false
		end
	end
	local function IsCurrent()
		if type(options.isCurrent) ~= "function" then return true end
		local ok, current = pcall(options.isCurrent)
		return ok and current == true
	end
	local function Complete(pngBase64, err)
		if completed then return end
		completed = true
		if not IsCurrent() then
			pngBase64, err = nil, "room screenshot became stale"
		end
		local callbackOk, callbackError = pcall(callback, pngBase64, err)
		if not callbackOk then
			if type(options.onCallbackError) == "function" then
				pcall(options.onCallbackError, callbackError)
			elseif Utils and Utils.PrintErrorText then
				Utils.PrintErrorText("Room screenshot callback failed: " .. tostring(callbackError))
			end
		end
	end

	if not AI_NPC.Globals.CanCaptureRoomScreenshot() then
		Complete(nil, "vision room capture is unavailable")
		return false
	end
	if not character or character.Removed or not IsCurrent() then
		Complete(nil, "room screenshot character is unavailable")
		return false
	end
	if RoomCaptureBusy then
		Complete(nil, "another room screenshot is already in progress")
		return false
	end

	local directoryOk, characterDirectory = pcall(SaveData.GetCharacterSaveDirectory, character)
	if not directoryOk or not characterDirectory or tostring(characterDirectory) == "" then
		Complete(nil, "character screenshot directory is unavailable")
		return false
	end

	local fileName = tostring(options.fileName or "VisionScreenshot.png")
	fileName = fileName:gsub("[^%w%._%-]", "_")
	if fileName == "" then fileName = "VisionScreenshot.png" end
	local filename = tostring(characterDirectory) .. "/" .. fileName
	local directoryPrepared, directoryError = pcall(function()
		if not File.DirectoryExists(characterDirectory) then
			File.CreateDirectory(characterDirectory)
		end
	end)
	if not directoryPrepared then
		Complete(nil, "unable to prepare screenshot directory: " .. tostring(directoryError))
		return false
	end

	RoomCaptureBusy = true
	ownsCapture = true
	local captureOk, captureError = pcall(function()
		pcall(function()
			RoomOnlyScreenshot.DebugLog = AI_NPC.Config and AI_NPC.Config.DebugVision == true
		end)
		RoomOnlyScreenshot.SaveRoomSized(character, filename, 0, 1.0, true, function()
			-- RoomOnlyScreenshot publishes through shared Last* fields. A timeout may
			-- report failure to the caller, but this physical lock is released only by
			-- the real renderer callback so a later capture cannot cross-wire results.
			ReleaseRenderer()
			local resultOk, lastOk, lastBase64, lastError = pcall(function()
				return RoomOnlyScreenshot.LastOk,
					RoomOnlyScreenshot.LastBase64,
					RoomOnlyScreenshot.LastError
			end)
			if resultOk and lastOk == true and type(lastBase64) == "string" and lastBase64 ~= "" then
				Complete(lastBase64, nil)
			else
				Complete(nil, resultOk and tostring(lastError or "room screenshot failed") or
					("unable to read room screenshot result: " .. tostring(lastOk)))
			end
		end)
	end)
	if not captureOk then
		ReleaseRenderer()
		if completed then return true end
		Complete(nil, "unable to start room screenshot: " .. tostring(captureError))
		return false
	end

	if Timer and type(Timer.Wait) == "function" then
		local timeoutOk, timeoutError = pcall(Timer.Wait, function()
			Complete(nil, "room screenshot timed out")
		end, ROOM_CAPTURE_TIMEOUT_MS)
		if not timeoutOk and not completed then
			Complete(nil, "unable to schedule room screenshot timeout: " .. tostring(timeoutError))
			return false
		end
	end
	return true
end

function AI_NPC.Globals.TakeScreenshot(
	client, character, msg, chattype, source, dispatchOnly, orderMessage,
	originalPlayerBubbleVisible, bypassInputCooldown, forceNoOrderChat)
	if not bypassInputCooldown
		and not AI_NPC.Globals.TryAcquireBotInputSlot(character)
	then
		return false
	end

	local dispatched = false
	local function Dispatch(png_b64)
		if dispatched then return end
		dispatched = true
		if dispatchOnly then
			AI_NPC.Globals.DispatchPlayerMessage(
				client, character, msg, chattype, source, png_b64, orderMessage,
				forceNoOrderChat)
		else
			AI_NPC.Globals.SendPlayerMessage(
				client, character, msg, chattype, source, png_b64,
				originalPlayerBubbleVisible)
		end
	end

	if AI_NPC.Globals.CanCaptureRoomScreenshot() then
		local started = AI_NPC.Globals.CaptureRoomScreenshot(character, {
			fileName = "VisionScreenshot.png"
		}, function(pngBase64, err)
			if err and Utils and Utils.PrintDebugInfo then
				Utils.PrintDebugInfo(tostring(err), "DebugVision")
			end
			Dispatch(pngBase64)
		end)
		if not started and not dispatched then Dispatch(nil) end
	else
		Dispatch(nil)
	end

	return true
end

-- Verify that the source belongs to the player who submitted the message.
local function IsPlayerAuthoredSource(client, source)
	if not source or source.Removed then return false end

	if client then
		local clientCharacter = client.Character
		if clientCharacter then
			return not clientCharacter.Removed
				and clientCharacter.ID == source.ID
		end
	end

	if Game.IsSingleplayer then
		local controlled = Character.Controlled
		return controlled
			and not controlled.Removed
			and controlled.ID == source.ID
	end

	return false
end

-- Use chat metadata so NPC speech and display-only echoes are not treated as input.
local function GetPlayerChatSource(client, chatMessage)
	if Game.IsSingleplayer then
		local sender = chatMessage and chatMessage.SenderCharacter or nil
		if not IsPlayerAuthoredSource(nil, sender) then return nil end
		return Character.Controlled
	end

	local source = client and client.Character or nil
	if not IsPlayerAuthoredSource(client, source) then return nil end
	return source
end

-- Individual singleplayer orders are emitted as ordinary default chat rather
-- than OrderChatMessage. Capture their exact generated text while the game
-- still exposes the Order and target, then consume only the matching line.
local PendingVanillaOrderSpeech = {}
local VANILLA_ORDER_SPEECH_TTL = 60.0
local VANILLA_ORDER_SPEECH_LIMIT = 32

local function QueueVanillaOrderSpeech(source, target, message)
	if not source or not target or type(message) ~= "string" or message == "" then return end
	local now = Timer.GetTime()
	for i = #PendingVanillaOrderSpeech, 1, -1 do
		if PendingVanillaOrderSpeech[i].expiresAt <= now then
			table.remove(PendingVanillaOrderSpeech, i)
		end
	end
	while #PendingVanillaOrderSpeech >= VANILLA_ORDER_SPEECH_LIMIT do
		table.remove(PendingVanillaOrderSpeech, 1)
	end
	table.insert(PendingVanillaOrderSpeech, {
		sourceId = source.ID,
		targetId = target.ID,
		message = message,
		expiresAt = now + VANILLA_ORDER_SPEECH_TTL
	})
	Utils.PrintDebugInfo(
		"[AI_NPC Orders/STEP] Captured vanilla UI speech for direct NO_ORDER chat target=" ..
		tostring(target.Name) .. " message=" .. message,
		"DebugOrders")
end

local function ConsumeVanillaOrderSpeech(source, message)
	if not source or type(message) ~= "string" then return nil end
	local now = Timer.GetTime()
	for i = #PendingVanillaOrderSpeech, 1, -1 do
		local pending = PendingVanillaOrderSpeech[i]
		if pending.expiresAt <= now then
			table.remove(PendingVanillaOrderSpeech, i)
		elseif pending.sourceId == source.ID and pending.message == message then
			table.remove(PendingVanillaOrderSpeech, i)
			local target = Entity.FindEntityByID(pending.targetId)
			Utils.PrintDebugInfo(
				"[AI_NPC Orders/STEP] Consumed vanilla UI speech before addressee resolver target=" ..
				tostring(target and target.Name or pending.targetId),
				"DebugOrders")
			return target
		end
	end
	return nil
end

if CLIENT then
	local activeVanillaOrderSpeech = nil

	Hook.Patch('Barotrauma.CrewManager', 'SetCharacterOrder', function(instance, ptable)
		if not Game.IsSingleplayer then return end

		local target = ptable and ptable['character'] or nil
		local order = ptable and ptable['order'] or nil
		if not target or not order or order.TargetAllCharacters then return end

		local source = order.OrderGiver
		if not source or source.Removed or source.ID == target.ID then return end
		if not IsPlayerAuthoredSource(nil, source) then return end

		activeVanillaOrderSpeech = { sourceId = source.ID, target = target }
	end, Hook.HookMethodType.Before)

	Hook.Patch('Barotrauma.Character', 'Speak', function(instance, ptable)
		local active = activeVanillaOrderSpeech
		if not active or not instance or instance.ID ~= active.sourceId then return end
		local message = ptable and ptable['message'] or nil
		if type(message) == "string" and message ~= "" then
			QueueVanillaOrderSpeech(instance, active.target, message)
		end
		activeVanillaOrderSpeech = nil
	end, Hook.HookMethodType.Before)

	Hook.Patch('Barotrauma.CrewManager', 'SetCharacterOrder', function(instance, ptable)
		activeVanillaOrderSpeech = nil
	end, Hook.HookMethodType.After)
end

-- Vanilla crew orders are already resolved by the game's order UI. Use either
-- the singleplayer capture above or OrderChatMessage's exact recipient to send
-- the spoken line directly through normal chat without either LLM router.
local function TryDispatchVanillaOrderSpeech(client, source, message, chattype, chatMessage)
	if not chatMessage or not source then return false end
	if not IsPlayerAuthoredSource(client, source) then return false end

	local target = ConsumeVanillaOrderSpeech(source, message)
	if not target then
		local isOrderMessage = false
		local typeOk, typeResult = pcall(function()
			return LuaUserData.IsTargetType(
				chatMessage, "Barotrauma.Networking.OrderChatMessage")
		end)
		if typeOk then isOrderMessage = typeResult == true end
		if not isOrderMessage then
			local metadataOk, hasOrderType = pcall(function()
				return chatMessage.Type == ChatMessageType.Order
			end)
			isOrderMessage = metadataOk and hasOrderType == true
		end
		if not isOrderMessage then return false end

		local targetOk
		targetOk, target = pcall(function() return chatMessage.TargetCharacter end)
		if not targetOk then return false end
	end
	if not target or target.Removed or not target.IsBot or not target.IsHuman
		or target.IsDead or target.IsUnconscious
	then
		return false
	end

	if AI_NPC.AddresseeResolver then
		AI_NPC.AddresseeResolver.Invalidate(source)
	end

	return AI_NPC.Globals.TakeScreenshot(
		client, target, message, chattype, source, true, nil, true, false, true)
end

local function ExpandResolvedCrewSelection(source, targets)
	local friendlyById = {}
	if Character and Character.GetFriendlyCrew then
		pcall(function()
			for member in Character.GetFriendlyCrew(source) do
				friendlyById[tostring(member.ID)] = member
			end
		end)
	end

	local recipients = {}
	local seen = {}
	local function AddRecipient(member)
		if not member then return false end
		local key = tostring(member.ID)
		member = friendlyById[key]
		if not member or member.Removed or not member.IsHuman or not member.IsBot
			or member.IsDead or member.IsUnconscious
			or seen[key]
		then
			return false
		end

		seen[key] = true
		recipients[#recipients + 1] = member
		return true
	end

	-- Preserve every explicitly named person before expanding overlapping
	-- groups. This makes a mixed list deterministic while the ID set prevents
	-- the same bot from receiving the shared order twice.
	for _, target in ipairs(targets or {}) do
		if target.kind == "person" then
			AddRecipient(Entity.FindEntityByID(target.entityId))
		end
	end
	for _, target in ipairs(targets or {}) do
		if target.kind == "role_all" then
			local crew = Utils.GetCrewByRole(source, target.roleId)
			for _, member in ipairs(crew) do AddRecipient(member) end
		end
	end
	for _, target in ipairs(targets or {}) do
		if target.kind == "role_one" then
			local preferred = Utils.FindCrewBotToOrder(source, target.roleId)
			if not AddRecipient(preferred) then
				local crew = Utils.GetCrewByRole(source, target.roleId)
				for _, member in ipairs(crew) do
					if AddRecipient(member) then break end
				end
			end
		end
	end

	return recipients
end

function AI_NPC.Globals.TryResolveAddressedCrewMessage(client, source, message, chattype)
	local resolver = AI_NPC.AddresseeResolver
	if not resolver or type(resolver.Resolve) ~= "function" then return false end
	if AI_NPC.Globals.GetCrewAddressingMode(AI_NPC.Config) ~= "resolver" then
		return false
	end
	-- Keep the resolver behind the same player-authorship boundary.
	if not IsPlayerAuthoredSource(client, source) then return false end

	return resolver.Resolve(source, message, function(decision)
		if not decision then return end
		if type(decision.orderMessage) ~= "string"
			or #decision.orderMessage == 0
		then
			return
		end

		if decision.kind == "person" then
			local character = Entity.FindEntityByID(decision.entityId)
			if character then
				AI_NPC.Globals.TakeScreenshot(
					client,
					character,
					message,
					chattype,
					source,
					true,
					decision.orderMessage)
			end
		elseif decision.kind == "role_one" then
			local character = Utils.FindCrewBotToOrder(source, decision.roleId)
			if character then
				AI_NPC.Globals.TakeScreenshot(
					client,
					character,
					message,
					chattype,
					source,
					true,
					decision.orderMessage)
			end
		elseif decision.kind == "role_all" then
			AI_NPC.Orders.DetermineRoleOrder(
				source,
				decision.roleId,
				decision.orderMessage,
				chattype,
				function(res) end)
		elseif decision.kind == "selection" then
			local recipients = ExpandResolvedCrewSelection(
				source, decision.targets)
			if #recipients == 1 then
				AI_NPC.Globals.TakeScreenshot(
					client,
					recipients[1],
					message,
					chattype,
					source,
					true,
					decision.orderMessage)
			elseif #recipients > 1
				and AI_NPC.Orders.DetermineRecipientsOrder
			then
				local recipientIds = {}
				for _, recipient in ipairs(recipients) do
					recipientIds[#recipientIds + 1] = recipient.ID
				end
				AI_NPC.Orders.DetermineRecipientsOrder(
					source,
					recipientIds,
					decision.orderMessage,
					chattype,
					function(res) end)
			end
		end
	end)
end

local function SplitChatWords(message)
	local words = {}
	for word in message:gmatch("%S+") do
		table.insert(words, word)
	end
	return words
end

-- Dispatch the explicit-prefix and first-word paths through the same parser so
-- names, professions, and built-in groups behave identically in SP and MP.
local function TrySendDeterministicAddressedMessage(
	client, source, message, chattype, usePrefix, originalPlayerBubbleVisible)
	local words = SplitChatWords(message)
	if #words == 0 then return false end

	local parsedRole, data = RoleParser.Parse(Utils.RemovePunctuation(message))
	if parsedRole then
		local text = Utils.RemoveQuotes(Utils.TrimLeadingWhitespace(
			table.concat(words, " ", data.matched_words + 1)))
		return AI_NPC.Globals.SendRoleMessage(
			client,
			data.amount,
			data.roleId,
			data.matched,
			text,
			chattype,
			source,
			originalPlayerBubbleVisible,
			usePrefix)
	end

	local character, addressedMsg =
		Utils.FindAddressedBotMessage(source, message, usePrefix)
	if character and addressedMsg and #addressedMsg > 0 then
		if AI_NPC.AddresseeResolver then
			AI_NPC.AddresseeResolver.Invalidate(source)
		end
		return AI_NPC.Globals.TakeScreenshot(
			client,
			character,
			addressedMsg,
			chattype,
			source,
			false,
			nil,
			originalPlayerBubbleVisible,
			usePrefix)
	end

	return false
end

if SERVER then
	-- Using this hook in MP now, because chatMessage hook's chattype does not work for Radio messages in MP.
	Hook.Add("modifyChatMessage", "modifyChatMessages", function(chatMessage, wifiComponentSender)
		if not chatMessage then
			return false
		end

		local message = chatMessage.Text
		local source = chatMessage.Sender
		local chattype = chatMessage.Type
		local client = chatMessage.SenderClient

		if type(message) ~= "string" or #message == 0 then
			return false
		end
		-- Every authenticated player-authored chat line pauses incidental crew
		-- chatter, even when the line is not addressed to a bot or uses a chat
		-- type that this mod otherwise ignores.
		if IsPlayerAuthoredSource(client, source) then
			NotifyAutonomousBanter("NotePlayerChat")
		end
		if TryDispatchVanillaOrderSpeech(client, source, message, chattype, chatMessage) then
			-- Preserve the vanilla OrderChatMessage and the order it represents.
			return false
		end
		
		-- Only radio or chat messages, no orders.
		if chattype ~= ChatMessageType.Radio and chattype ~= ChatMessageType.Default then
			return false
		end

		local hasExplicitPrefix = message:sub(1, 1) == "!"
		if not hasExplicitPrefix then
			if client and source and not source.IsBot then
				local addressingMode =
					AI_NPC.Globals.GetCrewAddressingMode(AI_NPC.Config)
				if addressingMode == "first_word" then
					return TrySendDeterministicAddressedMessage(
						client, source, message, chattype, false, true)
				elseif addressingMode == "resolver" then
					-- The original chat stays visible while the LLM resolver
					-- runs asynchronously.
					AI_NPC.Globals.TryResolveAddressedCrewMessage(
						client, source, message, chattype)
				end
			end
			return false
		end

		-- A leading ! is always the explicit deterministic addressing path.
		if #message <= 1 then
			return false
		end
		if not IsPlayerAuthoredSource(client, source) then
			return false
		end

		if AI_NPC.AddresseeResolver then
			AI_NPC.AddresseeResolver.Invalidate(source)
		end

		local words = SplitChatWords(message)
		local npcName = words[1]:sub(2)
		if AI_NPC.Config.EnableTextToSoundEffects and npcName == "sound" 
		and (#AI_NPC.Config.TextToSpeechAPIEndpoint > 0) and string.find(AI_NPC.Config.TextToSpeechAPIEndpoint, "api.elevenlabs.io") then
			if words[2] then
				local seconds = Utils.WordToNumber(words[2])
				if seconds then
					local description = Utils.RemoveQuotes(Utils.TrimLeadingWhitespace(table.concat(words, " ", 3)))
					if #description > 0 then
						TextToSpeech.GenerateSoundAndPlayAsync(description, client.Character, seconds)
					end
				else
					local description = Utils.RemoveQuotes(Utils.TrimLeadingWhitespace(table.concat(words, " ", 2)))
					if #description > 0 then
						TextToSpeech.GenerateSoundAndPlayAsync(description, client.Character, seconds)
					end
				end
			end

			return true
		end

		return TrySendDeterministicAddressedMessage(
			client, source, message, chattype, true, false)
	end)
else
	-- chatMessage fires for every line added to the chat box, including NPC
	-- speech and mod-rendered echoes. Authenticate its actual sender instead
	-- of treating every sender-less singleplayer line as player input.
	Hook.Add("chatMessage", "AI_NPC.PlayerChatMessage", function (message, client, chattype, chatMessage)
		local source = GetPlayerChatSource(client, chatMessage)
		if not source then return false end

		-- Empty messages still pass through untouched.
		if type(message) ~= "string" or #message == 0 then
			return false
		end
		NotifyAutonomousBanter("NotePlayerChat")
		if TryDispatchVanillaOrderSpeech(client, source, message, chattype, chatMessage) then
			-- Preserve the vanilla OrderChatMessage and the order it represents.
			return false
		end

		-- Only radio or chat messages, no orders.
		if chattype ~= ChatMessageType.Radio and chattype ~= ChatMessageType.Default then
			return false
		end

		local hasExplicitPrefix = message:sub(1, 1) == "!"
		if hasExplicitPrefix then
			if #message <= 1 then return false end
			if AI_NPC.AddresseeResolver then
				AI_NPC.AddresseeResolver.Invalidate(source)
			end
			return TrySendDeterministicAddressedMessage(
				client, source, message, chattype, true, false)
		end

		local addressingMode =
			AI_NPC.Globals.GetCrewAddressingMode(AI_NPC.Config)
		if addressingMode == "first_word" then
			-- The game already creates the player's raw speech bubble.
			return TrySendDeterministicAddressedMessage(
				client, source, message, chattype, false, true)
		elseif addressingMode == "resolver" then
			AI_NPC.Globals.TryResolveAddressedCrewMessage(
				client, source, message, chattype)
		end
		
		return false
	end)
end

-- Speech bubble text comes straight from the text box, so it is not blocked
-- by the return value of the chatMessage hook. Register this patch whenever
-- the client script loads: Game.IsSingleplayer may still be false in the main
-- menu, before a singleplayer session starts.
if CLIENT then
	Hook.Patch('Barotrauma.Character', 'ShowSpeechBubble', function(instance, ptable)
		if not Game.IsSingleplayer then return end

		local controlled = Character.Controlled
		if not controlled or not instance or instance.ID ~= controlled.ID then
			return
		end

		local text = ptable and ptable['text'] or nil
		if type(text) ~= "string" then return end

		local routedText = text:gsub("^%s+", "")
		local command, payload = routedText:match("^([^;]+);%s*(.*)$")
		if command then
			command = string.lower(command:match("^%s*(.-)%s*$") or "")
			if command == "r" or command == "radio" then
				routedText = payload
			end
		end

		if routedText:sub(1, 1) == '!' then
			ptable.PreventExecution = true
		end
	end, Hook.HookMethodType.Before)
end

--Game.GameSession.CrewManager.CreateRandomConversation()

--[[if CSActive then 
	LuaUserData.RegisterType("System.ValueTuple`2[Barotrauma.Character, System.String]")
end]]--

-- Reuse Barotrauma's own random-conversation cadence as the opportunity source.
-- A started/already-active AI exchange consumes that opportunity; otherwise
-- vanilla banter remains available unless its separate toggle is disabled.
-- Never write false here, so decisions made by earlier mod prefixes survive.
Hook.Patch('Barotrauma.CrewManager', 'CreateRandomConversation', function(instance, ptable) 
	local started, consumed = false, false
	local manager = AI_NPC.AutonomousConversations
	if manager and type(manager.TryStartFromVanillaOpportunity) == "function" then
		local ok, didStart, didConsume = pcall(manager.TryStartFromVanillaOpportunity, instance)
		if ok then
			started = didStart == true
			consumed = didConsume == true
		else
			Utils.PrintDebugInfo("[AI_NPC Banter/FAIL] Opportunity handler failed: " .. tostring(didStart))
		end
	end
	if started or consumed or AI_NPC.Config.EnableVanillaRandomConversations == false then
		ptable.PreventExecution = true
	end
end, Hook.HookMethodType.Before)

--[[local basicTimer = 0

Hook.Add("think", "timer", function()
    if basicTimer > Timer.GetTime() then return end -- skip code below

    basicTimer = Timer.GetTime() + 5 -- timer runs every 5 seconds
end)]]--

--[[if CSActive then 
	-- TODO: Experimental.
	Hook.Patch('Barotrauma.CrewManager', 'CreateRandomConversation', function(instance, ptable) 
		ptable.PreventExecution = false
		
		--print("CreateRandomConversation")
		--print(instance.pendingConversationLines)
		--for key in instance.pendingConversationLines do
		--	key.Item2 = ""
		--	print(key.Item1.Name)
		--	print(key.Item2)
		--end
		
		local testchar = FindValidCharacter("orval", true)
		if testchar then
			--print(testchar.Name)
			ConversationInterface.AddToConversation(testchar, "test")
		end
		--local str = ConversationInterface.GetPendingConversation()
		--ConversationInterface.ClearCurrentConversations()
		
		--print(str)
	end, Hook.HookMethodType.After)
end]]--

-- Hook function to check for hotkey press
--[[Hook.Add("think", "CaptureHotkeyHandler", function()
end)]]--
