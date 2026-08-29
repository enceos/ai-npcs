--[[
    OpenAI - purpose-bound provider
--]]

local Utils = AI_NPC.Utils
local AI_Providers = AI_NPC.AI_Providers
local Base = AI_NPC.AI_Providers.Base
local OpenAI = setmetatable({}, { __index = Base })
OpenAI.__index = OpenAI

OpenAI.Meta = {
    id = "OpenAI",
    displayName = "OpenAI",
    endpoints = {
        chat       = "https://api.openai.com/v1/chat/completions",
        orders     = "https://api.openai.com/v1/chat/completions",
        vision     = "https://api.openai.com/v1/chat/completions",
        embeddings = "https://api.openai.com/v1/embeddings",
        stt        = "https://api.openai.com/v1/audio/transcriptions",
        tts        = "https://api.openai.com/v1/audio/speech",
        images     = "https://api.openai.com/v1/images/generations",
        moderation = "https://api.openai.com/v1/moderations",
    },
    capabilities = {
        chat = true,
        orders = true,
        vision = true,
        embeddings = true,
        moderation = true,
        stt = true,
        tts = true,
        images = true
    },
    defaults = {
        useModel = true,
        useApiKey = true,
        moderation = false,
    },
    allowsCustomEndpoint = false,
    returnsTTSDirectly = true,
    ttsOutputFormats = {
        { id = "opus", label = "Opus", extension = ".opus" },
        { id = "mp3",  label = "MP3",  extension = ".mp3" },
        { id = "wav",  label = "WAV",  extension = ".wav" },
        { id = "flac", label = "FLAC", extension = ".flac" },
        { id = "aac",  label = "AAC",  extension = ".aac" },
    },
    defaultTTSOutputFormat = "opus",
    ttsControls = { speed = true, instructions = true, voicesEndpoint = false, customVoices = false },
    voice_speed_range = { min = 0.25, max = 4.0 }
}

-- ----------------------------
-- Construction
-- ----------------------------

function OpenAI.New(purpose)
    local o = setmetatable(Base.New(purpose), OpenAI)
    o:Init()
    return o
end

-- Resolved endpoint from Init
function OpenAI:GetEndpoint()
    return self.resolvedEndpoint
end

-- Resolved key from Init
function OpenAI:GetAuthHeader(_params)
    local key = self.resolvedApiKey
    if key and #key > 0 then
        return { ["Authorization"] = "Bearer " .. key }
    end
    return nil
end

function OpenAI:PrepareRequest(params)
    params = params or {}
    local purpose = self.purpose

    if purpose == "stt" then
        return self:BuildRequestJSON(params)
    else
        local endpoint = self:GetEndpoint()
        local headers  = self:GetAuthHeader(params)
        local body     = self:BuildRequestJSON(params)

        local ok, err = self:Validate(params, endpoint, body, headers)
        if not ok then
            return nil, err
        end

        local req = {
            endpoint = endpoint,
            headers = headers,
            body = body,
            content_type = "application/json",
        }
        if purpose == "tts" then req.response = self:GetTTSResponseDescriptor() end
        return req, nil
    end
end

-- ----------------------------
-- Builders
-- ----------------------------

function OpenAI:BuildChatRequestJSON(params)
    params = params or {}

    local userModel = params.model or self.resolvedModel
    if not userModel or userModel == "" then
        return nil
    end

    local data = {
        model = userModel,
        messages = self:BuildChatMessages(params)
    }
	if type(params.response_format) == "table" then
		data.response_format = params.response_format
	end

    if string.find(userModel, "gpt%-5") then
        data.reasoning_effort = "low" -- minimal, low, medium, high
        data.verbosity = "low"
    else
        data.temperature = params.temperature or 0.7
    end

    return json.serialize(data)
end

function OpenAI:BuildEmbeddingsRequestJSON(params)
    params = params or {}
    local dims = tonumber(AI_NPC.Config.MemoryVectorDimensions) or 256

    local model = params.model or self.resolvedModel
    if not model or model == "" then
        return nil
    end

    return json.serialize({
        input = params.input,
        model = model,
        dimensions = dims
    })
end

function OpenAI:BuildModerationRequestJSON(params)
    params = params or {}

    return json.serialize({
        input = params.input
    })
end

function OpenAI:BuildTTSRequestJSON(params)
    params = params or {}

    local model = params.model or self.resolvedModel
    local isOpenAICompatible = self.Meta and self.Meta.id == "OpenAICompatible"
    if (not model or model == "") and not isOpenAICompatible then
        return nil
    end

    local formatSpec = self:GetTTSOutputFormatInfo()
    local tts_request = {
        input = params.input,
        voice = params.voice,
        response_format = formatSpec and formatSpec.requestValue or "opus",
    }
    if model and model ~= "" then tts_request.model = model end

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

function OpenAI:BuildSTTRequestJSON(params)
    params = params or {}
    local endpoint = self:GetEndpoint()
    local headers = self:GetAuthHeader(params)
    local isOpenAICompatible = self.Meta and self.Meta.id == "OpenAICompatible"
    if not endpoint or endpoint == "" then return nil, "Missing OpenAI STT endpoint" end
    if not headers and not isOpenAICompatible then return nil, "Missing OpenAI STT API key" end

    local model = self.resolvedModel
    if (not model or model == "") and not isOpenAICompatible then
        return nil, "Missing OpenAI STT model_id"
    end

    local fields = {
        response_format = "text",
    }
    if model and model ~= "" then
        fields.model = model
    end

    if params.language and params.language ~= "" then
        fields.language = params.language
    end
    if params.temperature ~= nil then
        fields.temperature = params.temperature
    end
    if params.prompt and params.prompt ~= "" then
        fields.prompt = params.prompt
        if isOpenAICompatible then
            fields.initial_prompt = params.prompt
        end
    end

    return {
        kind = "multipart",
        method = "POST",
        endpoint = endpoint,
        headers = headers,
        accept = "text/plain",
        multipart = {
            fields = fields,
            file = {
                fieldName = "file",
                --fileName  = params.file_name,
                mimeType  = "audio/wav",
            },
        },
    }, nil
end

function OpenAI:BuildImageRequestJSON(params)
    params = params or {}
    local data = {
        model = "gpt-image-1-mini",
        prompt = params.prompt,
        quality = "low",
        size = "1024x1024",
        background = "transparent"
    }

    return json.serialize(data)
end

-- ----------------------------
-- Parsers
-- ----------------------------

function OpenAI:ParseChatResponse(raw)
    local purpose = self.purpose
    local ok, data = pcall(json.parse, raw)
    
    if not ok then
        Utils.PrintErrorText("Error parsing " .. purpose .. " JSON: " .. tostring(data))
        Utils.PrintErrorText("Raw: " .. tostring(raw))
        return nil
    end

    if data and data.error then
        Utils.PrintErrorText(purpose .. " API error: " .. tostring(data.error.message or "unknown_error"))
        return nil
    end

    local content = ""
    if data.choices and data.choices[1] and data.choices[1].message then
        content = data.choices[1].message.content or ""
    end

    local endpoint = self:GetEndpoint() or "<unknown>"
    if AI_NPC.Globals and AI_NPC.Globals.tokens_used_this_session and data.usage
        and data.usage.prompt_tokens and data.usage.completion_tokens then
        local total = data.usage.prompt_tokens + data.usage.completion_tokens
        AI_NPC.Globals.tokens_used_this_session[endpoint] =
            (AI_NPC.Globals.tokens_used_this_session[endpoint] or 0) + total
        print("Total for " .. endpoint .. ": " .. tostring(AI_NPC.Globals.tokens_used_this_session[endpoint]))
    end

    return content
end

function OpenAI:ParseEmbeddingsResponse(raw)
    local ok, data = pcall(json.parse, raw)
    if not ok then
        AI_NPC.Utils.PrintErrorText("Error parsing embeddings JSON: " .. tostring(data))
        AI_NPC.Utils.PrintErrorText("Raw: " .. tostring(raw))
        return nil, "json_parse_error"
    end

    if data and data.error then
        local msg = data.error.message or "unknown_error"
        AI_NPC.Utils.PrintErrorText("Embeddings API error: " .. tostring(msg))
        return nil, "api_error:" .. tostring(msg)
    end

    local emb = data.data and data.data[1] and data.data[1].embedding
    if not emb then
        return nil, "missing_embedding"
    end

    local endpoint = self:GetEndpoint() or "<unknown>"
    if AI_NPC.Globals and AI_NPC.Globals.tokens_used_this_session and data.usage and data.usage.prompt_tokens then
        AI_NPC.Globals.tokens_used_this_session[endpoint] =
            (AI_NPC.Globals.tokens_used_this_session[endpoint] or 0) + data.usage.prompt_tokens
    end

    return emb, nil
end

function OpenAI:LoadVoices(callback)
    local voices = {
        { Id = "",        Name = "None",    Description = "No voice." },

        { Id = "alloy",   Name = "alloy",   Description = "Male, neutral and balanced; good all-purpose default." },
        { Id = "ash",     Name = "ash",     Description = "Male, crisp and direct; clear diction and punch." },
        { Id = "ballad",  Name = "ballad",  Description = "Male, melodic and smooth; great for narration." },
        { Id = "coral",   Name = "coral",   Description = "Female, warm and bright; friendly and approachable." },
        { Id = "echo",    Name = "echo",    Description = "Male, resonant and upbeat; conversational energy." },
        { Id = "fable",   Name = "fable",   Description = "Male, gentle storyteller vibe; softer narrative cadence." },
        { Id = "nova",    Name = "nova",    Description = "Female, lively assistant style; expressive and responsive." },
        { Id = "onyx",    Name = "onyx",    Description = "Male, deep and authoritative; confident announcement tone." },
        { Id = "sage",    Name = "sage",    Description = "Male, calm and measured; steady and informative." },
        { Id = "shimmer", Name = "shimmer", Description = "Female, soft and soothing; calming delivery." },
        { Id = "verse",   Name = "verse",   Description = "Male, versatile and expressive; good for character reads." },

        { Id = "marin",   Name = "marin",   Description = "Female, most natural-sounding; recommended for best quality." },
        { Id = "cedar",   Name = "cedar",   Description = "Male, most natural-sounding; recommended for best quality." },
    }

    if callback then callback(voices) end
end

-- ----------------------------
-- Validation
-- ----------------------------

function OpenAI:Validate(_params, endpoint, body, headers)
    local purpose = self.purpose

    if not AI_NPC.Config.EnableAPI then
        return false, AI_NPC.Utils.MakeErrorText("API calls are currently disabled.")
    end

    if not endpoint or endpoint == "" then
        local key = self.endpointConfigKey or ("<endpoint for " .. tostring(purpose) .. ">")
        return false, AI_NPC.Utils.MakeErrorText("No API Endpoint has been set (" .. tostring(key) .. "), call will not be executed.")
    end

    if not headers then
        return false, AI_NPC.Utils.MakeErrorText("No API Key has been set (or provider did not build auth header), call will not be executed.")
    end

    if self.modelConfigKey then
        if not self.resolvedModel or #self.resolvedModel == 0 then
            return false, AI_NPC.Utils.MakeErrorText("No Model has been set, call will not be executed.")
        end
    end

    if (purpose == "chat" or purpose == "orders" or purpose == "vision" or purpose == "embeddings" or purpose == "tts" or purpose == "images")
        and (not body or body == "") then
        return false, AI_NPC.Utils.MakeErrorText("Request body was empty; call will not be executed.")
    end

    return true, nil
end

AI_NPC.AI_Providers.OpenAI = OpenAI
return OpenAI
