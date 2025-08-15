--[[
	Orders
--]]

local function UpdateOrderTooltip(order_identifier, character, newTooltip)
	-- Singleplayer or client in multiplayer, client writes the order tooltip.
	if CLIENT then
		LuaUserData.MakeFieldAccessible(Descriptors["Barotrauma.CrewManager"], "crewList")
		LuaUserData.MakeMethodAccessible(Descriptors["Barotrauma.CrewManager"], "GetCurrentOrderIconList")

		local crewList = GameMain.GameSession.CrewManager.crewList
		
		for component in crewList.Content.Children do
			local component_character = component.UserData
			if component_character == character then
				local currentOrderIconList = Game.GameSession.CrewManager.GetCurrentOrderIconList(component);
				if currentOrderIconList == nil then return end
					
				for icon in currentOrderIconList.Content.Children do
					local iconOrder = icon.UserData
					if iconOrder ~= nil and iconOrder.Identifier == order_identifier then
						icon.ToolTip = newTooltip
						return
					end
				end
			end
		end
	-- Multiplayer, the server has to do it and update the clients.
	else
		for client in Client.ClientList do
			local message = Networking.Start("updateordertooltip")
			message.WriteIdentifier(order_identifier)
			message.WriteUInt16(character.ID)
			message.WriteString(newTooltip)
			Networking.Send(message, client.Connection)
		end
	end
end

if CLIENT and Game.IsMultiplayer then
	Networking.Receive("updateordertooltip", function(message)
		local identifier = message.ReadIdentifier()
		local characterID = message.ReadUInt16()
		local tooltip = message.ReadString()

		local character = Entity.FindEntityByID(characterID)
		if character == nil then return end

		-- Delay changing the order tooltip text to ensure the order is assigned to the client.
		Timer.Wait(function()
        	UpdateOrderTooltip(identifier, character, tooltip)
    	end, 100)
	end)
end

-- Lets this run if on the server-side, if it's multiplayer, doesn't let it run on the client, and if it's singleplayer, lets it run on the client.
if CLIENT and Game.IsMultiplayer then return end

local Globals = AI_NPC.Globals
local Utils = AI_NPC.Utils
--AI_NPC.Orders.OrderQueue = {}

-- Make fabricationRecipes accessible so that recipes can be looked up.
LuaUserData.MakeFieldAccessible(Descriptors["Barotrauma.Items.Components.Fabricator"], "fabricationRecipes")
-- Make StartFabricating() accessible so that it can be used to start the fabricator.
LuaUserData.MakeMethodAccessible(Descriptors["Barotrauma.Items.Components.Fabricator"], "StartFabricating")
-- Make CanBeFabricated accessible so that it can be used to determine if the ingredients for a recipe are available.
LuaUserData.MakeMethodAccessible(Descriptors["Barotrauma.Items.Components.Fabricator"], "CanBeFabricated")
-- Make availableIngredients accessible and register its type, so that it can be used to call CanBeFabricated().
LuaUserData.MakeFieldAccessible(Descriptors["Barotrauma.Items.Components.Fabricator"], "availableIngredients")
LuaUserData.RegisterType("System.Collections.Generic.Dictionary`2[[Barotrauma.Identifier,BarotraumaCore],[System.Collections.Generic.List`1[[Barotrauma.Item]]]]")
-- Make RefreshAvailableIngredients accessible so that it can be called before checking ingredients in MP.
LuaUserData.MakeMethodAccessible(Descriptors["Barotrauma.Items.Components.Fabricator"], "RefreshAvailableIngredients")
-- Make GetRequiredTime so that we can see how long an item will take to craft.
LuaUserData.MakeMethodAccessible(Descriptors["Barotrauma.Items.Components.Fabricator"], "GetRequiredTime")
-- Make user accessible so that the user of the fabricator can be set.
LuaUserData.MakeFieldAccessible(Descriptors["Barotrauma.Items.Components.Fabricator"], "user")
-- TODO: Was going to use the state to determine when the fabricator was done fabricating, but couldn't get that to work yet.
--LuaUserData.MakeFieldAccessible(Descriptors["Barotrauma.Items.Components.Fabricator"], "state")

-- Registering this type because it's a parameter to TryPutItem, which is used in GiveItem.
LuaUserData.RegisterType('System.Collections.Generic.IEnumerable`1[[Barotrauma.InvSlotType]]')
-- Registering and creating a static OrderChatMessage so that these can be created when running as a server.
LuaUserData.RegisterType("Barotrauma.Networking.OrderChatMessage")
local OrderChatMessage = LuaUserData.CreateStatic("Barotrauma.Networking.OrderChatMessage", true)

-- Used for dismissing orders.
LuaUserData.MakeMethodAccessible(Descriptors["Barotrauma.AIObjectiveManager"], "DismissSelf")

if CLIENT then
	LuaUserData.MakeMethodAccessible(Descriptors["Barotrauma.AICharacter"], "SetOrderProjSpecific")
end

LuaUserData.MakeMethodAccessible(Descriptors["Barotrauma.AIObjectiveManager"], "GetCurrentObjective")

-- Used for custom Chat Command order.
LuaUserData.RegisterType("AI_NPCs.Shared.AI.Objectives.AIObjectiveChatCommands")
local AIObjectiveChatCommands = LuaUserData.CreateStatic("AI_NPCs.Shared.AI.Objectives.AIObjectiveChatCommands", true)

-- Used to freeze AI when wanting them to hold certain inputs, like when playing instruments.
LuaUserData.MakeFieldAccessible(Descriptors["Barotrauma.HumanAIController"], "freezeAI")

--LuaUserData.MakeMethodAccessible(Descriptors["Barotrauma.AIObjectiveIdle"], "SetTargetTimerHigh")
--LuaUserData.MakePropertyAccessible(Descriptors["Barotrauma.AIObjectiveIdle"], "AllowAutomaticItemUnequipping")

--LuaUserData.MakeMethodAccessible(Descriptors["Barotrauma.AIObjectiveIdle"], "get_AllowAutomaticItemUnequipping")

LuaUserData.RegisterType("Barotrauma.AIObjectiveGetItems")
AIObjectiveGetItems = LuaUserData.CreateStatic("Barotrauma.AIObjectiveGetItems")

-- More verbose console output for orders debug mode.
local function PrintOrdersDebugInfo(msg)
	if AI_NPC.Config.DebugOrders then
		print(msg)
	end
end

local function GetOrdersPromptJSON(prompt)
	local data = {
		model = AI_NPC.Config.OrdersModel,
		messages = {{
			role = "user",
			content = prompt
		}},
		temperature = 0.7,
	}
	
	PrintOrdersDebugInfo(data["messages"][1]["content"])
	
	return json.serialize(data)
end

local function GetOrdersAuthHeader()
	if AI_NPC.Config.OrdersAPIKey then
		return { ["Authorization"] = "Bearer " .. AI_NPC.Config.OrdersAPIKey }
	else
		return nil
	end
end

-- More verbose console output in debug mode.
local function DebugOrdersSpeak(character, msg)
	if AI_NPC.Config.DebugOrders then
		-- Use radio if character has a radio.
		local chatType = ChatMessageType.Default
		if character.Inventory.GetItemInLimbSlot(InvSlotType.Headset) then
			chatType = ChatMessageType.Radio
		end
		character.Speak(msg, chatType, 0, "ai_debugorder", 0)
	end
end

local function SetOrder(order, character, source, speak)
	character.SetOrder(order, true, speak or false, true)

	if SERVER then
		local msg = OrderChatMessage(order, speak and nil or "", character, source, true)
		Game.Server.SendOrderChatMessage(msg)
	end
end

-- Dismiss orders. If movementOnly is true, will only dismiss movement related orders like Follow or Wait.
local function DismissOrders(character, movementOnly)
	if character.CurrentOrders then
		for order in character.CurrentOrders do
			if order.identifier ~= "chat_commands" then -- Don't dismiss the chat commands order.
				if not movementOnly or (movementOnly and order.Category == OrderCategory.Movement) then
					local manager = character.AIController.ObjectiveManager
					manager.DismissSelf(order)
					--private void DismissSelf(Order order)
					--SetOrder(order.GetDismissal(), character, source, false)
				end
			end
		end
	end
end

-- Gets the chat command order, if it exists.
local function GetChatCommandsOrder(character)
	local manager = character.AIController.ObjectiveManager
	local ChatCommandsOrder = manager.GetOrder(AIObjectiveChatCommands)
	return ChatCommandsOrder
end

-- Gets the chat command order, if it exists. If it doesn't, it creates one and returns it.
local function GetOrCreateChatCommandsOrder(character, source)
	local manager = character.AIController.ObjectiveManager
	local ChatCommandsOrder = manager.GetOrder(AIObjectiveChatCommands)
	--[[for order in character.CurrentOrders do
		if order.identifier == "chat_commands" then
			ChatCommandsOrder = order
			print(ChatCommandsOrder.identifier)
			print(ChatCommandsOrder.Objective)
			break
		end
	end]]--

	if not ChatCommandsOrder then
		local orderPrefab = OrderPrefab.Prefabs["chat_commands"]
		--local aiObjectiveChatCommands = AIObjectiveChatCommands(character, manager, 1)
		--aiObjectiveChatCommands.AddSubObjective(objective)
		
		--local order = Order(orderPrefab, Identifier.Empty, nil, nil).WithObjective(aiObjectiveChatCommands)
		local order = Order(orderPrefab, Identifier.Empty, nil, source).WithManualPriority(CharacterInfo.HighestManualOrderPriority)
		SetOrder(order, character, source, false)
		--aicontroller.SetOrder(order, true)
		--character.AddCurrentOrder(order)
		-- Draw the order icon.
		--character.SetOrderProjSpecific(order);
		ChatCommandsOrder = manager.GetOrder(AIObjectiveChatCommands)
		ChatCommandsOrder.Hurry = true

		--if SERVER then
		--	local msg = OrderChatMessage(order, true, character, source, true)
		--	Game.Server.SendOrderChatMessage(msg)
		--end
	end

	return ChatCommandsOrder
end

local function FindRepairable(character, target, target_type, broken)
	if not character.Submarine or not target then return nil end

	local best_match = nil
	local best_score = -1

	for repairable in Item.RepairableItems do
		if character.Submarine:IsEntityFoundOnThisSub(repairable, false) then
			if broken and repairable.ConditionPercentage >= 50.0 then goto continue end

			if not repairable.Prefab or not repairable.Prefab.Name then goto continue end

			local name = string.lower(repairable.Prefab.Name.Value)
			local score = -1

			local target_found = string.find(name, target)
			local type_found = target_type and string.find(name, target_type)

			if target_type then
				if target_found and type_found then
					score = 3
				elseif target_found or type_found then
					score = 1
				end
			else
				if name == target then
					score = 2
				elseif target_found then
					score = 1
				end
			end

			if score > best_score then
				best_score = score
				best_match = repairable
				if score == 3 then break end
			end
		end
		::continue::
	end

	return best_match
end

local function FindCharacter(character, target, target_type, check_titles, friendly_only)
	local best_match = nil

	for _, entity in pairs(Character.CharacterList) do
		if entity ~= character and (not friendly_only or Character.IsOnFriendlyTeam(character, entity)) and
			(character.Submarine and entity.Submarine and character.Submarine.IsConnectedTo(entity.Submarine)) then

			local name = string.lower(entity.Name)
			local match_target = target and string.find(name, target)
			local match_type = target_type and string.find(name, target_type)

			if match_target and match_type then
				return entity
			elseif match_target or match_type then
				return entity
			end

			if check_titles and entity.Info and entity.Info.Title then
				local title = string.lower(entity.Info.Title.Value)

				local match_target = target and string.find(title, "%f[%a]" .. target .. "%f[%A]")
				local match_type = target_type and string.find(title, "%f[%a]" .. target_type .. "%f[%A]")

				if match_target and match_type then
					return entity -- Strong title match
				elseif match_target or match_type then
					best_match = entity -- Fallback match if no better found
				end
			end
		end
	end

	return best_match
end


local function FindItemInInventory(character, target, target_type, allowammo)
	local best_item = nil
	local best_priority = -1

	if not character or not target then return nil end

	for item in character.Inventory.AllItems do
		::continue::

		if not item.HasAccess(character) then goto continue end

		-- This looks for bullets in gun magazines like assaultrifleround.
		local projectile = item.GetComponent(Components.Projectile)
		if projectile and
			item.ParentInventory and
			LuaUserData.IsTargetType(item.ParentInventory, "Barotrauma.ItemInventory") and
			item.ParentInventory.Container and
			item.ParentInventory.Container.DrawInventory == false then
			goto continue 
		end

		if not allowammo and item.HasTag("handheldammo") then
			local name = string.lower(item.Prefab.Name.Value)
			local id = string.lower(item.Prefab.Identifier.Value)

			local name_has_target = target and string.find(name, target)
			local name_has_type = target_type and string.find(name, target_type)

			local id_has_target = target and string.find(id, target)
			local id_has_type = target_type and string.find(id, target_type)

			-- Require target and target_type to match either name or id.
			local valid_ammo =
				(name_has_target and name_has_type) or
				(id_has_target and id_has_type)

			if not valid_ammo then
				goto continue
			end
		end

		local name = string.lower(item.Prefab.Name.Value)
		local id = string.lower(item.Prefab.Identifier.Value)

		local priority = -1

		-- Name checks (highest priority).
		if target and target_type and string.find(name, target .. target_type) then
			priority = 6
		elseif target and string.find(name, target) then
			priority = 5
		elseif target_type and string.find(name, target_type) then
			priority = 4

		-- Identifier checks.
		elseif target and target_type and string.find(id, target .. target_type) then
			priority = 3
		elseif target and string.find(id, target) then
			priority = 2
		elseif target_type and string.find(id, target_type) then
			priority = 1

		-- Tag checks.
		elseif target and item.HasTag(target) then
			priority = 0.5
		elseif target_type and item.HasTag(target_type) then
			priority = 0.25
		end

		-- Penalize handheldammo priority slightly.
		if item.HasTag("handheldammo") then
			priority = priority - 0.5
		end

		if priority > best_priority then
			best_priority = priority
			best_item = item
			if priority == 6 then break end
		end
	end

	return best_item
end

local function FindOperable(character, target, target_type, unused)
	local function IsAnyoneElseOperatingItem(character, item_component)
		for _, other in pairs(Character.CharacterList) do
			if other ~= character then
				if other.IsBot then
					-- Check if a bot has been ordered to operate this.
					if other.TeamID == character.TeamID and other.IsHuman and not other.IsIncapacitated then
						local active = other.AIController.ObjectiveManager.GetActiveObjective()
						if LuaUserData.IsTargetType(active, "Barotrauma.AIObjectiveOperateItem") and active.operateTarget == item_component then
							return true
						end
					end
				elseif other.SelectedItem and other.SelectedItem.HasTag("periscope") then
					-- Check if a player is already operating this.
					for turret_component in character.SelectedItem.GetConnectedComponents(Components.Turret) do
						if turret_component == item_component then
							return true
						end
					end
				end
			end
		end
		return false
	end

	local best_item = nil
	local best_score = -1

	for _, item in pairs(Submarine.MainSub.GetItems(true)) do
		local name = string.lower(item.Prefab.Name.Value)
		local id = string.lower(item.Prefab.Identifier.Value)
		local score = -1
		local component = nil

		if not item.HasTag("turret") and not item.HasTag("reactor") then goto continue end

		component = item.GetComponent(Components.Turret) or item.GetComponent(Components.Reactor)
		if not component then goto continue end

		if unused and IsAnyoneElseOperatingItem(character, component) then goto continue end

		-- Scoring: prioritize name over id, and both terms > target > type
		if target and target_type and string.find(name, target .. target_type) then
			score = 6
		elseif target and string.find(name, target) then
			score = 5
		elseif target_type and string.find(name, target_type) then
			score = 4
		elseif target and target_type and string.find(id, target .. target_type) then
			score = 3
		elseif target and string.find(id, target) then
			score = 2
		elseif target_type and string.find(id, target_type) then
			score = 1
		end

		if score > best_score then
			best_score = score
			best_item = item
			if score >= 5 then break end
		end

		::continue::
	end

	return best_item
end


-- Gives the character the Wait order. Optional parameter will make it continue to the next order after a number of seconds.
local function Wait(source, character, target, remaining_orders, first_order)
	local chatorder = GetOrCreateChatCommandsOrder(character, source)
	local orderPrefab = OrderPrefab.Prefabs["wait"]
	local order = Order(orderPrefab, Identifier.Empty, nil, nil).WithManualPriority(CharacterInfo.HighestManualOrderPriority)
	SetOrder(order, character, source, first_order and not AI_NPC.Config.EnableChat)

	local wait_time = tonumber(target)
	if wait_time and wait_time > 0 then
		local OrderText = "Waiting for " .. tostring(wait_time) .. " seconds."
		DebugOrdersSpeak(character, OrderText)
		UpdateOrderTooltip(chatorder.identifier, character, OrderText)
		if next(remaining_orders) then
			Timer.Wait(function () AI_NPC.Orders.ProcessOrder(source, character, remaining_orders) end, wait_time * 1000)
		else
			Timer.Wait(function () DismissOrders(character, true) end, wait_time * 1000)
		end
	else
		local OrderText = "Waiting."
		DebugOrdersSpeak(character, OrderText)
		if next(remaining_orders) then
			local chatorder = GetOrCreateChatCommandsOrder(character, source)
			chatorder.WaitForCompletion = "wait"
			OrderText = "Waiting for Wait order to finish."
			PrintOrdersDebugInfo("Setting wait for completion to wait.")
			chatorder.WaitForCompletionAction = function()
				PrintOrdersDebugInfo("Done waiting for completion.")
				chatorder.WaitForCompletion = ""
				chatorder.WaitForCompletionAction = nil
				AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
			end
		end
		UpdateOrderTooltip(chatorder.identifier, character, OrderText)
	end
end

-- Gives the character the Follow order.
local function Follow(source, character, target, remaining_orders, first_order)
	local found_target = nil
	
	if target and target == "me" then
		found_target = source
	elseif target then
		-- Find a friendly character by name.
		found_target = FindCharacter(character, target, nil, false, true)
	end
	
	if found_target then
		PrintOrdersDebugInfo(found_target.Name)
		local OrderText = "Following " .. found_target.Name .. "."
		DebugOrdersSpeak(character, OrderText)
		local chatorder = GetOrCreateChatCommandsOrder(character, source)
		local orderPrefab = OrderPrefab.Prefabs["follow"]
		local order = Order(orderPrefab, found_target, nil, found_target).WithManualPriority(chatorder.Priority+1)
		SetOrder(order, character, source, first_order and not AI_NPC.Config.EnableChat)
		
		if next(remaining_orders) then
			chatorder.WaitForCompletion = "follow"
			PrintOrdersDebugInfo("Setting wait for completion to follow.")
			OrderText =  "Waiting for Follow order to finish."
			chatorder.WaitForCompletionAction = function()
				PrintOrdersDebugInfo("Done waiting for completion.")
				chatorder.WaitForCompletion = ""
				chatorder.WaitForCompletionAction = nil
				AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
			end
		end

		UpdateOrderTooltip(chatorder.identifier, character, OrderText)
	else
		DebugOrdersSpeak(character, "Could not find " .. target .. " for follow command. Skipping.")
		AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
	end
end

-- Sets an objective to go to a certain place, structure, or character. Will continue to the next order afterward.
local function GoTo(source, character, target, target_type, remaining_orders, first_order)
	local found_target = nil
	
	-- Variable that decides how close to get before stopping.
	local CloseEnoughMultiplier = 1
	
	if target and target == "me" or target == "here" then
		found_target = source
		-- Let them stop a little further away from people.
		CloseEnoughMultiplier = Utils.RandomDecimal(1, 2, 1)
	end
	
	if not found_target and target then
		-- Find a location on the current submarine.
		if character.Submarine and not found_target then
			for hull in character.Submarine.GetHulls(false) do
				local name = string.lower(hull.DisplayName.Value)
				if target and target_type and string.find(name, "%f[%a]" .. target_type .. "%f[%A]") and string.find(name, "%f[%a]" .. target .. "%f[%A]") then
					found_target = hull
					break
				elseif (target and string.find(name, "%f[%a]" .. target .. "%f[%A]")) or (target_type and string.find(name, "%f[%a]" .. target_type .. "%f[%A]")) then
					found_target = hull
				elseif (target and string.find(name, target)) or (target_type and string.find(name, target_type)) then
					found_target = found_target or hull
				end
			end
		end

		if not found_target then
			found_target = FindRepairable(character, target, target_type, false)
		end

		if not found_target then
			found_target = FindCharacter(character, target, target_type, true, true)
			CloseEnoughMultiplier = Utils.RandomDecimal(1, 2, 1)
		end
	end

	if found_target then
		PrintOrdersDebugInfo(found_target)

		local OrderText = ""
		if LuaUserData.IsTargetType(found_target, "Barotrauma.Hull") then
			-- If it's a hull, use DisplayName.
			OrderText = "Going to " .. string.lower(tostring(found_target.DisplayName.Value)) .. "."
		elseif LuaUserData.IsTargetType(found_target, "Barotrauma.Item") then
			-- If it's an item, use the localized prefab Name.
			OrderText =  "Going to " .. string.lower(tostring(found_target.Prefab.Name.Value)) .. "."
		else
			OrderText =  "Going to " .. tostring(found_target.Name) .. "."
		end

		DebugOrdersSpeak(character, OrderText)

		if character.IsBot and character.IsHuman and character.AIController then
			DismissOrders(character, true)
			
			local manager = character.AIController.ObjectiveManager
			local gotoObjective = AIObjectiveGoTo(found_target, character, manager)
			gotoObjective.BasePriority = 100
			gotoObjective.CloseEnough = math.random(80, 100)
			gotoObjective.CloseEnoughMultiplier = CloseEnoughMultiplier
			--gotoObjective.ExtraDistanceOutsideSub = 100
            --gotoObjective.ExtraDistanceWhileSwimming = 100
			--gotoObjective.AllowGoingOutside = true
			--gotoObjective.IsFollowOrder = true
			---gotoObjective.Mimic = true
			
			gotoObjective.Completed.add(function ()
				if next(remaining_orders) then
					AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
				else
					Wait(source, character, "", remaining_orders)
				end
			end)
			
			gotoObjective.Abandoned.add(function ()
				AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
			end)	
			
			local chatorder = GetOrCreateChatCommandsOrder(character, source)
			chatorder.AddNewSubObjective(gotoObjective)
			UpdateOrderTooltip(chatorder.identifier, character, OrderText)
			--manager.AddObjective(gotoObjective)
		-- TODO: Experimental pet commands.
		--[[elseif character.AIController and character.IsPet then
			print(character.AIController)
			local AIState = LuaUserData.CreateEnumTable("Barotrauma.AIState")
			local aitarget = AITarget(found_target)
			character.AIController.SelectTarget(aitarget)
			character.AIController.State = AIState.Follow
			
			--character.AIController.IsBeingChasedBy(source)
			--character.AIController.SelectTarget(aitarget)
			--character.AIController.State = AIState.FleeTo]


			--LuaUserData.MakeMethodAccessible(Descriptors["Barotrauma.EnemyAIController"], "set_Reverse")
			--character.AIController.set_Reverse(true)]]--
		else
			DebugOrdersSpeak(character, "Could not find " .. target .. " for go-to command. Skipping.")
			AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
		end
	end
end

-- Sets a repair order or objective. Will continue to the next order.
-- If no target is found or is unknown, set a general repair order.
-- If a target is found, set a repair objective.
local function Repair(source, character, target, target_type, remaining_orders, first_order)
	local found_item = nil
	if target then
		found_item = FindRepairable(character, target, target_type, true)
	end

	if found_item then
		PrintOrdersDebugInfo(found_item)
		DismissOrders(character, true)
		local manager = character.AIController.ObjectiveManager
		local getRepairObjective = AIObjectiveRepairItem(character, found_item, manager, 1, true)
		getRepairObjective.BasePriority = 100
		getRepairObjective.Completed.add(function ()
			AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
		end)
		
		getRepairObjective.Abandoned.add(function ()
			AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
		end)	
		
		local chatorder = GetOrCreateChatCommandsOrder(character, source)
		chatorder.AddNewSubObjective(getRepairObjective)

		local OrderText = "Repairing " .. string.lower(found_item.Prefab.Name.Value) .. "."
		UpdateOrderTooltip(chatorder.identifier, character, OrderText)
	else
		if target and not character.Submarine then
			DebugOrdersSpeak(character, "I'm not on a submarine right now, so I can't accept specific repair orders. Accepting general repair orders instead.")
		elseif target then
			DebugOrdersSpeak(character, "Could not find broken " .. target .. " for repair command. Accepting general repair orders.")
		else
			DebugOrdersSpeak(character, "No repair target specified. Accepting general repair orders.")
		end

		local repairPrefab = OrderPrefab.Prefabs["repairsystems"]
		local repairOrder = Order(repairPrefab, nil, character).WithManualPriority(CharacterInfo.HighestManualOrderPriority)
		SetOrder(repairOrder, character, source, first_order and not AI_NPC.Config.EnableChat)
		
		local fixleaksPrefab = OrderPrefab.Prefabs["fixleaks"]
		local fixleaksOrder = Order(fixleaksPrefab, nil, character).WithManualPriority(CharacterInfo.HighestManualOrderPriority)
		SetOrder(fixleaksOrder, character, source, false)
		
		AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
	end
end

local function GetItem(source, character, target, target_type, remaining_orders, first_order)
	-- TODO: Ability to get an item if one is already in inventory?
	local found_items = {}
	
	if target then
		found_items = AI_NPC.Utils.FindItemOnAnyFriendlySubmarine(character, target, target_type, 5000, false, true, false, false, false)
	end
	
	if #found_items > 0 then
		PrintOrdersDebugInfo(found_items[1].item)
		local OrderText = "Getting " .. string.lower(found_items[1].item.Prefab.Name.Value) .. "."
		DebugOrdersSpeak(character, OrderText)
		DismissOrders(character, true)
		local manager = character.AIController.ObjectiveManager

		-- Try to let the character find and get the closest item of the same type.
		--local getItemObjective = AIObjectiveGetItem(character, found_items[1].item.Prefab.Identifier, manager, true) --, true, 99, false)
		local getItemObjective = AIObjectiveGetItem(character, found_items[1].item, manager, true) --, true, 99, false)
		getItemObjective.BasePriority = 100

		-- Don't auto-equip handlocker items, only equip equipment.
		local MapEntityCategory = LuaUserData.CreateEnumTable("Barotrauma.MapEntityCategory")
		local AutoEquip = not found_items[1].item.HasTag("handlocker") and (bit32.band(found_items[1].item.Prefab.Category, MapEntityCategory.Equipment) ~= 0)

		getItemObjective.Wear = AutoEquip
		getItemObjective.Equip = AutoEquip
		
		getItemObjective.AllowVariants = true
		
		-- If it successfully gets the item.
		getItemObjective.Completed.add(function ()
			AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
		end)
		
		-- If it abandons the objective, it's because it couldn't find the item. Possibly because it's on a station.
		getItemObjective.Abandoned.add(function ()
		
				-- Manually go to the exact item we found and try to take it.
				local gotoItemObjective = AIObjectiveGoTo(found_items[1].item, character, manager)
				gotoItemObjective.BasePriority = 100
				gotoItemObjective.Completed.add(function ()
					character.AIController.TakeItem(found_items[1].item, character.Inventory, AutoEquip, AutoEquip, true, true, true)
					
					AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
				end)

				local chatorder = GetOrCreateChatCommandsOrder(character, source)
				chatorder.AddNewSubObjective(gotoItemObjective)
		end)
		
		local chatorder = GetOrCreateChatCommandsOrder(character, source)
		chatorder.AddNewSubObjective(getItemObjective)
		UpdateOrderTooltip(chatorder.identifier, character, OrderText)
	else
		DebugOrdersSpeak(character, "Could not find " .. target .. " for get command. Skipping.")
		AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
	end
end

local function Fight(source, character, target, target_type, remaining_orders, first_order)
	local found_target = nil
	
	if target and target == "me" then
		found_target = source
	elseif target then
		found_target = FindCharacter(character, target, target_type, true, false)
	end

	if found_target then
		PrintOrdersDebugInfo(found_target)
		local OrderText = "Fighting " .. tostring(found_target.Name) .. "."
		DebugOrdersSpeak(character, OrderText)
		DismissOrders(character, true)
		
		local manager = character.AIController.ObjectiveManager
		local gotoObjective = AIObjectiveGoTo(found_target, character, manager)
		gotoObjective.BasePriority = 100
		gotoObjective.CloseEnoughMultiplier = Utils.RandomDecimal(1, 2, 1)
		
		gotoObjective.Completed.add(function ()
			character.AIController.AddCombatObjective(AIObjectiveCombat.CombatMode.Offensive, found_target)
		end)

		local chatorder = GetOrCreateChatCommandsOrder(character, source)
		chatorder.AddNewSubObjective(gotoObjective)
		UpdateOrderTooltip(chatorder.identifier, character, OrderText)
	else
		if target then
			DebugOrdersSpeak(character, "Could not find " .. target .. " to fight. Accepting general fight intruder order instead.")
		else
			DebugOrdersSpeak(character, "No target specified. Accepting general fight intruder order instead.")
		end

		local orderPrefab = OrderPrefab.Prefabs["fightintruders"]
		local order = Order(orderPrefab, nil, source).WithManualPriority(CharacterInfo.HighestManualOrderPriority)
		SetOrder(order, character, source, first_order and not AI_NPC.Config.EnableChat)
	end
end

local function DropItem(source, character, target, target_type, remaining_orders, first_order)
	local found_item = nil
	if target then
		found_item = FindItemInInventory(character, target, target_type, true)
	end

	if found_item then
		PrintOrdersDebugInfo(found_item)
		DebugOrdersSpeak(character, "Dropping " .. string.lower(found_item.Prefab.Name.Value) .. ".")
		found_item.DontCleanUp = true
		found_item.Drop(character)
	else
		DebugOrdersSpeak(character, "Could not find " .. target .. " in inventory for drop command. Skipping")
	end

	AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
end

local function GiveItem(source, character, target, target_type, remaining_orders, first_order)
	local found_item = nil
	if target then
		found_item = FindItemInInventory(character, target, target_type, true)
	end

	if found_item then
		PrintOrdersDebugInfo(found_item)
		local OrderText = "Giving " .. string.lower(found_item.Prefab.Name.Value) .. " to " .. source.Name .. "."
		DebugOrdersSpeak(character, OrderText)
		DismissOrders(character, true)
		local manager = character.AIController.ObjectiveManager
		local gotoObjective = AIObjectiveGoTo(source, character, manager)
		gotoObjective.BasePriority = 100
		--gotoObjective.AllowGoingOutside = true;

		if found_item.ParentInventory == character.Inventory then
			character.Inventory.TryPutItem(found_item, character, { InvSlotType.LeftHand, InvSlotType.RightHand }, true)
		end

		gotoObjective.Completed.add(function ()
			if found_item.ParentInventory == character.Inventory then
				character.SelectCharacter(source)

				if SERVER then 
					character.SelectedCharacter.Inventory.TryPutItem(found_item, source, found_item.AllowedSlots);
				else
					if source.AIController then
						--source.AIController.TakeItem(found_item, source.Inventory, true, true, false, true, false)
						local success = source.AIController.TakeItem(found_item, source.Inventory, false)
						if not success then
							found_item.DontCleanUp = true
							found_item.Drop(character)
						end
						-- Try hands first
						--[[local success = source.Inventory:TryPutItem(found_item, source, { InvSlotType.LeftHand, InvSlotType.RightHand }, true)

						-- Fallback to equipping if hands fail (for suits)
						if not success then
							success = source.Inventory:TryPutItem(found_item, source, { InvSlotType.OuterClothes }, true)
						end]]--
					end
				end
			end
			
			AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
		end)
		
		
		gotoObjective.Abandoned.add(function ()
			AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
		end)
		
		local chatorder = GetOrCreateChatCommandsOrder(character, source)
		chatorder.AddNewSubObjective(gotoObjective)
		UpdateOrderTooltip(chatorder.identifier, character, OrderText)
	else
		DebugOrdersSpeak(character, "Could not find " .. target .. " for give command. Skipping.")
		AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
	end
end

local function TakeItem(source, character, target, target_type, remaining_orders, first_order)

	local found_item = nil
	if target then
		found_item = FindItemInInventory(source, target, target_type, true)
	end

	if found_item then
		PrintOrdersDebugInfo(found_item)
		local OrderText = "Taking " .. string.lower(found_item.Prefab.Name.Value) .. " from " .. source.Name .. "."
		DebugOrdersSpeak(character, OrderText)
		DismissOrders(character, true)
		local manager = character.AIController.ObjectiveManager
		local gotoObjective = AIObjectiveGoTo(source, character, manager)
		--gotoObjective.AllowGoingOutside = true;
		gotoObjective.BasePriority = 100

		-- Don't auto-equip handlocker items, only equip equipment.
		local MapEntityCategory = LuaUserData.CreateEnumTable("Barotrauma.MapEntityCategory")
		local AutoEquip = not found_item.HasTag("handlocker") and (bit32.band(found_item.Prefab.Category, MapEntityCategory.Equipment) ~= 0)

		gotoObjective.Completed.add(function ()
			
			if found_item.ParentInventory == source.Inventory then
				character.SelectCharacter(source)

				if SERVER then 
					character.SelectedCharacter.Inventory.TryPutItem(found_item, character, found_item.AllowedSlots);
					--character.SelectedCharacter.Inventory.TryPutItem(found_item, source, found_item.AllowedSlots);
				else
					if character.AIController then
						character.AIController.TakeItem(found_item, character.Inventory, AutoEquip, AutoEquip)
					end
				end
			end
			
			AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
		end)
		
		gotoObjective.Abandoned.add(function ()
			AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
		end)
		
		local chatorder = GetOrCreateChatCommandsOrder(character, source)
		chatorder.AddNewSubObjective(gotoObjective)
		UpdateOrderTooltip(chatorder.identifier, character, OrderText)
	else
		DebugOrdersSpeak(character, "Could not find " .. target .. " for take command. Skipping.")
		AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
	end
end

local function Fabricate(source, character, target, target_type, remaining_orders, first_order)

	-- Gets a lot of ingredients from the fabricator and its linked cabinets, plus the character's inventory.
	local function GetExtendedIngredients(fabricator_component, character)
		fabricator_component.user = character
		fabricator_component:RefreshAvailableIngredients()

		local ingredients = {}

		-- Flatten existing ingredients
		for key in fabricator_component.availableIngredients.Keys do
			for item in fabricator_component.availableIngredients[key] do
				table.insert(ingredients, item)
			end
		end

		-- Add character inventory items
		for item in character.Inventory.AllItems do
			if item and not item.Removed then
				table.insert(ingredients, item)
			end
		end

		return ingredients
	end

	-- Checks if a recipe can be fabricated given by the character with the available ingredients.
	local function CanBeFabricated(fabricator_component, recipe, availableItems, character, debug)
		if not recipe or not availableItems then
			PrintOrdersDebugInfo("Missing recipe or available items.")
			return false
		end

		-- Check if the character knows the recipe
		if recipe.RequiresRecipe and fabricator_component.MissingRequiredRecipe(recipe, character) then
			PrintOrdersDebugInfo("Character is missing the required recipe for: " .. recipe.TargetItem.Name.Value)
			return false
		end

		local matchedItems = {}

		for _, required in ipairs(recipe.RequiredItems) do
			local count = 0
			local requiredAmount = required.Amount or 1
			local matchedThisRequirement = false

			for _, item in ipairs(availableItems) do
				if item and not item.Removed and not matchedItems[item] and required:MatchesItem(item) then
					count = count + 1
					matchedItems[item] = true
					if count >= requiredAmount then
						matchedThisRequirement = true
						break
					end
				end
			end

			if count < requiredAmount then
				PrintOrdersDebugInfo("Missing requirement: needed " .. requiredAmount .. ", found " .. count)
				return false
			end
		end

		PrintOrdersDebugInfo("All required ingredients found for: " .. recipe.TargetItem.Name.Value)
		return true
	end

	-- Gets a craftable recipe matching the target and target_type.
	local function GetCraftableRecipe(fabricator_component, itemToCraft, itemToCraftType, character)
		local found_recipe = nil
		local best_score = -1

		if not fabricator_component then return nil end

		fabricator_component.user = character
		fabricator_component.RefreshAvailableIngredients()
		local all_ingredients = GetExtendedIngredients(fabricator_component, character)

		for _, recipe in pairs(fabricator_component.fabricationRecipes) do
			local name = string.lower(recipe.TargetItem.Name.Value)
			local id = string.lower(recipe.TargetItemPrefabIdentifier.ToString())
			local score = -1

			local name_has_target = itemToCraft and string.find(name, itemToCraft)
			local name_has_type = itemToCraftType and string.find(name, itemToCraftType)

			local id_has_target = itemToCraft and string.find(id, itemToCraft)
			local id_has_type = itemToCraftType and string.find(id, itemToCraftType)

			-- Scoring priority
			if name_has_target and name_has_type then
				score = 4
			elseif name_has_target then
				score = 3
			elseif name_has_type then
				score = 2
			elseif id_has_target and id_has_type then
				score = 1
			elseif id_has_target or id_has_type then
				score = 0
			end

			if score > best_score and CanBeFabricated(fabricator_component, recipe, all_ingredients, character) then
				best_score = score
				found_recipe = recipe
				if score == 4 then break end -- Best match found
			end
		end
		if found_recipe then
			print(found_recipe.TargetItem.Name.Value)
		end
		return found_recipe
	end
	
	-- Starts the fabrication process.
	local function TurnOnFabricator(fabricator_component, amount, recipe, character)
		-- Clears items from the fabricator's OutputContainer.Inventory using only stable overloads.
		local function ClearFabricatorOutput(component, character)
			local inv = component.OutputContainer and component.OutputContainer.Inventory
			if not inv or not inv.AllItems then
				PrintOrdersDebugInfo("Fabricator has no OutputContainer.Inventory.")
				return false
			end

			-- snapshot first (moving items mutates the inventory)
			local outs = {}
			for it in inv.AllItems do
				if it and not it.Removed then table.insert(outs, it) end
			end
			if #outs == 0 then return false end

			local cleared = 0
			for _, it in ipairs(outs) do
				-- make it eligible for later cleanup/storage
				pcall(function() it.DontCleanUp = false end)

				-- try the most stable overloads only
				local placed = false
				local ok, res = pcall(function()
					-- 2-arg overload: TryPutItem(Item, Character)
					return character.Inventory:TryPutItem(it, character)
				end)
				placed = ok and res or false

				if not placed then
					-- couldn't pocket -> drop at character (avoid SetTransform to dodge overload issues)
					pcall(function() it:Drop(character) end)
				end

				-- schedule relocation by the bot AI
				if character.AIController and character.AIController.HandleRelocation then
					pcall(function() character.AIController:HandleRelocation(it) end)
				end

				cleared = cleared + 1
			end

			PrintOrdersDebugInfo(("Cleared %d item(s) from fabricator output."):format(cleared))
			return true
		end

		ClearFabricatorOutput(fabricator_component, character)

		fabricator_component.AmountToFabricate = amount
		fabricator_component.StartFabricating(recipe, character)
		return true
	end

	local found_fabricator = nil
	local found_medical_fabricator = nil
	
	if character.Submarine and target then
		-- Find a fabricator on the current submarine.
		for repairable in Item.RepairableItems do
			if character.Submarine.IsEntityFoundOnThisSub(repairable, false) then
				if repairable.HasTag("fabricator") then
					found_fabricator = repairable
				elseif repairable.HasTag("medicalfabricator") then
					found_medical_fabricator = repairable
				end
			end
		end
		
		-- Find a fabricator on attached submarine.
		if not found_fabricator or not found_medical_fabricator then
			for repairable in Item.RepairableItems do
				if not found_fabricator and repairable.HasTag("fabricator") and character.Submarine.IsEntityFoundOnThisSub(repairable, true) then
					found_fabricator = repairable
				elseif not found_medical_fabricator and repairable.HasTag("medicalfabricator") and character.Submarine.IsEntityFoundOnThisSub(repairable, true) then
					found_medical_fabricator = repairable
				end
			end
		end
	end

	local fabricator_to_use = nil
	local component_to_use = nil
	local recipe = nil

	if found_fabricator then
		PrintOrdersDebugInfo("Fabricator: " .. found_fabricator.ToString())
		local fabricator_component = found_fabricator and found_fabricator.GetComponentString("Fabricator") or nil
		recipe = GetCraftableRecipe(fabricator_component, target, target_type, character)
	
		if recipe then
			fabricator_to_use = found_fabricator
			component_to_use = fabricator_component
		end
	end

	if not fabricator_to_use and found_medical_fabricator then
		PrintOrdersDebugInfo("Medical Fabricator: " .. found_medical_fabricator.ToString())

		local medical_fabricator_component = found_medical_fabricator and  found_medical_fabricator.GetComponentString("Fabricator") or nil
		recipe = GetCraftableRecipe(medical_fabricator_component, target, target_type, character)

		if recipe then	
			fabricator_to_use = found_medical_fabricator
			component_to_use = medical_fabricator_component
		end
	end

	if recipe and fabricator_to_use and component_to_use then
		DismissOrders(character, true)
		PrintOrdersDebugInfo("Recipe: " .. recipe.DisplayName.Value)
		local OrderText = "Going to " .. string.lower(fabricator_to_use.Prefab.Name.Value) .. " to craft " .. string.lower(recipe.TargetItem.Name.Value) .. "."
		DebugOrdersSpeak(character, OrderText)

		local manager = character.AIController.ObjectiveManager

		local gotoItemObjective = AIObjectiveGoTo(fabricator_to_use, character, manager)
		gotoItemObjective.BasePriority = 100
		
		gotoItemObjective.Completed.add(function ()
			local elapsed = 0
			local timeout = 20
			-- Auto-dismisses the wait order once an item begins fabricating.
			-- Either once the fabricator is done or the timeout occurs.
			local function WaitUntilFabricationDone()
				Timer.Wait(function ()
					if not component_to_use.IsActive or elapsed >= timeout then
						if next(remaining_orders) then
							DismissOrders(character, true)
						end
					else
						elapsed = elapsed + 1
						WaitUntilFabricationDone()
					end
				end, 1000)
			end

			-- Make the character the user and select the fabricator so that it will use the
			-- character's inventory.
			component_to_use.user = character
			character.SelectedItem = component_to_use.Item

			-- Start the fabrication process.
			TurnOnFabricator(component_to_use, 1, recipe, character)

			-- Create a wait order, if there are others after this then the Wait order
			-- will automatically wait for the Wait order to be dismissed before continuing.
			Wait(source, character, "", remaining_orders)

			-- Dismiss the Wait order automatically.
			WaitUntilFabricationDone()

		end)
		
		local chatorder = GetOrCreateChatCommandsOrder(character, source)
		chatorder.AddNewSubObjective(gotoItemObjective)
		UpdateOrderTooltip(chatorder.identifier, character, OrderText)
	else
		if not recipe then
			DebugOrdersSpeak(character, "Failed to find a recipe for " .. target .. " at a fabricator with the required ingredients. Skipping.")
		else
			DebugOrdersSpeak(character, "Failed to craft " .. target .. ". Skipping.")
		end
		
		AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
		return
	end
end

local function FindIngredientsAndFabricate(source, character, target, target_type, remaining_orders, first_order)

	-- Temporary tags we add to items (tag -> item) so we can clean them up later
	local tempTaggedItems = {}
	local selfIngredientTagPrefix = "aicraft_lowcond"
	local AllowRecycling = true

	-- Rules for whether an ingredient is obtainable.
	local function ShouldItemBeConsideredFetchable(item, character)
		if not item or item.Removed then return false end
		if not character or not character.Submarine then return false end
		if not character.Submarine:IsEntityFoundOnThisSub(item, true) then return false end

		-- Access and ownership.
		if not item:HasAccess(character) then return false end
		if character:IsItemTakenBySomeoneElse(item) then return false end

		-- Team and legitimacy rules.
		if not character:IsOnFriendlyTeam(item.Submarine.TeamID) then return false end
		if item.Illegitimate then return false end

		return true
	end

	-- Gets all obtainable items.
	local function GetFetchableItems(character)
		local items = {}
		for it in Item.ItemList do
			if ShouldItemBeConsideredFetchable(it, character) then
				table.insert(items, it)
			end
		end
		return items
	end

	-- Gets a lot of ingredients from the fabricator and its linked cabinets, plus the character's inventory.
	local function GetExtendedIngredients(fabricator_component, character)
		fabricator_component.user = character
		fabricator_component:RefreshAvailableIngredients()

		local ingredients = {}

		-- Flatten existing ingredients.
		for key in fabricator_component.availableIngredients.Keys do
			for item in fabricator_component.availableIngredients[key] do
				table.insert(ingredients, item)
			end
		end

		-- Add character inventory items.
		for item in character.Inventory.AllItems do
			if item and not item.Removed then
				table.insert(ingredients, item)
			end
		end

		return ingredients
	end

	-- Safe field access: returns nil if the member doesn't exist/throws.
	local function safeget(obj, field)
		local ok, val = pcall(function() return obj[field] end)
		if ok then return val end
		return nil
	end

	-- Map tag requirements to concrete item identifiers by scanning known prefabs.
	local function resolveTagsToIdentifiers(tagsEnumerable)
		local results = {}
		if not tagsEnumerable then return results end
		-- Collect tags into a Lua set for quick lookup
		local tags = {}
		for t in tagsEnumerable do tags[t] = true end

		for prefab in ItemPrefab.Prefabs do
			-- prefab.Tags is Identifier[]; use Contains for Identifier
			if prefab and prefab.Tags then
				for tag, _ in pairs(tags) do
					if prefab.Tags:Contains(tag) then
						table.insert(results, prefab.Identifier)
						break
					end
				end
			end
		end
		return results
	end

	-- Robustly resolve allowed item identifiers for a fabrication requirement.
	local function GetRequirementIdentifiers(required)
		local ids = {}

		-- 1) RequiredItemByIdentifier commonly exposes .Identifiers (IEnumerable<Identifier>)
		local identifiers = safeget(required, "Identifiers")
		if identifiers then
			for id in identifiers do table.insert(ids, id) end
			if #ids > 0 then return ids end
		end

		-- 2) Some variants expose .AllowedIdentifiers (IEnumerable<Identifier>)
		local allowed = safeget(required, "AllowedIdentifiers")
		if allowed then
			for id in allowed do table.insert(ids, id) end
			if #ids > 0 then return ids end
		end

		-- 3) Single prefab
		local prefab = safeget(required, "ItemPrefab")
		if prefab and prefab.Identifier then
			table.insert(ids, prefab.Identifier)
			return ids
		end

		-- 4) Multiple prefabs
		local prefabs = safeget(required, "ItemPrefabs")
		if prefabs then
			for p in prefabs do
				if p and p.Identifier then table.insert(ids, p.Identifier) end
			end
			if #ids > 0 then return ids end
		end

		-- 5) Tag-based requirements → resolve to known prefabs that carry any of the tags
		local tags = safeget(required, "Tags")
		if tags then
			ids = resolveTagsToIdentifiers(tags)
			if #ids > 0 then return ids end
		end

		return ids -- empty if nothing resolvable
	end

	local function IdentifiersEqual(a, b)
		if not a or not b then return false end
		local sa = (type(a) == "string") and a or (a.ToString and a:ToString()) or tostring(a)
		local sb = (type(b) == "string") and b or (b.ToString and b:ToString()) or tostring(b)
		return sa == sb
	end

	local function IdKey(id)
		return (type(id)=="string") and id or (id.ToString and id:ToString()) or tostring(id)
	end

	local function AsIdentifier(id)
		return (type(id)=="string") and Identifier(id) or id
	end

	-- Count how many items with a given prefab identifier exist in the given item list
	local function CountByIdentifier(items, id)
		local c = 0
		for _, it in ipairs(items) do
			if it and it.Prefab and it.Prefab.Identifier and IdentifiersEqual(it.Prefab.Identifier, id) then
				c = c + 1
			end
		end
		return c
	end

	-- Choose which identifiers to fetch for a single requirement with alternatives,
	-- preferring identifiers that are plentiful on the sub. `reserve` tracks what's
	-- already been "claimed" by earlier requirements to avoid double counting.
	local function SelectIdentifiersForRequirement(required, needed, availableOnSub, reserve)
		reserve = reserve or {}
		local result = {}
		local allowed = GetRequirementIdentifiers(required) or {}
		if #allowed == 0 or needed <= 0 then return result, reserve end

		-- build/refresh counts, respecting previous reservations
		local counts = {}
		for _, id in ipairs(allowed) do
			local k = IdKey(id)
			if reserve[k] == nil then
				reserve[k] = CountByIdentifier(availableOnSub, id)
			end
			counts[k] = reserve[k]
		end

		-- sort allowed by remaining count desc
		table.sort(allowed, function(a, b)
			return (counts[IdKey(a)] or 0) > (counts[IdKey(b)] or 0)
		end)

		-- greedily take from the most abundant ids
		for _, id in ipairs(allowed) do
			local k = IdKey(id)
			local have = counts[k] or 0
			if have > 0 then
				local take = math.min(needed - #result, have)
				for i = 1, take do table.insert(result, AsIdentifier(id)) end
				reserve[k] = have - take
				if #result >= needed then break end
			end
		end

		-- still short? fill with the first allowed id (even if not present on sub)
		if #result < needed then
			local fill = AsIdentifier(allowed[1])
			for i = #result + 1, needed do table.insert(result, fill) end
		end

		return result, reserve
	end

	-- Checks if a recipe is a recycling one that requires itself.
	local function IsRecyclingRecipe(recipe, required)
		local ids = GetRequirementIdentifiers(required) or {}
		local targetId = recipe.TargetItemPrefabIdentifier
		for _, id in ipairs(ids) do
			if IdentifiersEqual(id, targetId) then return true end
		end
		return false
	end

	-- Checks if an item is eligible to be recycled.
	local function ItemCanBeRecycled(required, item, recipe)
		if not (item and required and required:MatchesItem(item)) then return false end

		if AllowRecycling and IsRecyclingRecipe(recipe, required) then
			local ok, suitable = pcall(function()
				return required:IsConditionSuitable(item.Condition)
			end)
			if ok then return suitable end
			return false
		end
		return true
	end

	-- Tags low condition items eligible for recycling, so that the tag can be passed into GetItems AI Objective constructor.
	local function TagLowConditionRecyclingIngredients(recipe, required, needed, character)
		local taggedIdents = {}
		if needed <= 0 or not character or not character.Submarine then return taggedIdents end

		local targetId = recipe.TargetItemPrefabIdentifier
		local tagBase  = string.format("%s_%s_%d", selfIngredientTagPrefix,
									(targetId.ToString and targetId:ToString()) or tostring(targetId),
									character.ID)

		local count = 0
		for item in Item.ItemList do
			if item and not item.Removed
			and item.Prefab and item.Prefab.Identifier
			and character.Submarine:IsEntityFoundOnThisSub(item, true)
			-- self-ingredient: same identifier + engine’s condition rule
			and IdentifiersEqual(item.Prefab.Identifier, targetId)
			and required:MatchesItem(item)
			and required:IsConditionSuitable(item.Condition) then
				local tagStr = string.format("%s_%d", tagBase, item.ID or math.random(1, 1e6))
				local tag = Identifier(tagStr)
				item:AddTag(tag)
				tempTaggedItems[tagStr] = item
				table.insert(taggedIdents, tag)
				count = count + 1
				if count >= needed then break end
			end
		end
		return taggedIdents
	end

	-- Remove any temporary tags.
	local function CleanupTempTags()
		for tagStr, it in pairs(tempTaggedItems) do
			local tag = Identifier(tagStr)
			if it and not it.Removed then
				it:RemoveTag(tag)
			end
			tempTaggedItems[tagStr] = nil
		end
	end

	local function IsExactRecipeMatch(recipe, target, target_type)
		if not recipe or not target then return false end
		local name = string.lower(recipe.TargetItem.Name.Value)
		target = string.lower(target)
		if not target_type or target_type == "" then
			-- exact name equality when target_type is nil/empty
			return name == target
		end
		-- both target and target_type must appear in the recipe name
		local ttype = string.lower(target_type)
		return string.find(name, target, 1, true) and string.find(name, ttype, 1, true)
	end

	local function GetMissingRequirementCounts(recipe, availableItems)
		local missing = {}
		if not recipe or not availableItems then return missing end

		local matched = {}
		for _, required in ipairs(recipe.RequiredItems) do
			local requiredAmount = required.Amount or 1
			local have = 0

			for _, it in ipairs(availableItems) do
				if it and not it.Removed and not matched[it] and required:MatchesItem(it) and ItemCanBeRecycled(required, it, recipe) then
					have = have + 1
					matched[it] = true
					if have >= requiredAmount then break end
				end
			end

			local short = requiredAmount - have
			if short > 0 then
				table.insert(missing, { required = required, short = short })
			end
		end
		return missing
	end

	-- sums s.short across a shortages array
	local function SumShortages(shortages)
		local n = 0
		for _, s in ipairs(shortages or {}) do n = n + (s.short or 0) end
		return n
	end

	-- counts how many required amounts are already covered by "availableNow"
	local function CountSatisfiedNow(recipe, availableNow)
		local matched, have = {}, 0
		for _, required in ipairs(recipe.RequiredItems) do
			local need, got = required.Amount or 1, 0
			for _, it in ipairs(availableNow) do
				if it and not it.Removed and not matched[it]
				and ItemCanBeRecycled(required, it, recipe) then
					matched[it] = true
					got = got + 1
					if got >= need then break end
				end
			end
			have = have + math.min(got, need)
		end
		return have
	end

	-- Finds the "best" exact matching recipe to use.
	-- Uses the one with the fewest missing ingredients.
	local function FindBestExactMatchRecipe(fabricator_component, target, target_type, character)
		fabricator_component.user = character
		fabricator_component:RefreshAvailableIngredients()

		local availableNow   = GetExtendedIngredients(fabricator_component, character)
		local availableOnSub = GetFetchableItems(character)


		local zeroCandidate, zeroShortagesNow = nil, nil
		local best, bestShortagesNow = nil, {}
		local bestMissingOnSub, bestMissingNow, bestSatisfiedNow = math.huge, math.huge, -1

		for _, r in pairs(fabricator_component.fabricationRecipes) do
			if IsExactRecipeMatch(r, target, target_type) then
				local shortagesNow  = GetMissingRequirementCounts(r, availableNow)   or {}
				local shortagesSub  = GetMissingRequirementCounts(r, availableOnSub) or {}
				local missingNow    = SumShortages(shortagesNow)
				local missingOnSub  = SumShortages(shortagesSub)
				local satisfiedNow  = CountSatisfiedNow(r, availableNow)

				-- hard preference: if we can satisfy this variant entirely from the sub, take it
				if missingOnSub == 0 then
					zeroCandidate, zeroShortagesNow = r, shortagesNow
					break
				end

				local better =
					(missingOnSub < bestMissingOnSub) or
					(missingOnSub == bestMissingOnSub and missingNow < bestMissingNow) or
					(missingOnSub == bestMissingOnSub and missingNow == bestMissingNow and satisfiedNow > bestSatisfiedNow)

				if better then
					best, bestShortagesNow = r, shortagesNow
					bestMissingOnSub, bestMissingNow, bestSatisfiedNow = missingOnSub, missingNow, satisfiedNow
				end
			end
		end

		if zeroCandidate then
			return zeroCandidate, (zeroShortagesNow or {}), availableNow
		end
		return best, (bestShortagesNow or {}), availableNow
	end

	-- Checks if a recipe can be fabricated given by the character with the available ingredients.
	local function CanBeFabricated(fabricator_component, recipe, availableItems, character, debug)
		if not recipe or not availableItems then
			PrintOrdersDebugInfo("Missing recipe or available items.")
			return false
		end

		-- Check if the character knows the recipe
		if recipe.RequiresRecipe and fabricator_component.MissingRequiredRecipe(recipe, character) then
			PrintOrdersDebugInfo("Character is missing the required recipe for: " .. recipe.TargetItem.Name.Value)
			return false
		end

		local matchedItems = {}

		for _, required in ipairs(recipe.RequiredItems) do
			local count = 0
			local requiredAmount = required.Amount or 1
			local matchedThisRequirement = false

			for _, item in ipairs(availableItems) do
				if item and not item.Removed and not matchedItems[item] and required:MatchesItem(item) then
					count = count + 1
					matchedItems[item] = true
					if count >= requiredAmount then
						matchedThisRequirement = true
						break
					end
				end
			end

			if count < requiredAmount then
				PrintOrdersDebugInfo("Missing requirement: needed " .. requiredAmount .. ", found " .. count)
				return false
			end
		end

		PrintOrdersDebugInfo("All required ingredients found for: " .. recipe.TargetItem.Name.Value)
		return true
	end

	-- Gets a craftable recipe matching the target and target_type.
	local function GetCraftableRecipe(fabricator_component, itemToCraft, itemToCraftType, character, requireAllIngredients)
		requireAllIngredients = requireAllIngredients ~= false  -- default true
		local found_recipe, best_score = nil, -1
		local found_has_all_mats = false

		if not fabricator_component then return nil, false end

		local found_recipe = nil
		local best_score = -1

		if not fabricator_component then return nil end

		fabricator_component.user = character
		fabricator_component:RefreshAvailableIngredients()
		local all_ingredients = GetExtendedIngredients(fabricator_component, character)

		for _, recipe in pairs(fabricator_component.fabricationRecipes) do
			local name = string.lower(recipe.TargetItem.Name.Value)
			local id = string.lower(recipe.TargetItemPrefabIdentifier.ToString())
			local score = -1

			local name_has_target = itemToCraft and string.find(name, itemToCraft, 1, true)
			local name_has_type   = itemToCraftType and string.find(name, itemToCraftType, 1, true)
			local id_has_target   = itemToCraft and string.find(id, itemToCraft, 1, true)
			local id_has_type     = itemToCraftType and string.find(id, itemToCraftType, 1, true)

			-- Scoring priority
			if name_has_target and name_has_type then
				score = 4
			elseif name_has_target then
				score = 3
			elseif name_has_type then
				score = 2
			elseif id_has_target and id_has_type then
				score = 1
			elseif id_has_target or id_has_type then
				score = 0
			end

			if score > -1 then
				local canCraft = CanBeFabricated(fabricator_component, recipe, all_ingredients, character)
				-- If requireAllIngredients==true, we filter; otherwise we only *record* craftability.
				if (requireAllIngredients and canCraft) or (not requireAllIngredients) then
					if score > best_score then
						best_score = score
						found_recipe = recipe
						found_has_all_mats = canCraft
						if score == 4 and (requireAllIngredients and canCraft) then break end
					end
				end
			end
		end
		if found_recipe then
			print(found_recipe.TargetItem.Name.Value)
		end
		return found_recipe, found_has_all_mats
	end

	-- Starts the fabrication process.
	local function TurnOnFabricator(fabricator_component, amount, recipe, character)

		-- Clears items from the fabricator's OutputContainer.Inventory using only stable overloads.
		local function ClearFabricatorOutput(component, character)
			local inv = component.OutputContainer and component.OutputContainer.Inventory
			if not inv or not inv.AllItems then
				PrintOrdersDebugInfo("Fabricator has no OutputContainer.Inventory.")
				return false
			end

			-- snapshot first (moving items mutates the inventory)
			local outs = {}
			for it in inv.AllItems do
				if it and not it.Removed then table.insert(outs, it) end
			end
			if #outs == 0 then return false end

			local cleared = 0
			for _, it in ipairs(outs) do
				-- make it eligible for later cleanup/storage
				pcall(function() it.DontCleanUp = false end)

				-- try the most stable overloads only
				local placed = false
				local ok, res = pcall(function()
					-- 2-arg overload: TryPutItem(Item, Character)
					return character.Inventory:TryPutItem(it, character)
				end)
				placed = ok and res or false

				if not placed then
					-- couldn't pocket -> drop at character (avoid SetTransform to dodge overload issues)
					pcall(function() it:Drop(character) end)
				end

				-- schedule relocation by the bot AI
				if character.AIController and character.AIController.HandleRelocation then
					pcall(function() character.AIController:HandleRelocation(it) end)
				end

				cleared = cleared + 1
			end

			PrintOrdersDebugInfo(("Cleared %d item(s) from fabricator output."):format(cleared))
			return true
		end

		ClearFabricatorOutput(fabricator_component, character)

		fabricator_component.AmountToFabricate = amount
		fabricator_component.StartFabricating(recipe, character)
		return true
	end

	local function GoToAndFabricate(source, character, remaining_orders, fabricator_to_use, component_to_use, recipe)
		DismissOrders(character, true)
		PrintOrdersDebugInfo("Recipe: " .. recipe.DisplayName.Value)
		local OrderText = "Going to " .. string.lower(fabricator_to_use.Prefab.Name.Value) .. 
						" to craft " .. string.lower(recipe.TargetItem.Name.Value) .. "."
		DebugOrdersSpeak(character, OrderText)

		local manager = character.AIController.ObjectiveManager
		local gotoItemObjective = AIObjectiveGoTo(fabricator_to_use, character, manager)
		gotoItemObjective.BasePriority = 100

		gotoItemObjective.Completed.add(function ()
			local elapsed, timeout = 0, 20
			local function WaitUntilFabricationDone()
				Timer.Wait(function ()
					if not component_to_use.IsActive or elapsed >= timeout then
						if next(remaining_orders) then
							DismissOrders(character, true)
						end
					else
						elapsed = elapsed + 1
						WaitUntilFabricationDone()
					end
				end, 1000)
			end

			component_to_use.user = character
			character.SelectedItem = component_to_use.Item
			TurnOnFabricator(component_to_use, 1, recipe, character)
			Wait(source, character, "", remaining_orders)
			WaitUntilFabricationDone()
		end)

		local chatorder = GetOrCreateChatCommandsOrder(character, source)
		chatorder.AddNewSubObjective(gotoItemObjective)
		UpdateOrderTooltip(chatorder.identifier, character, OrderText)
	end

	local found_fabricator = nil
	local found_medical_fabricator = nil
	
	if character.Submarine and target then
		-- Find a fabricator on the current submarine.
		for repairable in Item.RepairableItems do
			if character.Submarine.IsEntityFoundOnThisSub(repairable, false) then
				if repairable.HasTag("fabricator") then
					found_fabricator = repairable
				elseif repairable.HasTag("medicalfabricator") then
					found_medical_fabricator = repairable
				end
			end
		end
		
		-- Find a fabricator on attached submarine.
		if not found_fabricator or not found_medical_fabricator then
			for repairable in Item.RepairableItems do
				if not found_fabricator and repairable.HasTag("fabricator") and character.Submarine.IsEntityFoundOnThisSub(repairable, true) then
					found_fabricator = repairable
				elseif not found_medical_fabricator and repairable.HasTag("medicalfabricator") and character.Submarine.IsEntityFoundOnThisSub(repairable, true) then
					found_medical_fabricator = repairable
				end
			end
		end
	end

	-- Toggle: if true, exact-match fallback only checks recipes on the NPC's current submarine
	local requireSameSubForFallback = true

	local fabricator_to_use = nil
	local component_to_use = nil
	local recipe = nil

	local recipeHasMats = false
	if found_fabricator then
		PrintOrdersDebugInfo("Fabricator: " .. found_fabricator.ToString())
		local fabricator_component = found_fabricator and found_fabricator.GetComponentString("Fabricator") or nil
		recipe, recipeHasMats = GetCraftableRecipe(fabricator_component, target, target_type, character, true)
		if recipe then
			fabricator_to_use = found_fabricator
			component_to_use = fabricator_component
		end
	end

	if not recipe and found_fabricator and requireSameSubForFallback then
		local fabricator_component = found_fabricator.GetComponentString("Fabricator")
		local bestRecipe, shortagesNow = FindBestExactMatchRecipe(fabricator_component, target, target_type, character)
		if bestRecipe and SumShortages(shortagesNow) > 0 then
			PrintOrdersDebugInfo("Fallback exact match found on current sub's fabricator, missing ingredients.")
			recipe = bestRecipe
			fabricator_to_use = found_fabricator
			component_to_use = fabricator_component

			local desiredIdentifiers = {}
			local availableOnSub = GetFetchableItems(character)
			local reserve = {}
			for _, s in ipairs(shortagesNow or {}) do
				if AllowRecycling and IsRecyclingRecipe(recipe, s.required) then
					local tagIdents = TagLowConditionRecyclingIngredients(recipe, s.required, s.short, character)
					for _, tg in ipairs(tagIdents) do
						table.insert(desiredIdentifiers, tg)
						PrintOrdersDebugInfo("Will fetch (tagged low-condition self-item): " .. tostring(tg))
					end
					local remaining = s.short - #tagIdents
					if remaining > 0 then
						-- fallback to identifier(s) for any still missing
						local ids = GetRequirementIdentifiers(s.required)
						local pick = ids and ids[1] or nil
						if pick then
							if type(pick) == "string" then pick = Identifier(pick) end
							for i = 1, remaining do table.insert(desiredIdentifiers, pick) end
							PrintOrdersDebugInfo(string.format("Will fetch (fallback id): %s x%d", tostring(pick), remaining))
						end
					end
				else
					-- NON self-ingredient: pick the best alternatives based on sub inventory
					local picks; picks, reserve = SelectIdentifiersForRequirement(s.required, s.short, availableOnSub, reserve)
					for _, pid in ipairs(picks) do
						table.insert(desiredIdentifiers, pid)
					end
					-- (optional debug)
					do
						local labels = {}
						for _, pid in ipairs(picks) do table.insert(labels, tostring(pid)) end
						PrintOrdersDebugInfo("Will fetch: " .. table.concat(labels, ", "))
					end
				end
			end

			if #desiredIdentifiers > 0 then
				local mgr = character.AIController.ObjectiveManager
				local getItems = AIObjectiveGetItems(character, mgr, desiredIdentifiers)
				getItems.BasePriority = 120
				getItems.Completed.add(function ()
					CleanupTempTags()
					component_to_use.user = character
					component_to_use:RefreshAvailableIngredients()
					local refreshed = GetExtendedIngredients(component_to_use, character)
					if not CanBeFabricated(component_to_use, recipe, refreshed, character) then
						DebugOrdersSpeak(character, "Couldn't acquire all ingredients for " .. recipe.TargetItem.Name.Value .. ". Skipping.")
						AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
						return
					end
					GoToAndFabricate(source, character, remaining_orders, fabricator_to_use, component_to_use, recipe)
				end)
				local chatorder = GetOrCreateChatCommandsOrder(character, source)
				chatorder.AddNewSubObjective(getItems)
				UpdateOrderTooltip(chatorder.identifier, character, "Gathering missing ingredients…")
				DebugOrdersSpeak(character, "Gathering missing ingredients before crafting.")
				return
			end
		end
	end

	if not recipe and fabricator_to_use and found_medical_fabricator then
		PrintOrdersDebugInfo("Medical Fabricator: " .. found_medical_fabricator.ToString())
		local medical_fabricator_component = found_medical_fabricator and found_medical_fabricator.GetComponentString("Fabricator") or nil
		recipe, recipeHasMats = GetCraftableRecipe(medical_fabricator_component, target, target_type, character, true)
		if recipe then
			fabricator_to_use = found_medical_fabricator
			component_to_use = medical_fabricator_component
		end
	end

	if not recipe and found_medical_fabricator and requireSameSubForFallback then
		local medical_fabricator_component = found_medical_fabricator.GetComponentString("Fabricator")
		local bestRecipe, shortagesNow = FindBestExactMatchRecipe(medical_fabricator_component, target, target_type, character)
		if bestRecipe and SumShortages(shortagesNow) > 0 then
			PrintOrdersDebugInfo("Fallback exact match found on current sub's fabricator, missing ingredients.")
			recipe = bestRecipe
			fabricator_to_use = found_medical_fabricator
			component_to_use = medical_fabricator_component

			local desiredIdentifiers = {}
			local availableOnSub = GetFetchableItems(character)
			local reserve = {}
			for _, s in ipairs(shortagesNow or {}) do
				if AllowRecycling and IsRecyclingRecipe(recipe, s.required) then
					local tagIdents = TagLowConditionRecyclingIngredients(recipe, s.required, s.short, character)
					for _, tg in ipairs(tagIdents) do
						table.insert(desiredIdentifiers, tg)
						PrintOrdersDebugInfo("Will fetch (tagged low-condition self-item): " .. tostring(tg))
					end
					local remaining = s.short - #tagIdents
					if remaining > 0 then
						-- fallback to identifier(s) for any still missing
						local ids = GetRequirementIdentifiers(s.required)
						local pick = ids and ids[1] or nil
						if pick then
							if type(pick) == "string" then pick = Identifier(pick) end
							for i = 1, remaining do table.insert(desiredIdentifiers, pick) end
							PrintOrdersDebugInfo(string.format("Will fetch (fallback id): %s x%d", tostring(pick), remaining))
						end
					end
				else
					-- NON self-ingredient: pick the best alternatives based on sub inventory
					local picks; picks, reserve = SelectIdentifiersForRequirement(s.required, s.short, availableOnSub, reserve)
					for _, pid in ipairs(picks) do
						table.insert(desiredIdentifiers, pid)
					end
					-- (optional debug)
					do
						local labels = {}
						for _, pid in ipairs(picks) do table.insert(labels, tostring(pid)) end
						PrintOrdersDebugInfo("Will fetch: " .. table.concat(labels, ", "))
					end
				end
			end

			if #desiredIdentifiers > 0 then
				local mgr = character.AIController.ObjectiveManager
				local getItems = AIObjectiveGetItems(character, mgr, desiredIdentifiers)
				getItems.BasePriority = 120
				getItems.Completed.add(function ()
					CleanupTempTags()
					component_to_use.user = character
					component_to_use:RefreshAvailableIngredients()
					local refreshed = GetExtendedIngredients(component_to_use, character)
					if not CanBeFabricated(component_to_use, recipe, refreshed, character) then
						DebugOrdersSpeak(character, "Couldn't acquire all ingredients for " .. recipe.TargetItem.Name.Value .. ". Skipping.")
						AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
						return
					end
					GoToAndFabricate(source, character, remaining_orders, fabricator_to_use, component_to_use, recipe)
				end)
				local chatorder = GetOrCreateChatCommandsOrder(character, source)
				chatorder.AddNewSubObjective(getItems)
				UpdateOrderTooltip(chatorder.identifier, character, "Gathering missing ingredients…")
				DebugOrdersSpeak(character, "Gathering missing ingredients before crafting.")
				return
			end
		end
	end
	
	if recipe and fabricator_to_use and component_to_use then
		GoToAndFabricate(source, character, remaining_orders, fabricator_to_use, component_to_use, recipe)
	else
		if not recipe then
			DebugOrdersSpeak(character, "Failed to find a recipe for " .. target .. " at a fabricator with the required ingredients. Skipping.")
		else
			DebugOrdersSpeak(character, "Failed to craft " .. target .. ". Skipping.")
		end
		
		AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
		return
	end
end

local function Operate(source, character, target, target_type, remaining_orders, first_order)

	local found_target = nil
	if target then
		found_target = FindOperable(character, target, target_type, true)
	end

	if found_target then
		if found_target.HasTag("turret") then
			local OrderText = "Operating the " .. string.lower(found_target.Prefab.Name.Value) .. "."
			DebugOrdersSpeak(character, OrderText)
			local chatorder = GetOrCreateChatCommandsOrder(character, source)
			local orderPrefab = OrderPrefab.Prefabs["operateweapons"]
			local order = Order(orderPrefab, found_target, found_target.GetComponentString("Turret")).WithManualPriority(chatorder.Priority+1)
			SetOrder(order, character, source, first_order and not AI_NPC.Config.EnableChat)

			if next(remaining_orders) then
				chatorder.WaitForCompletion = "operateweapons"
				OrderText = "Waiting for Operate Weapons order to complete."
				PrintOrdersDebugInfo("Setting wait for completion to operateweapons.")
				chatorder.WaitForCompletionAction = function()
					PrintOrdersDebugInfo("Done waiting for completion.")
					chatorder.WaitForCompletion = ""
					chatorder.WaitForCompletionAction = nil
					AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
				end
			end
			UpdateOrderTooltip(chatorder.identifier, character, OrderText)
		elseif found_target.HasTag("reactor") then
			local OrderText = "Operating the " .. string.lower(found_target.Prefab.Name.Value) .. "."
			DebugOrdersSpeak(character, OrderText)
			local chatorder = GetOrCreateChatCommandsOrder(character, source)
			local orderPrefab = OrderPrefab.Prefabs["operatereactor"]
			local order = Order(orderPrefab, "powerup", found_target, found_target.GetComponentString("Reactor")).WithManualPriority(chatorder.Priority+1)
			SetOrder(order, character, source, first_order and not AI_NPC.Config.EnableChat)

			if next(remaining_orders) then
				chatorder.WaitForCompletion = "operatereactor"
				OrderText = "Waiting for Operate Reactor order to complete."
				PrintOrdersDebugInfo("Setting wait for completion to operatereactor.")
				chatorder.WaitForCompletionAction = function()
					PrintOrdersDebugInfo("Done waiting for completion.")
					chatorder.WaitForCompletion = ""
					chatorder.WaitForCompletionAction = nil
					AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
				end
			end
			UpdateOrderTooltip(chatorder.identifier, character, OrderText)
		end
	else
		DebugOrdersSpeak(character, "Could not find unoccupied " .. target .. " for operate command. Skipping.")
		AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
	end
end

local function ReturnToSubmarine(source, character, target, remaining_orders, first_order)
	DismissOrders(character, true)
	
	local manager = character.AIController.ObjectiveManager
	local returnObjective = AIObjectiveReturn(character, source, manager)
	
	returnObjective.Completed.add(function ()
		AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
	end)

	returnObjective.Abandoned.add(function ()
		AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
	end)
	
	local OrderText = "Returning to the submarine."
	DebugOrdersSpeak(character, OrderText)
	local chatorder = GetOrCreateChatCommandsOrder(character, source)
	chatorder.AddNewSubObjective(returnObjective)
	UpdateOrderTooltip(chatorder.identifier, character, OrderText)
end

local function StoreItem(source, character, target, target_type, remaining_orders, first_order)

	local found_item = nil
	if target then
		found_item = FindItemInInventory(character, target, target_type, true)
	end

	if found_item then
		PrintOrdersDebugInfo(found_item)
		local OrderText = "Storing " .. string.lower(found_item.Prefab.Name.Value) .. "."
		DebugOrdersSpeak(character, OrderText)
		found_item.DontCleanUp = false
		
		local manager = character.AIController.ObjectiveManager
		local cleanupObjective = AIObjectiveCleanupItem(found_item, character, manager)
		cleanupObjective.BasePriority = 100
		
		cleanupObjective.Completed.add(function ()
			AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
		end)
	
		cleanupObjective.Abandoned.add(function ()
			AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
		end)
		
		local chatorder = GetOrCreateChatCommandsOrder(character, source)
		chatorder.AddNewSubObjective(cleanupObjective)
		UpdateOrderTooltip(chatorder.identifier, character, OrderText)
	else
		DebugOrdersSpeak(character, "Could not find " .. target .. " for store command. Skipping.")
		AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
	end
end

local function Rescue(source, character, target, remaining_orders, first_order)
	local found_target = nil
	
	if target and target == "me" then
		found_target = source
	elseif target then
		-- TODO: Prioritize injured characters?
		found_target = FindCharacter(character, target, nil, true, true)
	end

	if found_target then
		PrintOrdersDebugInfo(found_target)
		DismissOrders(character, true)
		local OrderText = "Giving medical attention to " .. found_target.Name .. "!"
		DebugOrdersSpeak(character, OrderText)

		local manager = character.AIController.ObjectiveManager
		local rescueObjective = AIObjectiveRescue(character, found_target, manager)
		rescueObjective.BasePriority = 100
		
		rescueObjective.Completed.add(function ()
			AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
		end)
		
		rescueObjective.Abandoned.add(function ()
			local orderPrefab = OrderPrefab.Prefabs["rescue"]
			local order = Order(orderPrefab, "rescue all", nil, nil).WithManualPriority(CharacterInfo.HighestManualOrderPriority)
			SetOrder(order, character, source, first_order and not AI_NPC.Config.EnableChat)
			
			AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
		end)
		
		local chatorder = GetOrCreateChatCommandsOrder(character, source)
		chatorder.AddNewSubObjective(rescueObjective)
		UpdateOrderTooltip(chatorder.identifier, character, OrderText)
	else
		if target then
			DebugOrdersSpeak(character, "Could not find " .. target .. " to save. Accepting general rescue order instead.")
		else
			DebugOrdersSpeak(character, "No target specified. Accepting general rescue order instead.")
		end

		local orderPrefab = OrderPrefab.Prefabs["rescue"]
		local order = Order(orderPrefab, "rescue all", nil, nil).WithManualPriority(CharacterInfo.HighestManualOrderPriority)
		SetOrder(order, character, source, first_order and not AI_NPC.Config.EnableChat)
	
		AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
	end
end

-- Did not like the idea of the bots grabbing the wrong thing and deconstructing it.
--[[local AIObjectiveDeconstructItem = LuaUserData.CreateStatic("Barotrauma.AIObjectiveDeconstructItem")
local function DeconstructItem(source, character, target, remaining_orders, first_order)
	-- TODO: Prioritize ammo for a gun if already has gun?
	-- TODO: Ability to get an item if one is already in inventory?
	local found_items = {}
	
	if target ~= "unknown" then
		found_items = FindItemOnAnyFriendlySubmarine(character, target, true, false, false, false)
	end
	
	if #found_items > 0 then
		PrintOrdersDebugInfo(found_items[1].item)
		DismissOrders(character, true)
		local manager = character.AIController.ObjectiveManager

		-- Try to let the character find and get the closest item of the same type.
		--local getItemObjective = AIObjectiveGetItem(character, found_items[1].item.Prefab.Identifier, manager, true) --, true, 99, false)
		local deconstructItemObjective = AIObjectiveDeconstructItem(found_items[1].item, character, manager)
		deconstructItemObjective.BasePriority = 100
		
		-- If it successfully gets the item.
		deconstructItemObjective.Completed.add(function ()
			AI_NPC.Orders.ProcessNextOrder(source, character)
		end)
		
		-- If it abandons the objective, it's because it couldn't find the item. Possibly because it's on a station.
		deconstructItemObjective.Abandoned.add(function ()
			AI_NPC.Orders.ProcessNextOrder(source, character)
		end)
		
		manager.AddObjective(deconstructItemObjective)
	else
		AI_NPC.Orders.ProcessNextOrder(source, character)
	end
end]]--

-- Gives the character the Deconstruct marked items order.
local function DeconstructItem(source, character, target, remaining_orders, first_order)
	local orderPrefab = OrderPrefab.Prefabs["deconstructitems"]
	local order = Order(orderPrefab, Identifier.Empty, nil, nil).WithManualPriority(CharacterInfo.HighestManualOrderPriority)
	SetOrder(order, character, source, first_order and not AI_NPC.Config.EnableChat)

	DebugOrdersSpeak(character, "Accepting deconstruct item order.")
	AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
end

-- Gives the character the Extinguish Fire order.
local function ExtinguishFires(source, character, target, remaining_orders, first_order)
	local orderPrefab = OrderPrefab.Prefabs["extinguishfires"]
	local order = Order(orderPrefab, Identifier.Empty, nil, nil).WithManualPriority(CharacterInfo.HighestManualOrderPriority)
	SetOrder(order, character, source, first_order and not AI_NPC.Config.EnableChat)

	DebugOrdersSpeak(character, "Accepting extinguish fire order.")
	AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
end

local function PlayMusic(source, character, target, remaining_orders, first_order)
	-- Find an instrument from inventory.
	local found_item = nil
	for inventory_item in character.Inventory.AllItems do
		if inventory_item.HasAccess(character) and inventory_item.HasTag("instrument") then
			found_item = inventory_item
		end
	end

	if found_item then
		PrintOrdersDebugInfo(found_item)
		found_item.DontCleanUp = false
		
		local aicontroller = character.AIController
		aicontroller.TakeItem(found_item, character.Inventory, true, false)
		--aicontroller.Enabled = false
		AI_NPC.Orders.SetCharacterState(character, true, nil, false, true, false, true, false)

		local play_time = tonumber(target)
		if play_time and play_time > 0 then
			play_time = play_time * 1000
		else
			play_time = 11000
		end

		Timer.Wait(function()
			aicontroller.Enabled = true
			Globals.AimStates[character.ID] = nil
			AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
		end, play_time)
	else
		AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
	end
end

-- This only works for hospital beds, not regular beds.
--[[local function Rest(source, character, target, remaining_orders, first_order)
	local found_bed = nil
	local found_distance = 0
	local found_priority = 0

	for _, item in ipairs(Item.ItemList) do
		if character.Submarine and item.Submarine and character.IsOnFriendlyTeam(item.Submarine.TeamID) and not item.ParentInventory then
			-- Check if it's interactable, already being used, and not a prison bed.
			local item_identifier = string.lower(item.Prefab.Identifier.Value)
			local controller = item.GetComponent(Components.Controller)
			if item.IsInteractable(character) and (controller and controller.User == nil) and not string.find(item_identifier, "prison") then
				local bed_name = string.lower(item.Name)
				local current_priority = 0
				local current_distance = 0

				-- Determine priority level. Prioritize beds on the current submarine.	
				if item_identifier == "opdeco_hospitalbed" or (string.find(bed_name, "hospital") or string.find(item_identifier, "hospital")) then
					current_distance = AIObjective.GetDistanceFactor(character.WorldPosition, item.WorldPosition, 0.0, 5.0, 5000.0, 1.0)
					if character.Submarine == item.Submarine then
						current_priority = 4 -- Highest priority.
					else
						current_priority = 3
					end
				elseif string.find(bed_name, "bed") or string.find(bed_name, "bunk") or string.find(item_identifier, "bed") or string.find(item_identifier, "bunk") then
					current_distance = AIObjective.GetDistanceFactor(character.WorldPosition, item.WorldPosition, 0.0, 5.0, 5000.0, 1.0)
					if character.Submarine == item.Submarine then
						current_priority = 2.
					else
						current_priority = 1 -- Lowest priority.
					end
				end

				-- If they have the same priority, only update found_item if this one is closer.
				if current_priority == found_priority and found_distance > current_distance then
					found_bed = item
					found_priority = current_priority
					found_distance = current_distance
				-- Update found_item if this has higher priority.
				elseif current_priority > found_priority then
					found_bed = item
					found_distance = current_distance
					found_priority = current_priority
				end
			end
		end
	end

	if found_bed then
		PrintOrdersDebugInfo(found_bed)
		DismissOrders(character, true)
		local manager = character.AIController.ObjectiveManager
		local gotoObjective = AIObjectiveGoTo(found_bed, character, manager)
		gotoObjective.BasePriority = 100
		
		gotoObjective.Completed.add(function ()
			found_bed.TryInteract(character, false, true, false);
			--Wait(source, character, remaining_orders)
		end)
		
		gotoObjective.Abandoned.add(function ()
			AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
		end)	
		
		manager.AddObjective(gotoObjective)
	end
end]]--

-- This order doesn't seem to do anything.
--[[LuaUserData.RegisterType("Barotrauma.AIObjectiveInspectNoises")
local AIObjectiveInspectNoises = LuaUserData.CreateStatic("Barotrauma.AIObjectiveInspectNoises", true)
local function IdentifyNoise(source, character, target, remaining_orders, first_order)
	DismissOrders(character, true)
	
	local manager = character.AIController.ObjectiveManager
	local inspectNoiseObjective = AIObjectiveInspectNoises(character, manager, 1)
	inspectNoiseObjective.Priority = 100
	inspectNoiseObjective.Completed.add(function ()
		AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
	end)
	
	inspectNoiseObjective.Abandoned.add(function ()
		AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
	end)
	
	manager.AddObjective(inspectNoiseObjective)
end]]--

-- Handles setting character inputs.
Hook.Patch('Barotrauma.Character', 'Control', function(instance, ptable) 
	ptable.PreventExecution = false
	
	if Globals.AimStates[instance.ID] then
		if Globals.AimStates[instance.ID].Freeze and instance.IsHuman and not instance.IsPlayer and instance.AIController then
			
			instance.AIController.freezeAI = Globals.AimStates[instance.ID].Freeze
			instance.AIController.Enabled = not Globals.AimStates[instance.ID].Freeze
			instance.AIController.SteeringManager.Reset()
		end

		if Globals.AimStates[instance.ID].CursorPosition then
			instance.CursorPosition = Globals.AimStates[instance.ID].CursorPosition
		end

		instance.SetInput(InputType.Aim, Globals.AimStates[instance.ID].Click_Aim, Globals.AimStates[instance.ID].Hold_Aim)
		instance.SetInput(InputType.Shoot, Globals.AimStates[instance.ID].Click_Shoot, Globals.AimStates[instance.ID].Hold_Shoot)
		instance.SetInput(InputType.Ragdoll, false, Globals.AimStates[instance.ID].Ragdoll);

		-- If aiming or shooting, make them face their cursor so that they don't aim behind their back.
		if Globals.AimStates[instance.ID].Click_Aim or Globals.AimStates[instance.ID].Hold_Aim or Globals.AimStates[instance.ID].Click_Shoot or Globals.AimStates[instance.ID].Hold_Shoot then
			local Direction = LuaUserData.CreateEnumTable("Barotrauma.Direction")
			if instance.CursorPosition.X < instance.AnimController.Collider.Position.X then
				instance.AnimController.TargetDir = Direction.Left
			elseif instance.CursorPosition.X > instance.AnimController.Collider.Position.X then
				instance.AnimController.TargetDir = Direction.Right
			end
		end
	end
end, Hook.HookMethodType.Before)

function AI_NPC.Orders.SetCharacterState(character, freeze, cursor_position, click_aim, hold_aim, click_shoot, hold_shoot, ragdoll)
	--if SERVER then
		Globals.AimStates[character.ID] = { Freeze = freeze, CursorPosition = cursor_position, Click_Aim = click_aim, Hold_Aim = hold_aim, Click_Shoot = click_shoot, Hold_Shoot = hold_shoot, Ragdoll = ragdoll }
	--elseif Game.IsSingleplayer then
		--[[if cursor_position then
			character.CursorPosition
		end

		end
		if aim then
			character.SetInput(InputType.Aim, false, true)
		end
		
		if shoot then
			character.SetInput(InputType.Shoot, false, true)
		end]]--
	if Game.IsSingleplayer then
		character.IsForceRagdolled = ragdoll
	end
end

function AI_NPC.Orders.ProcessOrder(source, character, remaining_orders, first_order)

	if not next(remaining_orders) then
		local chatorder = GetChatCommandsOrder(character)
		if chatorder then
			UpdateOrderTooltip(chatorder.identifier, character, "Done.")
		end
		return ""
	end

	local order = string.upper(remaining_orders[1].order)
	local target = remaining_orders[1].target and string.lower(remaining_orders[1].target) or nil
	local target_type = remaining_orders[1].target_type and string.lower(remaining_orders[1].target_type) or nil

	PrintOrdersDebugInfo("Order: " .. (order or "") .. ", Target: " .. (target or "") .. (target_type and (", Type: " .. target_type) or ""))
	table.remove(remaining_orders, 1)

	-- If the message was not an order or no matching order type was found.
	if order == "UNKNOWN" then
		return ""
	end

	if order == "REPAIR" and not character.LockHands then
		Repair(source, character, target, target_type, remaining_orders, first_order)
	elseif order == "GET" and target and not character.LockHands then
		GetItem(source, character, target, target_type, remaining_orders, first_order)
	elseif order == "FOLLOW" and target then
		Follow(source, character, target, remaining_orders, first_order)
	elseif order == "GOTO" and target then
		GoTo(source, character, target, target_type, remaining_orders, first_order)
	elseif order == "FIGHT" then
		Fight(source, character, target, target_type, remaining_orders, first_order)
	elseif order == "DROP" and target and not character.LockHands then
		DropItem(source, character, target, target_type, remaining_orders, first_order)
	elseif order == "GIVE_ME" and target and not character.LockHands then
		GiveItem(source, character, target, target_type, remaining_orders, first_order)
	elseif order == "TAKE_FROM_ME" and target and not character.LockHands then
		TakeItem(source, character, target, target_type, remaining_orders, first_order)
	--elseif order == "BRING" and target then
	--	table.insert(remaining_orders, 1, {order = "GET", target = target})
	--	table.insert(remaining_orders, 2, {order = "GIVE_ME", target = target})
	--	AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
	elseif order == "CRAFT" and target and not character.LockHands then
		if AI_NPC.Config.GetIngredientsBeforeFabricating then
			FindIngredientsAndFabricate(source, character, target, target_type, remaining_orders, first_order)
		else
			Fabricate(source, character, target, target_type, remaining_orders, first_order)
		end
	elseif order == "WAIT" then
		Wait(source, character, target, remaining_orders, first_order)
	elseif order == "OPERATE" and target and not character.LockHands then
		Operate(source, character, target, target_type, remaining_orders, first_order)
	elseif order == "GO_TO_SUBMARINE" then
		ReturnToSubmarine(source, character, target, remaining_orders, first_order)
	elseif order == "STORE" and target and not character.LockHands then
		StoreItem(source, character, target, target_type, remaining_orders, first_order)
	elseif order == "RESCUE" then
		Rescue(source, character, target, remaining_orders, first_order)
	elseif order == "DECONSTRUCT" and not character.LockHands then
		DeconstructItem(source, character, target, remaining_orders, first_order)
	elseif order == "EXTINGUISH_FIRE" and not character.LockHands then
		ExtinguishFires(source, character, target, remaining_orders, first_order)
	elseif order == "PLAY_MUSIC" and not character.LockHands then
		PlayMusic(source, character, target, remaining_orders, first_order)
	--elseif order == "REST" then
	--	Rest(source, character, target, remaining_orders, first_order)
	--elseif order == "IDENTIFY_NOISE" then
	--	IdentifyNoise(source, character, target, remaining_orders, first_order)
	else
		if next(remaining_orders) then
			AI_NPC.Orders.ProcessOrder(source, character, remaining_orders, false)
		else
			local chatorder = GetChatCommandsOrder(character)
			if chatorder then
				UpdateOrderTooltip(chatorder.identifier, character, "Done.")
			end
			return ""
		end
	end
	
	--return ", it contains an order that you will accept and then strive to achieve"
	return ", it contains a command that you will acknowledge and accept"
end

local function AssignOrder(source, character, msg, chatType, res, callback)
	local message = Utils.GetAPIResponse(AI_NPC.Config.OrdersAPIEndpoint, res)
	local OrderInfo = ""
	
	if #message > 0 then
		local messages = {}
		-- Split the message into lines and store them in the messages table
		for line in message:gmatch("[^\r\n]+") do
			table.insert(messages, line)
		end

		-- Initialize the orders table
		local orders = {}
		
		-- Process each line to extract the order and target
		for _, line in ipairs(messages) do
			local words = {}
			
			line = Utils.RemoveArticles(line):gsub("[%[%]<>]", "")
			
			-- Split the line into words
			for word in line:gmatch("%S+") do
				table.insert(words, word)
			end

			-- Extract the order and target
			local order = words[1]
			local target = (words[2] and string.lower(words[2]) ~= "unknown") and string.lower(words[2]) or nil
			local target_type = (words[3] and string.lower(words[3]) ~= "unknown") and string.lower(words[3]) or nil

			-- Store the order and target in the orders table
			table.insert(orders, {order = order, target = target, target_type = target_type})
		end
		
		-- Got rid of the wait because I wanted to be able to use the return value in the chat prompt.
		---- Process the first order. Wait a little bit so it's not instant.
		----local randomMilliseconds = math.random(1000, 3000)
		----Timer.Wait(function () AI_NPC.Orders.ProcessOrder(source, character, orders) end, randomMilliseconds)
		OrderInfo = AI_NPC.Orders.ProcessOrder(source, character, orders, true)
	end
	
	callback(OrderInfo)
end

function AI_NPC.Orders.DetermineOrder(source, character, msg, chatType, callback)

	if not AI_NPC.Config.EnableAPI or not AI_NPC.Config.EnableOrders then
		callback("") return
	end

	if #AI_NPC.Config.OrdersAPIEndpoint == 0 or not #AI_NPC.Config.OrdersModel == 0  then
		callback("") return
	end

	local prompt_header = ""
	if #AI_NPC.Config.OrderInstructions > 0 then
		prompt_header = AI_NPC.Config.OrderInstructions
	else
		-- Default prompt.
		prompt_header = [[Task:
Analyze the message and identify actions from these predefined types:
- FIGHT <target> <type>
- FOLLOW [target]
- REPAIR <target> <type>
- GET [item] <type>
- GOTO [target] <type>
- DROP [item] <type>
- GIVE_ME [item] <type>
- TAKE_FROM_ME [item] <type>
- CRAFT [item] <type>
- WAIT <seconds>
- OPERATE [turret or reactor] <type>
- GO_TO_SUBMARINE
- STORE [item] <type>
- RESCUE <target>
- DECONSTRUCT
- EXTINGUISH_FIRE
- PLAY_MUSIC <seconds>

Guidelines:
1. Format: Respond with the exact action followed by its parameter (if any). Use uppercase. Required parameters are in [ ], optional ones in < >.
   - Unknown parameters -> UNKNOWN
   - E.g., "Fix it" -> REPAIR UNKNOWN
2. Multiple Actions: For multiple actions or parameters, output each step on a new line.
3. Unknown or Complex Actions:
   - Break unknown actions into one or more predefined actions (e.g., "Bring me X" -> GET X, GIVE_ME X).
   - For requests giving (GIVE_ME) multiple items, retrieve (GET) each item before executing GIVE_ME.
   - For getting or taking items, use TAKE_FROM_ME if me/my is specified (e.g. "Take my X" or "Get my X" or "Get X from me" -> TAKE_FROM_ME X).
4. Ignore: Ignore temporal cues (e.g., "quickly") and casual phrases (e.g., "please").
5. Clarify Ambiguity: If unclear, replace references like "it" or "that" with UNKNOWN.

Examples:
- "bring me an SMG, 2 shotguns, and an assault rifle and then take my revolver and go to the command room"
  GET smg
  GET shotgun
  GET shotgun
  GET rifle assault
  GIVE_ME smg
  GIVE_ME shotgun
  GIVE_ME shotgun
  GIVE_ME rifle assault
  TAKE_FROM_ME revolver
  GOTO command

- "Fix the engine and follow John"
  REPAIR engine
  FOLLOW john

- "Come here!"
  GOTO me
  
- "follow me"
  FOLLOW me
  
- "Wait at the airlock for a few seconds."
  GOTO airlock
  WAIT 3

- "help"
  RESCUE me
  
- "wait here"
  GOTO me
  WAIT

Message: ]]
	end
	
	local prompt = prompt_header .. "\"" .. msg .. "\""
	
	local OrdersJSONData = GetOrdersPromptJSON(prompt)

	File.Write(AI_NPC.Path .. "/Last_Prompt_Orders.txt", prompt)
	local savePath = AI_NPC.Path .. "/HTTP_Response_Orders.txt" -- Save HTTP response to a file for debugging purposes.
	--if Utils.ValidateAPISettings() then
		Networking.HttpPost(AI_NPC.Config.OrdersAPIEndpoint, function(res) AssignOrder(source, character, msg, chatType, res, callback) end, OrdersJSONData, "application/json", GetOrdersAuthHeader(), savePath)
	--end
end