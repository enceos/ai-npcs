--[[
    Optional client-side fallback for otherwise unaddressed player chat.

    The client performs only deterministic roster-reference detection and a
    proximity lookup. It then routes the result through the mod's existing
    explicit !name path, so no addressee LLM request is required.
--]]

AI_NPC.ClosestCrewAddressing = AI_NPC.ClosestCrewAddressing or {}

local ClosestCrewAddressing = AI_NPC.ClosestCrewAddressing
local RoleParser = AI_NPC.RoleParser
local Profiles = AI_NPC.Profiles

local MAX_DISTANCE = 1500
local MAX_DISTANCE_SQUARED = MAX_DISTANCE * MAX_DISTANCE
local MAX_CHAT_LENGTH = 200
local IGNORED_PROXIMITY_ROLE_MENTIONS = { guard = true }

local function Trim(value)
    return tostring(value or ""):match("^%s*(.-)%s*$") or ""
end

local function TrimLeading(value)
    return tostring(value or ""):gsub("^%s+", "")
end

local function Normalize(value)
    value = string.lower(tostring(value or ""))
    -- Keep non-ASCII name/job bytes intact; Lua's %w class is ASCII-only.
    value = value:gsub("[%c%p_]+", " ")
    value = value:gsub("%s+", " ")
    return Trim(value)
end

local function ContainsPhrase(normalizedText, phrase)
    phrase = Normalize(phrase)
    if normalizedText == "" or phrase == "" then return false end
    return string.find(
        " " .. normalizedText .. " ",
        " " .. phrase .. " ",
        1,
        true) ~= nil
end

local function IsIgnoredProximityRoleMention(data)
    local matched = Normalize(data and data.matched or "")
    return IGNORED_PROXIMITY_ROLE_MENTIONS[matched] == true
end

local function AddUniqueAlias(aliases, seen, value)
    local normalized = Normalize(value)
    if normalized == "" or seen[normalized] then return end
    seen[normalized] = true
    aliases[#aliases + 1] = normalized
end

local function CollectCanonicalNameAliases(name)
    name = Trim(name)
    local aliases = {}
    local seen = {}

    AddUniqueAlias(aliases, seen, name)
    AddUniqueAlias(aliases, seen, name:match("^(%S+)"))
    AddUniqueAlias(aliases, seen, name:match("(%S+)$"))
    return aliases
end

-- Alias-aware guard for the closest-bot fallback. Canonical names come from
-- the local roster; custom aliases come from profiles (SP) or the cache (MP).
local function CollectRosterReferenceAliases(character)
    local aliases = CollectCanonicalNameAliases(character and character.Name)
    local seen = {}
    for _, alias in ipairs(aliases) do seen[alias] = true end

    local extraAliases = {}
    if Game and Game.IsMultiplayer then
        if Profiles and type(Profiles.GetCachedAliases) == "function" then
            local ok, cached = pcall(Profiles.GetCachedAliases, character)
            if ok and type(cached) == "table" then extraAliases = cached end
        end
    elseif Profiles and type(Profiles.GetAddressForms) == "function" then
        local ok, forms = pcall(Profiles.GetAddressForms, character)
        if ok and type(forms) == "table" then
            for _, form in ipairs(forms) do
                if type(form) == "table" and form.kind == "alias" then
                    extraAliases[#extraAliases + 1] = form.text
                end
            end
        end
    end

    for _, alias in ipairs(extraAliases) do
        AddUniqueAlias(aliases, seen, alias)
    end
    return aliases
end

local function GetProfessionAliases(character)
    local aliases = {}
    local seen = {}
    local roleId = ""
    local displayName = ""

    pcall(function()
        if character.JobIdentifier then
            roleId = tostring(
                character.JobIdentifier.Value or character.JobIdentifier)
        end
    end)
    pcall(function()
        if character.Info and character.Info.Job
            and character.Info.Job.Name
        then
            displayName = tostring(
                character.Info.Job.Name.Value or character.Info.Job.Name)
        end
    end)

    AddUniqueAlias(aliases, seen, roleId)
    AddUniqueAlias(aliases, seen, displayName)
    if displayName ~= ""
        and not string.find(string.lower(displayName), "s$")
    then
        AddUniqueAlias(aliases, seen, displayName .. "s")
    end
    return aliases, Normalize(roleId)
end

local function IsBaseCrewBot(character)
    return character
        and not character.Removed
        and character.IsHuman
        and character.IsBot
        and not character.IsDead
        and not character.IsUnconscious
end

local function IsAddressableCrewBot(source, character)
    if not IsBaseCrewBot(character) or not character.CanSpeak then
        return false
    end

    local ok, canHear = pcall(function()
        return character.CanHearCharacter(source)
    end)
    return ok and canHear == true
end

local function GetFriendlyCrew(source)
    local crew = {}
    if not source or not Character or not Character.GetFriendlyCrew then
        return crew
    end

    pcall(function()
        for character in Character.GetFriendlyCrew(source) do
            crew[#crew + 1] = character
        end
    end)
    return crew
end

local function DistanceSquared(left, right)
    local ok, distance = pcall(function()
        local leftPosition = left.WorldPosition
        local rightPosition = right.WorldPosition
        local dx = tonumber(leftPosition.X) - tonumber(rightPosition.X)
        local dy = tonumber(leftPosition.Y) - tonumber(rightPosition.Y)
        return dx * dx + dy * dy
    end)
    if not ok or type(distance) ~= "number" then return nil end
    return distance
end

local function StableEntityId(character)
    local ok, id = pcall(function() return tonumber(character.ID) end)
    if ok and id then return id end
    return math.huge
end

function ClosestCrewAddressing.HasRosterReference(source, message)
    local normalizedMessage = Normalize(message)
    if normalizedMessage == "" then return false end

    if RoleParser and type(RoleParser.FindMention) == "function" then
        local ok, found = pcall(
            RoleParser.FindMention,
            message,
            IGNORED_PROXIMITY_ROLE_MENTIONS)
        if ok and found == true then return true end
    end

    for _, character in ipairs(GetFriendlyCrew(source)) do
        if IsBaseCrewBot(character) then
            for _, alias in ipairs(CollectRosterReferenceAliases(character)) do
                if ContainsPhrase(normalizedMessage, alias) then return true end
            end
            for _, alias in ipairs(GetProfessionAliases(character)) do
                if ContainsPhrase(normalizedMessage, alias) then return true end
            end
        end
    end
    return false
end

-- Count distinct roster entities/groups mentioned anywhere in a transcription.
-- Speech-to-text uses this only to avoid collapsing a multi-address list into
-- its first deterministic !name/!role route; the authoritative LLM resolver
-- still decides whether the references are actual addressees.
function ClosestCrewAddressing.CountRosterReferences(source, message)
    local normalizedMessage = Normalize(message)
    if normalizedMessage == "" then return 0 end

    local seen = {}
    local count = 0
    local function Mark(key)
        key = tostring(key or "")
        if key == "" or seen[key] then return end
        seen[key] = true
        count = count + 1
    end

    for _, character in ipairs(GetFriendlyCrew(source)) do
        if IsBaseCrewBot(character) then
            local entityKey = nil
            pcall(function() entityKey = character.ID end)
            entityKey = "person:" .. tostring(entityKey or character)
            for _, alias in ipairs(CollectRosterReferenceAliases(character)) do
                if ContainsPhrase(normalizedMessage, alias) then
                    Mark(entityKey)
                    break
                end
            end

            local professionAliases, roleId = GetProfessionAliases(character)
            for _, alias in ipairs(professionAliases) do
                if ContainsPhrase(normalizedMessage, alias) then
                    Mark("role:" .. tostring(roleId ~= "" and roleId or alias))
                    break
                end
            end
        end
    end

    if RoleParser and type(RoleParser.Parse) == "function" then
        local words = {}
        for word in normalizedMessage:gmatch("%S+") do
            words[#words + 1] = word
        end
        for index = 1, #words do
            local suffix = table.concat(words, " ", index)
            local ok, matched, data = pcall(RoleParser.Parse, suffix)
            if ok and matched and data and data.roleId
                and not IsIgnoredProximityRoleMention(data)
            then
                Mark("role:" .. Normalize(data.roleId))
            end
        end
    end

    return count
end

function ClosestCrewAddressing.FindClosestEligibleBot(source)
    if not source or source.Removed or source.IsDead then return nil end

    local bestCharacter = nil
    local bestDistance = nil
    local bestId = nil

    for _, character in ipairs(GetFriendlyCrew(source)) do
        if IsAddressableCrewBot(source, character) then
            local distance = DistanceSquared(source, character)
            if distance and distance <= MAX_DISTANCE_SQUARED then
                local entityId = StableEntityId(character)
                if not bestDistance
                    or distance < bestDistance
                    or (distance == bestDistance and entityId < bestId)
                then
                    bestCharacter = character
                    bestDistance = distance
                    bestId = entityId
                end
            end
        end
    end

    return bestCharacter, bestDistance
end

function ClosestCrewAddressing.GetUniqueAddress(source, target)
    if not target then return nil end

    -- Generated !targets deliberately use canonical names, never aliases.
    local aliasCounts = {}
    for _, character in ipairs(GetFriendlyCrew(source)) do
        if IsAddressableCrewBot(source, character) then
            for _, alias in ipairs(CollectCanonicalNameAliases(character.Name)) do
                aliasCounts[alias] = (aliasCounts[alias] or 0) + 1
            end
        end
    end

    local fullName = Trim(target.Name)
    local firstName = fullName:match("^(%S+)")
    local normalizedFirstName = Normalize(firstName)
    local normalizedFullName = Normalize(fullName)

    if normalizedFirstName ~= ""
        and aliasCounts[normalizedFirstName] == 1
    then
        return firstName
    end
    if normalizedFullName ~= ""
        and aliasCounts[normalizedFullName] == 1
    then
        return fullName
    end
    return nil
end

local function SplitChatCommand(message)
    local separatorAt = string.find(message, ";", 1, true)
    if not separatorAt then
        return nil, message, nil
    end

    local command = string.lower(Trim(message:sub(1, separatorAt - 1)))
    local payload = TrimLeading(message:sub(separatorAt + 1))
    local prefix = message:sub(1, separatorAt)
    return command, payload, prefix
end

function ClosestCrewAddressing.IsEnabled()
    local config = AI_NPC.Config or {}
    return config.AddressClosestCrewWhenUnaddressed == true
end

function ClosestCrewAddressing.RewriteSubmittedMessage(source, message)
    if type(message) ~= "string"
        or not ClosestCrewAddressing.IsEnabled()
    then
        return message
    end

    local command, payload, commandPrefix = SplitChatCommand(message)
    if commandPrefix and command ~= "r" and command ~= "radio" then
        return message
    end

    payload = TrimLeading(payload)
    if payload == "" or payload:sub(1, 1) == "!" then return message end
    -- Without the MP alias snapshot, guessing could prepend the wrong bot.
    if Game and Game.IsMultiplayer then
        if not Profiles or type(Profiles.IsAliasSyncReady) ~= "function" then
            return message
        end
        local ok, ready = pcall(Profiles.IsAliasSyncReady)
        if not ok or ready ~= true then return message end
    end
    if ClosestCrewAddressing.HasRosterReference(source, payload) then
        return message
    end

    local target = ClosestCrewAddressing.FindClosestEligibleBot(source)
    local address = ClosestCrewAddressing.GetUniqueAddress(source, target)
    if not target or not address then return message end

    local rewrittenPayload = "!" .. address .. " " .. payload
    local rewritten = commandPrefix
        and (commandPrefix .. " " .. rewrittenPayload)
        or rewrittenPayload
    if #rewritten > MAX_CHAT_LENGTH then return message end
    return rewritten, target
end

if not CLIENT then return ClosestCrewAddressing end

local NetLobbyScreen = nil
pcall(function()
    LuaUserData.RegisterType("Barotrauma.NetLobbyScreen")
    NetLobbyScreen =
        LuaUserData.CreateStatic("Barotrauma.NetLobbyScreen", false)
end)

local function IsTeamChatSelected()
    local ok, selected = pcall(function()
        if NetLobbyScreen then return NetLobbyScreen.TeamChatSelected end
        if Game and Game.NetLobbyScreen then
            return Game.NetLobbyScreen.TeamChatSelected
        end
        return false
    end)
    return ok and selected == true
end

Hook.Patch(
    "Barotrauma.Networking.GameClient",
    "EnterChatMessage",
    function(_, ptable)
        if not Game.IsMultiplayer or IsTeamChatSelected() then return end

        local message = ptable and ptable["message"] or nil
        local source = Game.Client and Game.Client.Character or nil
        local rewritten =
            ClosestCrewAddressing.RewriteSubmittedMessage(source, message)
        if type(rewritten) == "string" and rewritten ~= message then
            ptable["message"] = rewritten
        end
    end,
    Hook.HookMethodType.Before)

local installedSingleplayerChatBox = nil
local installedSingleplayerOriginalHandler = nil
local installedSingleplayerWrapperHandler = nil

local function InvokeEnterHandler(handler, textBox, text)
    if type(handler) == "function" then
        return handler(textBox, text)
    end
    return handler.Invoke(textBox, text)
end

local function RestoreSingleplayerChatWrapper()
    local chatBox = installedSingleplayerChatBox
    local originalHandler = installedSingleplayerOriginalHandler
    local wrapperHandler = installedSingleplayerWrapperHandler

    installedSingleplayerChatBox = nil
    installedSingleplayerOriginalHandler = nil
    installedSingleplayerWrapperHandler = nil

    if not chatBox or not originalHandler or not wrapperHandler then
        return false
    end

    -- Do not overwrite a handler another mod installed after ours.
    local readOk, currentHandler =
        pcall(function() return chatBox.OnEnterMessage end)
    if not readOk or currentHandler ~= wrapperHandler then return false end

    local restoreOk = pcall(function()
        chatBox.OnEnterMessage = originalHandler
    end)
    return restoreOk
end

local function EnsureSingleplayerChatWrapper()
    if not Game.IsSingleplayer or not Game.GameSession
        or not Game.GameSession.CrewManager
    then
        return
    end

    if not ClosestCrewAddressing.IsEnabled() then
        RestoreSingleplayerChatWrapper()
        return
    end

    local chatBox = Game.GameSession.CrewManager.ChatBox
    if not chatBox then return end
    if chatBox == installedSingleplayerChatBox then return end
    if installedSingleplayerChatBox then
        RestoreSingleplayerChatWrapper()
    end

    local originalHandler = chatBox.OnEnterMessage
    if not originalHandler then return end

    local singleplayerEnterWrapper = function(textBox, text)
        local source = Character.Controlled
        local rewritten =
            ClosestCrewAddressing.RewriteSubmittedMessage(source, tostring(text))
        return InvokeEnterHandler(
            originalHandler,
            textBox,
            rewritten)
    end
    chatBox.OnEnterMessage = singleplayerEnterWrapper
    installedSingleplayerChatBox = chatBox
    installedSingleplayerOriginalHandler = originalHandler
    installedSingleplayerWrapperHandler = chatBox.OnEnterMessage
end

-- cl_reloadluacs calls the stop event before discarding the Lua environment.
-- Restore the vanilla C# delegate while this Lua closure is still callable, so
-- the surviving singleplayer ChatBox cannot retain a dead callback on reload.
Hook.Add(
    "stop",
    "AI_NPC.ClosestCrewAddressing.RestoreSingleplayerChatWrapper",
    RestoreSingleplayerChatWrapper)

Hook.Patch(
    "Barotrauma.Character",
    "ControlLocalPlayer",
    function()
        if Game.IsSingleplayer then
            EnsureSingleplayerChatWrapper()
        end
    end,
    Hook.HookMethodType.After)

return ClosestCrewAddressing
