--[[
    Gemini
--]]

-- Docs: https://ai.google.dev/gemini-api/docs/openai

local Base   = AI_NPC.AI_Providers.Base
local OpenAI = AI_NPC.AI_Providers.OpenAI

local Gemini = setmetatable({}, { __index = OpenAI })
Gemini.__index = Gemini

Gemini.Meta = {
    id = "Gemini",
    displayName = "Google Gemini",

    endpoints = {
        chat       = "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions",
        orders     = "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions",
        vision     = "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions",
        embeddings = "https://generativelanguage.googleapis.com/v1beta/openai/embeddings",
       -- models     = "https://generativelanguage.googleapis.com/v1beta/openai/models",
    },

    capabilities = {
        chat = true,
        orders = true,
        vision = true,
        embeddings = true,
        moderation = false,
        stt = false,
        tts = false,
    },

    defaults = {
        useModel = true,
        useApiKey = true,
        moderation = false,
    },

    allowsCustomEndpoint = false,
}

-- ----------------------------
-- Construction
-- ----------------------------

function Gemini.New(purpose)
    local o = setmetatable(Base.New(purpose), Gemini)
    o:Init()
    return o
end

--[[function Gemini:ListModels()
    local endpoint = self.Meta.endpoints.models
    local headers = self:GetAuthHeader(nil)
    if not endpoint or not headers then
        return nil, "missing_endpoint_or_auth"
    end

    local result = nil
    local err = nil

    Networking.HttpGet(endpoint,
        function(res)
            local ok, data = pcall(json.parse, res)
            if not ok then
                err = "json_parse_error"
                return
            end
            if data and data.error then
                err = "api_error:" .. tostring(data.error.message or "unknown")
                return
            end

            local out = {}
            if data and data.data then
                for _, m in ipairs(data.data) do
                    if m and m.id then table.insert(out, m.id) end
                end
            end
            result = out
        end,
        headers,
        nil
    )

    return result, err
end]]--

AI_NPC.AI_Providers.Gemini = Gemini
return Gemini
