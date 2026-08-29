AI_NPC.Bestiary = AI_NPC.Bestiary or {}

local reportedFailures = {}
local BestiaryService = nil

local function DebugEnabled()
	return AI_NPC.Config and AI_NPC.Config.DebugBestiary == true
end

local function DebugStep(message)
	if DebugEnabled() then print("[AI_NPC Bestiary/STEP] " .. tostring(message)) end
end

local function DebugFailure(message)
	if DebugEnabled() then print("[AI_NPC Bestiary/FAIL] " .. tostring(message)) end
end

local function ReportFailureOnce(key, message)
	key = tostring(key or message)
	if reportedFailures[key] then return end
	reportedFailures[key] = true
	print("[AI_NPC Bestiary/FAIL] " .. tostring(message))
end

local function RefreshDebugLogging()
	if BestiaryService then pcall(function() BestiaryService.SetDebugLoggingEnabled(DebugEnabled()) end) end
end

local function ReadJsonFile(path)
	local ok, value = pcall(function() return json.parse(File.Read(path)) end)
	if not ok then
		ReportFailureOnce("catalog-load:" .. tostring(path),
			"could not load catalog " .. tostring(path) .. ": " .. tostring(value))
		return {}
	end
	if type(value) ~= "table" then
		ReportFailureOnce("catalog-type:" .. tostring(path), "catalog " .. tostring(path) ..
			" parsed as " .. type(value) .. " instead of a table")
		return {}
	end
	return value
end

local curatedEntries = ReadJsonFile(AI_NPC.Data .. "/Bestiary.json")
local generatedEntries = ReadJsonFile(AI_NPC.SavePath .. "/BestiaryModded.json")
local entries = {}
local lookup = {}
local mentionLookup = {}
local aliases = {}
local morphologicalAliases = {}
local TestVisionCapability = nil
local AliasUtility = nil
local CatalogIndex = nil

if LuaUserData then
	pcall(function()
		LuaUserData.RegisterType("AI_NPCs.Shared.Bestiary.BestiaryAliasUtility")
		AliasUtility = LuaUserData.CreateStatic("AI_NPCs.Shared.Bestiary.BestiaryAliasUtility", true)
	end)
end

local function TextValue(value)
	if value == nil then return "" end
	local valueOk, inner = pcall(function() return value.Value end)
	if valueOk and inner ~= nil then return tostring(inner) end
	return tostring(value)
end

local function Normalize(value)
	local text = TextValue(value)
	if AliasUtility then
		local ok, normalized = pcall(function() return AliasUtility.NormalizeForLookup(text) end)
		if ok and normalized ~= nil then return tostring(normalized) end
	end
	local normalized = string.lower(text)
	normalized = normalized:gsub("[_%p%c]+", " "):gsub("%s+", " ")
	return normalized:match("^%s*(.-)%s*$") or ""
end

local function CanonicalKey(value)
	if CatalogIndex then
		local ok, key = pcall(function() return CatalogIndex.NormalizeKey(TextValue(value)) end)
		if ok and key ~= nil then return tostring(key) end
	end
	return Normalize(value):gsub("%s+", "_")
end

local function UsesUnsegmentedScript(value)
	if not AliasUtility then return false end
	local ok, result = pcall(function() return AliasUtility.UsesUnsegmentedScript(value) end)
	return ok and result == true
end

local function GetMorphologicalStems(value)
	if not AliasUtility then return {} end
	local aliasOk, enabled = pcall(function() return AliasUtility.IsMorphologicalAlias(value) end)
	if not aliasOk or enabled ~= true then return {} end

	local result = {}
	local seen = {}
	for token in Normalize(value):gmatch("%S+") do
		local stemOk, stem = pcall(function() return AliasUtility.GetMorphologicalStem(token) end)
		stem = stemOk and tostring(stem or "") or ""
		if stem ~= "" and not seen[stem] then
			seen[stem] = true
			table.insert(result, stem)
		end
	end
	return result
end

local function SortedDataKeys(source)
	local result = {}
	for key, entry in pairs(source or {}) do
		if type(entry) == "table" then table.insert(result, key) end
	end
	table.sort(result)
	return result
end

local function AddLookupAlias(text, entry)
	local normalized = Normalize(text)
	if normalized == "" then return end
	if lookup[normalized] == nil then lookup[normalized] = entry end

	local bucket = mentionLookup[normalized]
	if bucket == nil then
		bucket = { entries = {}, species = {} }
		mentionLookup[normalized] = bucket
	end
	local species = Normalize(entry.SpeciesIdentifier)
	if species == "" then species = Normalize(entry.BaseSpeciesIdentifier) end
	if species == "" then species = Normalize(entry.Name) end
	if species == "" then species = tostring(entry) end
	if bucket.species[species] then return end
	bucket.species[species] = true
	table.insert(bucket.entries, entry)
end

local function RebuildCatalog()
	entries = {}
	lookup = {}
	mentionLookup = {}
	aliases = {}
	morphologicalAliases = {}
	local records = {}
	local cardOverrides = {}
	if CatalogIndex then
		local overrideOk, overrideJson = pcall(function() return tostring(CatalogIndex.GetOverridesJson() or "{}") end)
		if overrideOk then
			local parseOk, parsed = pcall(json.parse, overrideJson)
			if parseOk and type(parsed) == "table" then cardOverrides = parsed end
		end
	end

	local function ApplyCardOverride(key, entry)
		local speciesKey = CanonicalKey(entry.SpeciesIdentifier)
		if speciesKey == "" then speciesKey = CanonicalKey(key) end
		local override = cardOverrides[speciesKey]
		if type(override) ~= "table" then return entry end
		if override.Hidden == true then return nil end

		local copy = {}
		for field, value in pairs(entry) do copy[field] = value end
		if override.HasDescription == true or override.Description ~= nil then
			copy.Description = tostring(override.Description or "")
		end
		if override.HasTargeting == true or override.Targeting ~= nil then
			local summary = {}
			if type(entry.Summary) == "table" then
				for field, value in pairs(entry.Summary) do summary[field] = value end
			end
			summary.Targeting = tostring(override.Targeting)
			copy.Summary = summary
		end
		return copy
	end

	local function AddSource(source, generated)
		for _, key in ipairs(SortedDataKeys(source)) do
			local entry = ApplyCardOverride(key, source[key])
			if entry then
				if generated and entry.ManualDescriptionRequested == true and entries[key] ~= nil then
					local merged = {}
					for field, value in pairs(entries[key]) do merged[field] = value end
					if entry.Description ~= nil then merged.Description = entry.Description end
					if type(entry.Summary) == "table" and entry.Summary.Targeting ~= nil then
						local summary = {}
						if type(merged.Summary) == "table" then
							for field, value in pairs(merged.Summary) do summary[field] = value end
						end
						summary.Targeting = entry.Summary.Targeting
						merged.Summary = summary
					end
					entries[key] = merged
					for _, record in ipairs(records) do
						if record.key == key then
							record.entry = merged
							break
						end
					end
				else
					if entries[key] == nil then entries[key] = entry end
					table.insert(records, { key = key, entry = entry, generated = generated })
				end
			end
		end
	end

	AddSource(curatedEntries, false)
	AddSource(generatedEntries, true)

	for _, record in ipairs(records) do
		local entry = record.entry
		AddLookupAlias(record.key, entry)
		AddLookupAlias(entry.SpeciesIdentifier, entry)
		AddLookupAlias(entry.BaseSpeciesIdentifier, entry)
		if type(entry.Aliases) == "table" then
			for _, alias in ipairs(entry.Aliases) do AddLookupAlias(alias, entry) end
		end
		AddLookupAlias(entry.Name, entry)
	end

	local morphologyLookup = {}
	for alias, bucket in pairs(mentionLookup) do
		table.insert(aliases, {
			text = alias,
			entries = bucket.entries,
			substring = UsesUnsegmentedScript(alias)
		})
		for _, stem in ipairs(GetMorphologicalStems(alias)) do
			local morphology = morphologyLookup[stem]
			if morphology == nil then
				morphology = { entries = {}, seen = {} }
				morphologyLookup[stem] = morphology
			end
			for _, entry in ipairs(bucket.entries) do
				if not morphology.seen[entry] then
					morphology.seen[entry] = true
					table.insert(morphology.entries, entry)
				end
			end
		end
	end
	table.sort(aliases, function(a, b)
		if #a.text ~= #b.text then return #a.text > #b.text end
		return a.text < b.text
	end)
	for stem, bucket in pairs(morphologyLookup) do
		table.insert(morphologicalAliases, { stem = stem, entries = bucket.entries })
	end
	table.sort(morphologicalAliases, function(a, b)
		if #a.stem ~= #b.stem then return #a.stem > #b.stem end
		return a.stem < b.stem
	end)

	entries.ResolveSpecies = AI_NPC.Bestiary.ResolveSpecies
	entries.ResolveCharacter = AI_NPC.Bestiary.ResolveCharacter
	entries.FindMentioned = AI_NPC.Bestiary.FindMentioned
	entries.FindExactMentioned = AI_NPC.Bestiary.FindExactMentioned
	entries.FormatContext = AI_NPC.Bestiary.FormatContext
	entries.BuildDialoguePacket = AI_NPC.Bestiary.BuildDialoguePacket
	entries.CanonicalEntryId = AI_NPC.Bestiary.CanonicalEntryId
	entries.GetDialogueSizeClass = AI_NPC.Bestiary.GetDialogueSizeClass
	entries.CanCompareForDialogue = AI_NPC.Bestiary.CanCompareForDialogue
	entries.BuildContext = AI_NPC.Bestiary.BuildContext
	entries.GetDiscoveredEntries = AI_NPC.Bestiary.GetDiscoveredEntries
	entries.GetDiscoveredSpeciesKeys = AI_NPC.Bestiary.GetDiscoveredSpeciesKeys
	entries.RefreshDebugLogging = AI_NPC.Bestiary.RefreshDebugLogging
	if TestVisionCapability then entries.TestVisionCapability = TestVisionCapability end
	AI_NPC.Bestiary = entries
end

local function ResolveSpecies(speciesName, baseSpeciesName)
	return lookup[Normalize(speciesName)] or lookup[Normalize(baseSpeciesName)]
end

local function ResolveCharacter(character)
	if not character then return nil end
	local speciesName = TextValue(character.SpeciesName)
	local baseSpeciesName = ""
	pcall(function() baseSpeciesName = TextValue(character.GetBaseCharacterSpeciesName()) end)
	return ResolveSpecies(speciesName, baseSpeciesName)
end

local function FindMentioned(text, limit)
	local normalized = Normalize(text)
	if normalized == "" then return {} end
	local padded = " " .. normalized .. " "
	local matches = {}
	for _, alias in ipairs(aliases) do
		local position
		if alias.substring then
			position = normalized:find(alias.text, 1, true)
		else
			position = padded:find(" " .. alias.text .. " ", 1, true)
			if position then position = position - 1 end
		end
		if position then
			table.insert(matches, {
				position = position,
				length = #alias.text,
				entries = alias.entries,
				fuzzy = false
			})
		end
	end
	local promptTokens = {}
	local searchFrom = 1
	for token in normalized:gmatch("%S+") do
		local position = normalized:find(token, searchFrom, true)
		if position then
			table.insert(promptTokens, { text = token, position = position })
			searchFrom = position + #token
		end
	end
	for _, alias in ipairs(morphologicalAliases) do
		for _, token in ipairs(promptTokens) do
			if #token.text >= #alias.stem and token.text:sub(1, #alias.stem) == alias.stem then
				table.insert(matches, {
					position = token.position,
					length = #alias.stem,
					entries = alias.entries,
					fuzzy = true
				})
			end
		end
	end
	table.sort(matches, function(a, b)
		if a.position ~= b.position then return a.position < b.position end
		if a.fuzzy ~= b.fuzzy then return not a.fuzzy end
		return a.length > b.length
	end)

	local selected = {}
	local seen = {}
	local mentionCount = 0
	local index = 1
	while index <= #matches and mentionCount < limit do
		local position = matches[index].position
		local groupEnd = index
		local hasExact = false
		while groupEnd <= #matches and matches[groupEnd].position == position do
			if not matches[groupEnd].fuzzy then hasExact = true end
			groupEnd = groupEnd + 1
		end

		local exactAdded = false
		for matchIndex = index, groupEnd - 1 do
			local match = matches[matchIndex]
			local include = match.fuzzy or (hasExact and not exactAdded)
			if include then
				for _, entry in ipairs(match.entries) do
					if not seen[entry] then
						seen[entry] = true
						table.insert(selected, entry)
					end
				end
			end
			if not match.fuzzy then exactAdded = true end
		end
		mentionCount = mentionCount + 1
		index = groupEnd
	end
	return selected
end

-- Dialogue validation needs exact catalog mentions only. The general matcher
-- also includes conservative morphological stems for user chat, which are too
-- broad for rejecting an autonomous line after generation.
local function FindExactMentioned(text, limit)
	local normalized = Normalize(text)
	if normalized == "" then return {} end
	local maximum = math.max(1, math.floor(tonumber(limit) or 16))
	local padded = " " .. normalized .. " "
	local matches = {}
	for _, alias in ipairs(aliases) do
		local position
		if alias.substring then
			position = normalized:find(alias.text, 1, true)
		else
			position = padded:find(" " .. alias.text .. " ", 1, true)
			if position then position = position - 1 end
		end
		if position then
			matches[#matches + 1] = {
				position = position,
				length = #alias.text,
				entries = alias.entries
			}
		end
	end
	table.sort(matches, function(left, right)
		if left.position ~= right.position then return left.position < right.position end
		return left.length > right.length
	end)

	local selected, seen = {}, {}
	for _, match in ipairs(matches) do
		for _, entry in ipairs(match.entries) do
			if not seen[entry] then
				seen[entry] = true
				selected[#selected + 1] = entry
				if #selected >= maximum then return selected end
			end
		end
	end
	return selected
end

local function FormatContext(selected)
	if not selected or #selected == 0 then return "" end
	local lines = {
		"[BESTIARY KNOWLEDGE] These are general species facts, not evidence that a creature is currently present."
	}
	for _, entry in ipairs(selected) do
		local line = "- " .. TextValue(entry.Name)
		local species = TextValue(entry.SpeciesIdentifier)
		if species ~= "" and Normalize(species) ~= Normalize(entry.Name) then
			line = line .. " | type: " .. species
		end
		if TextValue(entry.Size) ~= "" then line = line .. " | size: " .. TextValue(entry.Size) end
		if TextValue(entry.Description) ~= "" then line = line .. " | description: " .. TextValue(entry.Description) end
		local summary = type(entry.Summary) == "table" and entry.Summary or nil
		local descriptor = type(entry.Descriptor) == "table" and entry.Descriptor or nil
		local biology = summary and TextValue(summary.Biology) or ""
		local movement = summary and TextValue(summary.Movement) or ""
		local behavior = summary and TextValue(summary.Behavior) or ""
		local threats = summary and TextValue(summary.Threats) or ""
		local habitat = summary and TextValue(summary.Habitat) or ""
		local loot = summary and TextValue(summary.Loot) or ""
		local targeting = summary and TextValue(summary.Targeting) or ""
		if biology == "" and descriptor then biology = TextValue(descriptor.BiologySummary) end
		if movement == "" and descriptor then movement = TextValue(descriptor.MovementSummary) end
		if behavior == "" and descriptor then behavior = TextValue(descriptor.BehaviorSummary) end
		if threats == "" and descriptor then threats = TextValue(descriptor.ThreatSummary) end
		if habitat == "" and descriptor then habitat = TextValue(descriptor.SpawnSummary) end
		if loot == "" then loot = TextValue(entry.Loot) end
		if biology ~= "" then line = line .. " | biology: " .. biology end
		if movement ~= "" then line = line .. " | movement: " .. movement end
		if behavior ~= "" then line = line .. " | behavior: " .. behavior end
		if threats ~= "" then line = line .. " | threats: " .. threats end
		if habitat ~= "" then line = line .. " | habitat: " .. habitat:gsub("%.$", "") end
		if loot ~= "" then line = line .. " | known salvage: " .. loot end
		if AI_NPC.Config.EnableBestiaryTargetingAdvice ~= false and
			not (summary and summary.IsPet == true) and
			targeting ~= "" then
			line = line .. " | aiming advice: " .. targeting
		end
		table.insert(lines, line .. ".")
	end
	table.insert(lines, "[BESTIARY RULES] Entries sharing a name but listing different types are distinct known variants. Use relevant details naturally. Do not recite entries or invent abilities, weaknesses, encounters, or loot.")
	return "\n\n" .. table.concat(lines, "\n")
end

local function CompactDialogueFact(value, maximum)
	local text = TextValue(value):gsub("%s+", " "):match("^%s*(.-)%s*$") or ""
	maximum = math.max(40, math.floor(tonumber(maximum) or 220))
	if #text <= maximum then return text end
	local clipped = text:sub(1, maximum):match("^(.*)%s+%S*$") or text:sub(1, maximum)
	return clipped:gsub("[%s,;:]+$", "") .. "..."
end

local function CanonicalEntryId(entry)
	if type(entry) ~= "table" then return "" end
	local identifier = TextValue(entry.SpeciesIdentifier)
	if identifier == "" then identifier = TextValue(entry.Name) end
	return CanonicalKey(identifier)
end

local function GetDialogueSizeClass(entry)
	if type(entry) ~= "table" then return "" end
	return Normalize(entry.Size):gsub("%s+", "_")
end

local function CanCompareForDialogue(first, second)
	local firstClass = GetDialogueSizeClass(first)
	local secondClass = GetDialogueSizeClass(second)
	return firstClass ~= "" and firstClass == secondClass, firstClass, secondClass
end

local function DialogueFactMap(entry)
	local summary = type(entry.Summary) == "table" and entry.Summary or nil
	local descriptor = type(entry.Descriptor) == "table" and entry.Descriptor or nil
	local function Value(summaryKey, descriptorKey, fallback)
		local value = summary and TextValue(summary[summaryKey]) or ""
		if value == "" and descriptor and descriptorKey then
			value = TextValue(descriptor[descriptorKey])
		end
		if value == "" and fallback then value = TextValue(fallback) end
		return CompactDialogueFact(value, 220)
	end
	return {
		behavior = Value("Behavior", "BehaviorSummary"),
		movement = Value("Movement", "MovementSummary"),
		threat = Value("Threats", "ThreatSummary"),
		targeting = AI_NPC.Config.EnableBestiaryTargetingAdvice ~= false and
			Value("Targeting", nil) or "",
		biology = Value("Biology", "BiologySummary", entry.Description)
	}
end

local DIALOGUE_FACT_LABELS = {
	behavior = "Behavior",
	movement = "Movement",
	threat = "Main threat",
	targeting = "Practical response",
	biology = "Recognizable trait"
}

local function AddDialogueNumberSet(text, numberSet)
	for digits in tostring(text or ""):gmatch("%d+") do
		local number = tonumber(digits)
		if number then numberSet[math.floor(number)] = true end
	end
end

-- Builds the deliberately narrow fact packet used only by autonomous creature
-- banter. General chat keeps FormatContext's full encyclopedia-style cards.
local function BuildDialoguePacket(selected, mode, requestedFocus)
	if type(selected) ~= "table" or #selected == 0 then return nil end
	mode = tostring(mode or "single"):lower() == "comparison" and "comparison" or "single"
	if #selected < 2 then mode = "single" end
	local sharedSizeClass = ""
	if mode == "comparison" then
		local comparable, firstClass = CanCompareForDialogue(selected[1], selected[2])
		if comparable then
			sharedSizeClass = firstClass
		else
			-- A malformed or stale caller must never compare creatures across size classes.
			mode = "single"
		end
	end
	local count = mode == "comparison" and math.min(2, #selected) or 1
	local packet = {
		mode = mode,
		sizeClass = mode == "comparison" and sharedSizeClass or GetDialogueSizeClass(selected[1]),
		entries = {},
		activeIds = {},
		activeIdSet = {},
		activeNames = {},
		activeSizeClasses = {},
		allowedNumbers = {},
		allowedNumberSet = {}
	}
	local factMaps = {}
	for index = 1, count do
		local entry = selected[index]
		local speciesId = TextValue(entry.SpeciesIdentifier)
		if speciesId == "" then speciesId = TextValue(entry.Name) end
		local key = CanonicalEntryId(entry)
		local name = CompactDialogueFact(entry.Name, 96)
		if name == "" then name = speciesId end
		factMaps[index] = DialogueFactMap(entry)
		local sizeClass = GetDialogueSizeClass(entry)
		packet.entries[index] = {
			id = speciesId,
			key = key,
			name = name,
			sizeClass = sizeClass,
			facts = {}
		}
		packet.activeIds[index] = speciesId
		packet.activeIdSet[key] = true
		packet.activeNames[index] = name
		packet.activeSizeClasses[index] = sizeClass
	end
	packet.primaryId = packet.entries[1].id
	packet.primaryKey = packet.entries[1].key
	packet.primaryName = packet.entries[1].name

	local focus = tostring(requestedFocus or ""):lower()
	if mode == "comparison" then
		local priorities = { focus, "threat", "movement", "behavior", "targeting", "biology" }
		focus = ""
		for _, candidate in ipairs(priorities) do
			if candidate ~= "" and DIALOGUE_FACT_LABELS[candidate] and
				factMaps[1][candidate] ~= "" and factMaps[2][candidate] ~= ""
			then
				focus = candidate
				break
			end
		end
		if focus == "" then focus = "threat" end
		packet.comparisonFocus = focus
	end

	local lines = {
		"[CREATURE DIALOGUE FACTS — QUOTED GENERAL RECORD]",
		"Mode: " .. mode .. ". Primary subject: " .. packet.primaryName .. "."
	}
	if mode == "comparison" then
		lines[#lines + 1] = "Comparison eligibility: both creatures share the " .. sharedSizeClass .. " size class."
	end
	local singlePriorities = { "behavior", "movement", "threat", "targeting", "biology" }
	local comparisonSecondary = { "targeting", "threat", "behavior", "movement", "biology" }
	for index, entryPacket in ipairs(packet.entries) do
		lines[#lines + 1] = "- " .. entryPacket.name .. " (species id: " .. entryPacket.id .. ")"
		local keys = {}
		if mode == "comparison" then
			keys[#keys + 1] = focus
			for _, candidate in ipairs(comparisonSecondary) do
				if candidate ~= focus and factMaps[index][candidate] ~= "" then
					keys[#keys + 1] = candidate
					break
				end
			end
		else
			for _, candidate in ipairs(singlePriorities) do
				if factMaps[index][candidate] ~= "" then keys[#keys + 1] = candidate end
				if #keys >= 5 then break end
			end
		end
		for _, key in ipairs(keys) do
			local value = factMaps[index][key]
			if value ~= "" then
				entryPacket.facts[#entryPacket.facts + 1] = { category = key, text = value }
				lines[#lines + 1] = "  - " .. DIALOGUE_FACT_LABELS[key] .. ": " .. value
				AddDialogueNumberSet(value, packet.allowedNumberSet)
			end
		end
	end
	lines[#lines + 1] = "[CREATURE FACT BOUNDARY] These are records, not a current sighting or a personal memory. Discuss only the active species above. Do not add another species, encounter, expedition, injury, location, quantity, ability, motive, cognition, biological mechanism, or combat event."
	packet.context = "\n\n" .. table.concat(lines, "\n")
	for number in pairs(packet.allowedNumberSet) do packet.allowedNumbers[#packet.allowedNumbers + 1] = number end
	table.sort(packet.allowedNumbers)
	return packet
end

local function BuildContext(message, memoryInfo, limit)
	if AI_NPC.Config.EnableBestiaryContext == false then return "" end
	limit = math.max(1, math.min(3, math.floor(tonumber(limit) or 3)))
	local selected = FindMentioned(message, limit)
	if #selected == 0 then selected = FindMentioned(memoryInfo, 1) end
	return FormatContext(selected)
end

-- Returns full bestiary cards only for species recorded by the authoritative
-- discovery index. The general catalog intentionally contains undiscovered
-- vanilla entries too, so autonomous banter must go through this narrower API.
local function GetDiscoveredEntries(limit)
	if not CatalogIndex then return {} end
	local ok, raw = pcall(function() return CatalogIndex.GetDiscoveriesJson() end)
	if not ok or tostring(raw or "") == "" then return {} end
	local parsedOk, discoveries = pcall(json.parse, tostring(raw))
	if not parsedOk or type(discoveries) ~= "table" then return {} end

	local maximum = math.max(1, math.floor(tonumber(limit) or #discoveries))
	local result = {}
	local seen = {}
	for _, discovery in ipairs(discoveries) do
		if type(discovery) == "table" then
			local entry = ResolveSpecies(
				discovery.SpeciesIdentifier,
				discovery.CanonicalId)
			if not entry and discovery.Name then entry = lookup[Normalize(discovery.Name)] end
			if entry and not seen[entry] then
				seen[entry] = true
				result[#result + 1] = entry
				if #result >= maximum then break end
			end
		end
	end
	return result
end

-- Returns the authoritative canonical discovery IDs without resolving them to
-- full cards. Card resolution is intentionally lossy: a newly encountered
-- modded creature may not have finished generating its card yet, and a base
-- species can resolve through a variant alias. World-lore gates need the exact
-- encounter IDs. Hidden cards remain locked until they are rediscovered.
local function GetDiscoveredSpeciesKeys(limit)
	if not CatalogIndex then return {} end
	local ok, raw = pcall(function() return CatalogIndex.GetDiscoveriesJson() end)
	if not ok or tostring(raw or "") == "" then return {} end
	local parsedOk, discoveries = pcall(json.parse, tostring(raw))
	if not parsedOk or type(discoveries) ~= "table" then return {} end

	local maximum = math.max(0, math.floor(tonumber(limit) or #discoveries))
	if maximum == 0 then return {} end
	local result, seen = {}, {}
	for _, discovery in ipairs(discoveries) do
		if type(discovery) == "table" then
			local key = CanonicalKey(discovery.CanonicalId)
			if key == "" then key = CanonicalKey(discovery.SpeciesIdentifier) end
			if key ~= "" and not seen[key] then
				local hiddenOk, hidden = pcall(function()
					return CatalogIndex.IsCardHidden(key)
				end)
				if hiddenOk and hidden ~= true then
					seen[key] = true
					result[#result + 1] = key
					if #result >= maximum then break end
				end
			end
		end
	end
	return result
end

AI_NPC.Bestiary.ResolveSpecies = ResolveSpecies
AI_NPC.Bestiary.ResolveCharacter = ResolveCharacter
AI_NPC.Bestiary.FindMentioned = FindMentioned
AI_NPC.Bestiary.FindExactMentioned = FindExactMentioned
AI_NPC.Bestiary.FormatContext = FormatContext
AI_NPC.Bestiary.BuildDialoguePacket = BuildDialoguePacket
AI_NPC.Bestiary.CanonicalEntryId = CanonicalEntryId
AI_NPC.Bestiary.GetDialogueSizeClass = GetDialogueSizeClass
AI_NPC.Bestiary.CanCompareForDialogue = CanCompareForDialogue
AI_NPC.Bestiary.BuildContext = BuildContext
AI_NPC.Bestiary.GetDiscoveredEntries = GetDiscoveredEntries
AI_NPC.Bestiary.GetDiscoveredSpeciesKeys = GetDiscoveredSpeciesKeys
AI_NPC.Bestiary.RefreshDebugLogging = RefreshDebugLogging

local SyncRequestMessage = "aiNpcBestiarySyncRequest"
local ManifestStatusMessage = "aiNpcBestiaryManifestStatus"
local DiscoveryChunkMessage = "aiNpcBestiaryDiscoveryChunk"
local DiscoveryEventMessage = "aiNpcBestiaryDiscoveryEvent"
local DiscoveryChunkSize = 32
local IsDiscoveryAuthority = Game.IsSingleplayer or SERVER
local serviceOk, serviceError = pcall(function()
	LuaUserData.RegisterType("AI_NPCs.Shared.Bestiary.BestiaryDiscoveryService")
	LuaUserData.RegisterType("AI_NPCs.Shared.Bestiary.BestiaryCatalogIndex")
	BestiaryService = LuaUserData.CreateStatic("AI_NPCs.Shared.Bestiary.BestiaryDiscoveryService", true)
	CatalogIndex = LuaUserData.CreateStatic("AI_NPCs.Shared.Bestiary.BestiaryCatalogIndex", true)
	BestiaryService.SetDebugLoggingEnabled(DebugEnabled())
	BestiaryService.Initialize(AI_NPC.Path)
	CatalogIndex.Initialize(AI_NPC.Path)
	CatalogIndex.SeedDiscoveredEntriesJson(json.serialize(generatedEntries))
end)
if not serviceOk then
	RebuildCatalog()
	ReportFailureOnce("service-unavailable", "automatic bestiary service unavailable: " .. tostring(serviceError))
	return
end

RebuildCatalog()

local function CharacterSpecies(character)
	if not character then return "" end
	local removedOk, removed = pcall(function() return character.Removed end)
	if removedOk and removed == true then return "" end
	local humanOk, isHuman = pcall(function() return character.IsHuman end)
	if humanOk and isHuman == true then return "" end
	local speciesOk, species = pcall(function() return TextValue(character.SpeciesName) end)
	return speciesOk and tostring(species or "") or ""
end

local function SendStringMessage(name, payload, connection)
	local message = Networking.Start(name)
	message.WriteString(tostring(payload or ""))
	if connection then
		Networking.Send(message, connection)
	else
		Networking.Send(message)
	end
end

local function SendDiscoverySync(client)
	if not SERVER or not client or not client.Connection then return end
	SendStringMessage(ManifestStatusMessage, CatalogIndex.GetManifestStatusJson(), client.Connection)
	local total = tonumber(CatalogIndex.GetDiscoveredCount()) or 0
	for offset = 0, total - 1, DiscoveryChunkSize do
		SendStringMessage(
			DiscoveryChunkMessage,
			CatalogIndex.GetDiscoveryChunkJson(offset, DiscoveryChunkSize),
			client.Connection)
	end
end

local function BroadcastDiscovery(eventJson)
	if not SERVER or tostring(eventJson or "") == "" then return end
	for client in Client.ClientList do
		SendStringMessage(DiscoveryEventMessage, eventJson, client.Connection)
	end
end

local function BroadcastFullSync()
	if not SERVER then return end
	for client in Client.ClientList do SendDiscoverySync(client) end
end

local function ApplyServerDiscovery(raw)
	local parseOk, payload = pcall(json.parse, tostring(raw or ""))
	if not parseOk or type(payload) ~= "table" then
		ReportFailureOnce("server-discovery-payload", "could not parse server discovery payload: " .. tostring(payload))
		return
	end
	local records = payload.CanonicalId and { payload } or payload
	for _, record in ipairs(records) do
		if type(record) == "table" then
			local recordJson = json.serialize(record)
			local appliedOk, applied = pcall(function()
				return CatalogIndex.ApplyServerDiscoveryJson(recordJson)
			end)
			if appliedOk and applied == true and AI_NPC.Config.EnableAutomaticBestiaryExpansion ~= false then
				local species = tostring(record.SpeciesIdentifier or record.CanonicalId or "")
				local hiddenOk, hidden = pcall(function() return CatalogIndex.IsCardHidden(species) end)
				if not hiddenOk or hidden ~= true then
					pcall(function() BestiaryService.NotifySpeciesDiscovered(species) end)
				end
			end
		end
	end
end

local function ObserveCharacter(character)
	if AI_NPC.Config.EnableAutomaticBestiaryExpansion == false then return end
	local species = CharacterSpecies(character)
	if species == "" then return end
	if IsDiscoveryAuthority then
		local eventOk, eventJson = pcall(function() return CatalogIndex.MarkLocalDiscovery(species) end)
		if not eventOk then
			ReportFailureOnce("record-discovery:" .. species,
				"could not record creature discovery " .. species .. ": " .. tostring(eventJson))
			return
		end
		pcall(function() BestiaryService.NotifySpeciesDiscovered(species) end)
		if SERVER then BroadcastDiscovery(eventJson) end
	elseif CatalogIndex.IsDiscoveredSpecies(species) and not CatalogIndex.IsCardHidden(species) then
		pcall(function() BestiaryService.NotifySpeciesDiscovered(species) end)
	end
end

Hook.Add("character.created", "AI_NPC.Bestiary.QueueSpawnedCreature", ObserveCharacter)

if SERVER then
	Networking.Receive(SyncRequestMessage, function(message, client)
		SendDiscoverySync(client)
	end)
elseif CLIENT and Game.IsMultiplayer then
	Networking.Receive(ManifestStatusMessage, function(message)
		local raw = message.ReadString()
		local ok, err = pcall(function() CatalogIndex.ApplyServerManifestStatusJson(raw) end)
		if not ok then
			ReportFailureOnce("server-manifest-status", "could not apply server manifest status: " .. tostring(err))
		end
	end)
	Networking.Receive(DiscoveryChunkMessage, function(message)
		ApplyServerDiscovery(message.ReadString())
	end)
	Networking.Receive(DiscoveryEventMessage, function(message)
		ApplyServerDiscovery(message.ReadString())
	end)
	Timer.Wait(function()
		local request = Networking.Start(SyncRequestMessage)
		Networking.Send(request)
	end, 1500)
end

for character in Character.CharacterList do ObserveCharacter(character) end

local function TickCatalogIndex()
	local completedOk, completed = pcall(function() return CatalogIndex.TickRefresh(8) end)
	if not completedOk then
		ReportFailureOnce("catalog-index-refresh", "active creature index update failed: " .. tostring(completed))
	elseif completed == true and SERVER then
		BroadcastFullSync()
	end
	local completeOk, isComplete = pcall(function() return CatalogIndex.IsRefreshComplete() end)
	if completed == true or (completeOk and isComplete == true) then return end
	Timer.Wait(TickCatalogIndex, 100)
end
Timer.Wait(TickCatalogIndex, 100)

local lastRevision = -1
local lastIndexRevision = -1
local lastReloadFailure = ""
local visionBusy = false
local visionProbeRunning = false
local visionProbeCallbacks = {}
local lastVisionBlockedStatus = ""
local VisionProbeRequestTimeoutMs = 185000
local DescriptionRequestTimeoutMs = 10000
local VisionProbeResponsePath = AI_NPC.Path .. "/HTTP_Response_VisionTest.txt"

local function ReloadGeneratedCatalog()
	local revision = tonumber(BestiaryService.GetCatalogRevision()) or 0
	local indexRevision = tonumber(CatalogIndex.GetRevision()) or 0
	local serviceChanged = revision ~= lastRevision
	local indexChanged = indexRevision ~= lastIndexRevision
	if not serviceChanged and not indexChanged then return end

	if serviceChanged then
		local readOk, raw = pcall(function() return tostring(BestiaryService.GetCatalogJson() or "{}") end)
		local parseOk, parsed = false, nil
		if readOk then parseOk, parsed = pcall(json.parse, raw) end
		if not readOk or not parseOk or type(parsed) ~= "table" then
			local failure = string.format(
				"revision=%s bytes=%d error=%s",
				tostring(revision),
				readOk and #raw or 0,
				tostring(readOk and parsed or raw))
			if failure ~= lastReloadFailure then
				lastReloadFailure = failure
				ReportFailureOnce("catalog-reload:" .. failure, "generated catalog reload failed; " .. failure)
			end
			if indexChanged then
				RebuildCatalog()
				lastIndexRevision = indexRevision
			end
			return
		end
		if next(parsed) == nil and next(generatedEntries) ~= nil then
			local failure = "revision=" .. tostring(revision) ..
				" bytes=" .. tostring(#raw) ..
				" service returned an empty catalog; retaining the last valid generated catalog"
			if failure ~= lastReloadFailure then
				lastReloadFailure = failure
				ReportFailureOnce("catalog-reload:" .. failure, "generated catalog reload failed; " .. failure)
			end
			if indexChanged then
				RebuildCatalog()
				lastIndexRevision = indexRevision
			end
			return
		end
		generatedEntries = parsed
		lastRevision = revision
		lastReloadFailure = ""
	end
	RebuildCatalog()
	lastIndexRevision = indexRevision
end

local function ParseVisionResponse(content)
	content = tostring(content or ""):gsub("^%s*```[%w_-]*%s*", ""):gsub("%s*```%s*$", "")
	local first = content:find("{", 1, true)
	local last = content:match(".*()}")
	if first and last and last >= first then content = content:sub(first, last) end
	local ok, value = pcall(json.parse, content)
	if not ok or type(value) ~= "table" then return nil, "response was not a JSON object" end
	local description = tostring(value.description or ""):gsub("%s+", " "):match("^%s*(.-)%s*$")
	if description == "" then return nil, "response did not contain a description" end
	if #description > 1200 then return nil, "description exceeded 1200 characters" end
	local targetLabels = {}
	if type(value.targetLabels) == "table" then
		for id, label in pairs(value.targetLabels) do
			id = tostring(id or "")
			label = tostring(label or ""):gsub("%s+", " "):match("^%s*(.-)%s*$")
			if id:match("^[rswa]%d+$") and label ~= "" and #label <= 64 then
				targetLabels[id] = label
			end
		end
	end
	local supplementalReliableTargetId = tostring(value.extraReliableTargetId or "")
		:match("^%s*(.-)%s*$")
	if not supplementalReliableTargetId:match("^s%d+$") then
		supplementalReliableTargetId = ""
	end
	return {
		description = description,
		targetLabels = targetLabels,
		supplementalReliableTargetId = supplementalReliableTargetId
	}
end

local function BuildFieldGuideFacts(job)
	local summary = type(job.Summary) == "table" and job.Summary or {}
	local facts = {}
	local function AddFact(label, value)
		value = tostring(value or ""):gsub("%s+", " "):match("^%s*(.-)%s*$")
		if value ~= "" then table.insert(facts, "- " .. label .. ": " .. value) end
	end
	AddFact("Size", job.Size)
	AddFact("Biology", summary.Biology)
	AddFact("Movement", summary.Movement)
	AddFact("Behavior", summary.Behavior)
	AddFact("Threats", summary.Threats)
	AddFact("Habitat", summary.Habitat)
	AddFact("Role", summary.IsPet == true and "creature explicitly kept as a pet" or nil)
	if #facts == 0 then
		table.insert(facts, "- No structured facts are available; rely only on the portrait.")
	end
	return table.concat(facts, "\n")
end

local function HasTargetingPlan(job)
	local plan = type(job.TargetingPlan) == "table" and job.TargetingPlan or {}
	for _, field in ipairs({ "Reliable", "Conditional", "Avoid" }) do
		if type(plan[field]) == "table" and #plan[field] > 0 then return true end
	end
	return false
end

local function BuildTargetingPlan(job)
	local plan = type(job.TargetingPlan) == "table" and job.TargetingPlan or {}
	local lines = {}
	local function AddRegions(category, regions)
		if type(regions) ~= "table" then return end
		for _, region in ipairs(regions) do
			if type(region) == "table" then
				local id = tostring(region.Id or "")
				local label = tostring(region.Label or ""):gsub("%s+", " "):match("^%s*(.-)%s*$")
				local count = math.max(1, tonumber(region.Count) or 1)
				if id ~= "" and label ~= "" then
					table.insert(lines, "- " .. id .. " | " .. category ..
						" | analyzer label: " .. label ..
						(count > 1 and " | repeated parts: " .. tostring(count) or ""))
				end
			end
		end
	end
	AddRegions("reliable", plan.Reliable)
	AddRegions("supplemental reliable candidate", plan.Supplemental)
	AddRegions("conditional weakness", plan.Conditional)
	AddRegions("protected", plan.Avoid)
	return table.concat(lines, "\n")
end

local function BuildFieldGuidePrompt(job, includeTargeting)
	local summary = type(job.Summary) == "table" and job.Summary or {}
	local isPet = summary.IsPet == true
	local lines = {
		isPet
			and "You are writing an in-universe field-guide portrait of a creature kept as a pet in Barotrauma."
			or "You are writing an in-universe field-guide description of an encountered Barotrauma creature.",
		"The portrait is authoritative for visible anatomy, colors, textures, and appendages. The structured facts are authoritative for scale, movement, behavior, habitat, and abilities.",
		"The neutral gray background is artificial. The pose may be unusual, but every visible sprite part belongs to the creature.",
		""
	}
	if includeTargeting then
		table.insert(lines, 3,
			"The image is a comparison sheet: the normal creature portrait is on the left and its targeting map is on the right.")
		table.insert(lines, 4,
			"On the targeting map, yellow marks ordinary exposed targetable anatomy, magenta marks an explicit vulnerability, solid grayscale marks armored anatomy, and faint grayscale marks non-targetable anatomy.")
		table.insert(lines, 5,
			"The targeting plan was computed from the loaded creature's collidable limbs and damage modifiers. Its reliable, conditional, protected, and supplemental-candidate classifications are authoritative.")
	end
	if isPet then
		table.insert(lines, "This creature is explicitly classified as a pet. Treat that role as authoritative, but do not assume that it is harmless, cute, small, or pleasant to look at.")
		table.insert(lines, "Write one characterful paragraph of 65 to 85 words. Describe its distinctive appearance, movement, and temperament using details supported by the portrait and facts.")
		table.insert(lines, "Prioritize precise, concrete description over dramatic embellishment. Use at most one fitting epithet or brief figurative image and at most one short simile. Keep all other prose literal and concrete: do not stack comparisons, extend a metaphor, or describe the same trait through several figurative phrases.")
		table.insert(lines, "Let the tone follow the evidence: the creature may be cute, friendly, awkward, or mischievous, but it may instead be eerie, grotesque, uncanny, or quietly terrifying. Some pets are merely docile relatives of abyssal predators; preserve their unsettling anatomy, scale, and nature rather than softening them.")
		table.insert(lines, "Distinguish temperament from capability. A normally docile pet may still possess teeth, claws, venom, armor, immense strength, or dangerous defenses. Describe genuine hazards accurately without falsely making the creature hostile.")
		table.insert(lines, "Make the prose playful only when the evidence supports that tone. Avoid baby talk, forced affection, forced horror, automatic sentimentality, and melodramatic threat language.")
	else
		table.insert(lines, "Write one atmospheric paragraph of 65 to 85 words. Describe the creature's distinctive appearance, movement, behavior, and documented threat.")
		table.insert(lines, "Prioritize precise, concrete description over dramatic embellishment. Use at most one fitting epithet or brief figurative image and at most one short simile. Keep all other prose literal and concrete: do not stack comparisons, extend a metaphor, or describe the same trait through several figurative phrases.")
		table.insert(lines, "Make dangerous creatures frightening in proportion to the documented threat. Harmless creatures may instead feel strange or uncanny. Avoid melodramatic threat language that is not supported by the facts.")
	end
	table.insert(lines, includeTargeting
		and "Do not invent anatomy, abilities, motives, senses, weaknesses beyond the targeting facts, encounters, sounds, habitat, or loot. Do not quote raw statistics or identifiers in the field-guide paragraph, and do not write a list."
		or "Do not invent anatomy, abilities, motives, senses, weaknesses, encounters, sounds, habitat, or loot. Do not quote raw statistics or identifiers, and do not write a list.")
	table.insert(lines, "Translate technical facts into natural qualitative language. Metaphors must not imply unsupported literal powers.")
	table.insert(lines, "The paragraph must stand alone. Do not mention the portrait, source package, structured facts, a game, a mod, or this writing task.")
	table.insert(lines, "")
	table.insert(lines, "Creature: " .. tostring(job.Name or job.SpeciesIdentifier or "unknown"))
	table.insert(lines, "Source package: " .. tostring(job.SourcePackageName or "unknown"))
	table.insert(lines, "Structured facts:")
	table.insert(lines, BuildFieldGuideFacts(job))
	table.insert(lines, "")
	if includeTargeting then
		table.insert(lines, "Preselected target region IDs:")
		table.insert(lines, BuildTargetingPlan(job))
		table.insert(lines, "")
		table.insert(lines, "Deterministic targeting draft: " .. tostring(job.TargetingDraft or ""))
		table.insert(lines, "")
		table.insert(lines, "For targetLabels, map every listed ID to one short singular visible-anatomy noun phrase. Keep a clear analyzer label unchanged; use the portrait only to replace a generic label with a recognizable visible body part.")
		table.insert(lines, "Do not add, remove, merge, reclassify, or make tactical decisions about IDs. Do not put aiming instructions, armor judgments, weakness claims, statistics, or explanations in a label.")
		table.insert(lines, "For extraReliableTargetId, use the targeting-map image to complete the deterministic targeting draft. Choose at most one listed supplemental reliable candidate whose yellow anatomy is a major visible target omitted from the draft. Prefer a broad central body region over another small appendage. Return an empty string when no candidate adds important guidance.")
		table.insert(lines, "Never use a reliable, conditional, or protected ID as extraReliableTargetId. Never select grayscale armor, faint non-targetable anatomy, or invent a target that has no supplemental candidate ID.")
		table.insert(lines, "Return JSON only in this form: {\"description\":\"one concise field-guide paragraph\",\"targetLabels\":{\"r0\":\"visible anatomy name\",\"s0\":\"visible anatomy name\",\"w0\":\"visible anatomy name\",\"a0\":\"visible anatomy name\"},\"extraReliableTargetId\":\"s0 or empty\"}. Include only IDs that were listed.")
	else
		table.insert(lines, "Return JSON only in this form: {\"description\":\"one concise field-guide paragraph\"}")
	end
	return table.concat(lines, "\n"), isPet
end

local function CompactVisionMessage(value)
	local message = tostring(value or ""):gsub("%s+", " "):match("^%s*(.-)%s*$") or ""
	return #message > 240 and message:sub(1, 237) .. "..." or message
end

local function ReadResponseError(raw)
	local ok, value = pcall(json.parse, tostring(raw or ""))
	if not ok or type(value) ~= "table" then return nil end
	if value.ai_npc_bridge_error then return CompactVisionMessage(value.ai_npc_bridge_error) end
	if type(value.error) == "string" then return CompactVisionMessage(value.error) end
	if type(value.error) == "table" then
		return CompactVisionMessage(value.error.message or value.error.type or value.error.code)
	end
	return nil
end

local function IsVisionUnsupportedError(message)
	local value = string.lower(tostring(message or ""))
	local mentionsVision = value:find("image", 1, true) or value:find("vision", 1, true) or value:find("multimodal", 1, true)
	local rejectsInput = value:find("not support", 1, true) or value:find("unsupported", 1, true) or
		value:find("does not accept", 1, true) or value:find("cannot process", 1, true)
	return mentionsVision and rejectsInput
end

local function ParseVisionProbeResponse(content, expected)
	content = tostring(content or ""):gsub("^%s*```[%w_-]*%s*", ""):gsub("%s*```%s*$", "")
	local first = content:find("{", 1, true)
	local last = content:match(".*()}")
	if first and last and last >= first then content = content:sub(first, last) end
	local ok, value = pcall(json.parse, content)
	if not ok or type(value) ~= "table" or type(value.colors) ~= "table" then
		return false, "The model did not return the requested color sequence."
	end
	if #value.colors ~= #expected then return false, "The model returned the wrong number of color bars." end
	for index, expectedColor in ipairs(expected) do
		local actual = string.lower(tostring(value.colors[index] or "")):match("^%s*(.-)%s*$") or ""
		if actual ~= string.lower(tostring(expectedColor)) then
			return false, "The model returned the wrong color sequence."
		end
	end
	return true, "Vision test passed. This Chat model can read images."
end

local function SaveVisionCapability(result, message)
	local fingerprint = AI_NPC.AI_Providers.GetVisionConfigFingerprint(AI_NPC.Config)
	AI_NPC.Config.ChatVisionTestFingerprint = fingerprint
	AI_NPC.Config.ChatVisionTestResult = result
	AI_NPC.Config.ChatVisionTestMessage = CompactVisionMessage(message)
	local writeOk, writeError = pcall(function()
		File.Write(AI_NPC.ConfigPath, json.serialize(AI_NPC.Config))
	end)
	if not writeOk then
		ReportFailureOnce("vision-capability-save", "could not save Chat vision test result: " .. tostring(writeError))
	end
	return AI_NPC.AI_Providers.GetCachedVisionCapability(AI_NPC.Config)
end

TestVisionCapability = function(callback, force)
	local cached = AI_NPC.AI_Providers.GetCachedVisionCapability(AI_NPC.Config)
	if not force and cached.Result ~= "untested" then
		if type(callback) == "function" then callback(cached) end
		return true
	end
	if type(callback) == "function" then table.insert(visionProbeCallbacks, callback) end
	if visionProbeRunning then return true end
	if visionBusy then
		local callbacks = visionProbeCallbacks
		visionProbeCallbacks = {}
		local busy = {
			Fingerprint = cached.Fingerprint,
			Result = "busy",
			Message = "A bestiary vision request is already running. Try again when it finishes."
		}
		for _, pendingCallback in ipairs(callbacks) do pcall(pendingCallback, busy) end
		return false
	end

	local probeStartedAt = Timer.GetTime()
	visionBusy = true
	visionProbeRunning = true
	local completed = false
	local function Finish(result, message)
		if completed then return end
		completed = true
		visionBusy = false
		visionProbeRunning = false
		local status = SaveVisionCapability(result, message)
		status.ResponseTimeMs = math.max(0,
			math.floor((Timer.GetTime() - probeStartedAt) * 1000 + 0.5))
		local callbacks = visionProbeCallbacks
		visionProbeCallbacks = {}
		DebugStep("Chat vision capability test " .. result .. "; " .. tostring(status.Message))
		for _, pendingCallback in ipairs(callbacks) do pcall(pendingCallback, status) end
	end

	if AI_NPC.Config.EnableAPI == false then
		Finish("error", "API calls are disabled.")
		return false
	end

	local probeOk, probePayload = pcall(function() return BestiaryService.CreateVisionProbePayload(AI_NPC.Path) end)
	if not probeOk then
		Finish("error", "Could not generate the local vision test image: " .. CompactVisionMessage(probePayload))
		return false
	end
	local rawPayload = tostring(probePayload or "")
	local firstBreak = rawPayload:find("\n", 1, true)
	local payloadStatus = firstBreak and rawPayload:sub(1, firstBreak - 1) or ""
	if payloadStatus == "ERROR" then
		Finish("error", "Could not generate the local vision test image: " .. CompactVisionMessage(rawPayload:sub(firstBreak + 1)))
		return false
	end
	local secondBreak = firstBreak and rawPayload:find("\n", firstBreak + 1, true) or nil
	if payloadStatus ~= "OK" or not secondBreak then
		Finish("error", "Could not read the generated vision test image payload.")
		return false
	end
	local expected = {}
	for color in rawPayload:sub(firstBreak + 1, secondBreak - 1):gmatch("[^,]+") do
		table.insert(expected, color)
	end
	local imageBase64 = rawPayload:sub(secondBreak + 1)
	if #expected ~= 5 or imageBase64 == "" then
		Finish("error", "The generated vision test image data was incomplete.")
		return false
	end

	local prompt = table.concat({
		"Inspect the attached image containing five vertical color bars.",
		"Each bar is one of: red, green, blue, yellow, magenta, cyan, or orange.",
		"Report the colors from left to right.",
		"Return JSON only in this exact form: {\"colors\":[\"color1\",\"color2\",\"color3\",\"color4\",\"color5\"]}"
	}, "\n")
	pcall(function() File.Write(AI_NPC.Path .. "/Last_Prompt_VisionTest.txt", prompt) end)

	local providerOk, provider = pcall(function() return AI_NPC.AI_Providers.CreateForPurpose("vision") end)
	if not providerOk or not provider then
		Finish("error", providerOk and "The Chat vision provider is unavailable." or tostring(provider))
		return false
	end
	local prepareOk, request, requestError = pcall(function() return provider:PrepareRequest({
		text = prompt,
		image_b64 = imageBase64,
		image_mime = "image/jpeg",
		temperature = 0,
		local_execution = true
	}) end)
	if not prepareOk or not request then
		Finish("error", prepareOk and tostring(requestError or "Vision request preparation failed.") or tostring(request))
		return false
	end

	local function FinishRequest(raw, forcedError)
		if completed then return end
		if forcedError then
			Finish("error", forcedError)
			return
		end
		local responseError = ReadResponseError(raw)
		if File.Exists(VisionProbeResponsePath) then
			local readOk, savedResponse = pcall(function() return File.Read(VisionProbeResponsePath) end)
			if readOk then responseError = responseError or ReadResponseError(savedResponse) end
		end
		if responseError then
			Finish(IsVisionUnsupportedError(responseError) and "unsupported" or "error", responseError)
			return
		end
		local responseOk, parsedText, parseError = pcall(function() return provider:ParseResponse(raw) end)
		if not responseOk or not parsedText or tostring(parsedText) == "" then
			local errorText = responseOk and tostring(parseError or "The provider returned no usable response.") or tostring(parsedText)
			Finish(IsVisionUnsupportedError(errorText) and "unsupported" or "error", errorText)
			return
		end
		local supported, resultMessage = ParseVisionProbeResponse(parsedText, expected)
		Finish(supported and "supported" or "unsupported", resultMessage)
	end

	local sendOk, started = pcall(function()
		if File.Exists(VisionProbeResponsePath) then File.Delete(VisionProbeResponsePath) end
		return AI_NPC.AI_Providers.SendRequest(request, function(raw)
			FinishRequest(raw, nil)
		end, VisionProbeResponsePath)
	end)
	if not sendOk or started == false then
		FinishRequest(nil, sendOk and "Vision test request could not start." or tostring(started))
		return false
	end
	if completed then return true end

	DebugStep("queued Chat vision capability test; model=" ..
		tostring(request.model or "default") .. " transport=" .. tostring(request.transport or "http"))
	Timer.Wait(function()
		FinishRequest(nil, "Vision test timed out after " .. tostring(VisionProbeRequestTimeoutMs / 1000) .. " seconds.")
	end, VisionProbeRequestTimeoutMs)
	return true
end

AI_NPC.Bestiary.TestVisionCapability = TestVisionCapability

local function ProcessVisionJob()
	if visionBusy or
		not AI_NPC.Config.EnableAPI or
		AI_NPC.Config.EnableAutomaticBestiaryExpansion == false or
		AI_NPC.Config.EnableBestiaryVisionDescriptions == false then
		return
	end
	local metadataOk, metadata = pcall(function() return BestiaryService.GetNextVisionJobJson() end)
	if not metadataOk then
		pcall(function() BestiaryService.FailNextVisionJob("could not read job metadata: " .. tostring(metadata)) end)
		DebugFailure("could not read the next field-guide description job: " .. tostring(metadata))
		return
	end
	local jobText = tostring(metadata or "")
	if jobText == "" then return end
	local jobOk, job = pcall(json.parse, jobText)
	if not jobOk then
		pcall(function() BestiaryService.FailNextVisionJob("could not parse job metadata: " .. tostring(job)) end)
		DebugFailure("could not parse field-guide description metadata: " .. tostring(job))
		return
	end
	if type(job) ~= "table" then
		pcall(function() BestiaryService.FailNextVisionJob("job metadata type was " .. type(job)) end)
		DebugFailure("field-guide description metadata was not a table; type=" .. type(job))
		return
	end
	local key = tostring(job.Key or "")
	if key == "" then
		pcall(function() BestiaryService.FailNextVisionJob("job metadata had no creature key") end)
		DebugFailure("field-guide description metadata had no creature key")
		return
	end
	local capability = AI_NPC.AI_Providers.GetCachedVisionCapability(AI_NPC.Config)
	if capability.Result ~= "supported" then
		if capability.Result == "untested" then
			TestVisionCapability(nil, false)
		else
			local blockedStatus = capability.Fingerprint .. "|" .. capability.Result
			if blockedStatus ~= lastVisionBlockedStatus then
				lastVisionBlockedStatus = blockedStatus
				DebugStep("field-guide descriptions paused; Chat vision test result=" ..
					tostring(capability.Result) .. "; " .. tostring(capability.Message))
			end
		end
		return
	end
	lastVisionBlockedStatus = ""

	local jobSummary = type(job.Summary) == "table" and job.Summary or {}
	local includeTargeting = AI_NPC.Config.EnableBestiaryTargetingAdvice ~= false and
		jobSummary.IsPet ~= true and
		HasTargetingPlan(job)
	local prompt, isPet = BuildFieldGuidePrompt(job, includeTargeting)
	local promptWriteOk, promptWriteError = pcall(function()
		File.Write(AI_NPC.Path .. "/Last_Prompt_BestiaryVision.txt", prompt)
	end)
	if not promptWriteOk then
		BestiaryService.FailVisionJob(key, "could not write vision prompt: " .. tostring(promptWriteError))
		DebugFailure("could not write field-guide description prompt for " .. key .. ": " .. tostring(promptWriteError))
		return
	end

	local imageOk, imageValue = pcall(function()
		return BestiaryService.GetVisionPortraitBase64(key, includeTargeting)
	end)
	local imageBase64 = imageOk and tostring(imageValue or "") or ""
	if imageBase64 == "" then
		local imageError = imageOk and "portrait file was unavailable or empty" or tostring(imageValue)
		BestiaryService.FailVisionJob(key, imageError)
		DebugFailure("could not load portrait for " .. key .. ": " .. imageError)
		return
	end

	local providerOk, provider = pcall(function() return AI_NPC.AI_Providers.CreateForPurpose("vision") end)
	if not providerOk or not provider then
		local providerError = providerOk and "vision provider was unavailable" or tostring(provider)
		BestiaryService.FailVisionJob(key, providerError)
		DebugFailure("could not create vision provider for " .. key .. ": " .. providerError)
		return
	end
	local prepareOk, request, requestError = pcall(function() return provider:PrepareRequest({
		text = prompt,
		image_b64 = imageBase64,
		image_mime = "image/jpeg",
		temperature = 0.45,
		local_execution = true
	}) end)
	if not prepareOk or not request then
		local preparationError = prepareOk and tostring(requestError or "vision request preparation failed") or tostring(request)
		BestiaryService.FailVisionJob(key, preparationError)
		DebugFailure("could not prepare field-guide description request for " .. key .. ": " .. preparationError)
		return
	end

	local beginOk, began = pcall(function() return BestiaryService.BeginVisionJob(key) end)
	if not beginOk or began ~= true then
		DebugFailure("field-guide description job could not begin for " .. key ..
			(beginOk and "" or ": " .. tostring(began)))
		return
	end

	visionBusy = true
	local completed = false
	local function FinishVisionRequest(raw, forcedError)
		if completed then return end
		completed = true
		visionBusy = false
		if forcedError then
			BestiaryService.FailVisionJob(key, forcedError)
			DebugFailure("field-guide description request failed for " .. key .. ": " .. forcedError)
			return
		end
		local parsedText, parseError
		local responseOk, responseValue, providerError = pcall(function() return provider:ParseResponse(raw) end)
		if responseOk then
			parsedText, parseError = responseValue, providerError
		else
			parseError = responseValue
		end
		local result, resultError = ParseVisionResponse(parsedText)
		if result then
			if includeTargeting then
				BestiaryService.CompleteVisionJobWithTargetLabels(
					key,
					result.description,
					json.serialize(result.targetLabels or {}),
					result.supplementalReliableTargetId or "")
			else
				BestiaryService.CompleteVisionJob(key, result.description)
			end
		else
			BestiaryService.FailVisionJob(key, tostring(resultError or parseError or "vision response failed"))
		end
	end

	local sendOk, started = pcall(function()
		return AI_NPC.AI_Providers.SendRequest(request, function(raw)
			FinishVisionRequest(raw, nil)
		end, AI_NPC.Path .. "/HTTP_Response_BestiaryVision.txt")
	end)
	if not sendOk or started == false then
		FinishVisionRequest(nil, sendOk and "vision request could not start" or tostring(started))
		return
	end
	if completed then return end

	DebugStep("queued field-guide description request for " .. key ..
		" kind=" .. (isPet and "pet" or "creature") ..
		" targeting=" .. tostring(includeTargeting) ..
		" using the Chat LLM; model=" .. tostring(request.model or "default") ..
		" transport=" .. tostring(request.transport or "http") ..
		" timeout=" .. tostring(DescriptionRequestTimeoutMs / 1000) .. "s")
	Timer.Wait(function()
		FinishVisionRequest(nil, "field-guide description request timed out after " ..
			tostring(DescriptionRequestTimeoutMs / 1000) .. " seconds")
	end, DescriptionRequestTimeoutMs)
end

local function UpdateAutomaticBestiary()
	local updateOk, updateError = pcall(function()
		if AI_NPC.Bestiary.RefreshDebugLogging then AI_NPC.Bestiary.RefreshDebugLogging() end
		local targetingEnabled = AI_NPC.Config.EnableBestiaryVisionDescriptions ~= false and
			AI_NPC.Config.EnableBestiaryTargetingAdvice ~= false
		BestiaryService.SetTargetingGuidanceEnabled(targetingEnabled)
		if AI_NPC.Config.EnableAutomaticBestiaryExpansion ~= false then BestiaryService.Tick() end
		ReloadGeneratedCatalog()
		ProcessVisionJob()
	end)
	if not updateOk then
		ReportFailureOnce("automatic-update", "automatic bestiary update failed: " .. tostring(updateError))
	end
	Timer.Wait(UpdateAutomaticBestiary, 3000)
end

ReloadGeneratedCatalog()
Timer.Wait(UpdateAutomaticBestiary, 3000)
