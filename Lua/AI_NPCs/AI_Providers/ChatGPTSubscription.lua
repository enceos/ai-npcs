local Base = AI_NPC.AI_Providers.Base
local OpenAI = AI_NPC.AI_Providers.OpenAI
local ChatGPTSubscription = setmetatable({}, { __index = OpenAI })
ChatGPTSubscription.__index = ChatGPTSubscription

local bridge = nil
pcall(function()
    LuaUserData.RegisterType("AI_NPCs.ChatGPTAppServerBridge")
    bridge = LuaUserData.CreateStatic("AI_NPCs.ChatGPTAppServerBridge", true)
end)

local BRIDGE_PROTOCOL = "ai_npc_chatgpt_bridge_v1"
local REFRESH_REQUEST = "ai_npc_chatgpt_refresh_v1"
local REFRESH_RESPONSE = "ai_npc_chatgpt_refresh_result_v1"
local remote = {
    status = "ChatGPT server connection has not been checked.",
    modelsStatus = "Models have not been loaded.",
    compatibility = "Server compatibility has not been checked.",
    models = "",
    loading = false,
    generation = 0,
    callbacks = {}
}

ChatGPTSubscription.Meta = {
    id = "ChatGPTSubscription",
    displayName = "ChatGPT Codex",
    endpoints = {
        chat = "chatgpt-subscription://app-server",
        orders = "chatgpt-subscription://app-server",
        vision = "chatgpt-subscription://app-server",
    },
    capabilities = {
        chat = true,
        orders = true,
        vision = true,
    },
    defaults = {
        useModel = false,
        useApiKey = false,
        moderation = false,
    },
    allowsCustomEndpoint = false,
}

ChatGPTSubscription.Bridge = bridge

function ChatGPTSubscription.IsAvailable()
    return bridge ~= nil
end

local function UsesRemoteServerBridge()
    return CLIENT and Game.IsMultiplayer
end

local function BridgeText(propertyName, fallback)
    if not bridge then return fallback end
    local ok, value = pcall(function()
        if propertyName == "StatusText" then return bridge.StatusText end
        if propertyName == "ModelStatusText" then return bridge.ModelStatusText end
        if propertyName == "CompatibilityStatusText" then return bridge.CompatibilityStatusText end
        if propertyName == "ModelsJson" then return bridge.ModelsJson end
    end)
    if not ok or value == nil or tostring(value) == "" then return fallback end
    return tostring(value)
end

function ChatGPTSubscription.GetStatusText()
    if UsesRemoteServerBridge() then return remote.status end
    return BridgeText("StatusText", "ChatGPT bridge unavailable.")
end

function ChatGPTSubscription.GetModelStatusText()
    if UsesRemoteServerBridge() then return remote.modelsStatus end
    return BridgeText("ModelStatusText", "Models have not been loaded.")
end

function ChatGPTSubscription.GetCompatibilityStatusText()
    if UsesRemoteServerBridge() then return remote.compatibility end
    return BridgeText("CompatibilityStatusText", "Compatibility has not been checked.")
end

function ChatGPTSubscription.GetModelsJson()
    if UsesRemoteServerBridge() then return remote.models end
    return BridgeText("ModelsJson", "")
end

local function FinishRemoteRefresh()
    remote.loading = false
    local callbacks = remote.callbacks
    remote.callbacks = {}
    for _, callback in ipairs(callbacks) do pcall(callback) end
end

function ChatGPTSubscription.RefreshModels(onDone)
    if UsesRemoteServerBridge() then
        if type(onDone) == "function" then table.insert(remote.callbacks, onDone) end
        if remote.loading then return true end

        remote.loading = true
        remote.generation = remote.generation + 1
        local generation = remote.generation
        local message = Networking.Start(REFRESH_REQUEST)
        message.WriteString(BRIDGE_PROTOCOL)
        Networking.Send(message)
        Timer.Wait(function()
            if remote.loading and remote.generation == generation then
                remote.status = "The server did not answer the ChatGPT compatibility handshake."
                remote.modelsStatus = "A compatible AI NPCs server build is required."
                remote.compatibility = remote.modelsStatus
                remote.models = ""
                FinishRemoteRefresh()
            end
        end, 30000)
        return true
    end

    if not bridge then
        if type(onDone) == "function" then onDone() end
        return false
    end
    bridge.RefreshModels(function()
        if type(onDone) == "function" then onDone() end
    end)
    return true
end

function ChatGPTSubscription.RefreshStatus(onDone)
    return ChatGPTSubscription.RefreshModels(onDone)
end

function ChatGPTSubscription.New(purpose)
    local provider = setmetatable(Base.New(purpose), ChatGPTSubscription)
    provider:Init()
    return provider
end

function ChatGPTSubscription:GetEndpoint()
    return self.resolvedEndpoint
end

function ChatGPTSubscription:PrepareRequest(params)
    params = params or {}
    if not AI_NPC.Config.EnableAPI then
        return nil, AI_NPC.Utils.MakeErrorText("AI calls are currently disabled.")
    end
    if not bridge then
        return nil, AI_NPC.Utils.MakeErrorText("ChatGPT subscription bridge is unavailable on the server.")
    end
    if self.purpose ~= "chat" and self.purpose ~= "orders" and self.purpose ~= "vision" then
        return nil, AI_NPC.Utils.MakeErrorText("The ChatGPT subscription provider does not support " .. tostring(self.purpose) .. ".")
    end
    local hasExplicitMessages = type(params.messages) == "table" and #params.messages > 0
    local messages = self:BuildChatMessages(params)
    local prompt = hasExplicitMessages and self:RenderChatMessages(messages) or params.text
    if type(prompt) ~= "string" or prompt == "" then
        return nil, AI_NPC.Utils.MakeErrorText("The ChatGPT request prompt was empty.")
    end

    local isOrders = self.purpose == "orders"
    local modelKey = isOrders and "ChatGPTSubscriptionOrdersModel" or "ChatGPTSubscriptionChatModel"
    local effortKey = isOrders and "ChatGPTSubscriptionOrdersReasoningEffort" or "ChatGPTSubscriptionChatReasoningEffort"
    local serviceTierKey = isOrders and "ChatGPTSubscriptionOrdersServiceTier" or "ChatGPTSubscriptionChatServiceTier"

    local imageBase64 = params.image_b64 or params.png_b64 or ""
    if imageBase64 ~= "" and params.image_mime and not string.find(imageBase64, "^data:") then
        imageBase64 = "data:" .. params.image_mime .. ";base64," .. imageBase64
    end

    return {
        endpoint = self:GetEndpoint(),
        transport = "chatgpt_app_server",
        prompt = prompt,
        messages = messages,
        image_b64 = imageBase64,
        model = tostring(AI_NPC.Config[modelKey] or ""),
        reasoning_effort = tostring(AI_NPC.Config[effortKey] or ""),
        service_tier = tostring(AI_NPC.Config[serviceTierKey] or ""),
        purpose = self.purpose,
        allow_empty_response = true,
        local_execution = params.local_execution == true,
    }, nil
end

function ChatGPTSubscription.SendPrompt(req, onDone)
    if UsesRemoteServerBridge() and req.local_execution ~= true then
        return false, "ChatGPT subscription gameplay requests must be processed by the server."
    end
    if not bridge then return false, "ChatGPT subscription bridge is unavailable on the server." end

    bridge.SendPrompt(
        req.prompt or "",
        req.image_b64 or "",
        req.model or "",
        req.reasoning_effort or "",
        req.service_tier or "",
        req.purpose or "",
        req.allow_empty_response == true,
        function() onDone(tostring(bridge.LastResponse or "")) end)
    return true
end

if SERVER then
    Networking.Receive(REFRESH_REQUEST, function(message, client)
        if not client or not client.Connection or client.Connection ~= Game.Server.OwnerConnection then return end
        local connection = client.Connection
        local requestedProtocol = message.ReadString()

        local function SendSnapshot()
            local response = Networking.Start(REFRESH_RESPONSE)
            response.WriteString(BRIDGE_PROTOCOL)
            response.WriteString(requestedProtocol == BRIDGE_PROTOCOL
                and ChatGPTSubscription.GetStatusText()
                or "Client/server ChatGPT bridge versions are incompatible.")
            response.WriteString(ChatGPTSubscription.GetModelStatusText())
            response.WriteString(ChatGPTSubscription.GetCompatibilityStatusText())
            response.WriteString(requestedProtocol == BRIDGE_PROTOCOL and ChatGPTSubscription.GetModelsJson() or "")
            pcall(function() Networking.Send(response, connection) end)
        end

        if requestedProtocol ~= BRIDGE_PROTOCOL then
            SendSnapshot()
            return
        end
        ChatGPTSubscription.RefreshModels(SendSnapshot)
    end)
elseif CLIENT and Game.IsMultiplayer then
    Networking.Receive(REFRESH_RESPONSE, function(message)
        local protocol = message.ReadString()
        remote.status = message.ReadString()
        remote.modelsStatus = message.ReadString()
        remote.compatibility = message.ReadString()
        remote.models = message.ReadString()
        remote.generation = remote.generation + 1
        if protocol ~= BRIDGE_PROTOCOL then
            remote.status = "The server uses an incompatible ChatGPT bridge protocol."
            remote.modelsStatus = "Update AI NPCs on the server and client."
            remote.compatibility = remote.modelsStatus
            remote.models = ""
        end
        FinishRemoteRefresh()
    end)
end

AI_NPC.AI_Providers.ChatGPTSubscription = ChatGPTSubscription
return ChatGPTSubscription
