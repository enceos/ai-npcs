--[[
	Character Profiles
--]]

AI_NPC.Profiles = AI_NPC.Profiles or {}
AI_NPC.UniqueCharacterProfiles = {}
AI_NPC.CharacterProfiles = {}

-- Register NPCPersonalityTrait so that it can be read.
LuaUserData.RegisterType("Barotrauma.NPCPersonalityTrait")

local Globals = AI_NPC.Globals
local Utils = AI_NPC.Utils
local SaveData = AI_NPC.SaveData

-- Load the pre-generated NPC profiles.
local Profiles = json.parse(File.Read(AI_NPC.Data .. "/CharacterProfiles.json"))
local UniqueProfiles = json.parse(File.Read(AI_NPC.Data .. "/UniqueCharacterProfiles.json"))

local MAX_CHARACTER_ALIASES = 16
local MAX_CHARACTER_ALIAS_LENGTH = 64
local MAX_CHARACTER_ALIASES_LENGTH = 512
local ALIAS_SYNC_REQUEST_MESSAGE = "aiNpcCrewAliasSyncRequest"
local ALIAS_SYNC_MESSAGE = "aiNpcCrewAliasSync"
local MAX_ALIAS_SYNC_RECORDS = 64

local function CleanAlias(value)
	value = tostring(value or "")
	value = value:gsub("[%c]+", " ")
	value = value:gsub("%s+", " ")
	value = value:match("^%s*(.-)%s*$") or ""
	value = value:gsub("^!+", "")
	return value:match("^%s*(.-)%s*$") or ""
end

-- Returns a canonical comma-separated value followed by the individual
-- aliases. Accepting a table as well keeps older/manual JSON edits harmless.
function AI_NPC.Profiles.NormalizeAliases(value)
	local rawAliases = {}
	if type(value) == "table" then
		for _, alias in ipairs(value) do
			rawAliases[#rawAliases + 1] = alias
		end
	else
		for alias in (tostring(value or "") .. ","):gmatch("(.-),") do
			rawAliases[#rawAliases + 1] = alias
		end
	end

	local aliases = {}
	local seen = {}
	local totalLength = 0
	for _, rawAlias in ipairs(rawAliases) do
		if #aliases >= MAX_CHARACTER_ALIASES then break end

		local alias = CleanAlias(rawAlias)
		local key = string.lower(alias)
		if alias ~= ""
			and #alias <= MAX_CHARACTER_ALIAS_LENGTH
			and not seen[key]
		then
			local separatorLength = #aliases > 0 and 2 or 0
			local nextLength = totalLength + separatorLength + #alias
			if nextLength <= MAX_CHARACTER_ALIASES_LENGTH then
				seen[key] = true
				aliases[#aliases + 1] = alias
				totalLength = nextLength
			end
		end
	end

	return table.concat(aliases, ", "), aliases
end

local function GetCharacterEntityId(character)
	local ok, id = pcall(function()
		return tonumber(character and character.ID)
	end)
	if not ok or not id or id < 0 or id > 65535 then return nil end
	return math.floor(id)
end

-- Closest-bot alias protection: shared alias-cache helpers.
-- Multiplayer clients do not load SavedCharacters.json. Keep a deliberately
-- small, alias-only cache so local chat preprocessing can recognize configured
-- nicknames without receiving character descriptions or other profile data.
AI_NPC.Profiles.ClientAliasCache = {}
AI_NPC.Profiles.ClientAliasCacheReady = false

function AI_NPC.Profiles.ClearClientAliasCache()
	AI_NPC.Profiles.ClientAliasCache = {}
	AI_NPC.Profiles.ClientAliasCacheReady = false
end

function AI_NPC.Profiles.ReplaceClientAliasCache(records)
	local replacement = {}
	if type(records) == "table" then
		local count = math.min(#records, MAX_ALIAS_SYNC_RECORDS)
		for index = 1, count do
			local record = records[index]
			if type(record) == "table" then
				local id = tonumber(record.id or record.ID)
				if id and id >= 0 and id <= 65535 then
					id = math.floor(id)
					local _, aliases = AI_NPC.Profiles.NormalizeAliases(
						record.aliases or record.Aliases or "")
					if #aliases > 0 then replacement[id] = aliases end
				end
			end
		end
	end

	AI_NPC.Profiles.ClientAliasCache = replacement
	AI_NPC.Profiles.ClientAliasCacheReady = true
end

function AI_NPC.Profiles.GetCachedAliases(character)
	local id = GetCharacterEntityId(character)
	local cached = id and AI_NPC.Profiles.ClientAliasCache[id] or nil
	if not cached then return {} end

	local aliases = {}
	for index, alias in ipairs(cached) do aliases[index] = alias end
	return aliases
end

function AI_NPC.Profiles.IsAliasSyncReady()
	if not Game or Game.IsMultiplayer ~= true or not CLIENT then return true end
	return AI_NPC.Profiles.ClientAliasCacheReady == true
end

local function CleanPersonalityText(value)
	local text = tostring(value or "")
	text = text:gsub("[%c]+", " ")
	text = text:gsub("%s+", " ")
	text = text:match("^%s*(.-)%s*$") or ""
	return string.lower(text)
end

-- Profile matching uses stable trait identifiers, while this legacy alias keeps
-- older profile packs compatible with Barotrauma's "brokenenglish" identifier.
function AI_NPC.Profiles.NormalizePersonalityKey(value)
	local key = CleanPersonalityText(value)
	if key == "broken english" then return "brokenenglish" end
	return key
end

function AI_NPC.Profiles.GetPersonalityKey(character)
	local trait = character and character.Info and character.Info.PersonalityTrait or nil
	if not trait then return "" end

	local identifier = trait.Identifier and trait.Identifier.Value or nil
	local key = AI_NPC.Profiles.NormalizePersonalityKey(identifier)
	if key ~= "" then return key end

	local displayName = trait.DisplayName and trait.DisplayName.Value or nil
	return AI_NPC.Profiles.NormalizePersonalityKey(displayName)
end

function AI_NPC.Profiles.GetPersonalityDisplayName(character)
	local trait = character and character.Info and character.Info.PersonalityTrait or nil
	local displayName = trait and trait.DisplayName and trait.DisplayName.Value or nil
	local text = CleanPersonalityText(displayName)
	if text ~= "" then return text end

	local key = AI_NPC.Profiles.GetPersonalityKey(character)
	if key == "brokenenglish" then return "broken english" end
	return key
end

-- Gets a random selection of styles from the list, up to the limit.
local function GetRandomStyle(list, minimum, limit)
	if #list == 0 or limit == 0 then
		return ""
	end
	
	-- Make a shallow copy of the list to preserve the original list.
	local listCopy = Utils.ShallowCopyTable(list)

	-- Randomize the copy of the list.
	for i = #listCopy, 2, -1 do
		local j = math.random(1, i)
		listCopy[i], listCopy[j] = listCopy[j], listCopy[i]
	end

	-- Randomly decide the number of items to pick, between minimum and limit.
	local numItemsToPick = math.random(minimum, limit)

	-- Take up to numItemsToPick from the shuffled list.
	local selectedStrings = {}
	for i = 1, numItemsToPick do
		table.insert(selectedStrings, listCopy[i])
	end
	
	return table.concat(selectedStrings, ", ")
end

-- Gets a random profile.
-- If guaranteed is true, a profile will be returned if one is available.
function AI_NPC.Profiles.GetRandomProfile(personality, role, crew, guaranteed)
	personality = AI_NPC.Profiles.NormalizePersonalityKey(personality)
	local rand = math.random(1, 100)
	
		-- 15% chance to use "any" profiles.
	local UseAnyProfiles = guaranteed or (math.random(1, 100) <= 15)
	
	-- Get all of the profiles that match the role/personality.
	local matchingProfiles = {}
	for _, data in ipairs(Profiles) do
		local profilePersonality = AI_NPC.Profiles.NormalizePersonalityKey(data.Personality)
		if profilePersonality == personality and data.Role == role then
			table.insert(matchingProfiles, data)
		-- Add applicable "any" profiles.
		elseif UseAnyProfiles and (profilePersonality == personality or profilePersonality == "any") and (data.Role == role or data.Role == "any") then
			table.insert(matchingProfiles, data)
		end
	end
	
	-- Broken English needs a style to work properly.
	local minimum_styles = 0
	if personality == "brokenenglish" then
		minimum_styles = 1
	end
	
	-- If there is only one matching profile, lower the chance of getting it.
	if #matchingProfiles == 1 then
		if not guaranteed and crew and rand <= 70 then
			-- 70% chance to not get a profile.
			return "", ""
		elseif not guaranteed and not crew and rand <= 80 then
			-- 80% chance to not get a profile.
			return "", ""
		else		
			return matchingProfiles[1].Description, GetRandomStyle(matchingProfiles[1].Style, minimum_styles, 3)
		end
	-- If there are multiple matching profiles, increase the chance of getting one.
	elseif #matchingProfiles > 1 then
		if not guaranteed and crew and rand <= 40 then
			-- 40% chance to not get a profile.
			return "", ""
		elseif not guaranteed and not crew and rand <= 60 then
			-- 60% chance to not get a profile.
			return "", ""
		else
			local selected_profile = math.random(1, #matchingProfiles)
			return matchingProfiles[selected_profile].Description, GetRandomStyle(matchingProfiles[selected_profile].Style, minimum_styles, 3)
		end
	else
		-- No matching profile found.
		return "", ""
	end
end

-- Multiplayer client: request full alias snapshots and reset them each round.
-- Getting/assigning profiles remains server-authoritative in multiplayer. A
-- client only receives the alias-only snapshot used by local chat routing.
if CLIENT and Game.IsMultiplayer then
	Networking.Receive(ALIAS_SYNC_MESSAGE, function(message)
		local ok, records = pcall(function()
			local count = tonumber(message.ReadUInt16()) or 0
			if count > MAX_ALIAS_SYNC_RECORDS then
				error("crew alias snapshot exceeds the record limit")
			end

			local received = {}
			for index = 1, count do
				received[index] = {
					id = message.ReadUInt16(),
					aliases = message.ReadString()
				}
			end
			return received
		end)

		if ok then
			AI_NPC.Profiles.ReplaceClientAliasCache(records)
		else
			AI_NPC.Profiles.ClearClientAliasCache()
			print("[AI NPCs] Ignored invalid crew alias snapshot: " ..
				tostring(records))
		end
	end)

	function AI_NPC.Profiles.RequestAliasSnapshot()
		if not Game.IsMultiplayer then return false end
		local message = Networking.Start(ALIAS_SYNC_REQUEST_MESSAGE)
		Networking.Send(message)
		return true
	end

	local requestGeneration = 0
	local function CancelAliasRequestsAndClear()
		requestGeneration = requestGeneration + 1
		AI_NPC.Profiles.ClearClientAliasCache()
	end

	local function ScheduleAliasRequests()
		CancelAliasRequestsAndClear()
		local generation = requestGeneration
		for _, delay in ipairs({ 750, 2500, 5000 }) do
			Timer.Wait(function()
				if generation ~= requestGeneration
					or AI_NPC.Profiles.ClientAliasCacheReady
				then
					return
				end
				AI_NPC.Profiles.RequestAliasSnapshot()
			end, delay)
		end
	end

	Hook.Add("roundStart", "AI_NPC.RequestCrewAliasSnapshot", function()
		ScheduleAliasRequests()
	end)
	Hook.Add("roundEnd", "AI_NPC.ClearCrewAliasSnapshot", function()
		CancelAliasRequestsAndClear()
	end)

	ScheduleAliasRequests()
	return
end

function AI_NPC.Profiles.GetCharacterProfile(character)
	if not AI_NPC.Config.UseCharacterProfiles or not character.Info then return nil end

	local id = tostring(character.Info.GetIdentifierUsingOriginalName())
	if AI_NPC.CharacterProfiles and AI_NPC.CharacterProfiles[id] then
		return AI_NPC.CharacterProfiles[id]
	else
		return nil
	end
end

local function BoundPersonaText(value, maximumLength)
	local text = tostring(value or "")
	text = text:gsub("[%c]+", " ")
	text = text:gsub("%s+", " ")
	text = text:match("^%s*(.-)%s*$") or ""
	if #text > maximumLength then
		text = text:sub(1, maximumLength - 3) .. "..."
	end
	return text
end

-- Autonomous profile banter needs one immutable, present-tense cue rather than
-- the whole profile as an invitation to improvise a biography. Keep the full
-- description for normal characterization while exposing a much smaller anchor
-- for conversations that explicitly discuss the character.
local function BuildBanterCue(profile)
	local description = BoundPersonaText(profile and profile.Description or "", 700)
	if description == "" then return "" end
	local firstSentence = (description .. " "):match("^(.-[%.!?])%s") or description
	return BoundPersonaText(firstSentence, 220)
end

-- Returns a compact, plain-data persona record suitable for cross-character
-- prompts. The server may lazily assign the same optional profile used by
-- ordinary chat; multiplayer clients never create or receive private profiles.
function AI_NPC.Profiles.BuildPersonaSnapshot(character, assignIfMissing)
	if not character then return nil end

	local profile = AI_NPC.Profiles.GetCharacterProfile(character)
	if not profile and assignIfMissing == true and
		(not CLIENT or not Game.IsMultiplayer)
	then
		profile = AI_NPC.Profiles.AssignProfile(character, false)
	end

	local role = "crew member"
	local roleOk, parsedRole = pcall(function()
		local value = Utils.GetRole(character)
		return value
	end)
	if roleOk and parsedRole and tostring(parsedRole) ~= "" then
		role = tostring(parsedRole)
	end

	return {
		name = BoundPersonaText(character.Name, 96),
		id = character.Info and
			BoundPersonaText(character.Info.GetIdentifierUsingOriginalName(), 128) or "",
		role = BoundPersonaText(role, 96),
		personalityKey = AI_NPC.Profiles.GetPersonalityKey(character),
		personality = AI_NPC.Profiles.GetPersonalityDisplayName(character),
		description = BoundPersonaText(profile and profile.Description or "", 700),
		style = BoundPersonaText(profile and profile.Style or "", 240),
		banterCue = BuildBanterCue(profile)
	}
end

-- Returns the normal character-name forms plus explicitly configured aliases.
-- All consumers perform their own context-specific normalization/matching.
function AI_NPC.Profiles.GetAddressForms(character)
	local forms = {}
	local seen = {}

	local function Add(value, priority, kind)
		value = CleanAlias(value)
		local key = string.lower(value)
		if value == "" or seen[key] then return end
		seen[key] = true
		forms[#forms + 1] = {
			text = value,
			priority = priority,
			kind = kind
		}
	end

	local fullName = tostring(character and character.Name or "")
	Add(fullName, 20, "full_name")
	Add(fullName:match("^(%S+)"), 10, "short_name")
	Add(fullName:match("(%S+)$"), 10, "short_name")

	local profile = AI_NPC.Profiles.GetCharacterProfile(character)
	local _, aliases = AI_NPC.Profiles.NormalizeAliases(
		profile and profile.Aliases or "")
	for _, alias in ipairs(aliases) do
		Add(alias, 10, "alias")
	end

	return forms
end

-- Multiplayer server: build and distribute the complete live crew alias list.
-- Full snapshots make removed or cleared aliases disappear from client caches.
local function IsAliasSnapshotCharacter(character)
	return character
		and not character.Removed
		and character.IsHuman
		and character.IsBot
		and character.IsOnPlayerTeam
		and not character.IsDead
end

local function BuildAliasSnapshot()
	local records = {}
	if not Character or not Character.CharacterList then return records end

	for character in Character.CharacterList do
		if IsAliasSnapshotCharacter(character) then
			local id = GetCharacterEntityId(character)
			local profile = AI_NPC.Profiles.GetCharacterProfile(character)
			local aliases = AI_NPC.Profiles.NormalizeAliases(
				profile and profile.Aliases or "")
			if id and aliases ~= "" then
				records[#records + 1] = { id = id, aliases = aliases }
			end
		end
	end

	table.sort(records, function(left, right) return left.id < right.id end)
	while #records > MAX_ALIAS_SYNC_RECORDS do
		table.remove(records)
	end
	return records
end

function AI_NPC.Profiles.SendAliasSnapshot(client)
	if not SERVER or not Game.IsMultiplayer
		or not client or not client.Connection
	then
		return false
	end

	local records = BuildAliasSnapshot()
	local message = Networking.Start(ALIAS_SYNC_MESSAGE)
	message.WriteUInt16(#records)
	for _, record in ipairs(records) do
		message.WriteUInt16(record.id)
		message.WriteString(record.aliases)
	end
	Networking.Send(message, client.Connection)
	return true
end

function AI_NPC.Profiles.BroadcastAliasSnapshot()
	if not SERVER or not Game.IsMultiplayer then return end
	for client in Client.ClientList do
		AI_NPC.Profiles.SendAliasSnapshot(client)
	end
end

local aliasBroadcastGeneration = 0
function AI_NPC.Profiles.ScheduleAliasSnapshotBroadcast(delay)
	if not SERVER or not Game.IsMultiplayer then return end
	aliasBroadcastGeneration = aliasBroadcastGeneration + 1
	local generation = aliasBroadcastGeneration
	Timer.Wait(function()
		if generation ~= aliasBroadcastGeneration then return end
		AI_NPC.Profiles.BroadcastAliasSnapshot()
	end, tonumber(delay) or 250)
end

if SERVER and Game.IsMultiplayer then
	local lastRequestAt = {}
	Networking.Receive(ALIAS_SYNC_REQUEST_MESSAGE, function(_, client)
		if not client or not client.Connection then return end

		local timeOk, now = pcall(function() return Timer.GetTime() end)
		if timeOk and type(now) == "number" then
			local previous = lastRequestAt[client.Connection]
			if previous and now - previous < 1 then return end
			lastRequestAt[client.Connection] = now
		end

		AI_NPC.Profiles.SendAliasSnapshot(client)
	end)

	Hook.Add("character.created", "AI_NPC.RefreshCrewAliasSnapshot", function(character)
		if character and character.IsHuman then
			AI_NPC.Profiles.ScheduleAliasSnapshotBroadcast(500)
		end
	end)
	Hook.Add("roundStart", "AI_NPC.BroadcastCrewAliasSnapshot", function()
		AI_NPC.Profiles.ScheduleAliasSnapshotBroadcast(1000)
	end)
end

-- Gets the information required to select a profile from a character, calls GetRandomProfile() to get the profile, and then
-- writes it to the SavedCharactersFile.
function AI_NPC.Profiles.AssignProfile(character, guaranteed)
	if not AI_NPC.Config.UseCharacterProfiles or not character.Info then return nil end

	-- If this character has a unique profile, write it as-is into the saved profiles file.
	if UniqueProfiles and UniqueProfiles[character.Name] then
		local unique = UniqueProfiles[character.Name]

		local description = unique.Description or ""
		local style = table.concat(unique.Style, ", ") or ""

		return AI_NPC.Profiles.SetProfile(character, description, style)
	end

	if not character.Info.PersonalityTrait then
		return AI_NPC.Profiles.SetProfile(character)
	end
	
	local role, use_skill = Utils.GetRole(character)
	local personality = AI_NPC.Profiles.GetPersonalityKey(character)
	if personality == "" then return AI_NPC.Profiles.SetProfile(character) end
	local description, style = AI_NPC.Profiles.GetRandomProfile(personality, role, character.IsOnPlayerTeam, guaranteed)

	return AI_NPC.Profiles.SetProfile(character, description, style)
end

function AI_NPC.Profiles.SetProfile(character, description, style, voice, voice_speed, voice_instructions, aliases)
	if not AI_NPC.Config.UseCharacterProfiles or not character.Info then return nil end

	local id = tostring(character.Info.GetIdentifierUsingOriginalName())
	local existingProfile = AI_NPC.CharacterProfiles[id]
	local previousAliases = AI_NPC.Profiles.NormalizeAliases(
		existingProfile and existingProfile.Aliases or "")
	if aliases == nil and existingProfile then
		aliases = existingProfile.Aliases
	end
	aliases = AI_NPC.Profiles.NormalizeAliases(aliases)

	AI_NPC.CharacterProfiles[id] =
	{
		["Description"] = description or "",
		["Style"] = style or "",
		["Voice"] = voice or "",
		["VoiceSpeed"] = voice_speed or 1.0,
		["VoiceInstructions"] = voice_instructions or "",
		["Aliases"] = aliases,
	}

	-- Write this profile into the SavedCharactersFile to preserve it.
	File.Write(SaveData.SavedCharactersFile, json.serialize(AI_NPC.CharacterProfiles))
	-- Alias edits refresh client caches; other profile edits need no broadcast.
	if aliases ~= previousAliases then
		AI_NPC.Profiles.ScheduleAliasSnapshotBroadcast(100)
	end
	return AI_NPC.CharacterProfiles[id]
end
