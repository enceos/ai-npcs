--[[
	Commands
--]]

AI_NPC.Commands = AI_NPC.Commands or {}

local SaveData = AI_NPC.SaveData
local Utils = AI_NPC.Utils
local Profiles = AI_NPC.Profiles
local Memories = AI_NPC.Memories
local Player2DebugScreen = AI_NPC.Player2DebugScreen

local banterTopicSuggestions = {
	"random", "general", "memory", "recent_history", "relationship", "work",
	"combat", "creatures", "world", "vision", "ask_profile", "ask_trait", "haiku", "poem"
}
local banterFormSuggestions = {
	"--form=ordinary_discussion", "--form=ambient_remark", "--form=quick_question",
	"--form=observation_reaction", "--form=joke_wordplay",
	"--form=misunderstanding_correction", "--form=tease_retort",
	"--form=concern_reassurance", "--form=boast_challenge",
	"--form=callback_reframing", "--form=shared_grumble",
	"--form=rumor_hypothesis", "--form=anecdote", "--form=extended_bit"
}
local banterToneSuggestions = {
	"--tone=earnest", "--tone=dry", "--tone=playful", "--tone=morbid",
	"--tone=skeptical", "--tone=awkward"
}

-- Get list of configuration file values for the parameter list.
local function configParameter()
	local configNames = {}
	for key, _ in pairs(AI_NPC.Config) do
		table.insert(configNames, key)
	end
	return {configNames}
end

-- Get list of character names for the parameter list.
local function characterParameter()
	local characterNames = {}
	for c in Character.CharacterList do
		if c.IsHuman and c.IsBot then
			table.insert(characterNames, c.Name)
		end	
	end
	return {characterNames}
end

local function banterParameter()
	local characterNames = characterParameter()[1]
	return {
		characterNames,
		characterNames,
		banterTopicSuggestions,
		banterFormSuggestions,
		banterToneSuggestions
	}
end

-- The trio QA command uses quoted suggestions so accepting an autocomplete
-- entry also works for character names that contain spaces.
local function banterThreeParameter()
	local characterNames = {}
	for c in Character.CharacterList do
		if c.IsHuman and c.IsBot then
			table.insert(characterNames, "\"" .. tostring(c.Name) .. "\"")
		end
	end
	return {
		characterNames,
		characterNames,
		characterNames,
		banterTopicSuggestions,
		banterFormSuggestions,
		banterToneSuggestions
	}
end

local function ParseBanterTopicAndOptions(args, startIndex)
	local topicParts = {}
	local options = { forced = true }
	for index = startIndex, #(args or {}) do
		local value = Utils.RemoveQuotes(tostring(args[index] or ""))
		local flag, flagValue = value:match("^%-%-([%w_%-]+)=(.+)$")
		flag = flag and string.lower(flag):gsub("%-", "_") or nil
		if flag == "form" then
			options.dialogueForm = flagValue
		elseif flag == "tone" then
			options.dialogueTone = flagValue
		elseif flag == "pacing" then
			options.pacingProfile = flagValue
		else
			topicParts[#topicParts + 1] = value
		end
	end
	local topic = Utils.TrimLeadingWhitespace(table.concat(topicParts, " "))
	topic = topic:match("^%s*(.-)%s*$") or ""
	if topic == "" then topic = "random" end
	return topic, options
end

if (Game.IsMultiplayer and CLIENT) or Game.IsSingleplayer then
	-- Adds the commands to the list of valid commands.
	-- Sets the function that is called client-side when the command is used. Also ads the command to help list and enables autofilling parameters.
	Game.AddCommand(AI_NPC.CmdPrefix .. "setconfig", AI_NPC.CmdPrefix .. "setconfig [setting] [value]: Sets a value in the AI NPCs configuration file.", function(args) AI_NPC.Commands.setConfig(nil, args) end, configParameter)
	Game.AddCommand(AI_NPC.CmdPrefix .. "getconfig", AI_NPC.CmdPrefix .. "getconfig [setting]: Gets a value from the AI NPCs configuration file.", function(args) AI_NPC.Commands.getConfig(nil, args) end, configParameter)
	Game.AddCommand(AI_NPC.CmdPrefix .. "listconfig", AI_NPC.CmdPrefix .. "listconfig: Lists all of the values in the AI NPCs configuration file.", function(args) AI_NPC.Commands.listConfig(nil, args) end)
	--Game.AddCommand(AI_NPC.CmdPrefix .. "setprofile", AI_NPC.CmdPrefix .. "setprofile [character] [profile]: Sets the profile of a character.", function(args) AI_NPC.Commands.setProfile(nil, args) end, characterParameter)
	--Game.AddCommand(AI_NPC.CmdPrefix .. "getprofile", AI_NPC.CmdPrefix .. "getprofile [character]: Gets the profile of a character.", function(args) AI_NPC.Commands.getProfile(nil, args) end, characterParameter)
	--Game.AddCommand(AI_NPC.CmdPrefix .. "clearprofile", AI_NPC.CmdPrefix .. "clearprofile [character]: Clears the profile and style of a character.", function(args) AI_NPC.Commands.clearProfile(nil, args) end, characterParameter)
	--Game.AddCommand(AI_NPC.CmdPrefix .. "setstyle", AI_NPC.CmdPrefix .. "setstyle [character] [style]: Sets the style of a character.", function(args) AI_NPC.Commands.setStyle(nil, args) end, characterParameter)
	Game.AddCommand(AI_NPC.CmdPrefix .. "customize", AI_NPC.CmdPrefix .. "customize [character]: Opens the voice picker for a character.", function(args) AI_NPC.Commands.Customize(nil, args) end, characterParameter)
	--Game.AddCommand(AI_NPC.CmdPrefix .. "giverandomprofile", AI_NPC.CmdPrefix .. "giverandomprofile [character]: Gives the character a random profile.", function(args) AI_NPC.Commands.giveRandomProfile(nil, args) end, characterParameter)
	Game.AddCommand(AI_NPC.CmdPrefix .. "clearconversationhistory", AI_NPC.CmdPrefix .. "clearconversationhistory [character]: Clears the conversation history of a character.", function(args) AI_NPC.Commands.clearConversationHistory(nil, args) end, characterParameter)
	Game.AddCommand(AI_NPC.CmdPrefix .. "clearmemories", AI_NPC.CmdPrefix .. "clearmemories [character]: Clears the memories of a character.", function(args) AI_NPC.Commands.clearMemories(nil, args) end, characterParameter)
	Game.AddCommand(AI_NPC.CmdPrefix .. "addmemory", AI_NPC.CmdPrefix .. "addmemory [character] [memory]: Adds a memory to a character.", function(args) AI_NPC.Commands.addMemory(nil, args) end, characterParameter)
	Game.AddCommand(AI_NPC.CmdPrefix .. "memorystatus", AI_NPC.CmdPrefix .. "memorystatus: Shows persistent memory, embedding queue, and conversation-buffer status.", function(args) AI_NPC.Commands.memoryStatus(nil, args) end)
	Game.AddCommand(AI_NPC.CmdPrefix .. "memorytrace", AI_NPC.CmdPrefix .. "memorytrace [character] [query]: Writes a contextual memory retrieval trace without NPC speech.", function(args) AI_NPC.Commands.memoryTrace(nil, args) end, characterParameter)
	Game.AddCommand(AI_NPC.CmdPrefix .. "memoryreflectiontrace", AI_NPC.CmdPrefix .. "memoryreflectiontrace [character]: Writes the current expedition's balanced reflection source selection.", function(args) AI_NPC.Commands.memoryReflectionTrace(nil, args) end, characterParameter)
	Game.AddCommand(AI_NPC.CmdPrefix .. "memoryvalidate", AI_NPC.CmdPrefix .. "memoryvalidate [character|all]: Validates loaded MemoryV2 state without changing it.", function(args) AI_NPC.Commands.memoryValidate(nil, args) end, characterParameter)
	Game.AddCommand(AI_NPC.CmdPrefix .. "bantertest", AI_NPC.CmdPrefix .. "bantertest [bot1] [bot2] [topic] [--form=key] [--tone=key]: Starts a forced autonomous crew conversation. Quote names that contain spaces.", function(args) AI_NPC.Commands.banterTest(nil, args) end, banterParameter)
	Game.AddCommand(AI_NPC.CmdPrefix .. "bantertest3", AI_NPC.CmdPrefix .. "bantertest3 [bot1] [bot2] [bot3] [topic] [--form=key] [--tone=key]: Starts a forced three-bot autonomous crew conversation for QA. Quote names that contain spaces.", function(args) AI_NPC.Commands.banterTest3(nil, args) end, banterThreeParameter)
	Game.AddCommand(AI_NPC.CmdPrefix .. "banterstatus", AI_NPC.CmdPrefix .. "banterstatus: Shows the current autonomous crew-conversation state.", function(args) AI_NPC.Commands.banterStatus(nil, args) end)
	Game.AddCommand(AI_NPC.CmdPrefix .. "bantercancel", AI_NPC.CmdPrefix .. "bantercancel: Cancels the current autonomous crew conversation.", function(args) AI_NPC.Commands.banterCancel(nil, args) end)
	Game.AddCommand(AI_NPC.CmdPrefix .. "player2debug", AI_NPC.CmdPrefix .. "player2debug: If using Player2, opens a screen for uploading log files.", function(args) AI_NPC.Commands.player2Debug(Game.Client, args) end)
	Game.AddCommand(AI_NPC.CmdPrefix .. "debugentrytargets", AI_NPC.CmdPrefix .. "debugentrytargets: Prints beacon/wreck entry target and waypoint diagnostics to the console.", function(args) if AI_NPC.Orders and AI_NPC.Orders.DebugEntryTargets then AI_NPC.Orders.DebugEntryTargets() end end)
else
	-- Adds the commands to the list of valid commands.
	-- Functions will be called server-side, so do not set them here. This is only used for adding the command to help list and autofilling parameters.
	Game.AddCommand(AI_NPC.CmdPrefix .. "setconfig", AI_NPC.CmdPrefix .. "setconfig [setting]: Sets a value in the AI NPCs configuration file.", nil, configParameter)
	Game.AddCommand(AI_NPC.CmdPrefix .. "getconfig", AI_NPC.CmdPrefix .. "getconfig [setting]: Gets a value from the AI NPCs configuration file.", nil, configParameter)
	Game.AddCommand(AI_NPC.CmdPrefix .. "listconfig", AI_NPC.CmdPrefix .. "listconfig: Lists all of the values in the AI NPCs configuration file.", nil)
	--Game.AddCommand(AI_NPC.CmdPrefix .. "setprofile", AI_NPC.CmdPrefix .. "setprofile [character] [profile]: Sets the profile of a character.", nil, characterParameter)
	--Game.AddCommand(AI_NPC.CmdPrefix .. "getprofile", AI_NPC.CmdPrefix .. "getprofile [character]: Gets the profile of a character.", nil, characterParameter)
	--Game.AddCommand(AI_NPC.CmdPrefix .. "clearprofile", AI_NPC.CmdPrefix .. "clearprofile [character]: Clears the profile of a character.", nil, characterParameter)
	--Game.AddCommand(AI_NPC.CmdPrefix .. "setstyle", AI_NPC.CmdPrefix .. "setstyle [character] [style]: Sets the style of a character.", nil, characterParameter)
	Game.AddCommand(AI_NPC.CmdPrefix .. "customize", AI_NPC.CmdPrefix .. "customize [character]: Opens the voice picker for a character.", nil, characterParameter)
	--Game.AddCommand(AI_NPC.CmdPrefix .. "giverandomprofile", AI_NPC.CmdPrefix .. "giverandomprofile [character]: Gives the character a random profile.", nil, characterParameter)
	Game.AddCommand(AI_NPC.CmdPrefix .. "clearconversationhistory", AI_NPC.CmdPrefix .. "clearconversationhistory [character]: Clears the conversation history of a character.", nil, characterParameter)
	Game.AddCommand(AI_NPC.CmdPrefix .. "clearmemories", AI_NPC.CmdPrefix .. "clearmemories [character]: Clears the memories of a character.", nil, characterParameter)
	Game.AddCommand(AI_NPC.CmdPrefix .. "addmemory", AI_NPC.CmdPrefix .. "addmemory [character] [memory]: Adds a memory to a character.", nil, characterParameter)
	Game.AddCommand(AI_NPC.CmdPrefix .. "memorystatus", AI_NPC.CmdPrefix .. "memorystatus: Shows persistent memory, embedding queue, and conversation-buffer status.", nil)
	Game.AddCommand(AI_NPC.CmdPrefix .. "memorytrace", AI_NPC.CmdPrefix .. "memorytrace [character] [query]: Writes a contextual memory retrieval trace without NPC speech.", nil, characterParameter)
	Game.AddCommand(AI_NPC.CmdPrefix .. "memoryreflectiontrace", AI_NPC.CmdPrefix .. "memoryreflectiontrace [character]: Writes the current expedition's balanced reflection source selection.", nil, characterParameter)
	Game.AddCommand(AI_NPC.CmdPrefix .. "memoryvalidate", AI_NPC.CmdPrefix .. "memoryvalidate [character|all]: Validates loaded MemoryV2 state without changing it.", nil, characterParameter)
	Game.AddCommand(AI_NPC.CmdPrefix .. "bantertest", AI_NPC.CmdPrefix .. "bantertest [bot1] [bot2] [topic] [--form=key] [--tone=key]: Starts a forced autonomous crew conversation. Quote names that contain spaces.", nil, banterParameter)
	Game.AddCommand(AI_NPC.CmdPrefix .. "bantertest3", AI_NPC.CmdPrefix .. "bantertest3 [bot1] [bot2] [bot3] [topic] [--form=key] [--tone=key]: Starts a forced three-bot autonomous crew conversation for QA. Quote names that contain spaces.", nil, banterThreeParameter)
	Game.AddCommand(AI_NPC.CmdPrefix .. "banterstatus", AI_NPC.CmdPrefix .. "banterstatus: Shows the current autonomous crew-conversation state.", nil)
	Game.AddCommand(AI_NPC.CmdPrefix .. "bantercancel", AI_NPC.CmdPrefix .. "bantercancel: Cancels the current autonomous crew conversation.", nil)
	Game.AddCommand(AI_NPC.CmdPrefix .. "debugentrytargets", AI_NPC.CmdPrefix .. "debugentrytargets: Prints beacon/wreck entry target and waypoint diagnostics to the console.", nil)
end

-- Sets the functions that get called for the commands when the mod is the running on the server.
-- Has extra permission checks for the client.
if SERVER then

	Game.AssignOnClientRequestExecute(AI_NPC.CmdPrefix .. "setconfig", function(client, mousePosition, args)
		--local HasManageSettingsPermission = client.HasPermission(ClientPermissions.ManageSettings)
		local IsServerOwner = client.Connection == Game.Server.OwnerConnection
		
		if IsServerOwner then
			AI_NPC.Commands.setConfig(client, args)
		else
			Utils.SendResponse(client, "You must be the server host to use this command.", Color.Red)
		end
	end)

	Game.AssignOnClientRequestExecute(AI_NPC.CmdPrefix .. "getconfig", function(client, mousePosition, args)
		local IsServerOwner = client.Connection == Game.Server.OwnerConnection
		
		if IsServerOwner then
			AI_NPC.Commands.getConfig(client, args)
		else
			Utils.SendResponse(client, "You must be the server host to use this command.", Color.Red)
		end
	end)

	Game.AssignOnClientRequestExecute(AI_NPC.CmdPrefix .. "listconfig", function(client, mousePosition, args)
		local IsServerOwner = client.Connection == Game.Server.OwnerConnection
		
		if IsServerOwner then
			AI_NPC.Commands.listConfig(client)
		else
			Utils.SendResponse(client, "You must be the server host to use this command.", Color.Red)
		end
	end)
	
	--[[Game.AssignOnClientRequestExecute(AI_NPC.CmdPrefix .. "setprofile", function(client, mousePosition, args)
		local HasManageSettingsPermission = client.HasPermission(ClientPermissions.ManageSettings)

		if HasManageSettingsPermission then
			AI_NPC.Commands.setProfile(client, args)
		else
			Utils.SendResponse(client, "You do not have permission to manage settings.", Color.Red)
		end
	end)

	Game.AssignOnClientRequestExecute(AI_NPC.CmdPrefix .. "getprofile", function(client, mousePosition, args)
		local HasManageSettingsPermission = client.HasPermission(ClientPermissions.ManageSettings)

		if HasManageSettingsPermission then
			AI_NPC.Commands.getProfile(client, args)
		else
			Utils.SendResponse(client, "You do not have permission to manage settings.", Color.Red)
		end
	end)

	Game.AssignOnClientRequestExecute(AI_NPC.CmdPrefix .. "setstyle", function(client, mousePosition, args)
		local HasManageSettingsPermission = client.HasPermission(ClientPermissions.ManageSettings)

		if HasManageSettingsPermission then
			AI_NPC.Commands.setStyle(client, args)
		else
			Utils.SendResponse(client, "You do not have permission to manage settings.", Color.Red)
		end
	end)

	Game.AssignOnClientRequestExecute(AI_NPC.CmdPrefix .. "setvoice", function(client, mousePosition, args)
		local IsServerOwner = client.Connection == Game.Server.OwnerConnection

		if IsServerOwner then
			AI_NPC.Commands.setVoice(client, args)
		else
			Utils.SendResponse(client, "You must be the server host to use this command.", Color.Red)
		end
	end)]]--

	Game.AssignOnClientRequestExecute(AI_NPC.CmdPrefix .. "customize", function(client, mousePosition, args)
		local IsServerOwner = client.Connection == Game.Server.OwnerConnection

		if IsServerOwner then
			AI_NPC.Commands.Customize(client, args)
		else
			Utils.SendResponse(client, "You must be the server host to use this command.", Color.Red)
		end
	end)

	--[[Game.AssignOnClientRequestExecute(AI_NPC.CmdPrefix .. "giverandomprofile", function(client, mousePosition, args)
		local HasManageSettingsPermission = client.HasPermission(ClientPermissions.ManageSettings)

		if HasManageSettingsPermission then
			AI_NPC.Commands.giveRandomProfile(client, args)
		else
			Utils.SendResponse(client, "You do not have permission to manage settings.", Color.Red)
		end
	end)

	Game.AssignOnClientRequestExecute(AI_NPC.CmdPrefix .. "clearprofile", function(client, mousePosition, args)
		local HasManageSettingsPermission = client.HasPermission(ClientPermissions.ManageSettings)

		if HasManageSettingsPermission then
			AI_NPC.Commands.clearProfile(client, args)
		else
			Utils.SendResponse(client, "You do not have permission to manage settings.", Color.Red)
		end
	end)]]--

	Game.AssignOnClientRequestExecute(AI_NPC.CmdPrefix .. "clearconversationhistory", function(client, mousePosition, args)
		local HasManageSettingsPermission = client.HasPermission(ClientPermissions.ManageSettings)

		if HasManageSettingsPermission then
			AI_NPC.Commands.clearConversationHistory(client, args)
		else
			Utils.SendResponse(client, "You do not have permission to manage settings.", Color.Red)
		end
	end)

	Game.AssignOnClientRequestExecute(AI_NPC.CmdPrefix .. "clearmemories", function(client, mousePosition, args)
		local HasManageSettingsPermission = client.HasPermission(ClientPermissions.ManageSettings)

		if HasManageSettingsPermission then
			AI_NPC.Commands.clearMemories(client, args)
		else
			Utils.SendResponse(client, "You do not have permission to manage settings.", Color.Red)
		end
	end)

	Game.AssignOnClientRequestExecute(AI_NPC.CmdPrefix .. "addmemory", function(client, mousePosition, args)
		local HasManageSettingsPermission = client.HasPermission(ClientPermissions.ManageSettings)

		if HasManageSettingsPermission then
			AI_NPC.Commands.addMemory(client, args)
		else
			Utils.SendResponse(client, "You do not have permission to manage settings.", Color.Red)
		end
	end)

	Game.AssignOnClientRequestExecute(AI_NPC.CmdPrefix .. "memorystatus", function(client, mousePosition, args)
		local IsServerOwner = client.Connection == Game.Server.OwnerConnection
		if IsServerOwner then
			AI_NPC.Commands.memoryStatus(client, args)
		else
			Utils.SendResponse(client, "You must be the server host to use this command.", Color.Red)
		end
	end)

	Game.AssignOnClientRequestExecute(AI_NPC.CmdPrefix .. "memorytrace", function(client, mousePosition, args)
		local IsServerOwner = client.Connection == Game.Server.OwnerConnection
		if IsServerOwner then
			AI_NPC.Commands.memoryTrace(client, args)
		else
			Utils.SendResponse(client, "You must be the server host to use this command.", Color.Red)
		end
	end)

	Game.AssignOnClientRequestExecute(AI_NPC.CmdPrefix .. "memoryreflectiontrace", function(client, mousePosition, args)
		local IsServerOwner = client.Connection == Game.Server.OwnerConnection
		if IsServerOwner then
			AI_NPC.Commands.memoryReflectionTrace(client, args)
		else
			Utils.SendResponse(client, "You must be the server host to use this command.", Color.Red)
		end
	end)

	Game.AssignOnClientRequestExecute(AI_NPC.CmdPrefix .. "memoryvalidate", function(client, mousePosition, args)
		local IsServerOwner = client.Connection == Game.Server.OwnerConnection
		if IsServerOwner then
			AI_NPC.Commands.memoryValidate(client, args)
		else
			Utils.SendResponse(client, "You must be the server host to use this command.", Color.Red)
		end
	end)

	local function RunHostBanterCommand(client, action, args)
		local IsServerOwner = client.Connection == Game.Server.OwnerConnection
		if IsServerOwner then
			action(client, args)
		else
			Utils.SendResponse(client, "You must be the server host to use this command.", Color.Red)
		end
	end

	Game.AssignOnClientRequestExecute(AI_NPC.CmdPrefix .. "bantertest", function(client, mousePosition, args)
		RunHostBanterCommand(client, AI_NPC.Commands.banterTest, args)
	end)

	Game.AssignOnClientRequestExecute(AI_NPC.CmdPrefix .. "bantertest3", function(client, mousePosition, args)
		RunHostBanterCommand(client, AI_NPC.Commands.banterTest3, args)
	end)

	Game.AssignOnClientRequestExecute(AI_NPC.CmdPrefix .. "banterstatus", function(client, mousePosition, args)
		RunHostBanterCommand(client, AI_NPC.Commands.banterStatus, args)
	end)

	Game.AssignOnClientRequestExecute(AI_NPC.CmdPrefix .. "bantercancel", function(client, mousePosition, args)
		RunHostBanterCommand(client, AI_NPC.Commands.banterCancel, args)
	end)

	Game.AssignOnClientRequestExecute(AI_NPC.CmdPrefix .. "debugentrytargets", function(client, mousePosition, args)
		local IsServerOwner = client.Connection == Game.Server.OwnerConnection
		if IsServerOwner then
			if AI_NPC.Orders and AI_NPC.Orders.DebugEntryTargets then AI_NPC.Orders.DebugEntryTargets() end
		else
			Utils.SendResponse(client, "You must be the server host to use this command.", Color.Red)
		end
	end)
end

-- Only run server-side in Multiplayer and in Singleplayer.
if (Game.IsMultiplayer and SERVER) or Game.IsSingleplayer then

	-- The local functions that actually perform the command action.
	local function ModifyConfigSetting(client, setting, newvalue)
		if AI_NPC.Config[setting] ~= nil then
			local previousValue = AI_NPC.Config[setting]
			if not newvalue then
				newvalue = ""
			end
		
			if AI_NPC.ConfigType[setting] == "number" then
				local IsNumber = tonumber(newvalue)
				if IsNumber then
					AI_NPC.Config[setting] = IsNumber
				else
					Utils.SendResponse(client, setting .. " requires a numerical value.", Color.Red)
					return
				end
			elseif AI_NPC.ConfigType[setting] == "boolean" then
				if newvalue:lower() == "true" then
					AI_NPC.Config[setting] = true
				elseif newvalue:lower() == "false" then
					AI_NPC.Config[setting] = false
				else
					Utils.SendResponse(client, setting .. " requires a true or false value.", Color.Red)
					return
				end
			else
				-- Otherwise treat it as a string.
				AI_NPC.Config[setting] = newvalue
			end

			if AI_NPC.Globals.NormalizeCrewAddressingConfig then
				AI_NPC.Globals.NormalizeCrewAddressingConfig(
					AI_NPC.Config, setting)
			end
			-- Match the options screen lifecycle: disabling structured conversation
			-- memory closes any open sessions so they cannot be resumed accidentally.
			if setting == "EnableConversationSessionMemory" and
				previousValue == true and AI_NPC.Config[setting] ~= true and Memories and
				type(Memories.OnConversationSessionMemorySettingChanged) == "function"
			then
				pcall(Memories.OnConversationSessionMemorySettingChanged, false)
			end
			File.Write(AI_NPC.ConfigPath, json.serialize(AI_NPC.Config))
			Utils.SendResponse(client, setting .. " configuration setting has been set to: " .. tostring(AI_NPC.Config[setting]), Color.Red)
		else
			Utils.SendResponse(client, setting .. " not found in configuration file.", Color.Red)
		end
	end

	local function GetConfigSetting(client, setting)
		if AI_NPC.Config[setting] ~= nil then
			Utils.SendResponse(client, setting .. ": " .. tostring(AI_NPC.Config[setting]), Color.White)
		else
			Utils.SendResponse(client, setting .. " not found in configuration file.", Color.White)
		end
	end

	local function ListConfigSettings(client)
		for key, value in pairs(AI_NPC.Config) do
			if AI_NPC.ConfigDescription[key] then
				Utils.SendResponse(client, key .. " - " .. AI_NPC.ConfigDescription[key]:gsub("\n", " "), Color.Orange)
				Utils.SendResponse(client, key .. ": " .. tostring(value), Color.White)
			end
		end
	end

	--[[local function SetProfile(client, character, str)
		if not AI_NPC.Config.UseCharacterProfiles then
			Utils.SendResponse(client, "Character Profiles are not enabled.", Color.Red)
			Utils.SendResponse(client, "Use the  \"" .. AI_NPC.CmdPrefix .. "setconfig UseCharacterProfiles true\" command to enable them!", Color.Red)
			return
		end

		if not character.Info then Utils.SendResponse(client, "Failed to get character info.", Color.Red) return end

		local profile = Profiles.GetCharacterProfile(character)
		if profile then
			profile = Profiles.SetProfile(character, str, profile.Style, profile.Voice, profile.VoiceSpeed, profile.VoiceInstructions)
		else
			profile = Profiles.SetProfile(character, str)
		end

		Utils.SendResponse(client, character.Name .. " profile has been set to: " .. str, Color.Red)
	end

	local function GetProfile(client, character)
		if not AI_NPC.Config.UseCharacterProfiles then
			Utils.SendResponse(client, "Character Profiles are not enabled.", Color.Red)
			Utils.SendResponse(client, "Use the  \"" .. AI_NPC.CmdPrefix .. "setconfig UseCharacterProfiles true\" command to enable them!", Color.Red)
			return
		end
		
		local Profile = Profiles.GetCharacterProfile(character)
		if Profile then
			-- If it's a unique character's name.
			Utils.SendResponse(client, character.Name .. "'s Profile: " .. Profile.Description, Color.White)
		else
			Utils.SendResponse(client, "No profile found for " .. character.Name .. ".", Color.Red)
		end
	end

	local function ClearProfile(client, character)
		if not AI_NPC.Config.UseCharacterProfiles then
			Utils.SendResponse(client, "Character Profiles are not enabled.", Color.Red)
			Utils.SendResponse(client, "Use the  \"" .. AI_NPC.CmdPrefix .. "setconfig UseCharacterProfiles true\" command to enable them!", Color.Red)
			return
		end

		SetProfile(client, character, "")
	end
	
	local function SetStyle(client, character, str)
		if not AI_NPC.Config.UseCharacterProfiles then
			Utils.SendResponse(client, "Character Profiles are not enabled.", Color.Red)
			Utils.SendResponse(client, "Use the  \"" .. AI_NPC.CmdPrefix .. "setconfig UseCharacterProfiles true\" command to enable them!", Color.Red)
			return
		end
		
		if not character.Info then Utils.SendResponse(client, "Failed to get character info.", Color.Red) return end

		local profile = Profiles.GetCharacterProfile(character)
		if profile then
			profile = Profiles.SetProfile(character, profile.Description, str, profile.Voice, profile.VoiceSpeed, profile.VoiceInstructions)
		else
			profile = Profiles.SetProfile(character, "", str)
		end

		Utils.SendResponse(client, character.Name .. " style has been set to: " .. str, Color.Red)
	end

	local function GiveRandomProfile(client, character)
		if not AI_NPC.Config.UseCharacterProfiles then
			Utils.SendResponse(client, "Character Profiles are not enabled.", Color.Red)
			Utils.SendResponse(client, "Use the  \"" .. AI_NPC.CmdPrefix .. "setconfig UseCharacterProfiles true\" command to enable them!", Color.Red)
			return
		end

		local profile = Profiles.AssignProfile(character, true)
		
		if profile then
			Utils.SendResponse(client, character.Name .. " profile has been set.", Color.White)
			Utils.SendResponse(client, "Description: " .. profile.Description, Color.White)
			Utils.SendResponse(client, "Style: " .. profile.Style, Color.White)
		else
			Utils.SendResponse(client, "Character profile not set.", Color.Red)
		end
	end]]--

	local function ClearConversationHistory(client, character)
		local character_directory = SaveData.GetCharacterSaveDirectory(character)
		local legacyDeleted = false
		if character_directory then
			local filename = character_directory .. "/conversations.txt"
			if File.Exists(filename) then
				File.Delete(filename)
				legacyDeleted = true
			end
		end
		local structuredDeleted = 0
		if Memories and type(Memories.ClearConversationSessions) == "function" then
			structuredDeleted = tonumber(Memories.ClearConversationSessions(character)) or 0
		end
		if legacyDeleted or structuredDeleted > 0 then
			Utils.SendResponse(client, character.Name .. "'s legacy and new conversation history has been deleted.", Color.Red)
		else
			Utils.SendResponse(client, "No conversation history found for " .. character.Name .. ".", Color.Red)
		end
	end

	local function ClearMemories(client, character)
		Memories.RemoveMemories(character)
		Utils.SendResponse(client, character.Name .. "'s memories have been deleted.", Color.Red)
	end

	local function AddMemory(client, character, str)
		if not AI_NPC.Config.EnableNPCMemories then
			Utils.SendResponse(client, "NPC Memories are not enabled.", Color.Red)
			Utils.SendResponse(client, "Use the  \"" .. AI_NPC.CmdPrefix .. "setconfig EnableNPCMemories true\" command to enable them!", Color.Red)
			return
		end
		
		Memories.AddMemoryAsync(character, str, "M", "E")
		Utils.SendResponse(client, "Added memory to " .. character.Name .. ".", Color.Red)
	end

	-- The global functions that validate the argument list and call the local functions.
	function AI_NPC.Commands.setConfig(client, args)
		if args and args[1] then
			ModifyConfigSetting(client, args[1], args[2])
		else
			Utils.SendResponse(client, "Invalid argument list. Usage: " .. AI_NPC.CmdPrefix .. "setconfig [setting] [value]", Color.Red)
		end
	end

	function AI_NPC.Commands.getConfig(client, args)
		if args and args[1] then
			GetConfigSetting(client, args[1])
		else
			Utils.SendResponse(client, "Invalid argument list. Usage: " .. AI_NPC.CmdPrefix .. "getconfig [setting]", Color.Red)
		end
	end

	function AI_NPC.Commands.listConfig(client, args)
		ListConfigSettings(client)
	end

	--[[function AI_NPC.Commands.setProfile(client, args)
		if not args or not args[1] then
			Utils.SendResponse(client, "Invalid argument list. Usage: " .. AI_NPC.CmdPrefix .. "setprofile [character] [profile]", Color.Red)
			return
		end
		
		local targetname = string.lower(Utils.RemoveQuotes(args[1]))
		
		local profile = ""
		if args[2] then
			profile = Utils.TrimLeadingWhitespace(table.concat(args, " ", 2))
		end
		
		local character = Utils.FindValidCharacter(targetname, false)
		if character then
			SetProfile(client, character, profile)
		else
			Utils.SendResponse(client, "Character not found. Usage: " .. AI_NPC.CmdPrefix .. "setprofile [character] [profile]", Color.Red)
		end
	end

	function AI_NPC.Commands.getProfile(client, args)
		if not args or not args[1] then
			Utils.SendResponse(client, "Invalid argument list. Usage: " .. AI_NPC.CmdPrefix .. "getprofile [character]", Color.Red)
			return
		end
		
		local targetname = string.lower(Utils.RemoveQuotes(args[1]))
		local character = Utils.FindValidCharacter(targetname, false)
		if character then
			GetProfile(client, character)
		else
			Utils.SendResponse(client, "Character not found. Usage: " .. AI_NPC.CmdPrefix .. "getprofile [character]", Color.Red)
		end
	end

	function AI_NPC.Commands.clearProfile(client, args)
		if not args or not args[1] then
			Utils.SendResponse(client, "Invalid argument list. Usage: " .. AI_NPC.CmdPrefix .. "clearprofile [character]", Color.Red)
			return
		end
		
		local targetname = string.lower(Utils.RemoveQuotes(args[1]))
		local character = Utils.FindValidCharacter(targetname, false)
		if character then
			ClearProfile(client, character)
		else
			Utils.SendResponse(client, "Character not found. Usage: " .. AI_NPC.CmdPrefix .. "clearprofile [character]", Color.Red)
		end
	end
	
	function AI_NPC.Commands.setStyle(client, args)
		if not args or not args[1] then
			Utils.SendResponse(client, "Invalid argument list. Usage: " .. AI_NPC.CmdPrefix .. "setstyle [character] [style]", Color.Red)
			return
		end
		
		local targetname = string.lower(Utils.RemoveQuotes(args[1]))
		
		local style = ""
		if args[2] then
			style = Utils.TrimLeadingWhitespace(table.concat(args, " ", 2))
		end
		
		local character = Utils.FindValidCharacter(targetname, false)
		if character then
			SetStyle(client, character, style)
		else
			Utils.SendResponse(client, "Character not found. Usage: " .. AI_NPC.CmdPrefix .. "setstyle [character] [style]", Color.Red)
		end
	end]]--
	
	function AI_NPC.Commands.Customize(client, args)
		if not args or not args[1] then
			Utils.SendResponse(client, "Invalid argument list. Usage: " .. AI_NPC.CmdPrefix .. "customize [character]", Color.Red)
			return
		end

		local targetname = string.lower(Utils.RemoveQuotes(args[1]))
		local character = Utils.FindValidCharacter(targetname, false)

		if not character then
			Utils.SendResponse(client, "Character not found. Usage: " .. AI_NPC.CmdPrefix .. "customize [character]", Color.Red)
			return
		end

		if Game.IsSingleplayer then
			AI_NPC.CustomizeCharacterScreen.OpenLocal(character)
		else
			AI_NPC.CustomizeCharacterScreen.RequestOpen(client, character)
		end
	end

	--[[function AI_NPC.Commands.giveRandomProfile(client, args)
		if not args or not args[1] then
			Utils.SendResponse(client, "Invalid argument list. Usage: " .. AI_NPC.CmdPrefix .. "giverandomprofile [character]", Color.Red)
			return
		end
		
		local targetname = string.lower(Utils.RemoveQuotes(args[1]))
		local character = Utils.FindValidCharacter(targetname, false)
		if character then
			GiveRandomProfile(client, character)
		else
			Utils.SendResponse(client, "Character not found. Usage: " .. AI_NPC.CmdPrefix .. "giverandomprofile [character]", Color.Red)
		end
	end]]--
	
	function AI_NPC.Commands.clearConversationHistory(client, args)
		if not args or not args[1] then
			Utils.SendResponse(client, "Invalid argument list. Usage: " .. AI_NPC.CmdPrefix .. "clearconversationhistory [character]", Color.Red)
			return
		end
		
		local targetname = string.lower(Utils.RemoveQuotes(args[1]))
		local character = Utils.FindValidCharacter(targetname, false)
		if character then
			ClearConversationHistory(client, character)
		else
			Utils.SendResponse(client, "Character not found. Usage: " .. AI_NPC.CmdPrefix .. "clearconversationhistory [character]", Color.Red)
		end
	end

	function AI_NPC.Commands.clearMemories(client, args)
		if not args or not args[1] then
			Utils.SendResponse(client, "Invalid argument list. Usage: " .. AI_NPC.CmdPrefix .. "clearmemories [character]", Color.Red)
			return
		end
		
		local targetname = string.lower(Utils.RemoveQuotes(args[1]))
		local character = Utils.FindValidCharacter(targetname, false)
		if character then
			ClearMemories(client, character)
		else
			Utils.SendResponse(client, "Character not found. Usage: " .. AI_NPC.CmdPrefix .. "clearmemories [character]", Color.Red)
		end
	end

	function AI_NPC.Commands.addMemory(client, args)
		if not AI_NPC.Config.EnableNPCMemories then
			Utils.SendResponse(client, "NPC Memories are not enabled.", Color.Red)
			Utils.SendResponse(client, "Use the  \"" .. AI_NPC.CmdPrefix .. "setconfig EnableNPCMemories true\" command to enable them!", Color.Red)
			return
		end

		if not args or not args[1] or not args[2] then
			Utils.SendResponse(client, "Invalid argument list. Usage: " .. AI_NPC.CmdPrefix .. "addmemory [character] [memory]", Color.Red)
			return
		end
		
		local targetname = string.lower(Utils.RemoveQuotes(args[1]))
		local character = Utils.FindValidCharacter(targetname, false)

		local memory = ""
		if args[2] then
			memory = Utils.TrimLeadingWhitespace(table.concat(args, " ", 2))
		end

		if character and #memory > 0 then
			AddMemory(client, character, memory)
		else
			Utils.SendResponse(client, "Character not found. Usage: " .. AI_NPC.CmdPrefix .. "addmemory [character] [memory]", Color.Red)
		end
	end

	function AI_NPC.Commands.memoryStatus(client, args)
		local status = Memories.GetStatus and Memories.GetStatus() or "MemoryV2 service is unavailable."
		Utils.SendResponse(client, status, Color.White)
	end

	function AI_NPC.Commands.memoryTrace(client, args)
		if not AI_NPC.Config.EnableNPCMemories then
			Utils.SendResponse(client, "NPC Memories are not enabled.", Color.Red)
			return
		end
		if not args or not args[1] or not args[2] then
			Utils.SendResponse(client, "Invalid argument list. Usage: " ..
				AI_NPC.CmdPrefix .. "memorytrace [character] [query]", Color.Red)
			return
		end

		local targetName = string.lower(Utils.RemoveQuotes(args[1]))
		local character = Utils.FindValidCharacter(targetName, false)
		if not character then
			Utils.SendResponse(client, "Character not found. Usage: " ..
				AI_NPC.CmdPrefix .. "memorytrace [character] [query]", Color.Red)
			return
		end

		local query = Utils.TrimLeadingWhitespace(table.concat(args, " ", 2))
		local source = client and client.Character or Character.Controlled
		Memories.WriteTraceAsync(character, source, query, function(path, err)
			if path then
				Utils.SendResponse(client, "Memory trace written to " .. tostring(path), Color.White)
			else
				Utils.SendResponse(client, "Memory trace failed: " .. tostring(err or "unknown error"), Color.Red)
			end
		end)
	end

	function AI_NPC.Commands.memoryReflectionTrace(client, args)
		if not AI_NPC.Config.EnableNPCMemories then
			Utils.SendResponse(client, "NPC Memories are not enabled.", Color.Red)
			return
		end
		if not args or not args[1] then
			Utils.SendResponse(client, "Invalid argument list. Usage: " ..
				AI_NPC.CmdPrefix .. "memoryreflectiontrace [character]", Color.Red)
			return
		end

		local targetName = string.lower(Utils.RemoveQuotes(args[1]))
		local character = Utils.FindValidCharacter(targetName, false)
		if not character then
			Utils.SendResponse(client, "Character not found. Usage: " ..
				AI_NPC.CmdPrefix .. "memoryreflectiontrace [character]", Color.Red)
			return
		end

		local path, err = Memories.WriteReflectionSelectionTrace(character)
		if path then
			Utils.SendResponse(client, "Reflection selection trace written to " .. tostring(path), Color.White)
		else
			Utils.SendResponse(client, "Reflection selection trace failed: " .. tostring(err or "unknown error"), Color.Red)
		end
	end

	function AI_NPC.Commands.memoryValidate(client, args)
		if not AI_NPC.Config.EnableNPCMemories then
			Utils.SendResponse(client, "NPC Memories are not enabled.", Color.Red)
			return
		end

		local character = nil
		if args and args[1] and string.lower(Utils.RemoveQuotes(args[1])) ~= "all" then
			local targetName = string.lower(Utils.RemoveQuotes(args[1]))
			character = Utils.FindValidCharacter(targetName, false)
			if not character then
				Utils.SendResponse(client, "Character not found. Usage: " ..
					AI_NPC.CmdPrefix .. "memoryvalidate [character|all]", Color.Red)
				return
			end
		end

		local path, err = Memories.WriteValidation(character)
		if path then
			Utils.SendResponse(client, "Memory validation report written to " .. tostring(path), Color.White)
		else
			Utils.SendResponse(client, "Memory validation failed: " .. tostring(err or "unknown error"), Color.Red)
		end
	end

	function AI_NPC.Commands.banterTest(client, args)
		if not args or not args[1] or not args[2] then
			Utils.SendResponse(client, "Invalid argument list. Usage: " ..
				AI_NPC.CmdPrefix .. "bantertest [bot1] [bot2] [topic] [--form=key] [--tone=key]", Color.Red)
			return
		end

		local firstName = string.lower(Utils.RemoveQuotes(args[1]))
		local secondName = string.lower(Utils.RemoveQuotes(args[2]))
		local first = Utils.FindValidCharacter(firstName, true)
		local second = Utils.FindValidCharacter(secondName, true)
		if not first or not second or first == second then
			Utils.SendResponse(client, "Two distinct living crew bots are required. Quote full names that contain spaces.", Color.Red)
			return
		end

		local topic, startOptions = ParseBanterTopicAndOptions(args, 3)
		local manager = AI_NPC.AutonomousConversations
		if not manager or type(manager.StartForPair) ~= "function" then
			Utils.SendResponse(client, "Autonomous conversation manager is unavailable.", Color.Red)
			return
		end
		-- A completed text exchange may still own future lifecycle-aware audio.
		-- A forced diagnostic starts from a clean global autonomous channel.
		if not manager.IsActive or not manager.IsActive() then
			local cancelAudio = AI_NPC.Globals and AI_NPC.Globals.CancelAllAutonomousSpeechAudio
			if type(cancelAudio) == "function" then pcall(cancelAudio) end
		end
		local started, reason = manager.StartForPair(first, second, topic, startOptions)
		if started then
			Utils.SendResponse(client, "Started autonomous banter between " .. first.Name ..
				" and " .. second.Name .. " (topic: " .. tostring(reason) .. "). " ..
				tostring(manager.GetStatus and manager.GetStatus() or ""), Color.White)
		else
			Utils.SendResponse(client, "Could not start autonomous banter: " .. tostring(reason), Color.Red)
		end
	end

	-- Resolve the exact bot selected by the host. The regular two-bot command
	-- deliberately keeps its older partial-name lookup behavior unchanged.
	local function FindExactBanterBot(value)
		local requestedName = Utils.RemoveQuotes(tostring(value or ""))
		requestedName = requestedName:match("^%s*(.-)%s*$") or ""
		local normalizedName = string.lower(requestedName)
		if normalizedName == "" then
			return nil, "the bot name is empty"
		end

		local found = nil
		for character in Character.CharacterList do
			local characterName = string.lower(tostring(character.Name or ""))
			if characterName == normalizedName
				and character.IsHuman and character.IsBot and character.IsOnPlayerTeam
				and not character.Removed and not character.IsDead and not character.IsUnconscious
				and character.CanSpeak ~= false
			then
				if found then
					return nil, "more than one eligible crew bot has the exact name \"" .. requestedName .. "\""
				end
				found = character
			end
		end

		if not found then
			return nil, "no living, speaking player-team bot has the exact name \"" .. requestedName .. "\""
		end
		return found, nil
	end

	function AI_NPC.Commands.banterTest3(client, args)
		local usage = AI_NPC.CmdPrefix ..
			"bantertest3 [bot1] [bot2] [bot3] [topic] [--form=key] [--tone=key]"
		if not args or not args[1] or not args[2] or not args[3] then
			Utils.SendResponse(client, "Invalid argument list. Usage: " .. usage ..
				". Use three exact bot names and quote names that contain spaces.", Color.Red)
			return
		end

		local first, firstError = FindExactBanterBot(args[1])
		if not first then
			Utils.SendResponse(client, "Could not resolve bot1: " .. tostring(firstError) .. ". Usage: " .. usage, Color.Red)
			return
		end
		local second, secondError = FindExactBanterBot(args[2])
		if not second then
			Utils.SendResponse(client, "Could not resolve bot2: " .. tostring(secondError) .. ". Usage: " .. usage, Color.Red)
			return
		end
		local third, thirdError = FindExactBanterBot(args[3])
		if not third then
			Utils.SendResponse(client, "Could not resolve bot3: " .. tostring(thirdError) .. ". Usage: " .. usage, Color.Red)
			return
		end

		if first == second or first == third or second == third then
			Utils.SendResponse(client, "Three distinct living player-team crew bots are required. Usage: " .. usage, Color.Red)
			return
		end

		local topic, startOptions = ParseBanterTopicAndOptions(args, 4)

		local manager = AI_NPC.AutonomousConversations
		if not manager or type(manager.StartForParticipants) ~= "function" then
			Utils.SendResponse(client, "Autonomous conversation manager does not support three-bot conversations.", Color.Red)
			return
		end

		-- Forced diagnostics start from a clean autonomous audio channel when no
		-- text conversation is active, matching the existing pair QA behavior.
		if not manager.IsActive or not manager.IsActive() then
			local cancelAudio = AI_NPC.Globals and AI_NPC.Globals.CancelAllAutonomousSpeechAudio
			if type(cancelAudio) == "function" then pcall(cancelAudio) end
		end

		local started, reason = manager.StartForParticipants(
			{ first, second, third }, topic, startOptions)
		if started then
			Utils.SendResponse(client, "Started forced three-bot autonomous banter with " ..
				first.Name .. ", " .. second.Name .. ", and " .. third.Name ..
				" (topic: " .. tostring(reason or topic) .. "). " ..
				tostring(manager.GetStatus and manager.GetStatus() or ""), Color.White)
		else
			Utils.SendResponse(client, "Could not start forced three-bot autonomous banter: " ..
				tostring(reason or "unknown reason"), Color.Red)
		end
	end

	function AI_NPC.Commands.banterStatus(client, args)
		local manager = AI_NPC.AutonomousConversations
		local status = manager and manager.GetStatus and manager.GetStatus() or
			"Autonomous conversation manager is unavailable."
		Utils.SendResponse(client, tostring(status), Color.White)
	end

	function AI_NPC.Commands.banterCancel(client, args)
		local manager = AI_NPC.AutonomousConversations
		local cancelledConversation = manager and manager.CancelAll and
			manager.CancelAll("cancelled by host command") or false
		local cancelAudio = AI_NPC.Globals and AI_NPC.Globals.CancelAllAutonomousSpeechAudio
		local cancelledAudio = false
		if type(cancelAudio) == "function" then
			local ok, result = pcall(cancelAudio)
			cancelledAudio = ok and result == true
		end
		if cancelledConversation or cancelledAudio then
			Utils.SendResponse(client, "Cancelled the autonomous crew conversation.", Color.White)
		else
			Utils.SendResponse(client, "No autonomous crew conversation is active.", Color.White)
		end
	end
end

if (Game.IsMultiplayer and CLIENT) or Game.IsSingleplayer then
	function AI_NPC.Commands.player2Debug(client, args)
		if Game.IsMultiplayer and not client.IsServerOwner then
			Utils.SendResponse(client, "You must be the server host to use this command.", Color.Red)
			return
		end

		Player2DebugScreen.OpenLocal()
	end
end
