--[[
    OpenAICompatible - A customizable default provider that assumes OpenAI compatiblity to work.
--]]

local Base  = AI_NPC.AI_Providers.Base
local OpenAI = AI_NPC.AI_Providers.OpenAI
local Utils = AI_NPC.Utils

local MAX_VOICES = 1024
local MAX_VOICE_ID_LENGTH = 1024
local MAX_VOICE_NAME_LENGTH = 256
local MAX_VOICE_DESCRIPTION_LENGTH = 512
local PROBE_TIMEOUT_MS = 1500

local P = setmetatable({}, { __index = OpenAI })
P.__index = P

P.Meta = {
  id = "OpenAICompatible",
  displayName = "Other (OpenAI Compatible)",
  endpoints = {},
  capabilities = {
    chat = true,
    orders = true,
    vision = false,
    embeddings = true,
    stt = true,
    -- Reuses OpenAI's JSON TTS builder and direct Opus response handling.
    tts = true,
    moderation = false,
  },
  returnsTTSDirectly = true,
  allowsCustomEndpoint = true,
  ttsOutputFormats = {
    { id = "opus", label = "Opus", extension = ".opus" },
    { id = "wav",  label = "WAV",  extension = ".wav" },
    { id = "mp3",  label = "MP3",  extension = ".mp3" },
    { id = "flac", label = "FLAC", extension = ".flac" },
    { id = "aac",  label = "AAC",  extension = ".aac" },
  },
  defaultTTSOutputFormat = "opus",
  ttsControls = { speed = true, instructions = true, voicesEndpoint = true, customVoices = true },
  defaults = {
    moderation = false,
  }
}

-- ----------------------------
-- Construction
-- ----------------------------

function P.New(purpose)
  local o = setmetatable(Base.New(purpose), P)
  o:Init()
  return o
end

-- Endpoint can be custom, get it from config file.
function P:GetEndpoint()
  local endpoint = self:GetEndpointFromConfig()
  if self.purpose ~= "embeddings" or not endpoint or endpoint == "" then
    return endpoint
  end

  endpoint = endpoint:gsub("%s+$", ""):gsub("/+$", "")
  if endpoint:match("/v1$") then
    return endpoint .. "/embeddings"
  end
  return endpoint
end

-- Header can be optional, don't include it if key is blank.
function P:GetAuthHeader(_params)
  local key = self.resolvedApiKey
  
  if not key or key == "" then return nil end
  return { ["Authorization"] = "Bearer " .. key }
end

-- ----------------------------
-- TTS voice discovery
-- ----------------------------

local function trim(value)
  return tostring(value or ""):match("^%s*(.-)%s*$") or ""
end

local function truncate(value, maxLength)
  value = tostring(value or "")
  if #value <= maxLength then return value end
  return value:sub(1, maxLength - 3) .. "..."
end

local function safeGet(value, key)
  if value == nil then return nil end
  if type(value) == "table" then return value[key] end
  local ok, result = pcall(function() return value[key] end)
  return ok and result or nil
end

-- JSON tables stringify as memory addresses, so only accept scalar metadata.
local function scalar(value)
  local valueType = type(value)
  if value == nil or valueType == "table" then return "" end
  return trim(Utils.JsonStr(value))
end

local function firstScalar(value, keys)
  for _, key in ipairs(keys) do
    local result = scalar(safeGet(value, key))
    if result ~= "" then return result end
  end
  return ""
end

local function buildDescription(value, fallback)
  local explicit = firstScalar(value, { "description", "summary" })
  if explicit ~= "" then return explicit end

  local parts = {}
  for _, field in ipairs({ "gender", "language", "language_code", "locale", "accent", "style" }) do
    local item = scalar(safeGet(value, field))
    if item ~= "" then table.insert(parts, item) end
  end
  if #parts > 0 then return table.concat(parts, ", ") .. "." end
  return fallback or "Voice reported by the TTS server."
end

local function appendVoice(output, seen, id, name, description)
  id = trim(id)
  if id == "" or #id > MAX_VOICE_ID_LENGTH or seen[id] or #output >= MAX_VOICES then return end

  seen[id] = true
  table.insert(output, {
    Id = id,
    Name = truncate(trim(name) ~= "" and trim(name) or id, MAX_VOICE_NAME_LENGTH),
    Description = truncate(trim(description) ~= "" and trim(description) or
      "Voice reported by the TTS server.", MAX_VOICE_DESCRIPTION_LENGTH),
  })
end

local function normalizeVoiceItem(item, kind, mapKey)
  local itemType = type(item)
  if itemType ~= "table" and itemType ~= "userdata" then
    local id = scalar(item)
    if id == "" then id = scalar(mapKey) end
    if id == "" then return nil end
    return id, id, kind == "chatterbox-reference" and
      "Chatterbox cloned/reference voice." or "Voice reported by the TTS server."
  end

  local id
  local profileId
  if kind == "localai" then
    -- LocalAI returns an opaque URI; construct it only when an older response exposes just the UUID.
    id = firstScalar(item, { "voice", "voice_reference", "voice_ref", "uri", "reference" })
    profileId = firstScalar(item, { "id", "profile_id" })
    if id == "" and profileId ~= "" then
      id = "localai://voice-profiles/" .. profileId
    end
  elseif kind == "opentts" and scalar(mapKey) ~= "" then
    -- OpenTTS keys its metadata object by the complete, directly usable voice ID.
    id = scalar(mapKey)
  else
    id = firstScalar(item, { "id", "voice_id", "filename", "name" })
  end
  if id == "" then id = scalar(mapKey) end
  if id == "" then return nil end

  local name = firstScalar(item, { "display_name", "name", "label" })
  if name == "" then name = profileId ~= "" and profileId or id end

  local fallback = "Voice reported by the TTS server."
  if kind == "localai" then
    fallback = "LocalAI Voice Library profile."
  elseif kind == "chatterbox-reference" then
    fallback = "Chatterbox cloned/reference voice."
  end
  return id, name, buildDescription(item, fallback)
end

local function normalizeList(list, kind)
  local voices = {}
  local seen = {}
  if type(list) ~= "table" then return voices end

  local function add(item, mapKey)
    local id, name, description = normalizeVoiceItem(item, kind, mapKey)
    if id then appendVoice(voices, seen, id, name, description) end
  end

  if #list > 0 then
    for _, item in ipairs(list) do add(item, nil) end
  else
    for key, item in pairs(list) do add(item, key) end
  end
  return voices
end

local function findList(data, kind)
  if type(data) ~= "table" then return nil end
  if #data > 0 then return data end

  local keys
  if kind == "localai" then
    keys = { "profiles", "voice_profiles", "data", "items", "voices" }
  elseif kind == "chatterbox-reference" then
    keys = { "reference_files", "files", "reference_ids", "data", "items", "voices" }
  else
    keys = { "voices", "data", "items", "profiles" }
  end

  for _, key in ipairs(keys) do
    local value = safeGet(data, key)
    if type(value) == "table" then
      local nested = safeGet(value, "voices") or safeGet(value, "profiles") or safeGet(value, "items")
      if type(nested) == "table" then return nested end
      return value
    end
  end
  return nil
end

local function parseJsonVoices(raw, kind)
  local ok, data = pcall(function() return json.parse(tostring(raw or "")) end)
  if not ok or type(data) ~= "table" then return {}, false, {} end

  -- Accept a top-level array, including an empty array, as an authoritative result.
  local list
  if trim(raw):sub(1, 1) == "[" then
    list = data
  else
    list = findList(data, kind)
    -- OpenTTS returns a top-level map keyed by voice ID rather than an array.
    if type(list) ~= "table" and kind == "opentts" then list = data end
  end
  if type(list) ~= "table" then return {}, false, {} end

  local status = scalar(safeGet(data, "status")):lower()
  return normalizeList(list, kind), true, {
    chatterbox = (kind == "standard" or kind == "generic") and status == "ok",
  }
end

local function parseCoquiVoices(raw)
  local voices = {}
  local seen = {}

  -- Coqui's MaryTTS endpoint emits: <speaker ID> <locale> <gender>.
  for line in tostring(raw or ""):gmatch("[^\r\n]+") do
    line = trim(line)
    local id, locale, gender = line:match("^(.-)%s+(%S+)%s+(%S+)$")
    if id and id ~= "" and locale and locale:match("^[%a][%w_%-]*$") and
        gender and gender:match("^[uUmMfF]$") then
      local genderText = gender:lower()
      if genderText == "m" then genderText = "male"
      elseif genderText == "f" then genderText = "female"
      else genderText = "unspecified gender" end
      appendVoice(voices, seen, id, id, locale .. ", " .. genderText .. ".")
    end
  end
  return voices, #voices > 0, {}
end

local function mergeVoices(target, seen, source)
  for _, voice in ipairs(source or {}) do
    appendVoice(target, seen, voice.Id, voice.Name, voice.Description)
  end
end

local function sortVoices(voices)
  table.sort(voices, function(a, b)
    if a.Id == "" then return true end
    if b.Id == "" then return false end
    local aName = tostring(a.Name or ""):lower()
    local bName = tostring(b.Name or ""):lower()
    if aName == bName then return tostring(a.Id or "") < tostring(b.Id or "") end
    return aName < bName
  end)
end

local function getProviderProfile()
  if AI_NPC.AI_Providers.GetProviderProfile then
    return AI_NPC.AI_Providers.GetProviderProfile(
      "tts", "OpenAICompatible", AI_NPC.Config, false)
  end
  local settings = AI_NPC.Config and AI_NPC.Config.ProviderSettings
  settings = type(settings) == "table" and settings.tts or nil
  settings = type(settings) == "table" and settings.OpenAICompatible or nil
  return type(settings) == "table" and settings or nil
end

local function encodeModelPath(value)
  -- Speaches treats model IDs as a path, so preserve '/' while escaping query/control characters.
  return (tostring(value or ""):gsub("([^%w%-%._~/])", function(char)
    return string.format("%%%02X", string.byte(char))
  end))
end

local function endpointParts(endpoint)
  local clean = trim(endpoint):gsub("[?#].*$", ""):gsub("/+$", "")
  local origin = clean:match("^([%a][%w+%.%-]*://[^/]+)")
  local apiBase = clean:match("^(.-)/audio/speech$")
  if not apiBase and clean:match("/v1$") then apiBase = clean end
  if not apiBase and origin then apiBase = origin .. "/v1" end
  local root = apiBase and apiBase:gsub("/v1$", "") or origin
  return clean, apiBase, root, origin
end

local function resolveOverrideEndpoint(value, root, origin)
  value = trim(value)
  if value == "" or value:lower() == "auto" then return "" end
  if value:match("^[%a][%w+%.%-]*://") then return value end
  if value:sub(1, 1) == "/" and origin then return origin .. value end
  if root then return root .. "/" .. value:gsub("^/+", "") end
  return value
end

local function buildFallbackVoices(provider)
  local inherited = {}
  OpenAI.LoadVoices(provider, function(voices) inherited = voices or {} end)

  local fallback = {}
  for _, voice in ipairs(inherited) do
    local id = tostring(voice.Id or "")
    table.insert(fallback, {
      Id = id,
      Name = tostring(voice.Name or id),
      Description = id == "" and "No voice." or
        "Common OpenAI-compatible alias; this voice was not reported by the configured server.",
    })
  end
  return fallback
end

local function parseConfiguredVoices(profile)
  if type(profile) ~= "table" then return {} end
  local configured = profile.customVoices
  if configured == nil or (type(configured) == "string" and trim(configured) == "") or
      (type(configured) == "table" and next(configured) == nil) then
    configured = profile.voices
  end
  if type(configured) == "table" then return normalizeList(configured, "generic") end
  if type(configured) ~= "string" then return {} end

  local list = {}
  for id in configured:gmatch("[^,\r\n]+") do table.insert(list, trim(id)) end
  return normalizeList(list, "generic")
end

function P:LoadVoices(callback)
  local profile = getProviderProfile()
  local configuredVoices = parseConfiguredVoices(profile)
  local _, apiBase, root, origin = endpointParts(self:GetEndpoint() or "")
  local candidates = {}
  local candidateUrls = {}

  local function addCandidate(url, kind)
    url = trim(url)
    if url == "" or candidateUrls[url] then return end
    candidateUrls[url] = true
    table.insert(candidates, { url = url, kind = kind })
  end

  local configuredEndpoint = trim(profile and profile.voicesEndpoint or "")
  if configuredEndpoint == "" then
    configuredEndpoint = trim(profile and profile.voiceEndpoint or "")
  end
  local override = resolveOverrideEndpoint(configuredEndpoint, root, origin)
  if override ~= "" then
    addCandidate(override, "generic")
  elseif apiBase then
    local model = trim(self.resolvedModel or "")
    if model ~= "" then addCandidate(apiBase .. "/models/" .. encodeModelPath(model), "model") end
    addCandidate(apiBase .. "/audio/voices", "standard")
    if root then
      addCandidate(root .. "/api/voice-profiles", "localai")
      addCandidate(root .. "/api/voices", "opentts")
      addCandidate(root .. "/voices", "coqui")
    end
  end

  local completed = false
  local attemptSerial = 0
  local headers = self:GetAuthHeader(nil)

  local function finalize(discovered, authoritative)
    if completed then return end
    completed = true

    local voices = { { Id = "", Name = "None", Description = "No voice." } }
    local seen = { [""] = true }
    mergeVoices(voices, seen, discovered)
    mergeVoices(voices, seen, configuredVoices)

    if #voices == 1 and not authoritative then
      voices = buildFallbackVoices(self)
    end
    sortVoices(voices)
    if callback then callback(voices) end
  end

  local function statusSucceeded(statusCode)
    local code = tonumber(statusCode)
    return code == nil or (code >= 200 and code < 300)
  end

  local function parseResponse(raw, kind)
    if kind == "coqui" then return parseCoquiVoices(raw) end
    if kind == "generic" then
      local voices, recognized, metadata = parseJsonVoices(raw, kind)
      if recognized then return voices, recognized, metadata end
      -- A manually configured endpoint may point at Coqui's plain-text /voices route.
      return parseCoquiVoices(raw)
    end
    return parseJsonVoices(raw, kind)
  end

  local runProbe

  local function mergeChatterboxReferences(baseVoices, finish)
    if not root then finish(baseVoices) return end

    local settled = false
    local function finishOnce(extra)
      if settled or completed then return end
      settled = true
      local merged = {}
      local seen = {}
      mergeVoices(merged, seen, baseVoices)
      mergeVoices(merged, seen, extra)
      finish(merged)
    end

    local ok = pcall(function()
      Networking.HttpGet(root .. "/get_reference_files", function(res, statusCode)
        if not statusSucceeded(statusCode) then finishOnce(nil) return end
        local extra, recognized = parseJsonVoices(res, "chatterbox-reference")
        finishOnce(recognized and extra or nil)
      end, headers, nil)
    end)
    if not ok then finishOnce(nil) return end

    Timer.Wait(function() finishOnce(nil) end, PROBE_TIMEOUT_MS)
  end

  runProbe = function(index)
    if completed then return end
    if index > #candidates then finalize(nil, false) return end

    attemptSerial = attemptSerial + 1
    local serial = attemptSerial
    local settled = false
    local candidate = candidates[index]

    local function advance()
      if settled or completed or serial ~= attemptSerial then return end
      settled = true
      runProbe(index + 1)
    end

    local ok = pcall(function()
      Networking.HttpGet(candidate.url, function(res, statusCode)
        if settled or completed or serial ~= attemptSerial then return end
        if not statusSucceeded(statusCode) then advance() return end

        local voices, recognized, metadata = parseResponse(res, candidate.kind)
        if not recognized or (candidate.kind == "model" and #voices == 0) then
          advance()
          return
        end

        settled = true
        if metadata and metadata.chatterbox then
          attemptSerial = attemptSerial + 1
          mergeChatterboxReferences(voices, function(merged)
            finalize(merged, true)
          end)
        else
          finalize(voices, true)
        end
      end, headers, nil)
    end)
    if not ok then advance() return end

    -- Some HTTP failures never invoke the callback; advance without leaving the dialog stuck.
    Timer.Wait(function()
      if not settled and not completed and serial == attemptSerial then advance() end
    end, PROBE_TIMEOUT_MS)
  end

  if #candidates == 0 then
    finalize(nil, false)
  else
    runProbe(1)
  end
end

-- ----------------------------
-- Validation
-- ----------------------------

function P:Validate(_params, endpoint, body, headers)
  local purpose = self.purpose

  if not AI_NPC.Config.EnableAPI then
    return false, AI_NPC.Utils.MakeErrorText("API calls are currently disabled.")
  end

  if not endpoint or endpoint == "" then
    local key = self.endpointConfigKey or ("<endpoint for " .. tostring(purpose) .. ">")
    return false, AI_NPC.Utils.MakeErrorText("No API Endpoint has been set (" .. tostring(key) .. "), call will not be executed.")
  end

  -- JSON-based calls require a serialized body; compatible TTS servers may omit the model.
  if (purpose == "chat" or purpose == "orders" or purpose == "vision" or purpose == "embeddings" or purpose == "tts")
      and (not body or body == "") then
    return false, AI_NPC.Utils.MakeErrorText("Request body was empty; call will not be executed.")
  end

  return true, nil
end

AI_NPC.AI_Providers.OpenAICompatible = P
return P
