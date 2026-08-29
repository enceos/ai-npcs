--[[
    SaveData - Sets up save directories and handles loading data.
--]]

AI_NPC.SaveData = AI_NPC.SaveData or {}

-- Lets this run if on the server-side, if it's multiplayer, doesn't let it run on the client, and if it's singleplayer, lets it run on the client.
if CLIENT and Game.IsMultiplayer then return end

local Utils = AI_NPC.Utils
local Missions = AI_NPC.Missions
local Memories = AI_NPC.Memories
local Profiles = AI_NPC.Profiles
local Conversations = AI_NPC.Conversations

AI_NPC.SaveData.CurrentSaveDirectory = ""
AI_NPC.SaveData.SavedCharactersFile = ""

-- Load data and create folders in case Lua was reloaded mid-session.
if Game.GameSession then
	if Game.GameSession.Campaign ~= nil then
		Utils.PrintDebugInfo("Reloaded campaign mid-session: " .. Game.GameSession.GameMode.Map.Seed)
		AI_NPC.SaveData.CurrentSaveDirectory = AI_NPC.SavePath .. "/" .. Game.GameSession.GameMode.Map.Seed
	else
		Utils.PrintDebugInfo("Reloaded other multiplayer match mid-session: " .. Game.GameSession.GameMode.ToString() .. ", " .. Game.GameSession.Level.Seed)
		AI_NPC.SaveData.CurrentSaveDirectory = AI_NPC.SavePath .. "/" .. Game.GameSession.Level.Seed
	end
	
	AI_NPC.SaveData.SavedCharactersFile = AI_NPC.SaveData.CurrentSaveDirectory .. "/SavedCharacters.json"
	if File.DirectoryExists(AI_NPC.SaveData.CurrentSaveDirectory) then
		-- If there is an existing profiles file, load it.
		if AI_NPC.Config.UseCharacterProfiles and File.Exists(AI_NPC.SaveData.SavedCharactersFile) then
			AI_NPC.CharacterProfiles = json.parse(File.Read(AI_NPC.SaveData.SavedCharactersFile))
		end
	else
		File.CreateDirectory(AI_NPC.SaveData.CurrentSaveDirectory)
	end

	-- Ensure AI controllers are re-enabled incase an NPC was doing something before Lua was reloaded.
	for _, character in pairs(Character.CharacterList) do
		if character.IsHuman and character.IsBot and Profiles.GetCharacterProfile(character) then
			local aicontroller = character.AIController
			aicontroller.Enabled = true
		end
	end
	
	Missions.LoadMissions(AI_NPC.SaveData.CurrentSaveDirectory .. "/Missions.txt", true)
end

-- Loading data if it's campaign and previous data exists.
-- Creating folders at the start if previous data does not exist.
Hook.Add("roundStart", "AI_NPC.LoadNPCData", function()

	if Game.GameSession.Campaign ~= nil then
		Utils.PrintDebugInfo("Loaded campaign: " .. Game.GameSession.GameMode.Map.Seed)
		AI_NPC.SaveData.CurrentSaveDirectory = AI_NPC.SavePath .. "/" .. Game.GameSession.GameMode.Map.Seed
	else
		Utils.PrintDebugInfo("Loaded other multiplayer match: " ..Game.GameSession.GameMode.ToString() .. ", " .. Game.GameSession.Level.Seed)
		AI_NPC.SaveData.CurrentSaveDirectory = AI_NPC.SavePath .. "/" .. Game.GameSession.Level.Seed
	end
	
	AI_NPC.SaveData.SavedCharactersFile = AI_NPC.SaveData.CurrentSaveDirectory .. "/SavedCharacters.json"
	
	if File.DirectoryExists(AI_NPC.SaveData.CurrentSaveDirectory) then
		-- If there is an existing profiles file, load it.
		if AI_NPC.Config.UseCharacterProfiles and File.Exists(AI_NPC.SaveData.SavedCharactersFile) then
			AI_NPC.CharacterProfiles = json.parse(File.Read(AI_NPC.SaveData.SavedCharactersFile))
		end
	else
		File.CreateDirectory(AI_NPC.SaveData.CurrentSaveDirectory)
	end	
	
	Missions.LoadMissions(AI_NPC.SaveData.CurrentSaveDirectory .. "/Missions.txt", false)

	local current_level = Game.GameSession and Game.GameSession.Campaign and Game.GameSession.Campaign.TotalPassedLevels or 0
	if Game.GameSession.Campaign ~= nil then
		for _, entity in pairs(Character.CharacterList) do
			if entity.IsHuman and entity.IsBot then
				-- Purge conversation lines for this level from all characters.
				Conversations.RemoveConversationLinesForLevel(entity, current_level)
			end

			if AI_NPC.Config.EnableNPCMemories and entity.IsHuman and entity.IsBot and entity.IsOnPlayerTeam  then
				-- Purge conversation lines for this level from all crew characters.
				Memories.RemoveMemories(entity, current_level)
			end
		end
	end
end)

-- Cleaning up on round end.
-- This function only runs server-side.
Hook.Add("roundEnd", "AI_NPC.DeleteNPCData", function()
	
	--if CLIENT or Game.GameSession.GameMode == "multiplayercampaign" then
	if Game.GameSession.Campaign ~= nil then
		Utils.PrintDebugInfo("Ended campaign: " .. Game.GameSession.GameMode.Map.Seed)
		
		-- Delete missions file.
		if File.DirectoryExists(AI_NPC.SaveData.CurrentSaveDirectory) and File.Exists(Missions.MissionsFile) then
			File.Delete(Missions.MissionsFile)
		end
	else
		-- If was a temporary game mode, delete entire directory.
		Utils.PrintDebugInfo("Ended other multiplayer match: " .. Game.GameSession.GameMode.ToString() .. ", " .. Game.GameSession.Level.Seed)
		local memoryCleanupOwnsDirectory = Memories and Memories.ScheduleTemporarySessionCleanup and
			Memories.ScheduleTemporarySessionCleanup(AI_NPC.SaveData.CurrentSaveDirectory) == true
		if not memoryCleanupOwnsDirectory and File.DirectoryExists(AI_NPC.SaveData.CurrentSaveDirectory) then
			File.DeleteDirectory(AI_NPC.SaveData.CurrentSaveDirectory)
		end
	end
end)

function AI_NPC.SaveData.GetCharacterSaveDirectory(character)
	if character.Info then
		return string.format("%s/%s - %s", AI_NPC.SaveData.CurrentSaveDirectory, tostring(character.Info.GetIdentifierUsingOriginalName()), character.Info.OriginalName)
	else
		return nil
	end
end
