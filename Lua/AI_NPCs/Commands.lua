--[[
	Commands
--]]

local SaveData = AI_NPC.SaveData
local Utils = AI_NPC.Utils
local Profiles = AI_NPC.Profiles
local Memories = AI_NPC.Memories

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

if Game.IsSingleplayer then
	-- Adds the commands to the list of valid commands.
	-- Sets the function that is called client-side when the command is used. Also ads the command to help list and enables autofilling parameters.
	Game.AddCommand(AI_NPC.CmdPrefix .. "setconfig", AI_NPC.CmdPrefix .. "setconfig [setting] [value]: Sets a value in the AI NPCs configuration file.", function(args) AI_NPC.Commands.setConfig(nil, args) end, configParameter)
	Game.AddCommand(AI_NPC.CmdPrefix .. "getconfig", AI_NPC.CmdPrefix .. "getconfig [setting]: Gets a value from the AI NPCs configuration file.", function(args) AI_NPC.Commands.getConfig(nil, args) end, configParameter)
	Game.AddCommand(AI_NPC.CmdPrefix .. "listconfig", AI_NPC.CmdPrefix .. "listconfig: Lists all of the values in the AI NPCs configuration file.", function(args) AI_NPC.Commands.listConfig(nil, args) end)
	Game.AddCommand(AI_NPC.CmdPrefix .. "setprofile", AI_NPC.CmdPrefix .. "setprofile [character] [profile]: Sets the profile of a character.", function(args) AI_NPC.Commands.setProfile(nil, args) end, characterParameter)
	Game.AddCommand(AI_NPC.CmdPrefix .. "getprofile", AI_NPC.CmdPrefix .. "getprofile [character]: Gets the profile of a character.", function(args) AI_NPC.Commands.getProfile(nil, args) end, characterParameter)
	Game.AddCommand(AI_NPC.CmdPrefix .. "clearprofile", AI_NPC.CmdPrefix .. "clearprofile [character]: Clears the profile and style of a character.", function(args) AI_NPC.Commands.clearProfile(nil, args) end, characterParameter)
	Game.AddCommand(AI_NPC.CmdPrefix .. "setstyle", AI_NPC.CmdPrefix .. "setstyle [character] [style]: Sets the style of a character.", function(args) AI_NPC.Commands.setStyle(nil, args) end, characterParameter)
	Game.AddCommand(AI_NPC.CmdPrefix .. "giverandomprofile", AI_NPC.CmdPrefix .. "giverandomprofile [character]: Gives the character a random profile.", function(args) AI_NPC.Commands.giveRandomProfile(nil, args) end, characterParameter)
	Game.AddCommand(AI_NPC.CmdPrefix .. "clearconversationhistory", AI_NPC.CmdPrefix .. "clearconversationhistory [character]: Clears the conversation history of a character.", function(args) AI_NPC.Commands.clearConversationHistory(nil, args) end, characterParameter)
	Game.AddCommand(AI_NPC.CmdPrefix .. "clearmemories", AI_NPC.CmdPrefix .. "clearmemories [character]: Clears the memories of a character.", function(args) AI_NPC.Commands.clearMemories(nil, args) end, characterParameter)
	Game.AddCommand(AI_NPC.CmdPrefix .. "addmemory", AI_NPC.CmdPrefix .. "addmemory [character] [memory]: Adds a memory to a character.", function(args) AI_NPC.Commands.addMemory(nil, args) end, characterParameter)
else
	-- Adds the commands to the list of valid commands.
	-- Functions will be called server-side, so do not set them here. This is only used for adding the command to help list and autofilling parameters.
	Game.AddCommand(AI_NPC.CmdPrefix .. "setconfig", AI_NPC.CmdPrefix .. "setconfig [setting]: Sets a value in the AI NPCs configuration file.", nil, configParameter)
	Game.AddCommand(AI_NPC.CmdPrefix .. "getconfig", AI_NPC.CmdPrefix .. "getconfig [setting]: Gets a value from the AI NPCs configuration file.", nil, configParameter)
	Game.AddCommand(AI_NPC.CmdPrefix .. "listconfig", AI_NPC.CmdPrefix .. "listconfig: Lists all of the values in the AI NPCs configuration file.", nil)
	Game.AddCommand(AI_NPC.CmdPrefix .. "setprofile", AI_NPC.CmdPrefix .. "setprofile [character] [profile]: Sets the profile of a character.", nil, characterParameter)
	Game.AddCommand(AI_NPC.CmdPrefix .. "getprofile", AI_NPC.CmdPrefix .. "getprofile [character]: Gets the profile of a character.", nil, characterParameter)
	Game.AddCommand(AI_NPC.CmdPrefix .. "clearprofile", AI_NPC.CmdPrefix .. "clearprofile [character]: Clears the profile of a character.", nil, characterParameter)
	Game.AddCommand(AI_NPC.CmdPrefix .. "setstyle", AI_NPC.CmdPrefix .. "setstyle [character] [style]: Sets the style of a character.", nil, characterParameter)
	Game.AddCommand(AI_NPC.CmdPrefix .. "giverandomprofile", AI_NPC.CmdPrefix .. "giverandomprofile [character]: Gives the character a random profile.", nil, characterParameter)
	Game.AddCommand(AI_NPC.CmdPrefix .. "clearconversationhistory", AI_NPC.CmdPrefix .. "clearconversationhistory [character]: Clears the conversation history of a character.", nil, characterParameter)
	Game.AddCommand(AI_NPC.CmdPrefix .. "clearmemories", AI_NPC.CmdPrefix .. "clearmemories [character]: Clears the memories of a character.", nil, characterParameter)
	Game.AddCommand(AI_NPC.CmdPrefix .. "addmemory", AI_NPC.CmdPrefix .. "addmemory [character] [memory]: Adds a memory to a character.", nil, characterParameter)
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
			Utils.SendResponse(client, "You do not have permission to manage settings.", Color.Red)
		end
	end)

	Game.AssignOnClientRequestExecute(AI_NPC.CmdPrefix .. "getconfig", function(client, mousePosition, args)
		local IsServerOwner = client.Connection == Game.Server.OwnerConnection
		
		if IsServerOwner then
			AI_NPC.Commands.getConfig(client, args)
		else
			Utils.SendResponse(client, "You do not have permission to manage settings.", Color.Red)
		end
	end)

	Game.AssignOnClientRequestExecute(AI_NPC.CmdPrefix .. "listconfig", function(client, mousePosition, args)
		local IsServerOwner = client.Connection == Game.Server.OwnerConnection
		
		if IsServerOwner then
			AI_NPC.Commands.listConfig(client)
		else
			Utils.SendResponse(client, "You do not have permission to manage settings.", Color.Red)
		end
	end)
	
	Game.AssignOnClientRequestExecute(AI_NPC.CmdPrefix .. "setprofile", function(client, mousePosition, args)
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
	
	Game.AssignOnClientRequestExecute(AI_NPC.CmdPrefix .. "giverandomprofile", function(client, mousePosition, args)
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
	end)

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
end

-- Only run server-side in Multiplayer and in Singleplayer.
if (Game.IsMultiplayer and SERVER) or Game.IsSingleplayer then

	-- The local functions that actually perform the command action.
	local function ModifyConfigSetting(client, setting, newvalue)
		if AI_NPC.Config[setting] ~= nil then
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

			File.Write(AI_NPC.ConfigPath, json.serialize(AI_NPC.Config))
			Utils.SendResponse(client, setting .. " configuration setting has been set to: " .. tostring(AI_NPC.Config[setting]), Color.Red)
			--[[if setting == "APIKey" then
				if SERVER then
					Utils.SendResponse(client, "If the mod was not loaded because the APIKey was not set, use the 'reloadlua' command.", Color.Red)
				elseif Game.IsSingleplayer then
					Utils.SendResponse(client, "If the mod was not loaded because the APIKey was not set, use the 'cl_reloadlua' command.", Color.Red)
				end
			end]]--
		else
			Utils.SendResponse(client, setting .. " not found in configuration file.", Color.Red)
		end
	end

	local function GetConfigSetting(client, setting)
		if AI_NPC.Config[setting] then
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

	local function SetProfile(client, character, str)
		if not AI_NPC.Config.UseCharacterProfiles then
			Utils.SendResponse(client, "Character Profiles are not enabled.", Color.Red)
			Utils.SendResponse(client, "Use the  \"" .. AI_NPC.CmdPrefix .. "setconfig UseCharacterProfiles true\" command to enable them!", Color.Red)
			return
		end
		
		if not AI_NPC.CharacterProfiles[tostring(character.Info.GetIdentifierUsingOriginalName())] then
			AI_NPC.CharacterProfiles[tostring(character.Info.GetIdentifierUsingOriginalName())] = {
				["Description"] = str,
				["Style"] = ""
			}
		else
			AI_NPC.CharacterProfiles[tostring(character.Info.GetIdentifierUsingOriginalName())].Description = str
		end
		-- Write this profile into the profiles file to preserve it.
		File.Write(SaveData.SavedCharactersFile, json.serialize(AI_NPC.CharacterProfiles))
		Utils.SendResponse(client, character.Name .. " profile has been set to: " .. str, Color.Red)
	end

	local function GetProfile(client, character)
		if not AI_NPC.Config.UseCharacterProfiles then
			Utils.SendResponse(client, "Character Profiles are not enabled.", Color.Red)
			Utils.SendResponse(client, "Use the  \"" .. AI_NPC.CmdPrefix .. "setconfig UseCharacterProfiles true\" command to enable them!", Color.Red)
			return
		end
		
		local Profile = ""
		if AI_NPC.UniqueProfiles[character.Name] then
			-- If it's a unique character's name.
			Profile = AI_NPC.UniqueProfiles[character.Name].Description
			Utils.SendResponse(client, character.Name .. "'s Profile: " .. Profile, Color.White)
			return
		elseif AI_NPC.CharacterProfiles[tostring(character.Info.GetIdentifierUsingOriginalName())] then
			Profile = AI_NPC.CharacterProfiles[tostring(character.Info.GetIdentifierUsingOriginalName())].Description
			Utils.SendResponse(client, character.Name .. "'s Profile: " .. Profile, Color.White)
			return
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
		
		if not AI_NPC.CharacterProfiles[tostring(character.Info.GetIdentifierUsingOriginalName())] then
			AI_NPC.CharacterProfiles[tostring(character.Info.GetIdentifierUsingOriginalName())] = {
				["Description"] = "",
				["Style"] = str
			}
		else
			AI_NPC.CharacterProfiles[tostring(character.Info.GetIdentifierUsingOriginalName())].Style = str
		end
		-- Write this profile into the profiles file to preserve it.
		File.Write(SaveData.SavedCharactersFile, json.serialize(AI_NPC.CharacterProfiles))
		Utils.SendResponse(client, character.Name .. " style has been set to: " .. str, Color.Red)
	end

	local function GiveRandomProfile(client, character)
		if not AI_NPC.Config.UseCharacterProfiles then
			Utils.SendResponse(client, "Character Profiles are not enabled.", Color.Red)
			Utils.SendResponse(client, "Use the  \"" .. AI_NPC.CmdPrefix .. "setconfig UseCharacterProfiles true\" command to enable them!", Color.Red)
			return
		end

		Profiles.AssignProfile(character, true)
		
		if AI_NPC.CharacterProfiles[tostring(character.Info.GetIdentifierUsingOriginalName())] then
			Utils.SendResponse(client, character.Name .. " profile has been set.", Color.White)
			Utils.SendResponse(client, "Description: " .. AI_NPC.CharacterProfiles[tostring(character.Info.GetIdentifierUsingOriginalName())].Description, Color.White)
			Utils.SendResponse(client, "Style: " .. AI_NPC.CharacterProfiles[tostring(character.Info.GetIdentifierUsingOriginalName())].Style, Color.White)
		else
			Utils.SendResponse(client, "Character profile not set.", Color.Red)
		end
	end

	local function ClearConversationHistory(client, character)
		local filename = string.format("%s/%s - %s/conversations.txt", SaveData.CurrentSaveDirectory, tostring(character.Info.GetIdentifierUsingOriginalName()), character.Info.OriginalName)
		if File.Exists(filename) then
			File.Delete(filename)
			Utils.SendResponse(client, character.Name .. "'s conversation history has been deleted.", Color.Red)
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

	function AI_NPC.Commands.setProfile(client, args)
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
	end
	
	function AI_NPC.Commands.giveRandomProfile(client, args)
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
	end
	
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
end