--[[
		Player2 - Special provider that routes through an app, so it doesn't require a key or model. Also recommends pinging the health endpoint every minute.
--]]

local AI_Providers = AI_NPC.AI_Providers
local Base  = AI_NPC.AI_Providers.Base
local OpenAI = AI_NPC.AI_Providers.OpenAI
local Utils = AI_NPC.Utils

LuaUserData.RegisterType("AI_NPCs.Utils")
local CSUtils = LuaUserData.CreateStatic("AI_NPCs.Utils", true)

local Player2 = setmetatable({}, { __index = OpenAI })
Player2.__index = Player2

local DEFAULT_BASE_URL = "http://127.0.0.1:4315"

Player2.Meta = {
  id = "Player2",
  displayName = "Player2",
  game_key = "019b815c-8eae-7e94-9f7c-f07769362ba2", -- Unique identifier for this mod.
  defaultBaseUrl = DEFAULT_BASE_URL,
  -- Kept as an alias for compatibility with the earlier Player2 profile prototype.
  default_base_url = DEFAULT_BASE_URL,
  endpoints = {
    chat   = "http://127.0.0.1:4315/v1/chat/completions",
    orders = "http://127.0.0.1:4315/v1/chat/completions",
    vision = "http://127.0.0.1:4315/v1/chat/completions",
    health = "http://127.0.0.1:4315/v1/health",
    ai_profiles = "http://127.0.0.1:4315/v1/ai_profiles",
    stt = "Player2", -- Just a placeholder to put in the Config file for saving/loading purposes.
    stt_start = "http://127.0.0.1:4315/v1/stt/start",
    stt_stop  = "http://127.0.0.1:4315/v1/stt/stop",
    tts = "http://127.0.0.1:4315/v1/tts/speak",
    voices = "http://localhost:4315/v1/tts/voices",
    debug = "http://localhost:4315/v1/logs/upload", -- Special API for uploading log files.
  },
  -- Full URLs above remain available for legacy provider inference. Runtime routing
  -- uses these relative paths so each service can target its selected Player2 app.
  endpointPaths = {
    chat = "/v1/chat/completions",
    orders = "/v1/chat/completions",
    vision = "/v1/chat/completions",
    tts = "/v1/tts/speak",
    voices = "/v1/tts/voices",
    health = "/v1/health",
    ai_profiles = "/v1/ai_profiles",
    stt_start = "/v1/stt/start",
    stt_stop = "/v1/stt/stop",
    debug = "/v1/logs/upload",
  },
  capabilities = {
    chat = true,
    orders = true,
    vision = true,
    embeddings = false,
    stt = true,
    tts = true,
    moderation = false,
  },
  allowsCustomEndpoint = false,
  customEndpointPurposes = {
    chat = true,
    vision = true,
    orders = true,
    tts = true,
  },
  returnsTTSDirectly = false, -- TTS is returned in JSON data.
  ttsOutputFormats = {
    { id = "opus", label = "Opus", extension = ".opus" },
  },
  defaultTTSOutputFormat = "opus",
  ttsControls = {
    speed = true,
    instructions = true,
    voicesEndpoint = false,
    customVoices = false,
  },
  sttMode = "remote_start_stop", -- Special flag this unique type of STT mode.
  defaults = {
    useApiKey = false,
    useModel = false,
    moderation = false,
  },
  voice_speed_range = { min = 0.25, max = 4.0 }
}

local function trim(value)
  return (tostring(value or ""):match("^%s*(.-)%s*$"))
end

local function safeGet(value, key)
  if value == nil then return nil end
  if type(value) == "table" then return value[key] end
  local ok, result = pcall(function() return value[key] end)
  if ok then return result end
  return nil
end

local function stripSuffixIgnoreCase(value, suffix)
  if #value < #suffix then return value, false end
  if value:sub(-#suffix):lower() ~= suffix:lower() then return value, false end
  return value:sub(1, #value - #suffix), true
end

-- Returns nil for malformed values. The public normalizer deliberately falls
-- back to the local coordinator so bad saved input never becomes a request URL.
local function tryNormalizeBaseUrl(value)
  local configured = trim(value)
  if configured == "" then return nil end
  if configured:find("%s") or configured:find("[?#]") then return nil end

  local lower = configured:lower()
  if not (lower:match("^http://[^/]+") or lower:match("^https://[^/]+")) then
    return nil
  end

  configured = configured:gsub("/+$", "")
  for _, route in pairs(Player2.Meta.endpointPaths or {}) do
    local stripped, matched = stripSuffixIgnoreCase(configured, tostring(route or ""))
    if matched then
      configured = stripped:gsub("/+$", "")
      break
    end
  end

  local withoutV1, matchedV1 = stripSuffixIgnoreCase(configured, "/v1")
  if matchedV1 then configured = withoutV1:gsub("/+$", "") end
  if configured == "" then return nil end
  return configured
end

function Player2.GetDefaultBaseUrl()
  return tryNormalizeBaseUrl(Player2.Meta.defaultBaseUrl or Player2.Meta.default_base_url)
    or DEFAULT_BASE_URL
end

-- UI code uses the strict form so invalid manual input can be preserved and
-- explained instead of being mistaken for an intentional default selection.
function Player2.TryNormalizeBaseUrl(value)
  return tryNormalizeBaseUrl(value)
end

function Player2.NormalizeBaseUrl(value)
  return tryNormalizeBaseUrl(value) or Player2.GetDefaultBaseUrl()
end

function Player2.BuildEndpoint(baseUrl, routeOrPurpose)
  local route = Player2.Meta.endpointPaths[routeOrPurpose] or tostring(routeOrPurpose or "")
  if route:lower():match("^https?://") then return route end
  if route == "" then return Player2.NormalizeBaseUrl(baseUrl) end
  if route:sub(1, 1) ~= "/" then route = "/" .. route end
  return Player2.NormalizeBaseUrl(baseUrl) .. route
end

local function profileForPurpose(purpose, config)
  local effectivePurpose = purpose == "vision" and "chat" or purpose
  if type(AI_Providers.GetProviderProfile) == "function" then
    local ok, profile = pcall(AI_Providers.GetProviderProfile,
      effectivePurpose, "Player2", config, false)
    if ok and type(profile) == "table" then return profile end
  end
  local settings = config and config.ProviderSettings
  settings = type(settings) == "table" and settings[effectivePurpose] or nil
  return type(settings) == "table" and settings.Player2 or nil
end

function Player2.GetConfiguredBaseUrl(purpose, config)
  config = config or AI_NPC.Config or {}
  local effectivePurpose = purpose == "vision" and "chat" or purpose
  local profile = profileForPurpose(effectivePurpose, config)
  local configured = profile and
    (profile.endpoint or profile.baseUrl or profile.base_url) or nil

  if trim(configured) == "" then
    local key = type(AI_Providers.GetEndpointConfigKeyForPurpose) == "function" and
      AI_Providers.GetEndpointConfigKeyForPurpose(effectivePurpose) or nil
    configured = key and config[key] or nil
  end
  return Player2.NormalizeBaseUrl(configured)
end

-- ----------------------------
-- Construction
-- ----------------------------

function Player2.New(purpose)
  local o = setmetatable(Base.New(purpose), Player2)
  o:Init()
  return o
end

function Player2:Init()
  Base.Init(self)
  if self.Meta.endpointPaths[self.purpose] then
    self.resolvedBaseUrl = Player2.GetConfiguredBaseUrl(self.purpose, AI_NPC.Config)
    self.resolvedEndpoint = Player2.BuildEndpoint(self.resolvedBaseUrl, self.purpose)
  end
end

function Player2:GetBaseUrl(purpose, config)
  purpose = purpose or self.purpose
  if purpose == self.purpose and self.resolvedBaseUrl then return self.resolvedBaseUrl end
  return Player2.GetConfiguredBaseUrl(purpose, config or AI_NPC.Config)
end

function Player2:GetEndpoint()
  return self.resolvedEndpoint
end

local function copyProfiles(profiles)
  local result = {}
  for _, profile in ipairs(profiles or {}) do
    result[#result + 1] = {
      id = profile.id,
      name = profile.name,
      base_url = profile.base_url,
      -- Uppercase aliases match the other provider dropdown data structures.
      Id = profile.id,
      Name = profile.name,
      BaseUrl = profile.base_url,
    }
  end
  return result
end

function Player2.ParseProfiles(data)
  if type(data) ~= "table" then return nil, "invalid_profiles_payload" end
  local list = safeGet(data, "data")
  if type(list) ~= "table" then list = data end

  local profiles, seen = {}, {}
  for _, rawProfile in ipairs(list) do
    if type(rawProfile) == "table" then
      local rawBase = safeGet(rawProfile, "base_url") or
        safeGet(rawProfile, "baseUrl") or safeGet(rawProfile, "endpoint")
      local baseUrl = tryNormalizeBaseUrl(rawBase)
      if baseUrl then
        local dedupeKey = baseUrl:lower()
        if not seen[dedupeKey] then
          seen[dedupeKey] = true
          local id = trim(safeGet(rawProfile, "id"))
          if id == "" then id = baseUrl end
          local name = trim(safeGet(rawProfile, "name"))
          if name == "" then name = id end
          profiles[#profiles + 1] = {
            id = id,
            name = name,
            base_url = baseUrl,
          }
        end
      end
    end
  end

  table.sort(profiles, function(a, b)
    local aName, bName = a.name:lower(), b.name:lower()
    if aName ~= bName then return aName < bName end
    if a.id ~= b.id then return a.id < b.id end
    return a.base_url < b.base_url
  end)
  return profiles, nil
end

Player2._profileCache = nil
Player2._profileCallbacks = {}
Player2._profilesLoading = false

local function completeProfileLoad(profiles, err)
  if not err then Player2._profileCache = copyProfiles(profiles) end
  Player2._profilesLoading = false
  local callbacks = Player2._profileCallbacks
  Player2._profileCallbacks = {}
  local delivered = err and Player2._profileCache or profiles
  delivered = copyProfiles(delivered or {})
  for _, callback in ipairs(callbacks) do
    pcall(callback, copyProfiles(delivered), err)
  end
end

function Player2.LoadProfiles(callback, forceRefresh)
  if type(callback) == "function" then
    Player2._profileCallbacks[#Player2._profileCallbacks + 1] = callback
  end

  -- Do not permanently cache an empty registry: Player2 may finish starting
  -- after the Options screen first opens, and the next open should retry.
  if Player2._profileCache and #Player2._profileCache > 0 and
      not forceRefresh and not Player2._profilesLoading then
    completeProfileLoad(Player2._profileCache, nil)
    return
  end
  -- Calls made while discovery is running share the same HTTP request.
  if Player2._profilesLoading then return end
  Player2._profilesLoading = true

  if not Networking or type(Networking.HttpGet) ~= "function" then
    completeProfileLoad(nil, "networking_unavailable")
    return
  end

  local endpoint = Player2.BuildEndpoint(Player2.GetDefaultBaseUrl(), "ai_profiles")
  local savePath = AI_NPC.Path .. "/HTTP_Player2_Profiles.txt"
  local ok = pcall(function()
    Networking.HttpGet(endpoint, function(res, statusCode)
      local code = tonumber(statusCode)
      if code and (code < 200 or code >= 300) then
        completeProfileLoad(nil, "http_" .. tostring(code))
        return
      end
      local parsedOk, data = pcall(json.parse, res or "")
      if not parsedOk then
        completeProfileLoad(nil, "json_parse_failed")
        return
      end
      local profiles, parseError = Player2.ParseProfiles(data)
      completeProfileLoad(profiles, parseError)
    end, { ["player2-game-key"] = Player2.Meta.game_key }, savePath)
  end)
  if not ok then completeProfileLoad(nil, "request_failed") end
end

function Player2:PrepareRequest(params)
  local req, err = OpenAI.PrepareRequest(self, params)
  if req and self.purpose == "tts" then
    -- Player2 wraps the Opus bytes in JSON instead of returning audio directly.
    req.response = {
      mode = "base64_json",
      format = "opus",
      extension = ".opus",
    }
  end
  return req, err
end

-- Player2 uses a custom header.
function Player2:GetAuthHeader(_params)
  return { ["player2-game-key"] = Player2.Meta.game_key }
end

-- ----------------------------
-- Builders
-- ----------------------------

-- Removed model requirement.
function Player2:BuildChatRequestJSON(params)
  params = params or {}
  local temperature = params.temperature or 0.7

  local data = {
    messages = self:BuildChatMessages(params),
    temperature = temperature,
  }
	if type(params.response_format) == "table" then
		data.response_format = params.response_format
	end

  return json.serialize(data)
end

function Player2:BuildTTSRequestJSON(params)
    params = params or {}

    local tts_request = {
        text = params.input,
        voice_ids = { params.voice },
        audio_format = "opus",
        play_in_app = false,
    }

    local speed = tonumber(params.speed) or 1.0
    local instructions = params.instructions or ""

    if AI_NPC.Config.EnableTTSIntensityModifiers then
        speed, instructions = AI_Providers.ApplyIntensityToVoice(speed, instructions)
    end

    -- Ensure speed is within supported range.
    local minSpeed, maxSpeed = self:GetVoiceSpeedRange()
    if speed < minSpeed then speed = minSpeed end
    if speed > maxSpeed then speed = maxSpeed end
    tts_request.speed = speed

    if #instructions > 0 then
        tts_request.instructions = instructions
    end

    return json.serialize(tts_request)
end

function Player2:ParseTTSResponse(raw, statusCode, _headers, _req, savedPath)
  local code = tonumber(statusCode)
  if code and (code < 200 or code >= 300) then
    return nil, "Player2 TTS request failed (HTTP " .. tostring(code) .. ")."
  end
  if type(raw) ~= "string" or raw == "" then
    return nil, "Player2 TTS returned an empty response."
  end

  local ok, data = pcall(json.parse, raw)
  if not ok or type(data) ~= "table" then
    return nil, "Player2 TTS returned malformed JSON."
  end

  if data.error or data.message then
    local apiError = data.error
    if type(apiError) == "table" then apiError = apiError.message or apiError.code end
    apiError = apiError or data.message or "unknown_error"
    return nil, "Player2 TTS API error: " .. tostring(apiError)
  end

  local base64 = nil
  if type(data.data) == "string" then
    base64 = data.data
  elseif type(data.data) == "table" then
    local item = data.data[1]
    if type(item) == "table" then
      base64 = item.base64 or item.b64 or item.audio
    end
  end
  base64 = base64 or data.audio_base64 or data.audio

  if type(base64) ~= "string" or base64 == "" then
    return nil, "Player2 TTS response contained no audio data."
  end
  base64 = base64:match("base64,(.+)") or base64

  if not CSUtils.TryWriteBytesFromBase64(base64, savedPath) then
    return nil, "Player2 TTS audio data was not valid base64."
  end
  return savedPath, nil
end

-- ----------------------------
-- Validation
-- ----------------------------

-- Removed model requirement.
function Player2:Validate(_params, endpoint, body, headers)
  local purpose = self.purpose

  if not AI_NPC.Config.EnableAPI then
    return false, AI_NPC.Utils.MakeErrorText("API calls are currently disabled.")
  end

  if not endpoint or endpoint == "" then
    local key = self.endpointConfigKey or ("<endpoint for " .. tostring(purpose) .. ">")
    return false, AI_NPC.Utils.MakeErrorText("No API Endpoint has been set (" .. tostring(key) .. "), call will not be executed.")
  end

  if not headers then
    return false, AI_NPC.Utils.MakeErrorText("Player2 auth header missing; call will not be executed.")
  end

  if (purpose == "chat" or purpose == "orders" or purpose == "vision")
      and (not body or body == "") then
    return false, AI_NPC.Utils.MakeErrorText("Request body was empty; call will not be executed.")
  end

  return true, nil
end

function Player2:STTStart(params)
  if Game.IsMultiplayer and SERVER then return end

  local start_endpoint = Player2.Meta.endpoints.stt_start
  local data = json.serialize({ timeout = 30 })
  local headers = self:GetAuthHeader(nil) or {}
  headers["Accept"] = "*/*" 

  --print(tostring(Timer.GetTime()) .. " start")
  local savePath = AI_NPC.Path .. "/Player2_Start_STT.txt"
  Networking.HttpPost(start_endpoint, function(res) print(res) end, data, "application/json", headers, savePath)
end

function Player2:STTStop(params)
  if Game.IsMultiplayer and SERVER then return end

  local outputPath = AI_NPC.Path .. "/Whisper/output.txt"
  local stop_endpoint = Player2.Meta.endpoints.stt_stop
  local headers = self:GetAuthHeader(nil) or {}
  headers["accept"] = "application/json"

  --print(tostring(Timer.GetTime()) .. " stop")
  local savePath = AI_NPC.Path .. "/Player2_Stop_STT.txt"
  Networking.HttpPost(stop_endpoint, function(res) 
    local ok, data = pcall(json.parse, res)
    if not ok then
      Utils.PrintErrorText("Error parsing JSON: " .. tostring(data))
      Utils.PrintErrorText("Raw: " .. tostring(res))
      return
    end

    if data and data.message then 
      Utils.PrintErrorText("API error: " .. tostring(data.message or "unknown_error"))
      return
    end

    if data.text then 
      File.Write(outputPath, data.text)
    end
  end, "", "application/json", headers, savePath)
end

function Player2:LoadVoices(callback)
    -- Voice discovery must follow the selected TTS instance, not whichever
    -- Player2 app happens to be running on the historical default port.
    local voice_endpoint = Player2.BuildEndpoint(self:GetBaseUrl("tts"), "voices")
    local savePath = AI_NPC.Path .. "/HTTP_Voices.txt"

    local function asTable(x)
        return (type(x) == "table") and x or nil
    end

    local function safeGet(obj, key)
        if obj == nil then return nil end
        if type(obj) == "table" then return obj[key] end
        local ok, v = pcall(function() return obj[key] end)
        if ok then return v end
        return nil
    end

    local function titleCaseWords(s)
        s = tostring(s or "")
        s = s:gsub("_", " ")
        return (s:gsub("(%a)([%w']*)", function(a, b)
            return string.upper(a) .. string.lower(b)
        end))
    end

    local function buildDescription(v)
        local gender = titleCaseWords(Utils.JsonStr(safeGet(v, "gender")))
        local lang   = titleCaseWords(Utils.JsonStr(safeGet(v, "language")))

        if gender ~= "" and lang ~= "" then
            return gender .. ", " .. lang .. "."
        elseif gender ~= "" then
            return gender .. "."
        elseif lang ~= "" then
            return lang .. "."
        end

        return "No description."
    end

    Networking.HttpGet(
        voice_endpoint,
        function(res)
            local voices = {
                { Id = "", Name = "None", Description = "No voice." }
            }

            local ok, data = pcall(function()
                return json.parse(res or "")
            end)

            if not ok or type(data) ~= "table" then
                print("[AI_NPC] Player2: Failed to parse voices JSON.")
                if callback then callback(voices) end
                return
            end

            local list = safeGet(data, "voices")
            if type(list) ~= "table" then
                if callback then callback(voices) end
                return
            end

            for _, v in ipairs(list) do
                local id = Utils.JsonStr(safeGet(v, "id"))
                if id ~= "" then
                    local name = Utils.JsonStr(safeGet(v, "name"))
                    if name == "" then name = id end

                    table.insert(voices, {
                        Id = id,
                        Name = name,
                        Description = buildDescription(v),
                    })
                end
            end

            -- Sort the dropdown with None first.
            table.sort(voices, function(a, b)
                if a.Id == "" then return true end
                if b.Id == "" then return false end
                return tostring(a.Name or ""):lower() < tostring(b.Name or ""):lower()
            end)

            if callback then callback(voices) end
        end,
        self:GetAuthHeader(nil),
        savePath
    )
end

Player2._healthSchedules = Player2._healthSchedules or {}
Player2._healthToken = Player2._healthToken or 0

local function configuredProviderIsPlayer2(purpose, config)
  -- Vision deliberately shares the chat provider/profile in this migration.
  local effectivePurpose = purpose == "vision" and "chat" or purpose
  if type(AI_Providers.GetConfiguredProviderId) == "function" then
    local ok, providerId = pcall(AI_Providers.GetConfiguredProviderId,
      effectivePurpose, config)
    return ok and providerId == "Player2"
  end
  local selections = config and config.ProviderSelections
  return type(selections) == "table" and selections[effectivePurpose] == "Player2"
end

local function collectServerHealthBases(config)
  local bases = {}
  local function add(enabled, purpose)
    if enabled and configuredProviderIsPlayer2(purpose, config) then
      local baseUrl = Player2.GetConfiguredBaseUrl(purpose, config)
      bases[baseUrl:lower()] = baseUrl
    end
  end
  add(config.EnableChat, "chat")
  add(config.EnableOrders, "orders")
  add(config.EnableTextToSpeech, "tts")
  add(config.EnableVision or config.EnableBestiaryVisionDescriptions, "vision")
  return bases
end

local function healthSavePath(baseUrl)
  if baseUrl:lower() == Player2.GetDefaultBaseUrl():lower() then
    return AI_NPC.Path .. "/HTTP_Player2_HealthPing.txt"
  end
  local slug = baseUrl:gsub("[^%w]+", "_"):sub(1, 80)
  return AI_NPC.Path .. "/HTTP_Player2_HealthPing_" .. slug .. ".txt"
end

local function startHealthLoop(baseUrl)
  local key = baseUrl:lower()
  if Player2._healthSchedules[key] then return end

  Player2._healthToken = Player2._healthToken + 1
  local token = Player2._healthToken
  Player2._healthSchedules[key] = { token = token, baseUrl = baseUrl }

  local function ping()
    local active = Player2._healthSchedules[key]
    if not active or active.token ~= token then return end
    if not AI_NPC.Config or not AI_NPC.Config.EnableAPI then
      Player2._healthSchedules[key] = nil
      return
    end

    if Networking and type(Networking.HttpGet) == "function" then
      pcall(Networking.HttpGet,
        Player2.BuildEndpoint(baseUrl, "health"),
        function(_res) end,
        { ["player2-game-key"] = Player2.Meta.game_key },
        healthSavePath(baseUrl))
    end

    -- LuaCs Timer.Wait cannot be cancelled, so the token check makes stale
    -- callbacks harmless after Apply changes or disables an endpoint.
    if Timer and type(Timer.Wait) == "function" then
      Timer.Wait(function()
        local current = Player2._healthSchedules[key]
        if current and current.token == token then ping() end
      end, 60 * 1000)
    end
  end

  ping()
end

function Player2:RefreshHealthPings()
  local config = AI_NPC.Config or {}
  local wanted = {}
  local multiplayer = Game and Game.IsMultiplayer
  local singleplayer = Game and Game.IsSingleplayer
  local serverBases = collectServerHealthBases(config)

  if config.EnableAPI then
    if singleplayer or (multiplayer and SERVER) then
      for key, baseUrl in pairs(serverBases) do wanted[key] = baseUrl end
    end

    if config.EnableSpeechToText and configuredProviderIsPlayer2("stt", config) and
        (singleplayer or (multiplayer and not SERVER)) then
      local sttBase = Player2.GetDefaultBaseUrl()
      local sttKey = sttBase:lower()
      local hostClient = multiplayer and not SERVER and Game.Client and Game.Client.IsServerOwner
      -- A listen-server client only suppresses its STT ping when the server is
      -- already pinging that same coordinator; remote service bases do not count.
      if not (hostClient and serverBases[sttKey]) then wanted[sttKey] = sttBase end
    end
  end

  for key, _ in pairs(Player2._healthSchedules) do
    if not wanted[key] then Player2._healthSchedules[key] = nil end
  end
  for key, baseUrl in pairs(wanted) do
    if not Player2._healthSchedules[key] then startHealthLoop(baseUrl) end
  end
  return wanted
end

-- Compatibility entry point used by the loader and existing Options screen.
function Player2:PingHealth()
  return self:RefreshHealthPings()
end

AI_NPC.AI_Providers.Player2 = Player2
return Player2
