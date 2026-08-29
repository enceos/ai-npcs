--[[
    ElevenLabs - High quality TTS and STT provider.
--]]

local AI_Providers = AI_NPC.AI_Providers
local Base = AI_NPC.AI_Providers.Base
local Utils = AI_NPC.Utils

local ElevenLabs = setmetatable({}, { __index = Base })
ElevenLabs.__index = ElevenLabs

ElevenLabs.Meta = {
    id = "ElevenLabs",
    displayName = "ElevenLabs",
    endpoints = {
        tts     = "https://api.elevenlabs.io/v1/text-to-speech", -- Needs voice ID appended to the end.
        soundfx = "https://api.elevenlabs.io/v1/sound-generation",
        stt     = "https://api.elevenlabs.io/v1/speech-to-text",
        voices  = "https://api.elevenlabs.io/v2/voices",
    },
    capabilities = {
        tts = true,
        soundfx = true,
        stt = true,
        chat = false,
        orders = false,
        vision = false,
        embeddings = false,
        moderation = false,
    },
    defaults = {
        useModel = true,
        useApiKey = true,
        moderation = false,
    },
    defaultModels = {
        stt = "scribe_v2",
        tts = "eleven_flash_v2_5",
    },
    allowsCustomEndpoint = false,
    returnsTTSDirectly = true,
    ttsOutputFormats = {
        { id = "opus", label = "Opus", requestValue = "opus_48000_32", extension = ".opus" },
        { id = "mp3", label = "MP3", requestValue = "mp3_44100_128", extension = ".mp3" },
    },
    defaultTTSOutputFormat = "opus",
    ttsControls = { speed = true, instructions = false, voicesEndpoint = false, customVoices = false },
    voice_speed_range = { min = 0.7, max = 1.2 }
}

-- ----------------------------
-- Construction
-- ----------------------------

function ElevenLabs.New(purpose)
    local o = setmetatable(Base.New(purpose), ElevenLabs)
    o:Init()
    return o
end

function ElevenLabs:GetAuthHeader(_params)
    local key = self.resolvedApiKey
    if key and #key > 0 then
        return { ["xi-api-key"] = key }
    end
    return nil
end

function ElevenLabs:GetEndpoint()
    return self.resolvedEndpoint
end

function ElevenLabs:PrepareRequest(params)
    params = params or {}

    local purpose = self.purpose
    local headers = self:GetAuthHeader(params)
    local endpoint = self:GetEndpoint()

    if not AI_NPC.Config.EnableAPI then
        return nil, "API disabled"
    end
    if not headers then
        return nil, "Missing ElevenLabs API key"
    end
    if not endpoint or endpoint == "" then
        return nil, "Missing ElevenLabs endpoint"
    end

    -- -------------------------
    -- TTS
    -- -------------------------
    if purpose == "tts" then
        local voice_id = params.voice or params.voice_id
        local text = params.input or params.text
        if not voice_id or voice_id == "" then
            return nil, "Missing voice_id for ElevenLabs TTS"
        end
        if not text or text == "" then
            return nil, "Missing input text for ElevenLabs TTS"
        end

        local formatSpec = self:GetTTSOutputFormatInfo()
        local output_format = params.output_format or
            (formatSpec and formatSpec.requestValue) or "opus_48000_32"
        local url = endpoint .. "/" .. voice_id .. "?output_format=" .. output_format

        local bodyTbl = {
            text = text,
        }

        -- Use the configured model or this provider's TTS default.
        local model_id = params.model_id or self.resolvedModel
        if not model_id or model_id == "" then
            model_id = self.Meta.defaultModels and self.Meta.defaultModels.tts
        end
        if model_id and model_id ~= "" then
            bodyTbl.model_id = model_id
        end

        -- Optional voice settings.
        if params.voice_settings then
            bodyTbl.voice_settings = params.voice_settings
        else
            bodyTbl.voice_settings = {
                stability = params.stability or 0.25,
                similarity_boost = params.similarity_boost or 0.75,
            }
        end

        local speed = tonumber(params.speed) or 1.0
        local instructions = params.instructions or "" -- Unused in ElevenLabs.

        if AI_NPC.Config.EnableTTSIntensityModifiers then
            speed, instructions = AI_Providers.ApplyIntensityToVoice(speed, instructions)
        end

        -- Ensure speed is within supported range.
        local minSpeed, maxSpeed = self:GetVoiceSpeedRange()
        if speed < minSpeed then speed = minSpeed end
        if speed > maxSpeed then speed = maxSpeed end
        bodyTbl.voice_settings.speed = speed

        if params.language_code and params.language_code ~= "" then
            bodyTbl.language_code = params.language_code
        end

        return {
            endpoint = url,
            headers = headers,
            content_type = "application/json",
            body = json.serialize(bodyTbl),
            response = self:GetTTSResponseDescriptor(),
        }, nil
    end

    -- -------------------------
    -- Sound effects
    -- -------------------------
    if purpose == "soundfx" then
        local text = params.input or params.text
        if not text or text == "" then
            return nil, "Missing input text for ElevenLabs SoundFX"
        end

        local bodyTbl = {
            text = text,
            output_format = params.output_format or "opus_48000_32",
            prompt_influence = params.prompt_influence or 0.3,
        }
        if params.duration_seconds ~= nil then
            bodyTbl.duration_seconds = params.duration_seconds
        elseif params.duration ~= nil then
            bodyTbl.duration_seconds = params.duration
        end

        return {
            endpoint = endpoint,
            headers = headers,
            content_type = "application/json",
            body = json.serialize(bodyTbl),
        }, nil
    end

    -- -------------------------
    -- Speech-to-text
    -- -------------------------
    if purpose == "stt" then
        return self:BuildRequestJSON(params)
    end

    self:NotImplemented("PrepareRequest(" .. tostring(purpose) .. ")")
    return nil, "not_implemented"
end

function ElevenLabs:BuildSTTRequestJSON(params)
    params = params or {}

    local endpoint = self:GetEndpoint()
    local headers = self:GetAuthHeader(params)
    if not endpoint or endpoint == "" then return nil, "Missing ElevenLabs STT endpoint" end
    if not headers then return nil, "Missing ElevenLabs API key" end

    local model_id = self.resolvedModel
    if not model_id or model_id == "" then
        model_id = self.Meta.defaultModels and self.Meta.defaultModels.stt
    end
    if not model_id or model_id == "" then
        return nil, "Missing ElevenLabs STT model_id"
    end

    local fields = { model_id = model_id }
    if params.language and params.language ~= "" then
        fields.language_code = params.language
    end

    return {
        kind = "multipart",
        method = "POST",
        endpoint = endpoint,
        headers = headers,
        accept = "application/json",

        multipart = {
            fields = fields,
            file = {
                fieldName = "file",
                mimeType  = "audio/wav",
            },
        },

        response = {
            jsonField = "text",
        },
    }, nil
end

function ElevenLabs:LoadVoices(callback)
    -- Not using multiple pages, so adding ?page_size=100 allows 
    -- pulling the maximum number of voices from one request.
    local voice_endpoint = ElevenLabs.Meta.endpoints.voices .. "?page_size=100"
    local savePath = AI_NPC.Path .. "/HTTP_Voices.txt"

    -- Helper functions to extract data.
    local function asTable(x)
        return (type(x) == "table") and x or nil
    end

    local function safeGet(t, k)
        t = asTable(t)
        return t and t[k] or nil
    end

    local function labelGet(labels, key)
        if labels == nil then return "" end

        if type(labels) == "table" then
            return Utils.JsonStr(labels[key])
        end

        local ok, v = pcall(function() return labels[key] end)
        if ok then return Utils.JsonStr(v) end
        return ""
    end

    -- Function to build a description from a voice's labels.
    -- Used if no description is available.
    local function buildDescFromLabels(labels)
        if labels == nil then return "" end

        local parts = {}

        local gender  = labelGet(labels, "gender")
        local accent  = labelGet(labels, "accent")
        local age     = labelGet(labels, "age")
        local usecase = labelGet(labels, "use_case")
        local lang    = labelGet(labels, "language")
        local style   = labelGet(labels, "style")
        local vibe    = labelGet(labels, "descriptive")

        if gender ~= "" then table.insert(parts, gender) end
        if accent ~= "" then table.insert(parts, accent .. " accent") end
        if age ~= "" then table.insert(parts, age) end
        if usecase ~= "" then table.insert(parts, usecase) end
        if lang ~= "" then table.insert(parts, lang) end
        if style ~= "" then table.insert(parts, style) end
        if vibe ~= "" then table.insert(parts, vibe) end

        local summary = table.concat(parts, ", ")

        -- Treat labels.description as a mood tag and append it.
        local mood = labelGet(labels, "description")
        if mood ~= "" then
            if summary ~= "" then return summary .. "; " .. mood end
            return mood
        end

        return summary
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
                print("[AI_NPC] ElevenLabs: Failed to parse voices JSON.")
                if callback then callback(voices) end
                return
            end

            local list = data.voices
            if type(list) ~= "table" then
                if callback then callback(voices) end
                return
            end

            for _, v in ipairs(list) do
                local id = Utils.JsonStr(safeGet(v, "voice_id"))
                if id ~= "" then
                    local sharing = asTable(safeGet(v, "sharing"))

                    local name = Utils.JsonStr(
                        safeGet(v, "name")
                        or safeGet(sharing, "name")
                        or id
                    )

                    -- Description priority
                    local desc = Utils.JsonStr(
                        safeGet(v, "description")
                        or safeGet(sharing, "description")
                    )

                    -- If still empty, synthesize from labels
                    if desc == "" then
                        local labels = asTable(safeGet(v, "labels")) or asTable(safeGet(sharing, "labels"))

                        if desc == "" then
                            local labels = safeGet(v, "labels") or safeGet(sharing, "labels")
                            desc = buildDescFromLabels(labels)
                        end
                    end

                    if desc == "" then desc = "No description." end

                    table.insert(voices, {
                        Id = id,
                        Name = name,
                        Description = desc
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

AI_NPC.AI_Providers.ElevenLabs = ElevenLabs
return ElevenLabs
