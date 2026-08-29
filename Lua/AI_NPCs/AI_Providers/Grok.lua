--[[
    Grok (xAI)
--]]

-- Docs: https://docs.x.ai/

local Base   = AI_NPC.AI_Providers.Base
local OpenAI = AI_NPC.AI_Providers.OpenAI

local Grok = setmetatable({}, { __index = OpenAI })
Grok.__index = Grok

Grok.Meta = {
    id = "Grok",
    displayName = "Grok (xAI)",
    endpoints = {
        chat   = "https://api.x.ai/v1/chat/completions",
        orders = "https://api.x.ai/v1/chat/completions",
        vision = "https://api.x.ai/v1/chat/completions",
        --models = "https://api.x.ai/v1/models",
    },

    capabilities = {
        chat = true,
        orders = true,
        vision = true,
        embeddings = false,
        moderation = false,
        stt = false,
        tts = false,
        soundfx = false,
    },

    -- UI / default behavior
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

function Grok.New(purpose)
  local o = setmetatable(Base.New(purpose), Grok)
  o:Init()
  return o
end

AI_NPC.AI_Providers.Grok = Grok
return Grok