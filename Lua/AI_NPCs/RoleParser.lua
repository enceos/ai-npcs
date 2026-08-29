--[[
    RoleParser
--]]

AI_NPC.RoleParser = AI_NPC.RoleParser or {}

-- scope prefix words
local SCOPE_ALL = { all=true, every=true }
local SCOPE_ONE = { one=true, any=true }

-- Vanilla alias index (normalized: lowercase, punctuation stripped)
-- hint = "one" means default-to-one-random if no "all/every" prefix
-- hint = "all" means this phrase implies ALL (e.g., plural/group phrase)
-- len = number of words in the phrase
local VanillaAliasIndex = {
  -- Captain
  ["captain"]  = { roleId="captain",  hint="one", len=1 },
  ["captains"] = { roleId="captain",  hint="all", len=1 },

  -- Engineer
  ["engineer"]  = { roleId="engineer", hint="one", len=1 },
  ["engineers"] = { roleId="engineer", hint="all", len=1 },

  -- Mechanic
  ["mechanic"]  = { roleId="mechanic", hint="one", len=1 },
  ["mechanics"] = { roleId="mechanic", hint="all", len=1 },

  -- Security Officer
  ["security officer"]  = { roleId="securityofficer", hint="one", len=2 },
  ["security"]          = { roleId="securityofficer", hint="all", len=1 },
  ["guard"]             = { roleId="securityofficer", hint="one", len=1 },
  ["security officers"] = { roleId="securityofficer", hint="all", len=2 },
  ["guards"]            = { roleId="securityofficer", hint="all", len=1 },

  -- Medical Doctor
  ["medical doctor"]  = { roleId="medicaldoctor", hint="one", len=2 },
  ["doctor"]          = { roleId="medicaldoctor", hint="one", len=1 },
  ["medic"]           = { roleId="medicaldoctor", hint="one", len=1 },
  ["medical doctors"] = { roleId="medicaldoctor", hint="all", len=2 },
  ["doctors"]         = { roleId="medicaldoctor", hint="all", len=1 },
  ["medics"]          = { roleId="medicaldoctor", hint="all", len=1 },

  -- Assistant
  ["assistant"]  = { roleId="assistant", hint="one", len=1 },
  ["assistants"] = { roleId="assistant", hint="all", len=1 },

  -- Entire Crew
  ["crew"]         = { roleId="crew", hint="all", len=1 },
  ["entire crew"]  = { roleId="crew", hint="all", len=2 },
  ["whole crew"]   = { roleId="crew", hint="all", len=2 },
  ["crewman"]      = { roleId="crew", hint="one", len=1 },
  ["crewmen"]      = { roleId="crew", hint="all", len=1 },
  ["crewmate"]     = { roleId="crew", hint="one", len=1 },
  ["crewmates"]    = { roleId="crew", hint="all", len=1 },
  ["crew mate"]    = { roleId="crew", hint="one", len=2 },
  ["crew mates"]   = { roleId="crew", hint="all", len=2 },
  ["crew member"]  = { roleId="crew", hint="one", len=2 },
  ["crew members"] = { roleId="crew", hint="all", len=2 },
  ["sailor"]       = { roleId="crew", hint="one", len=1 },
  ["sailors"]      = { roleId="crew", hint="all", len=1 },
  ["anyone"]       = { roleId="crew", hint="one", len=1 },
  ["someone"]      = { roleId="crew", hint="one", len=1 },
  ["everyone"]     = { roleId="crew", hint="all", len=1 },
  ["everybody"]    = { roleId="crew", hint="all", len=1 },
  ["guys"]         = { roleId="crew", hint="all", len=1 },
  ["hands"]        = { roleId="crew", hint="all", len=1 }, -- For "all hands".
}

AI_NPC.RoleParser.maxAliasLen = 2

-- ---------- utils ----------
local function normalize(s)
  s = string.lower(s or "")
  s = s:gsub("[^%w]+", " ") -- Convert punctuation to spaces.
  s = s:gsub("%s+", " "):gsub("^%s+",""):gsub("%s+$","")
  return s
end

local function splitTokens(s)
  local t = {}
  for w in s:gmatch("%S+") do t[#t+1] = w end
  return t
end

local function join(tokens, i, j)
  if i > j then return "" end
  local out = {}
  for k=i, j do out[#out+1] = tokens[k] end
  return table.concat(out, " ")
end

local function wordCount(s)
  s = normalize(s)
  if s == "" then return 0 end
  local n = 0
  for _ in s:gmatch("%S+") do n = n + 1 end
  return n
end

-- ---------- registration ----------
--[[local function addAlias(phrase, roleId, hint)
  phrase = normalize(phrase)
  if phrase == "" then return end

  local len = #splitTokens(phrase)
  Parser.maxAliasLen = math.max(Parser.maxAliasLen, len)

  local existing = Parser.aliasIndex[phrase]
  if not existing then
    Parser.aliasIndex[phrase] = { roleId=roleId, hint=hint, len=len }
    return
  end

  -- mark ambiguous if two roles claim same phrase
  if existing.ambiguous then
    existing.roles[roleId] = true
  else
    if existing.roleId ~= roleId then
      Parser.aliasIndex[phrase] = {
        ambiguous = true,
        len = len,
        roles = { [existing.roleId]=true, [roleId]=true }
      }
    end
  end
end

function Parser.registerRole(roleId, canonical, oneAliases, allAliases)
  -- canonical always counts as "one"
  addAlias(canonical, roleId, "one")

  for _, a in ipairs(oneAliases or {}) do
    addAlias(a, roleId, "one")
  end
  for _, a in ipairs(allAliases or {}) do
    addAlias(a, roleId, "all") -- plural/group phrases live here
  end
end]]--

function AI_NPC.RoleParser.Parse(text)
  local nt = normalize(text)
  if nt == "" then return false, { error="empty" } end

  local tokens = splitTokens(nt)
  local idx = 1
  local forcedScope = nil

  -- optional scope prefix
  local first = tokens[idx]
  if SCOPE_ALL[first] then
    forcedScope = "all"; idx = idx + 1
  elseif SCOPE_ONE[first] then
    forcedScope = "one"; idx = idx + 1
  end
  if idx > #tokens then return false, { error="no_role" } end

  -- longest-match role phrase at the start
  local maxL = math.min(AI_NPC.RoleParser.maxAliasLen, #tokens - idx + 1)
  for L = maxL, 1, -1 do
    local phrase = join(tokens, idx, idx + L - 1)
    local entry = VanillaAliasIndex[phrase]
    if entry then
      if entry.ambiguous then
        local roles = {}
        for r,_ in pairs(entry.roles) do roles[#roles+1] = r end
        return false, { error="ambiguous_role", matched=phrase, candidates=roles }
      end

      local amount = forcedScope or (entry.hint == "all" and "all" or "one")
      local cmd = join(tokens, idx + L, #tokens)

      local matched = forcedScope and join(tokens, 1, idx + L - 1) or phrase
      local matched_words = wordCount(matched)

      return true, { amount=amount, roleId=entry.roleId, command=cmd, matched=matched, matched_words=matched_words }
    end
  end

  return false, { error="no_role" }
end

-- Conservatively detect a registered profession/group anywhere in a message.
-- This does not decide whether the term is a direct address; it only prevents
-- the closest-crew fallback from overriding an explicit roster reference.
function AI_NPC.RoleParser.FindMention(text, ignoredMatches)
  local tokens = splitTokens(normalize(text))
  for idx = 1, #tokens do
    local matched, data =
      AI_NPC.RoleParser.Parse(join(tokens, idx, #tokens))
    if matched then
      local matchedText = normalize(data and data.matched or "")
      if type(ignoredMatches) ~= "table"
        or ignoredMatches[matchedText] ~= true
      then
        data.start_word = idx
        return true, data
      end
    end
  end
  return false, { error="no_role" }
end
