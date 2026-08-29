--[[
    DeepSeek
--]]

-- Docs: https://api-docs.deepseek.com/

local Base   = AI_NPC.AI_Providers.Base
local OpenAI = AI_NPC.AI_Providers.OpenAI

local DeepSeek = setmetatable({}, { __index = OpenAI })
DeepSeek.__index = DeepSeek

DeepSeek.Meta = {
    id = "DeepSeek",
    displayName = "DeepSeek",

    endpoints = {
        chat       = "https://api.deepseek.com/v1/chat/completions",
        orders     = "https://api.deepseek.com/v1/chat/completions",
    },

    capabilities = {
        chat = true,
        orders = true,
        vision = false,
        embeddings = false,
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

function DeepSeek.New(purpose)
    local o = setmetatable(Base.New(purpose), DeepSeek)
    o:Init()
    return o
end

AI_NPC.AI_Providers.DeepSeek = DeepSeek
return DeepSeek