--[[
    OpenRouter
--]]

-- Docs: https://openrouter.ai/docs/quickstart

local Base  = AI_NPC.AI_Providers.Base
local OpenAI = AI_NPC.AI_Providers.OpenAI

local OpenRouter = setmetatable({}, { __index = OpenAI })
OpenRouter.__index = OpenRouter

OpenRouter.Meta = {
  id = "OpenRouter",
  displayName = "OpenRouter",
  endpoints = {
    chat   = "https://openrouter.ai/api/v1/chat/completions",
    orders = "https://openrouter.ai/api/v1/chat/completions",
    vision = "https://openrouter.ai/api/v1/chat/completions",
    embeddings = "https://openrouter.ai/api/v1/embeddings"
      --models     = "https://openrouter.ai/api/v1/models",
  },
  capabilities = {
    chat = true,
    orders = true,
    vision = true,
    embeddings = true,
    stt = false,
    tts = false,
    moderation = false,
  },

  allowsCustomEndpoint = false,

  defaults = {
    useApiKey = true,
    useModel  = true,
    moderation = false,
  },
}

-- ----------------------------
-- Construction
-- ----------------------------

function OpenRouter.New(purpose)
  local o = setmetatable(Base.New(purpose), OpenRouter)
  o:Init()
  return o
end

--[[function OpenRouter:GetEndpoint()
  return self:GetEndpointFromConfig()
end

function OpenRouter:GetAuthHeader(_params)
  local key = self.resolvedApiKey
  if not key or key == "" then return nil end
  return { ["Authorization"] = "Bearer " .. key }
end]]--

AI_NPC.AI_Providers.OpenRouter = OpenRouter
return OpenRouter
