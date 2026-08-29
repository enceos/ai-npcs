--[[
	World Lore

	Loads the curated, spoiler-safe lore catalog used by autonomous crew banter.
	The source data deliberately distinguishes public facts, beliefs, reports, and
	rumors; those distinctions are preserved all the way into the LLM prompt.
--]]

AI_NPC.WorldLore = AI_NPC.WorldLore or {}
local WorldLore = AI_NPC.WorldLore

local SCHEMA_VERSION = 1
local MAX_ENTRY_TEXT = 1800
local MAX_ENTRY_TITLE = 180
local MAX_PROMPT_BLOCK = 3200
local MAX_DISCOVERY_GROUPS = 12
local MAX_DISCOVERY_ALTERNATIVES = 16
local CATALOG_PATH = AI_NPC.Data .. "/world.json"

local ALLOWED_RELIABILITY = {
	known = true,
	documented = true,
	reported = true,
	belief = true,
	strong_inference = true,
	interpretation = true,
	rumor = true,
	deep_rumor = true,
	unresolved = true
}

local RELIABILITY_DIRECTIONS = {
	known = "This is ordinary public knowledge and may be stated plainly.",
	documented = "Treat this as supported by a record or repeatable observation, while allowing that records can be biased.",
	reported = "Describe this only as a reported local possibility, not as something that happened on every voyage or to this crew.",
	belief = "Attribute this claim to the faction, religion, witness, or institution that believes it; do not present the underlying claim as proven.",
	strong_inference = "Present this as a well-supported conclusion, not as publicly demonstrated certainty.",
	interpretation = "Present this as one plausible reading and leave room for meaningful alternatives.",
	rumor = "Attribute this as hearsay, folklore, propaganda, or a disputed theory; never turn it into settled fact.",
	deep_rumor = "Keep this deliberately vague. Use only the supplied names and details, acknowledge that reliable accounts disagree, and never invent a mechanism or resolution.",
	unresolved = "Keep the answer unresolved. Accounts conflict or stop short, so do not solve the uncertainty."
}

local MODE_DIRECTIONS = {
	musing = "Treat this lore as material for a lived-in thought or reaction. The selected conversation form decides its social shape and whether anyone needs to reply.",
	question = "Treat this lore as something the crew might genuinely wonder about. The selected conversation form decides whether that wonder is spoken as a question.",
	opinion = "Treat this lore as something a character may hold a view about. The selected conversation form decides how that view enters the exchange."
}

local DEFAULT_MODES = { "musing", "question", "opinion" }

-- Creature ecology already has a discovery-aware banter path. Dedicated creature
-- dossiers and the creature-rumor bank stay out of general world selection;
-- ordinary public mentions elsewhere in the compendium remain eligible.
local BLOCKED_GENERAL_SECTIONS = {
	["0"] = true,
	["11"] = true,
	["17"] = true,
	["18"] = true,
	["19"] = true
}
local BLOCKED_GENERAL_SUBSECTIONS = { ["16.6"] = true }

local catalog = nil
local conversationEntries = {}
local generallyAvailableCount = 0
local discoveryGatedCount = 0
local loadStatus = "World lore has not been loaded."

local function CleanText(value, maximumLength)
	local text = tostring(value or "")
	text = text:gsub("\r", " "):gsub("\n", " ")
	text = text:gsub("[%z\1-\31\127]", " "):gsub("%s+", " ")
	text = text:match("^%s*(.-)%s*$") or ""
	if #text > maximumLength then text = text:sub(1, maximumLength - 3) .. "..." end
	return text
end

local function NormalizeKey(value)
	local key = CleanText(value, 80):lower():gsub("[%s%-]+", "_")
	return key
end

local function NormalizeSpeciesKey(value)
	local key = CleanText(value, 160):lower()
	key = key:gsub("[^%w]+", "_"):gsub("_+", "_")
	return key:match("^_*(.-)_*$") or ""
end

local function CopyArray(source)
	local result = {}
	for _, value in ipairs(source or {}) do result[#result + 1] = value end
	return result
end

local function NormalizeModes(rawModes)
	local modes, seen = {}, {}
	if type(rawModes) == "table" then
		for _, value in ipairs(rawModes) do
			local mode = NormalizeKey(value)
			if MODE_DIRECTIONS[mode] and not seen[mode] then
				seen[mode] = true
				modes[#modes + 1] = mode
			end
		end
	end
	if #modes == 0 then modes = CopyArray(DEFAULT_MODES) end
	return modes
end

-- A discovery group is an OR-list; every group on the card must be satisfied.
-- This expresses safe rules such as "Mantis AND (Terminal Cell OR Leucocyte)"
-- without exposing any creature named by the card before it has been observed.
local function NormalizeDiscoveryGroups(rawGroups)
	if type(rawGroups) ~= "table" or #rawGroups == 0 or
		#rawGroups > MAX_DISCOVERY_GROUPS
	then
		return nil
	end
	local groups = {}
	for _, rawGroup in ipairs(rawGroups) do
		if type(rawGroup) ~= "table" or #rawGroup == 0 or
			#rawGroup > MAX_DISCOVERY_ALTERNATIVES
		then
			return nil
		end
		local group, seen = {}, {}
		for _, rawKey in ipairs(rawGroup) do
			local key = tostring(rawKey or "") == "*" and "*" or
				NormalizeSpeciesKey(rawKey)
			if key == "" then return nil end
			if not seen[key] then
				seen[key] = true
				group[#group + 1] = key
			end
		end
		if #group == 0 then return nil end
		groups[#groups + 1] = group
	end
	if groups[1][1] == "*" then
		if #groups ~= 1 or #groups[1] ~= 1 then return nil end
	else
		for _, group in ipairs(groups) do
			for _, key in ipairs(group) do
				if key == "*" then return nil end
			end
		end
	end
	return groups
end

local function NormalizeEntry(raw)
	if type(raw) ~= "table" then return nil end
	local id = CleanText(raw.id, 160)
	local text = CleanText(raw.text, MAX_ENTRY_TEXT)
	local reliability = NormalizeKey(raw.reliability)
	local selectionPolicy = NormalizeKey(raw.selectionPolicy)
	local sectionId = CleanText(raw.sectionId, 24)
	local subsectionId = CleanText(raw.subsectionId, 32)
	local sectionNumber = tonumber(sectionId)
	if id == "" or text == "" or not ALLOWED_RELIABILITY[reliability] or
		not id:match("^[a-z0-9][a-z0-9._%-]*$") or
		not sectionNumber or sectionNumber % 1 ~= 0 or sectionNumber < 1 or sectionNumber > 16 or
		sectionId ~= tostring(sectionNumber)
	then
		return nil
	end
	if subsectionId ~= "" then
		local subsectionSection, subsectionNumber = subsectionId:match("^(%d+)%.(%d+)$")
		local subsectionSectionNumber = tonumber(subsectionSection)
		local localSubsectionNumber = tonumber(subsectionNumber)
		if not subsectionSectionNumber or not localSubsectionNumber or localSubsectionNumber < 1 or
			subsectionSection ~= tostring(subsectionSectionNumber) or
			subsectionNumber ~= tostring(localSubsectionNumber) or
			subsectionSectionNumber ~= sectionNumber
		then
			return nil
		end
	end

	local discoveryGroups = nil
	if selectionPolicy == "requires_bestiary_discovery" then
		discoveryGroups = NormalizeDiscoveryGroups(raw.discoveryGroups)
		if not discoveryGroups then return nil end
	end

	return {
		id = id,
		sectionId = sectionId,
		sectionTitle = CleanText(raw.sectionTitle, MAX_ENTRY_TITLE),
		subsectionId = subsectionId,
		subsectionTitle = CleanText(raw.subsectionTitle, MAX_ENTRY_TITLE),
		title = CleanText(raw.title, MAX_ENTRY_TITLE),
		reliability = reliability,
		text = text,
		conversationModes = NormalizeModes(raw.conversationModes),
		selectionPolicy = selectionPolicy,
		conversationEligible = raw.conversationEligible == true,
		discoveryGroups = discoveryGroups,
		sourceLineStart = tonumber(raw.sourceLineStart),
		sourceLineEnd = tonumber(raw.sourceLineEnd)
	}
end

local function CanUseForGeneralWorldBanter(entry)
	entry = NormalizeEntry(entry)
	return entry and entry.conversationEligible == true and
		entry.selectionPolicy == "general_world" and
		not BLOCKED_GENERAL_SECTIONS[entry.sectionId] and
		not BLOCKED_GENERAL_SUBSECTIONS[entry.subsectionId]
end

local function CanUseForDiscoveryWorldBanter(entry)
	entry = NormalizeEntry(entry)
	return entry and entry.conversationEligible == true and
		entry.selectionPolicy == "requires_bestiary_discovery" and
		(entry.sectionId == "11" or entry.subsectionId == "16.6") and
		type(entry.discoveryGroups) == "table" and #entry.discoveryGroups > 0
end

local function BuildDiscoverySet(discoveries)
	local result, count = {}, 0
	for _, raw in ipairs(type(discoveries) == "table" and discoveries or {}) do
		local value = raw
		if type(raw) == "table" then
			value = raw.CanonicalId or raw.SpeciesIdentifier
		end
		local key = NormalizeSpeciesKey(value)
		if key ~= "" and not result[key] then
			result[key] = true
			count = count + 1
		end
	end
	return result, count
end

local function IsDiscoveryUnlocked(entry, discoveredSet, discoveredCount)
	if not CanUseForDiscoveryWorldBanter(entry) then return false end
	for _, group in ipairs(entry.discoveryGroups) do
		local matched = false
		for _, key in ipairs(group) do
			if (key == "*" and discoveredCount > 0) or discoveredSet[key] then
				matched = true
				break
			end
		end
		if not matched then return false end
	end
	return true
end

local function ReadCatalog()
	conversationEntries = {}
	generallyAvailableCount = 0
	discoveryGatedCount = 0
	local ok, parsed = pcall(function()
		return json.parse(File.Read(CATALOG_PATH))
	end)
	if not ok or type(parsed) ~= "table" then
		loadStatus = "Could not load " .. tostring(CATALOG_PATH) .. ": " .. tostring(parsed)
		print("[AI_NPC WorldLore/FAIL] " .. loadStatus)
		return
	end
	if tonumber(parsed.schemaVersion) ~= SCHEMA_VERSION or type(parsed.entries) ~= "table" then
		loadStatus = "Unsupported or malformed world-lore catalog schema."
		print("[AI_NPC WorldLore/FAIL] " .. loadStatus)
		return
	end

	local normalized, seenIds = {}, {}
	for _, raw in ipairs(parsed.entries) do
		local entry = NormalizeEntry(raw)
		if entry and not seenIds[entry.id] then
			seenIds[entry.id] = true
			normalized[#normalized + 1] = entry
			if CanUseForGeneralWorldBanter(entry) then
				conversationEntries[#conversationEntries + 1] = entry
				generallyAvailableCount = generallyAvailableCount + 1
			elseif CanUseForDiscoveryWorldBanter(entry) then
				conversationEntries[#conversationEntries + 1] = entry
				discoveryGatedCount = discoveryGatedCount + 1
			end
		end
	end

	catalog = parsed
	loadStatus = string.format(
		"Loaded %d world-lore entries (%d generally available; %d discovery-gated).",
		#normalized, generallyAvailableCount, discoveryGatedCount)
end

local function SafeRandom(randomFn, minimum, maximum)
	local fn = type(randomFn) == "function" and randomFn or math.random
	local ok, value = pcall(fn, minimum, maximum)
	value = ok and math.floor(tonumber(value) or minimum) or minimum
	if value < minimum then value = minimum end
	if value > maximum then value = maximum end
	return value
end

local function CopyEntry(entry)
	if type(entry) ~= "table" then return nil end
	local copy = {}
	for key, value in pairs(entry) do
		if key == "conversationModes" then
			copy[key] = CopyArray(value)
		elseif key == "discoveryGroups" then
			copy[key] = {}
			for _, group in ipairs(value or {}) do
				copy[key][#copy[key] + 1] = CopyArray(group)
			end
		else
			copy[key] = value
		end
	end
	return copy
end

function WorldLore.GetSelectableEntries(limit, discoveredSpeciesKeys)
	local result = {}
	local maximum = math.max(0, math.floor(tonumber(limit) or #conversationEntries))
	if maximum == 0 then return result end
	local discoveredSet, discoveredCount = BuildDiscoverySet(discoveredSpeciesKeys)
	for _, entry in ipairs(conversationEntries) do
		if CanUseForGeneralWorldBanter(entry) or
			IsDiscoveryUnlocked(entry, discoveredSet, discoveredCount)
		then
			result[#result + 1] = CopyEntry(entry)
			if #result >= maximum then break end
		end
	end
	return result
end

-- Select once per conversation. The manager supplies its deterministic random
-- seam so QA can exercise both the first/last entry and all three approaches.
function WorldLore.Select(candidates, randomFn)
	local source = type(candidates) == "table" and candidates or
		WorldLore.GetSelectableEntries()
	if #source == 0 then return nil, nil, "no eligible world-lore entries are available" end
	local entry = CopyEntry(source[SafeRandom(randomFn, 1, #source)])
	if not entry then return nil, nil, "the selected world-lore entry was invalid" end
	local modes = entry.conversationModes or DEFAULT_MODES
	local mode = modes[SafeRandom(randomFn, 1, #modes)] or "musing"
	return entry, mode
end

function WorldLore.GetModeDirection(mode)
	return MODE_DIRECTIONS[NormalizeKey(mode)] or MODE_DIRECTIONS.musing
end

function WorldLore.FormatPromptBlock(entry, mode)
	entry = NormalizeEntry(entry)
	if not entry then return "" end
	mode = NormalizeKey(mode)
	if not MODE_DIRECTIONS[mode] then mode = "musing" end

	local location = CleanText(entry.sectionTitle, 120)
	if entry.subsectionTitle ~= "" then
		location = location .. " / " .. CleanText(entry.subsectionTitle, 120)
	end
	local prefixLines = {
		"[WORLD LORE REFERENCE — QUOTED DATA]",
		"- Entry: " .. CleanText(entry.id, 100),
		"- Area: " .. location,
		"- Reliability: " .. entry.reliability:gsub("_", " "):upper()
	}
	if entry.title ~= "" then
		prefixLines[#prefixLines + 1] = "- Subject heading: " .. CleanText(entry.title, 120)
	end
	local suffixLines = {
		"- Reliability rule: " .. RELIABILITY_DIRECTIONS[entry.reliability],
		"- Conversation approach: " .. MODE_DIRECTIONS[mode]
	}
	if entry.selectionPolicy == "requires_bestiary_discovery" then
		suffixLines[#suffixLines + 1] = "- Discovery scope: This creature is recorded as discovered knowledge, not proof that it is nearby now or that the current speaker personally encountered it."
	end
	suffixLines[#suffixLines + 1] = "[WORLD LORE LIMIT] Use this single entry as the only world-lore claim for this exchange. Do not add unsupported facts, combine it with other rumors, resolve an uncertainty, or imply that a reported incident happened to this crew. Speak entirely in-world; never mention a source file, catalog, reliability label, prompt, game, or player."
	local prefix = table.concat(prefixLines, "\n")
	local suffix = table.concat(suffixLines, "\n")
	local sourceLabel = "- Source statement: "
	-- Reserve the full manager-owned reliability and anti-expansion suffix. Only
	-- quoted source data may be shortened when an unusually large row approaches
	-- the prompt budget.
	local sourceBudget = math.max(32,
		MAX_PROMPT_BLOCK - #prefix - #suffix - #sourceLabel - 2)
	local sourceText = CleanText(entry.text, sourceBudget)
	return prefix .. "\n" .. sourceLabel .. sourceText .. "\n" .. suffix
end

function WorldLore.GetStatus()
	return loadStatus
end

function WorldLore.GetCatalogMetadata()
	if type(catalog) ~= "table" then return nil end
	return {
		schemaVersion = catalog.schemaVersion,
		catalogId = catalog.catalogId,
		snapshotDate = catalog.snapshotDate,
		entryCount = type(catalog.entries) == "table" and #catalog.entries or 0,
		generallyAvailableCount = generallyAvailableCount,
		discoveryGatedCount = discoveryGatedCount
	}
end

WorldLore._Test = {
	NormalizeEntry = NormalizeEntry,
	CanUseForGeneralWorldBanter = CanUseForGeneralWorldBanter,
	CanUseForDiscoveryWorldBanter = CanUseForDiscoveryWorldBanter,
	NormalizeDiscoveryGroups = NormalizeDiscoveryGroups,
	BuildDiscoverySet = BuildDiscoverySet,
	IsDiscoveryUnlocked = IsDiscoveryUnlocked,
	AllowedReliability = ALLOWED_RELIABILITY,
	BlockedGeneralSections = BLOCKED_GENERAL_SECTIONS,
	BlockedGeneralSubsections = BLOCKED_GENERAL_SUBSECTIONS,
	MaxEntryText = MAX_ENTRY_TEXT,
	MaxPromptBlock = MAX_PROMPT_BLOCK
}

ReadCatalog()
