--[[
	Missions
--]]

AI_NPC.Missions = AI_NPC.Missions or {}

-- Lets this run if on the server-side, if it's multiplayer, doesn't let it run on the client, and if it's singleplayer, lets it run on the client.
if CLIENT and Game.IsMultiplayer then return end

local Utils = AI_NPC.Utils
local Missions = AI_NPC.Missions

Missions.MissionsFile = ""
Missions.CurrentMissions = ""

-- Delete or replace problematic parts of mission descriptions.
local function FixMissionText(input)
	-- Define a regular expression pattern to match text between ‖
	local pattern = "‖(.-)‖"

	-- Replace the matched text with an empty string
	local result = string.gsub(input, pattern, "")

	-- Escape double quotes.
	result = Utils.EscapeQuotes(result)
	
	-- Also replace percent symbols.
	result = result:gsub("%%", " percent")

	return result
end

-- Reads a localized mission name or description and sanitizes it for prompt use.
local function ReadMissionText(localizedText)
	if localizedText == nil then return "" end
	local text = ""
	local ok = pcall(function() text = tostring(localizedText.Value or "") end)
	if not ok or text == "" then text = tostring(localizedText) end
	return FixMissionText(text)
end

-- Returns every mission in the current round with its live status.
-- Ongoing missions keep their objective text; completed and failed missions use concise names as past context.
local function BuildMissionEntries()
	local entries = {}
	if not (Game.GameSession and Game.GameSession.Missions) then return entries end

	for mission in Game.GameSession.Missions do
		local status = mission.Completed and "COMPLETED" or mission.Failed and "FAILED" or "ONGOING"
		local name = ReadMissionText(mission.Name)
		local description = ReadMissionText(mission.Description)
		local text = status == "ONGOING" and description or name
		if text == "" then text = status == "ONGOING" and name or description end
		if text ~= "" then
			table.insert(entries, string.format("- [%s] '%s'", status, text))
		end
	end

	return entries
end

-- Rebuilds the mission block for each prompt so status changes are visible without a round or Lua reload.
function Missions.BuildPromptText()
	local entries = BuildMissionEntries()
	Missions.CurrentMissions = table.concat(entries, "\n")
	if #entries == 0 then return "Your crew is just passing through." end

	return "Your crew's missions are:\n" .. Missions.CurrentMissions ..
		"\nMission statuses are authoritative. Ongoing missions are current work. " ..
		"Completed and failed missions are past outcomes; do not plan, suggest, or speak as though they still need action. " ..
		"Mention past missions only when the conversation concerns past missions or accomplishments."
end

-- Retains the existing lifecycle entry point while replacing the obsolete cached LLM summary.
function Missions.LoadMissions(filename, _)
	Missions.MissionsFile = filename
	Missions.BuildPromptText()

	-- Remove summaries written by older versions; prompt text now comes from live mission state.
	if filename ~= "" and File.Exists(filename) then File.Delete(filename) end
end
