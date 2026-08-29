--[[
    Base - Template for other providers. Not usable directly.
--]]

local Utils = AI_NPC.Utils

local Base = {}
Base.__index = Base

Base.Meta = {
    id = "Base",
    displayName = "Base",
    endpoints = {},       -- purpose -> fixed endpoint string
    capabilities = {},    -- purpose -> bool
    defaults = {},        -- UI defaults
    allowsCustomEndpoint = false,
}

-- Empty voice IDs disable TTS, so native providers use this opaque value when
-- their server can synthesize with a provider-selected default voice.
AI_NPC.AI_Providers.DEFAULT_TTS_VOICE_ID = "__ai_npc_provider_default__"

-- ----------------------------
-- Config key lookup tables
-- ----------------------------

AI_NPC.AI_Providers.PurposeToEndpointConfigKey = {
    chat       = "APIEndpoint",
    vision     = "APIEndpoint",
    orders     = "OrdersAPIEndpoint",
    embeddings = "MemoryAPIEndpoint",
    stt        = "SpeechToTextAPIEndpoint",
    tts        = "TextToSpeechAPIEndpoint"
}

AI_NPC.AI_Providers.PurposeToApiKeyConfigKey = {
    chat       = "APIKey",
    vision     = "APIKey",
    orders     = "OrdersAPIKey",
    embeddings = "MemoryAPIKey",
    stt        = "SpeechToTextAPIKey",
    tts        = "TextToSpeechAPIKey",
    moderation = "APIKey",
    images = "APIKey",
}

AI_NPC.AI_Providers.PurposeToModelConfigKey = {
    chat       = "Model",
    vision     = "Model",
    orders     = "OrdersModel",
    embeddings = "MemoryEmbeddingModel",
    stt        = "SpeechToTextModel",
    tts        = "TextToSpeechModel",
    moderation = nil,
}

function AI_NPC.AI_Providers.GetEndpointConfigKeyForPurpose(purpose)
    return AI_NPC.AI_Providers.PurposeToEndpointConfigKey[purpose]
end

function AI_NPC.AI_Providers.GetApiKeyConfigKeyForPurpose(purpose)
    return AI_NPC.AI_Providers.PurposeToApiKeyConfigKey[purpose]
end

function AI_NPC.AI_Providers.GetModelConfigKeyForPurpose(purpose)
    return AI_NPC.AI_Providers.PurposeToModelConfigKey[purpose]
end

-- ----------------------------
-- Provider profile/config helpers
-- ----------------------------

-- Providers may opt into editable endpoints globally (the legacy flag) or
-- only for selected purposes. An explicit per-purpose value takes precedence,
-- which also lets a provider disable one purpose while retaining a global flag.
function AI_NPC.AI_Providers.AllowsCustomEndpoint(meta, purpose)
    if type(meta) ~= "table" then return false end

    local purposeFlags = meta.customEndpointPurposes
    if type(purposeFlags) == "table" and purposeFlags[purpose] ~= nil then
        return purposeFlags[purpose] == true
    end
    return meta.allowsCustomEndpoint == true
end

local function providerSupportsPurpose(Provider, purpose)
    if type(Provider) ~= "table" or type(Provider.Meta) ~= "table" then return false end
    local meta = Provider.Meta
    return (meta.capabilities and meta.capabilities[purpose] == true) or
        (meta.endpoints and meta.endpoints[purpose] ~= nil)
end

function AI_NPC.AI_Providers.GetPurposeProviderSettings(purpose, config, create)
    config = config or AI_NPC.Config
    if type(config) ~= "table" then return nil end
    if type(config.ProviderSettings) ~= "table" then
        if not create then return nil end
        config.ProviderSettings = {}
    end
    if type(config.ProviderSettings[purpose]) ~= "table" then
        if not create then return nil end
        config.ProviderSettings[purpose] = {}
    end
    return config.ProviderSettings[purpose]
end

function AI_NPC.AI_Providers.GetProviderProfile(purpose, providerId, config, create)
    if not providerId or providerId == "" then return nil end
    local purposeSettings = AI_NPC.AI_Providers.GetPurposeProviderSettings(purpose, config, create)
    if not purposeSettings then return nil end
    if type(purposeSettings[providerId]) ~= "table" then
        if not create then return nil end
        purposeSettings[providerId] = {}
    end
    return purposeSettings[providerId]
end

function AI_NPC.AI_Providers.SetSelectedProviderId(purpose, providerId, config)
    config = config or AI_NPC.Config
    if type(config) ~= "table" then return false end
    if type(config.ProviderSelections) ~= "table" then config.ProviderSelections = {} end

    local Provider = AI_NPC.AI_Providers[providerId]
    if not providerSupportsPurpose(Provider, purpose) then return false end
    config.ProviderSelections[purpose] = providerId
    return true
end

function AI_NPC.AI_Providers.GetSelectedProviderId(purpose, config)
    config = config or AI_NPC.Config or {}
    local providerId = type(config.ProviderSelections) == "table" and
        config.ProviderSelections[purpose] or nil

    -- Read the early prototype location as a migration courtesy.
    if not providerId then
        local purposeSettings = AI_NPC.AI_Providers.GetPurposeProviderSettings(purpose, config, false)
        providerId = purposeSettings and purposeSettings._selectedProvider or nil
    end

    local Provider = providerId and AI_NPC.AI_Providers[providerId] or nil
    if providerSupportsPurpose(Provider, purpose) then return providerId end

    -- Vision shares APIEndpoint and its UI selection with chat. Inherit only
    -- when vision has no explicit selection; a saved vision choice (including
    -- an invalid one) must keep the legacy endpoint-inference fallback intact.
    local hasExplicitSelection = providerId ~= nil and providerId ~= ""
    if purpose == "vision" and not hasExplicitSelection then
        local chatProviderId = type(config.ProviderSelections) == "table" and
            config.ProviderSelections.chat or nil
        if not chatProviderId then
            local chatSettings = AI_NPC.AI_Providers.GetPurposeProviderSettings("chat", config, false)
            chatProviderId = chatSettings and chatSettings._selectedProvider or nil
        end

        local ChatProvider = chatProviderId and AI_NPC.AI_Providers[chatProviderId] or nil
        if providerSupportsPurpose(ChatProvider, "vision") then return chatProviderId end
    end
    return nil
end

-- ----------------------------
-- Construction
-- ----------------------------

function Base.New(purpose)
    return setmetatable({
        purpose = purpose,

        endpointConfigKey = AI_NPC.AI_Providers.GetEndpointConfigKeyForPurpose(purpose),
        apiKeyConfigKey   = AI_NPC.AI_Providers.GetApiKeyConfigKeyForPurpose(purpose),
        modelConfigKey    = AI_NPC.AI_Providers.GetModelConfigKeyForPurpose(purpose),

        resolvedEndpoint  = nil,
        resolvedApiKey    = nil,
        resolvedModel     = nil,
    }, Base)
end

function Base:Init()
    -- Resolve endpoint: fixed endpoint unless provider allows custom endpoints.
    local meta = self.Meta or {}
    local fixed = meta.endpoints and meta.endpoints[self.purpose] or nil
    if fixed and not AI_NPC.AI_Providers.AllowsCustomEndpoint(meta, self.purpose) then
        self.resolvedEndpoint = fixed
    else
        local configured = self:GetEndpointFromConfig()
        self.resolvedEndpoint = (configured and configured ~= "") and configured or fixed
    end

    -- Resolve API key/model from config for this purpose.
    if self.apiKeyConfigKey then
        self.resolvedApiKey = AI_NPC.Config[self.apiKeyConfigKey]
    end
    if self.modelConfigKey then
        self.resolvedModel = AI_NPC.Config[self.modelConfigKey]
    end
end

function Base:GetProviderProfile(config, create)
    local providerId = self.Meta and self.Meta.id
    return AI_NPC.AI_Providers.GetProviderProfile(
        self.purpose, providerId, config or AI_NPC.Config, create)
end

function Base:NotImplemented(fnName)
    local pid = (self.Meta and self.Meta.id) or "?"
    Utils.PrintErrorText(string.format("[%s/%s] Not implemented: %s", pid, tostring(self.purpose), tostring(fnName)))
end

-- ----------------------------
-- Resolved getters
-- ----------------------------

function Base:GetEndpointFromConfig()
    local key = self.endpointConfigKey
    return key and AI_NPC.Config[key] or nil
end

function Base:GetEndpoint()
    self:NotImplemented("GetEndpoint")
    return nil
end

function Base:GetAuthHeader(_params)
    self:NotImplemented("GetAuthHeader")
    return nil
end

local TTS_FORMAT_EXTENSIONS = {
    opus = ".opus",
    ogg = ".ogg",
    wav = ".wav",
    mp3 = ".mp3",
    flac = ".flac",
    aac = ".aac",
    m4a = ".m4a",
}

local function normalizeTTSFormatSpec(value)
    if type(value) == "string" then
        local id = value:lower()
        return { id = id, label = value:upper(), requestValue = id,
            extension = TTS_FORMAT_EXTENSIONS[id] or ("." .. id) }
    end
    if type(value) ~= "table" then return nil end
    local id = tostring(value.id or value.format or ""):lower()
    if id == "" then return nil end
    return {
        id = id,
        label = tostring(value.label or id:upper()),
        requestValue = tostring(value.requestValue or value.request_value or id),
        extension = tostring(value.extension or TTS_FORMAT_EXTENSIONS[id] or ("." .. id)),
    }
end

local function getResponseHeader(headers, name)
    if headers == nil then return nil end
    if type(headers) == "table" then
        for key, value in pairs(headers) do
            if tostring(key):lower() == name:lower() then return value end
        end
    end

    -- LuaCs may expose response headers through a userdata indexer instead.
    for _, key in ipairs({ name, name:lower() }) do
        local ok, value = pcall(function() return headers[key] end)
        if ok and value ~= nil then return value end
    end
    return nil
end

local function startsLikeJSON(value)
    if type(value) ~= "string" then return false end
    value = value:gsub("^\239\187\191", "")
    local first = value:match("^%s*([%{%[])")
    return first == "{" or first == "["
end

local function startsLikeTextError(value)
    if type(value) ~= "string" then return false end
    value = value:gsub("^\239\187\191", ""):match("^%s*(.*)") or ""
    local prefix = value:sub(1, 96):lower()
    return prefix:find("<!doctype", 1, true) == 1 or
        prefix:find("<html", 1, true) == 1 or
        prefix:find("<?xml", 1, true) == 1 or
        prefix:find("internal server error", 1, true) == 1 or
        prefix:find("traceback", 1, true) == 1 or
        prefix:match("^error[%s:]") ~= nil
end

local function isTextInsteadOfAudio(raw, headers, savedPath)
    local contentType = tostring(getResponseHeader(headers, "Content-Type") or ""):lower()
    if contentType:find("json", 1, true) or contentType:find("html", 1, true) or
        contentType:find("xml", 1, true) or contentType:find("text/", 1, true) == 1 then
        return true
    end
    if startsLikeJSON(raw) or startsLikeTextError(raw) then return true end

    -- Trust explicit binary media types and avoid loading normal audio back into Lua memory.
    if contentType:find("audio/", 1, true) == 1 or
        contentType:find("application/octet-stream", 1, true) == 1 then
        return false
    end

    -- Some Networking builds only expose a saved response file when savePath is used.
    if savedPath and savedPath ~= "" and File and File.Read then
        local ok, contents = pcall(function() return File.Read(savedPath) end)
        if ok and (startsLikeJSON(contents) or startsLikeTextError(contents)) then return true end
    end
    return false
end

function Base:GetTTSOutputFormatInfo(config)
    local meta = self.Meta or {}
    local supported = {}
    for _, entry in ipairs(meta.ttsOutputFormats or {}) do
        local spec = normalizeTTSFormatSpec(entry)
        if spec then supported[spec.id] = spec end
    end

    local profile = self:GetProviderProfile(config, false)
    local selected = tostring(profile and (profile.outputFormat or profile.output_format) or ""):lower()
    if selected ~= "" and supported[selected] then return supported[selected] end

    local defaultId = tostring(meta.defaultTTSOutputFormat or "opus"):lower()
    if supported[defaultId] then return supported[defaultId] end
    for _, entry in ipairs(meta.ttsOutputFormats or {}) do
        local spec = normalizeTTSFormatSpec(entry)
        if spec then return spec end
    end
    return normalizeTTSFormatSpec(defaultId)
end

function Base:GetTTSOutputFormat(config)
    local spec = self:GetTTSOutputFormatInfo(config)
    return spec and spec.id or "opus"
end

function Base:GetTTSResponseDescriptor(config)
    local spec = self:GetTTSOutputFormatInfo(config)
    return {
        mode = "binary",
        format = spec and spec.id or "opus",
        extension = spec and spec.extension or ".opus",
    }
end

-- ----------------------------
-- Dispatchers
-- ----------------------------

local CHAT_MESSAGE_ROLES = {
    system = true,
    user = true,
    assistant = true,
}

local function copyChatContent(content)
    if type(content) ~= "table" then return tostring(content or "") end
    local copy = {}
    for _, part in ipairs(content) do
        if type(part) == "table" then
            local partCopy = {}
            for key, value in pairs(part) do partCopy[key] = value end
            copy[#copy + 1] = partCopy
        end
    end
    return copy
end

-- Normalize the shared chat contract without mutating the caller's table.
-- `params.messages` takes precedence over the legacy `params.text` prompt.
-- Images belong to the latest user turn, which is the current input for all
-- direct-dialogue and vision callers.
function Base:BuildChatMessages(params)
    params = params or {}
    local messages = {}
    if type(params.messages) == "table" then
        for _, message in ipairs(params.messages) do
            if type(message) == "table" then
                local role = string.lower(tostring(message.role or ""))
                if CHAT_MESSAGE_ROLES[role] then
                    local normalized = {
                        role = role,
                        content = copyChatContent(message.content),
                    }
                    if type(message.name) == "string" and message.name ~= "" then
                        normalized.name = message.name
                    end
                    messages[#messages + 1] = normalized
                end
            end
        end
    end

    if #messages == 0 and type(params.text) == "string" then
        messages[1] = { role = "user", content = params.text }
    end

    local imageBase64 = params.image_b64 or params.png_b64
    if imageBase64 and imageBase64 ~= "" then
        local userIndex = nil
        for index = #messages, 1, -1 do
            if messages[index].role == "user" then
                userIndex = index
                break
            end
        end
        if not userIndex then
            messages[#messages + 1] = { role = "user", content = "" }
            userIndex = #messages
        end

        local current = messages[userIndex]
        local content = current.content
        if type(content) ~= "table" then
            content = { { type = "text", text = tostring(content or "") } }
        end
        content[#content + 1] = {
            type = "image_url",
            image_url = {
                url = "data:" .. tostring(params.image_mime or "image/png") .. ";base64," .. imageBase64,
                detail = "low",
            }
        }
        current.content = content
    end
    return messages
end

-- The ChatGPT subscription bridge currently accepts one textual turn. Keep
-- role boundaries explicit when adapting the shared messages contract to it.
function Base:RenderChatMessages(messages)
    local rendered = {}
    for _, message in ipairs(type(messages) == "table" and messages or {}) do
        local role = CHAT_MESSAGE_ROLES[tostring(message.role or ""):lower()] and
            tostring(message.role):lower() or "user"
        local content = message.content
        local parts = {}
        if type(content) == "table" then
            for _, part in ipairs(content) do
                if type(part) == "table" and part.type == "text" then
                    parts[#parts + 1] = tostring(part.text or "")
                elseif type(part) == "table" and part.type == "image_url" then
                    parts[#parts + 1] = "[image attached to this user message]"
                end
            end
        else
            parts[1] = tostring(content or "")
        end
        rendered[#rendered + 1] = "<" .. role .. ">\n" ..
            table.concat(parts, "\n") .. "\n</" .. role .. ">"
    end
    return table.concat(rendered, "\n\n")
end

function Base:BuildRequestJSON(params)
    local p = self.purpose
    if p == "chat" or p == "orders" or p == "vision" then
        return self:BuildChatRequestJSON(params)
    elseif p == "embeddings" then
        return self:BuildEmbeddingsRequestJSON(params)
    elseif p == "tts" then
        return self:BuildTTSRequestJSON(params)
    elseif p == "stt" then
        return self:BuildSTTRequestJSON(params)
    elseif p == "moderation" then
        return self:BuildModerationRequestJSON(params)
    elseif p == "soundfx" then
        return self:BuildSoundFXRequestJSON(params)
    elseif p == "images" then
        return self:BuildImageRequestJSON(params)
    end
    self:NotImplemented("BuildRequestJSON")
    return nil
end

function Base:ParseResponse(raw)
    local p = self.purpose
    if p == "chat" or p == "orders" or p == "vision" then
        return self:ParseChatResponse(raw)
    elseif p == "embeddings" then
        return self:ParseEmbeddingsResponse(raw)
    elseif p == "tts" then
        return self:ParseTTSResponse(raw)
    elseif p == "stt" then
        return self:ParseSTTResponse(raw)
    elseif p == "moderation" then
        return self:ParseModerationResponse(raw)
    elseif p == "soundfx" then
        return self:ParseSoundFXResponse(raw)
    end
    -- TODO: Parse Moderation Response?
    self:NotImplemented("ParseResponse")
    return nil, "not_implemented"
end

function Base:PrepareRequest(_params)
    self:NotImplemented("PrepareRequest")
    return nil, "not_implemented"
end

-- ----------------------------
-- Request builder stubs
-- ----------------------------

function Base:BuildChatRequestJSON(_params)        self:NotImplemented("BuildChatRequestJSON"); return nil end
function Base:BuildEmbeddingsRequestJSON(_params)  self:NotImplemented("BuildEmbeddingsRequestJSON"); return nil end
function Base:BuildTTSRequestJSON(_params)         self:NotImplemented("BuildTTSRequestJSON"); return nil end
function Base:BuildSTTRequestJSON(_params)         self:NotImplemented("BuildSTTRequestJSON"); return nil end
function Base:BuildModerationRequestJSON(_params)  self:NotImplemented("BuildModerationRequestJSON"); return nil end
function Base:BuildSoundFXRequestJSON(_params)     self:NotImplemented("BuildSoundFXRequestJSON"); return nil end
function Base:BuildImageRequestJSON(_params)     self:NotImplemented("BuildImageRequestJSON"); return nil end

function Base:LoadVoices(callback)
    self:NotImplemented("PrepareRequest")
    return nil, "not_implemented"
end

-- ----------------------------
-- Parser stubs
-- ----------------------------

function Base:ParseChatResponse(_raw)        self:NotImplemented("ParseChatResponse"); return nil, "not_implemented" end
function Base:ParseEmbeddingsResponse(_raw)  self:NotImplemented("ParseEmbeddingsResponse"); return nil, "not_implemented" end
function Base:ParseTTSResponse(raw, statusCode, _headers, req, savedPath)
    local code = tonumber(statusCode)
    if code and (code < 200 or code >= 300) then
        return nil, "TTS request failed (HTTP " .. tostring(code) .. ")."
    end

    local response = type(req) == "table" and req.response or nil
    local mode = response and response.mode or
        ((self.Meta and self.Meta.returnsTTSDirectly) and "binary" or nil)
    if mode ~= "binary" then
        return nil, "Unsupported TTS response mode: " .. tostring(mode or "missing")
    end

    if isTextInsteadOfAudio(raw, _headers, savedPath) then
        return nil, "TTS endpoint returned JSON or text instead of binary audio."
    end

    if not savedPath or savedPath == "" then return nil, "TTS response path is missing" end
    if File and File.Exists and not File.Exists(savedPath) then
        return nil, "TTS response file was not created"
    end
    return {
        kind = "file",
        path = savedPath,
        format = response and response.format or "opus",
    }, nil
end
function Base:ParseSTTResponse(_raw)         self:NotImplemented("ParseSTTResponse"); return nil, "not_implemented" end
function Base:ParseModerationResponse(_raw)  self:NotImplemented("ParseModerationResponse"); return nil, "not_implemented" end
function Base:ParseSoundFXResponse(_raw)     self:NotImplemented("ParseSoundFXResponse"); return nil, "not_implemented" end

-- ----------------------------
-- Validation stub
-- ----------------------------

function Base:Validate(_params, _endpoint, _body, _headers)
    self:NotImplemented("Validate")
    return false, "not_implemented"
end

function AI_NPC.AI_Providers.SendRequest(req, callback, savePath)
    if type(req) ~= "table" or type(callback) ~= "function" then
        return false
    end

    if req.transport ~= "chatgpt_app_server" then
        Networking.HttpPost(req.endpoint, callback, req.body, req.content_type, req.headers, savePath)
        return true
    end

    local provider = AI_NPC.AI_Providers.ChatGPTSubscription
    local emptyResponse = json.serialize({
        choices = {
            { index = 0, message = { role = "assistant", content = "" }, finish_reason = "stop" }
        }
    })

    local function finish(raw)
        raw = tostring(raw or "")
        if savePath and savePath ~= "" then
            File.Write(savePath, raw)
        end

        local ok, parsed = pcall(json.parse, raw)
        if ok and parsed and parsed.ai_npc_bridge_error then
            AI_NPC.Utils.PrintErrorText("ChatGPT subscription request failed: " .. tostring(parsed.ai_npc_bridge_error))
            callback(emptyResponse)
            return
        end
        callback(raw)
    end

    if not provider or type(provider.SendPrompt) ~= "function" then
        AI_NPC.Utils.PrintErrorText("ChatGPT subscription bridge is unavailable.")
        finish(json.serialize({ ai_npc_bridge_error = "ChatGPT subscription bridge is unavailable." }))
        return false
    end

    local ok, started, error = pcall(provider.SendPrompt, req, finish)
    if not ok then
        finish(json.serialize({ ai_npc_bridge_error = tostring(started) }))
        return false
    end
    if started == false then
        finish(json.serialize({ ai_npc_bridge_error = tostring(error or "ChatGPT subscription request could not start.") }))
        return false
    end
    return true
end

-- ----------------------------
-- Provider selection
-- ----------------------------

function AI_NPC.AI_Providers.GetProviderIdForEndpoint(purpose, endpoint)
    for id, Provider in pairs(AI_NPC.AI_Providers) do
        if type(Provider) == "table" and Provider.Meta and Provider.Meta.endpoints then
            local fixedEndpoint = Provider.Meta.endpoints[purpose]
            if fixedEndpoint ~= nil and fixedEndpoint == endpoint then
                return id
            end
        end
    end
    return "OpenAICompatible" -- Default for unknown endpoints.
end

-- Provider identity is persisted independently from editable endpoint text.
-- Endpoint inference remains the migration path for existing configurations.
function AI_NPC.AI_Providers.GetConfiguredProviderId(purpose, config)
    config = config or AI_NPC.Config or {}
    local selected = AI_NPC.AI_Providers.GetSelectedProviderId(purpose, config)
    if selected then return selected end

    local key = AI_NPC.AI_Providers.GetEndpointConfigKeyForPurpose(purpose)
    local endpoint = key and config[key] or nil
    return AI_NPC.AI_Providers.GetProviderIdForEndpoint(purpose, endpoint)
end

function AI_NPC.AI_Providers.GetVisionConfigFingerprint(config)
    config = config or AI_NPC.Config or {}
    local endpoint = tostring(config.APIEndpoint or ""):match("^%s*(.-)%s*$") or ""
    local providerId = AI_NPC.AI_Providers.GetConfiguredProviderId("vision", config)
    -- Player2 vision deliberately shares its selected Chat profile. That
    -- profile can point at a different base URL without changing APIEndpoint,
    -- so include the effective address or a stale successful probe could be
    -- reused for another server.
    if providerId == "Player2" and AI_NPC.AI_Providers.Player2 and
        type(AI_NPC.AI_Providers.Player2.GetConfiguredBaseUrl) == "function"
    then
        local endpointOk, effectiveEndpoint = pcall(
            AI_NPC.AI_Providers.Player2.GetConfiguredBaseUrl, "vision", config)
        if endpointOk and effectiveEndpoint then endpoint = tostring(effectiveEndpoint) end
    end
    local model = providerId == "ChatGPTSubscription"
        and config.ChatGPTSubscriptionChatModel
        or config.Model
    model = tostring(model or ""):match("^%s*(.-)%s*$") or ""
    return table.concat({ "vision-probe-v4", string.lower(providerId), string.lower(endpoint), model }, "|")
end

function AI_NPC.AI_Providers.GetCachedVisionCapability(config)
    config = config or AI_NPC.Config or {}
    local fingerprint = AI_NPC.AI_Providers.GetVisionConfigFingerprint(config)
    local result = tostring(config.ChatVisionTestResult or "")
    if tostring(config.ChatVisionTestFingerprint or "") ~= fingerprint or
        (result ~= "supported" and result ~= "unsupported" and result ~= "error") then
        result = "untested"
    end
    return {
        Fingerprint = fingerprint,
        Result = result,
        Message = result == "untested" and "" or tostring(config.ChatVisionTestMessage or "")
    }
end

function AI_NPC.AI_Providers.CreateForPurpose(purpose)
    local providerId = AI_NPC.AI_Providers.GetConfiguredProviderId(purpose, AI_NPC.Config)
    local Provider = AI_NPC.AI_Providers[providerId] or AI_NPC.AI_Providers.OpenAICompatible

    return Provider.New(purpose)
end

-- ----------------------------
-- TTS Utils
-- ----------------------------

-- Voice speed range helper.
function Base:GetVoiceSpeedRange()
    local meta     = self.Meta or {}
    local range = meta.voice_speed_range

    -- Defaults just incase something isn't setup.
    local minSpeed, maxSpeed = 0.5, 1.5

    if range then
        if range.min ~= nil then
            minSpeed = tonumber(range.min) or minSpeed
        end
        if range.max ~= nil then
            maxSpeed = tonumber(range.max) or maxSpeed
        end
    end

    return minSpeed, maxSpeed
end

-- Get current EventManager intensity.
function AI_NPC.AI_Providers.GetCurrentIntensity()
    if not Game or not Game.GameSession or not Game.GameSession.EventManager then
        return 0.0
    end

    if not AI_NPC.Config.EnableTTSIntensityModifiers then
        return 0.0
    end

    local ok, value = pcall(function()
        return Game.GameSession.EventManager.CurrentIntensity
    end)

    if not ok or type(value) ~= "number" then
        return 0.0
    end

    if value < 0 then
        return 0.0
    elseif value > 1 then
        return 1.0
    end

    return value
end

-- Apply intensity to voice speed and add TTS instructions.
function AI_NPC.AI_Providers.ApplyIntensityToVoice(baseSpeed, baseInstructions)
    local intensity = AI_NPC.AI_Providers.GetCurrentIntensity()
    Utils.PrintDebugInfo("Intensity: " .. tostring(intensity), "DebugTTS")
    
    local speedMult
    local extraInstr = nil

    if intensity >= 0.75 then
        speedMult = 1.15
        extraInstr = "The situation is extremely intense and dangerous. " ..
                     "Speak quickly, with urgency and stress in your voice."
    elseif intensity >= 0.4 then
        speedMult = 1.10
        extraInstr = "The situation is tense. Speak a bit faster and more urgent than normal."
    else
        speedMult = 1.0
    end

    local finalSpeed = (baseSpeed or 1.0) * speedMult

    local finalInstructions = baseInstructions
    if extraInstr then
        if finalInstructions and #finalInstructions > 0 then
            finalInstructions = finalInstructions .. " " .. extraInstr
        else
            finalInstructions = extraInstr
        end
    end

    return finalSpeed, finalInstructions
end

AI_NPC.AI_Providers.Base = Base
return Base
