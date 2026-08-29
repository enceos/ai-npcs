--[[
	Reactions - Handles autonomous NPC behavior for non-crew characters,
	reacting based on their personality, relationship with the speaker,
	current scenario, and message content.
--]]

AI_NPC.Reactions = AI_NPC.Reactions or {}

-- Lets this run if on the server-side, if it's multiplayer, doesn't let it run on the client, and if it's singleplayer, lets it run on the client.
if CLIENT and Game.IsMultiplayer then return end

--LuaUserData.MakeMethodAccessible(Descriptors["Barotrauma.HumanAIController"], "RespondToAttack")

-- Used for getting Reputation values.
LuaUserData.RegisterType("Barotrauma.Reputation")
Reputation = LuaUserData.CreateStatic("Barotrauma.Reputation")

-- Register HumanPrefab so that NpcSetIdentifier can be accessed.
LuaUserData.RegisterType("Barotrauma.HumanPrefab")

local Globals = AI_NPC.Globals
local Utils = AI_NPC.Utils
local Profiles = AI_NPC.Profiles
local Conversations = AI_NPC.Conversations


-- HaggleMultipliers[storeIdentifierString][itemIdentifierString] = multiplier (e.g. 0.85 for -15%)
local HaggleMultipliers = {}

local function FindStockMatches(storeId, needle)
    local store = Game.GameSession.StartLocation:GetStore(storeId)
    if not store or not store.Stock then return nil end

    local n = tostring(needle or ""):lower()
    if n == "" then return nil end

    for stockItem in store.Stock do
        local prefab = stockItem.ItemPrefab
        if prefab then
            local id   = tostring(prefab.Identifier)
            local name = tostring(prefab.Name)

            if id:lower():find(n, 1, true) or name:lower():find(n, 1, true) then
                return id  -- **string**
            end
        end
    end

    return nil
end

local function SetHaggleMultiplier(storeId, needleOrItemIdStr, mult)
    local storeKey = tostring(storeId)
    local itemKey  = FindStockMatches(storeId, needleOrItemIdStr)
    if not itemKey then
        print("[Haggle] item not found in stock:", storeKey, needleOrItemIdStr)
        return
    end

    HaggleMultipliers[storeKey] = HaggleMultipliers[storeKey] or {}
    HaggleMultipliers[storeKey][itemKey] = mult

    print("[Haggle] set", storeKey, itemKey, "mult", mult)
end

Hook.Patch("Barotrauma.Location+StoreInfo", "GetAdjustedItemBuyPrice",   { "Barotrauma.ItemPrefab", "Barotrauma.PriceInfo", "System.Boolean" }, function(instance, ptable)
        local item = ptable["item"]
        if not item then return end

        local storeId = tostring(instance.Identifier)      -- matches the store.Identifier you saw in GetPriceInfo
        local itemId  = tostring(item.Identifier)
print(storeId .. " " .. itemId)
        local mult = HaggleMultipliers[storeId] and HaggleMultipliers[storeId][itemId]
		print(mult)
        if not mult then return end

        local basePrice = ptable.ReturnValue            -- int returned by vanilla :contentReference[oaicite:1]{index=1}
        if type(basePrice) ~= "number" then return end

				
        local newPrice = math.max(1, math.floor(basePrice * mult + 0.5))
        return newPrice                                -- overrides return value :contentReference[oaicite:2]{index=2}
    end,
Hook.HookMethodType.After)

Hook.Patch("Barotrauma.Location+StoreInfo", "GetAdjustedItemSellPrice",   { "Barotrauma.ItemPrefab", "Barotrauma.PriceInfo", "System.Boolean" }, function(instance, ptable)
        local item = ptable["item"]
        if not item then return end

        local storeId = tostring(instance.Identifier)
		
        local itemId  = tostring(item.Identifier)

        local mult = HaggleMultipliers[storeId] and HaggleMultipliers[storeId][itemId]
        if not mult then return end

        local basePrice = ptable.ReturnValue
        if type(basePrice) ~= "number" then return end

        return math.max(1, math.floor(basePrice * mult + 0.5))
    end,
Hook.HookMethodType.After)


-- More verbose console output for orders debug mode.
local function PrintReactionsDebugInfo(msg)
	if AI_NPC.Config.DebugOrders then
		print(msg)
	end
end

local function ModifyReputation(amount)
	if Game.GameSession and Game.GameSession.Campaign ~= nil then
		Game.GameSession.GameMode.Map.CurrentLocation.Reputation.AddReputation(amount, Reputation.MaxReputationLossFromNPCDamage);
	end
end

-- Tell the character what they're carrying and wearing.
local function GetInventoryInfo(character)
	local InventoryInfo = ""

	local weapons = {}
    local weapon_tools = {}

	for item in character.Inventory.AllItems do
		if not Utils.FindStringInTable(weapons, string.lower(item.Prefab.Name.Value)) 
        and item.GetComponent(Components.RangedWeapon) or item.GetComponent(Components.MeleeWeapon) and not item.HasTag("tool") then
            -- Save actual weapons.
            table.insert(weapons, string.lower(item.Prefab.Name.Value))
        elseif not Utils.FindStringInTable(weapons, string.lower(item.Prefab.Name.Value))
        and item.GetComponent(Components.RangedWeapon) or item.GetComponent(Components.MeleeWeapon) and item.HasTag("tool") then
            -- Save tools that can be used as weapons.
            table.insert(weapon_tools, string.lower(item.Prefab.Name.Value))
        end
    end
	
	if #weapons > 0 then
		InventoryInfo = "You are armed with: " .. table.concat(weapons, ", ") .. "."
    elseif #weapon_tools > 0 then
		InventoryInfo = "You are armed only with your tools: " .. table.concat(weapon_tools, ", ") .. "."
	else
        InventoryInfo = "You are unarmed and defenseless."
    end

	-- Tell the character they're handcuffed.
	if character.LockHands then
		InventoryInfo = InventoryInfo .. "You are are handcuffed, and unable to break out of them. "
	end

    --"abyssdivingsuit" "combatdivingsuit", "bodyarmor"

	-- Tell the character if they're wearing armor.
	local OuterClothing = character.Inventory.GetItemInLimbSlot(InvSlotType.OuterClothes)
	if OuterClothing then
		if string.lower(OuterClothing.Prefab.Identifier.Value) == "exosuit" then
			InventoryInfo = InventoryInfo .. "You are wearing a large, bulky, heavy, well-armored, nuclear powered, mechanical exosuit."
		else
			InventoryInfo = InventoryInfo .. "You are wearing " .. OuterClothing.Prefab.Name.Value .. "."
		end
	end

	return InventoryInfo
end

local function GetRoleInfo(character)
    -- TODO: Do we need faction here?
    local faction = Utils.GetCharacterFaction(character)
    local role = Utils.GetRole(character)
    return "You are a " .. faction .. " " .. role .. "."
end

-- More verbose console output in debug mode.
local function DebugReactionsSpeak(character, msg)
	if AI_NPC.Config.DebugOrders then
		-- Use radio if character has a radio.
		local chatType = ChatMessageType.Default
		if character.Inventory.GetItemInLimbSlot(InvSlotType.Headset) then
			chatType = ChatMessageType.Radio
		end
		character.Speak(msg, chatType, 0, "ai_debugreaction", 0)
	end
end

local function Speak(source, character, msg, message, event, chatType, identifier, delay)
	DebugReactionsSpeak(character, "I will respond with a message: " .. message)

	if source then
		AI_NPC.Globals.ProcessPlayerSpeach(source, character, msg, chatType, 0.0, "", "")
	else
    	Globals.NPCSpeak(character, chatType, message, identifier, delay, event, true)
	end
end

-- Placeholder API to trigger the desired behavior
local function SpeakTo(source, source_msg, character, target, message, chatType, identifier, delay)
	DebugReactionsSpeak(character, "I will respond with a message: " .. message)
	Conversations.AddToConversationHistoryNew(source, character, source_msg)
    Globals.NPCSpeak(character, chatType, message, identifier, delay, "", true, target)
end

--[[local function Reply(character, message, event)
	DebugReactionsSpeak(character, "I will respond with a message: " .. message)
	AI_NPC.Globals.ProcessPlayerSpeach(source, character, msg, chatType, orderInfo, memoryInfo)
    Globals.NPCSpeak(character, ChatMessageType.Default, message, Identifier("aimingat_" .. tostring(character.ID)), 45.0, event, true)
end]]--

local function CallSecurity(source, character, reason, event, identifier, delay)
	DebugReactionsSpeak(character, "I am calling security. Reason: " .. reason)
    Globals.NPCSpeak(character, ChatMessageType.Default, "Security! Come quick! " .. reason, identifier, delay, event, true)

	local manager = character.AIController
	if manager then
		--source.IsCriminal = true
		local attack = AttackResult(100)
		--character.RespondToAttack(source, attack)
		manager.OnAttacked(source, attack)
		character.DisableLine("dialogattackedbyfriendlysecurityresponse")
		character.DisableLine("DialogAttackedByFriendly")
	end
end

local function RunAway(character, from)
	DebugReactionsSpeak(character, "I am running away from " .. from.Name)
    --character.AIController.AddCombatObjective(AIObjectiveCombat.CombatMode.Retreat, from)
    local manager = character.AIController.ObjectiveManager
    local retreatObjective = AIObjectiveCombat(character, from, AIObjectiveCombat.CombatMode.Retreat, manager, 100, 30.0)
    retreatObjective.BasePriority = 100
    manager.AddObjective(retreatObjective)
end

local function Arrest(character, target)
	DebugReactionsSpeak(character, "I am attempting to arrest " .. target.Name)
    character.AIController.AddCombatObjective(AIObjectiveCombat.CombatMode.Arrest, target)
end

local function Fight(character, target)
	DebugReactionsSpeak(character, "I am initiating combat with " .. target.Name)
    character.AIController.AddCombatObjective(AIObjectiveCombat.CombatMode.Offensive, target)
end

function AI_NPC.Reactions.DetermineSpeechReaction(source, character, msg, chatType, identifier, delay)

	Conversations.MakeCharacterFaceOther(character, source)

	--You are controlling an NPC in the Barotrauma universe. Given your personality, equipment, and the current event, decide on an appropriate action.
	--Only respond with one action. No extra text. No explanations.
	local prompt = [[
You are controlling an NPC in the Barotrauma universe. Given your personality, equipment, and the current event, decide on an appropriate action.

Your personality is: <PERSONALITY>
<ROLE>
<INVENTORY>

Only use one of these actions:
- SPEAK <message>
- SPEAK_TO <name> <message>
- REPLY_TO_MESSAGE <message>
- CALL_SECURITY <reason>
- RUN_AWAY <reason>
- ARREST <target>
- FIGHT <target>
- HAGGLE <item (one word)> <discount_percentage>

Use SPEAK to just say something not directed at an individual.
Use REPLY_TO_MESSAGE to speak directly to whomever spoke to you.
Use SPEAK_TO to speak to someone other than the person that spoke to you, the first parameter should be only their first or last name followed by the message.
Use HAGGLE to adjust the price of an item in your shop.

Additionally, provide a single integer value that represents how the event makes the NPC feel:
- Positive actions (compliments, help, kindness) → positive value (e.g., +1)
- Neutral/regular interactions → 0
- Negative actions (insults, threats, attacks) → negative value (e.g., -1, -2)

The event is: <EVENT>

Only respond with two lines:
Action: <chosen action>
ReputationChange: <integer value>]]

    local personality = ""
   	if character.Info and character.Info.PersonalityTrait and character.Info.PersonalityTrait.DisplayName then
	    personality = string.lower(character.Info.PersonalityTrait.DisplayName.Value)
    end
    local CharacterProfile = AI_NPC.Profiles.GetCharacterProfile(character)
    local PersonalityInfo = CharacterProfile and CharacterProfile.Description or personality
    prompt = prompt:gsub("<PERSONALITY>", PersonalityInfo)

	local InventoryInfo = GetInventoryInfo(character)
	prompt = prompt:gsub("<INVENTORY>", InventoryInfo)

	local RoleInfo = GetRoleInfo(character)
	prompt = prompt:gsub("<ROLE>", RoleInfo)

	prompt = Utils.EscapeQuotes(prompt)

	local EventInfo = source.Name .. " said to you: \"" .. msg .. "\""
	prompt = prompt:gsub("<EVENT>", EventInfo)

	local OrdersProvider = AI_NPC.AI_Providers.CreateForPurpose("orders")
	local params = { text = prompt }
	local req, err = OrdersProvider:PrepareRequest(params)
	if not req then
		Utils.PrintErrorText(err or "Unable to prepare reaction request.")
		return
	end

	local savePath = AI_NPC.Path .. "/HTTP_Response_Reactions.txt"

	AI_NPC.AI_Providers.SendRequest(req, function(res)
		local OrdersProvider = AI_NPC.AI_Providers.CreateForPurpose("orders")
		local response = OrdersProvider:ParseResponse(res)
		response = response:gsub('^%s*"(.*)"%s*$', '%1')
		--local command, param = action:match("^(%S+)%s*(.*)$")
		--command = command and string.upper(command) or ""

		local action_line, rep_line = response:match("Action:%s*(.-)%s*ReputationChange:%s*([%+%-]?%d+)")
		if action_line and rep_line then
			print(action_line)
			print(rep_line)
			-- Split action_line into command and param
			local command, param = action_line:match("^(%S+)%s*(.*)$")
			command = command and string.upper(command) or ""
			local reputation = tonumber(rep_line) or 0
			print("Command: " .. command .. ", " .. "Reputation: " .. tostring(reputation))
			ModifyReputation(reputation)

			if command == "SPEAK" then
				--Speak(character, param, EventInfo, chatType, identifier, delay)
				Speak(nil, character, "", param, "", chatType, identifier, delay)
			elseif command == "SPEAK_TO" then
				-- Separate the input by spaces, to create a table of words.
				local words = {}
				for word in param:gmatch("%S+") do
					table.insert(words, word)
				end
				
				-- Concatenate words starting from the second word (index 2) to form the message being sent.
				-- Remove double quotes and whitespace from edges.
				local npcName = words[1]
				local message = Utils.RemoveQuotes(Utils.TrimLeadingWhitespace(table.concat(words, " ", 2)))
				
				SpeakTo(source, msg, character, npcName, message, chatType, identifier, delay)
			elseif command == "REPLY_TO_MESSAGE" then
				--local firstName, lastName = string.match(string.lower(source.Name), "(%S+)%s*(%S*)")
				Speak(source, character, msg, param, "", chatType, identifier, delay)
			elseif command == "CALL_SECURITY" then
				CallSecurity(source, character, param, EventInfo, identifier, delay)
			elseif command == "RUN_AWAY" then
				RunAway(character, source)
			elseif command == "ARREST" then
				Arrest(character, source)
			elseif command == "FIGHT" then
				Fight(character, source)
			elseif command == "HAGGLE" then
				local identifier = character.MerchantIdentifier
				--print(identifier)
				local words = {}
				for word in param:gmatch("%S+") do
					table.insert(words, word)
				end

				local item_name = words[1] or nil
				local discount = words[2] and tonumber(words[2]) or nil
				--print(item_name)
				--print(discount)
				if identifier and item_name and discount then
					discount = 1.0 - (discount / 100.0)
					print("Setting multiplier for: " .. item_name)
					SetHaggleMultiplier(identifier, item_name, discount)
					AI_NPC.Reactions.DetermineEventReaction(source, character, "You just granted " .. source.Name .. " a " .. words[2] .. " percent discount on " .. item_name .. ".", identifier, delay)
				end
			else
				print("Unknown reaction: " .. tostring(command))
			end
		end

		--if callback then callback("") end
	end, savePath)
end

function AI_NPC.Reactions.DetermineEventReaction(source, character, event, identifier, delay)

	--if not Config.EnableReactions then
	--	callback("") return
	--end

	--You are controlling an NPC in the Barotrauma universe. Given your personality, equipment, and the current event, decide on an appropriate action.
	--Only respond with one action. No extra text. No explanations.
	local prompt = [[
You are controlling an NPC in the Barotrauma universe. Given your personality, equipment, and the current event, decide on an appropriate action.

Your personality is: <PERSONALITY>
<ROLE>
<INVENTORY>

Only use one of these actions:
- SPEAK <message>
- CALL_SECURITY <reason>
- RUN_AWAY <reason>
- ARREST <target>
- FIGHT <target>

Additionally, provide a single integer value that represents how the event makes the NPC feel:
- Positive actions (compliments, help, kindness) → positive value (e.g., +1)
- Neutral/regular interactions → 0
- Negative actions (insults, threats, attacks) → negative value (e.g., -1, -2)

The event is: <EVENT>

Only respond with two lines:
Action: <chosen action>
ReputationChange: <integer value>]]

    local personality = ""
   	if character.Info and character.Info.PersonalityTrait and character.Info.PersonalityTrait.DisplayName then
	    personality = string.lower(character.Info.PersonalityTrait.DisplayName.Value)
    end
    local CharacterProfile = AI_NPC.Profiles.GetCharacterProfile(character)
    local PersonalityInfo = CharacterProfile and CharacterProfile.Description or personality
    prompt = prompt:gsub("<PERSONALITY>", PersonalityInfo)

	local InventoryInfo = GetInventoryInfo(character)
	prompt = prompt:gsub("<INVENTORY>", InventoryInfo)

	local RoleInfo = GetRoleInfo(character)
	prompt = prompt:gsub("<ROLE>", RoleInfo)

	prompt = Utils.EscapeQuotes(prompt)

	local EventInfo = Utils.EscapeQuotes(event)
	prompt = prompt:gsub("<EVENT>", EventInfo)

	local OrdersProvider = AI_NPC.AI_Providers.CreateForPurpose("orders")
	local params = { text = prompt }
	local req, err = OrdersProvider:PrepareRequest(params)
	if not req then
		Utils.PrintErrorText(err or "Unable to prepare reaction request.")
		return
	end
	
	local savePath = AI_NPC.Path .. "/HTTP_Response_Reactions.txt"

	AI_NPC.AI_Providers.SendRequest(req, function(res)
		local OrdersProvider = AI_NPC.AI_Providers.CreateForPurpose("orders")
		local response = OrdersProvider:ParseResponse(res)
		response = response:gsub('^%s*"(.*)"%s*$', '%1')
		--local command, param = action:match("^(%S+)%s*(.*)$")
		--command = command and string.upper(command) or ""

		local action_line, rep_line = response:match("Action:%s*(.-)%s*ReputationChange:%s*([%+%-]?%d+)")
		if action_line and rep_line then
			print(action_line)
			print(rep_line)
			-- Split action_line into command and param
			local command, param = action_line:match("^(%S+)%s*(.*)$")
			command = command and string.upper(command) or ""
			local reputation = tonumber(rep_line) or 0
			print(command)
			print(tostring(reputation))
			ModifyReputation(reputation)

			if command == "SPEAK" then
				Speak(nil, character, "", param, event, ChatMessageType.Default, identifier, delay)
			--elseif command == "REPLY" then
			--	Reply(character, source, param)
			elseif command == "CALL_SECURITY" then
				CallSecurity(source, character, param, event, identifier, delay)
			elseif command == "RUN_AWAY" then
				RunAway(character, source)
			elseif command == "ARREST" then
				Arrest(character, source)
			elseif command == "FIGHT" then
				Fight(character, source)
			else
				print("Unknown reaction: " .. tostring(command))
			end
		end

		--if callback then callback("") end
	end, savePath)
end
