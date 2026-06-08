--[[
	Orders
--]]

AI_NPC.Orders = AI_NPC.Orders or {}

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

-- Barotrauma's paused/previous-order icon is client-side UI only. Source check:
-- CrewManager.AddPreviousOrderIcon.OnSecondaryClicked removes the GUI button from
-- GetPreviousOrderIconGroup; it does not send another order/dismissal command.
local function RemovePreviousChatCommandIcon(character)
	if CLIENT then
		pcall(function()
			LuaUserData.MakeFieldAccessible(Descriptors["Barotrauma.CrewManager"], "crewList")
			LuaUserData.MakeMethodAccessible(Descriptors["Barotrauma.CrewManager"], "GetPreviousOrderIconGroup")
		end)

		local crewManager = GameMain.GameSession and GameMain.GameSession.CrewManager
		local crewList = crewManager and crewManager.crewList
		if not crewManager or not crewList or not character then return end

		for component in crewList.Content.Children do
			if component.UserData == character then
				local previousOrderIconGroup = crewManager.GetPreviousOrderIconGroup(component)
				if previousOrderIconGroup == nil then return end

				local iconsToRemove = {}
				for icon in previousOrderIconGroup.Children do
					local iconOrder = icon.UserData
					if iconOrder ~= nil and iconOrder.Identifier == "chat_commands" then
						table.insert(iconsToRemove, icon)
					end
				end

				for _, icon in ipairs(iconsToRemove) do
					previousOrderIconGroup.RemoveChild(icon)
				end
				pcall(function() previousOrderIconGroup.Recalculate() end)
				return
			end
		end
	elseif SERVER and Game.IsMultiplayer then
		for client in Client.ClientList do
			local message = Networking.Start("removepreviouschatcommandicon")
			message.WriteUInt16(character.ID)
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

	Networking.Receive("removepreviouschatcommandicon", function(message)
		local characterID = message.ReadUInt16()
		local character = Entity.FindEntityByID(characterID)
		if character == nil then return end

		-- Delay until the dismissed current-order icon has had time to move into the
		-- previous-order UI group, then remove that previous icon just like right-clicking it.
		Timer.Wait(function()
			RemovePreviousChatCommandIcon(character)
		end, 100)
	end)
end

-- Lets this run if on the server-side, if it's multiplayer, doesn't let it run on the client, and if it's singleplayer, lets it run on the client.
if CLIENT and Game.IsMultiplayer then return end

local Globals = AI_NPC.Globals
local Utils = AI_NPC.Utils
local EntityReservations = AI_NPC.EntityReservations
--local Reactions = AI_NPC.Reactions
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

-- TODO: These next two might not be used anymore?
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

-- Used for fabrication.
LuaUserData.RegisterType("Barotrauma.AIObjectiveGetItems")
AIObjectiveGetItems = LuaUserData.CreateStatic("Barotrauma.AIObjectiveGetItems")

-- For Crew/Friendly check.
--local HumanAIController = LuaUserData.CreateStatic("Barotrauma.HumanAIController", false)

-- More verbose console output for orders debug mode.
local function PrintOrdersDebugInfo(msg)
	if AI_NPC.Config.DebugOrders then
		print(msg)
	end
end

-- Verbose order diagnostics for the F3 console. These are only printed when
-- DebugOrders is enabled so normal order execution stays quiet.
local function PrintOrdersFailInfo(msg)
	if AI_NPC.Config.DebugOrders then
		print("[AI_NPC Orders/FAIL] " .. tostring(msg))
	end
end

local function PrintOrdersStepInfo(msg)
	if AI_NPC.Config.DebugOrders then
		print("[AI_NPC Orders/STEP] " .. tostring(msg))
	end
end

local function OrdersEntityName(entity)
	if not entity then return "nil" end
	if entity.Name then return tostring(entity.Name) end
	if entity.Prefab and entity.Prefab.Name and entity.Prefab.Name.Value then return tostring(entity.Prefab.Name.Value) end
	return tostring(entity)
end

local function OrdersVectorText(vec)
	if not vec then return "nil" end
	local x = tonumber(vec.X) or 0
	local y = tonumber(vec.Y) or 0
	return string.format("(%.1f, %.1f)", x, y)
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

-- Dismiss only vanilla Wait before activating/planning a new chat command.
-- A lingering Wait can keep the bot parked and make the newly queued chat objective fail.
local function DismissWaitOrderBeforeChatCommand(character)
	if not character or not character.AIController or not character.CurrentOrders then return end
	local manager = character.AIController.ObjectiveManager
	if not manager then return end
	for order in character.CurrentOrders do
		if order.identifier == "wait" then
			PrintOrdersDebugInfo("Dismissing active Wait before planning chat command.")
			manager.DismissSelf(order)
			break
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

-- TODO: Add submarine paramter and check that entity.Submarine != that?
local function FindCharacterOutsideSubmarine(target, target_type, check_titles)
	local best_match = nil

	for _, entity in pairs(Character.CharacterList) do
		if not entity.Submarine and entity.IsHuman then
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

		-- Name checks (highest priority). Exact display-name/prefab-id matches must
		-- outrank substring matches so "titanium" does not select Titanium-Aluminum Alloy.
		if target and target_type and (name == (target .. target_type) or id == (target .. target_type)) then
			priority = 8
		elseif target and (name == target or id == target) then
			priority = 7
		elseif target_type and (name == target_type or id == target_type) then
			priority = 6.5
		elseif target and target_type and string.find(name, target .. target_type) then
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
			if other ~= character
				and other.TeamID == character.TeamID
				and not other.IsIncapacitated then

				-- Reservation check first.
				if item_component.Item and EntityReservations.IsReserved(item_component.Item, "operate", character) then
					return true
				end

				-- Check if a anyone is currently on a periscope connected to this turret.
				local sel = other.SelectedItem
				if sel and sel.HasTag("periscope") then
					for turret_component in sel.GetConnectedComponents(Components.Turret) do
						if turret_component == item_component then
							return true
						end
					end
				end

				-- Bot objective check.
				if other.IsBot and other.AIController and other.AIController.ObjectiveManager then
					local active = other.AIController.ObjectiveManager.GetActiveObjective()
					if active and LuaUserData.IsTargetType(active, "Barotrauma.AIObjectiveOperateItem") then
						-- OperateTarget isn’t always reliable in all contexts; Component is safer if present.
						local comp = active.Component or active.component
						local op   = active.OperateTarget or active.operateTarget

						if comp == item_component or op == item_component then
							return true
						end

						-- Compare items if we have them.
						if comp and comp.Item and item_component.Item and comp.Item == item_component.Item then
							return true
						end
						if op and op.Item and item_component.Item and op.Item == item_component.Item then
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
 		if id == "turrethardpoint" or id == "largeturrethardpoint" then goto continue end

		component = item.GetComponent(Components.Turret) or item.GetComponent(Components.Reactor)
		if not component then goto continue end

		if unused and EntityReservations.IsReserved(item, "operate", character) then goto continue end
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

		if item.HasTag("turret") and (target == "turret") then
			score = score + 1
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

-- Finds a navigation terminal that controls the character's CURRENT submarine.
-- Searches connected subs too.
-- If unused is true, skips terminals reserved by someone else.
local function FindNavTerminal(character, unused)
	if not character or not character.Submarine then return nil end

	local currentSub = character.Submarine

	local function IsAnyoneElseOperatingNavTerminal(character, steering_component)
		for _, other in pairs(Character.CharacterList) do
			if other ~= character
				and other.TeamID == character.TeamID
				and not other.IsIncapacitated then

				-- Reservation check first.
				if steering_component.Item and EntityReservations.IsReserved(steering_component.Item, "steer", character) then
					return true
				end

				-- If someone is currently "using" / has it selected.
				local sel = other.SelectedItem
				if sel and steering_component.Item and sel == steering_component.Item then
					return true
				end

				-- Bot objective check (same pattern as your existing helper).
				if other.IsBot and other.AIController and other.AIController.ObjectiveManager then
					local active = other.AIController.ObjectiveManager.GetActiveObjective()
					if active and LuaUserData.IsTargetType(active, "Barotrauma.AIObjectiveOperateItem") then
						local comp = active.Component or active.component
						local op   = active.OperateTarget or active.operateTarget

						if comp == steering_component or op == steering_component then
							return true
						end

						if comp and comp.Item and steering_component.Item and comp.Item == steering_component.Item then
							return true
						end
						if op and op.Item and steering_component.Item and op.Item == steering_component.Item then
							return true
						end
					end
				end
			end
		end
		return false
	end

	local function LooksLikeNavTerminal(item)
		if not item or item.Removed or not item.Prefab then return false end

		local id = string.lower(item.Prefab.Identifier.Value)

		if id == "navterminal" or id == "shuttlenavterminal" then return true end
		if string.find(id, "navterminal", 1, true) ~= nil then return true end

		if item.HasTag("navterminal") or item.HasTag("secondarynavterminal") then return true end

		return false
	end

	local function IsValidNavTerminalForCurrentSub(character, item)
		if not LooksLikeNavTerminal(item) then return false end

		-- Must have a Steering component.
		local steering_component = item.GetComponentString("Steering")
		if not steering_component then return false end

		-- Must be controlling the character's current submarine.
		if steering_component.ControlledSub ~= currentSub then return false end

		if unused and IsAnyoneElseOperatingNavTerminal(character, steering_component) then return false end
		--if unused and EntityReservations.IsReserved(item, "steer", character) then return false end

		return true, steering_component
	end

	-- Check items on current sub.
	for _, item in pairs(currentSub.GetItems(false)) do
		local ok = IsValidNavTerminalForCurrentSub(character, item)
		if ok then return item end
	end

	-- Check items on connected subs too.
	for _, item in pairs(currentSub.GetItems(true)) do
		local ok = IsValidNavTerminalForCurrentSub(character, item)
		if ok then return item end
	end

	return nil
end

-- Returns a nav terminal item if the character is currently operating one, otherwise nil.
local function GetOperatedNavTerminal(character)
	if not character or character.Removed or character.IsDead then return nil end

	-- Check if the bot is currently using a nav terminal.
	local sel = character.SelectedItem
	if sel and sel.GetComponentString("Steering") then
		return sel
		-- Verify it's the current sub's nav terminal.
		--local steering = sel.GetComponentString("Steering")
		--if steering and steering.ControlledSub == character.Submarine then
		--	return sel
		--end
	end

	-- Check if the bot is assigned to a nav terminal.
	if character.IsBot and character.AIController and character.AIController.ObjectiveManager then
		local active = character.AIController.ObjectiveManager.GetActiveObjective()
		if active and LuaUserData.IsTargetType(active, "Barotrauma.AIObjectiveOperateItem") then
			local comp = active.Component or active.component
			if comp and comp.Item and comp.Item.GetComponentString("Steering") then
				return comp.Item
				-- Verify it's the current sub's nav terminal.
				--local steering = comp.Item.GetComponentString("Steering")
				--if steering and steering.ControlledSub == character.Submarine then
				--	return comp.Item
				--end
			end
		end
	end

	return nil
end

-- Gives the character the Wait order.
-- Optional parameter will make it wait for a number of seconds.
-- If optional parameter is not provided and there are more orders, then continue to the next order once the Wait order is dismissed.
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
			Timer.Wait(function () 
				DismissOrders(character, true)
				AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
			end, wait_time * 1000)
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
		else
			AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
		end
		UpdateOrderTooltip(chatorder.identifier, character, OrderText)
	end
end

-- Gives the character the Follow order. Will wait until order is dismissed before continuing to the next order.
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
		else
			AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
		end

		UpdateOrderTooltip(chatorder.identifier, character, OrderText)
	else
		DebugOrdersSpeak(character, "Could not find " .. target .. " for follow command. Skipping.")
		AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
	end
end

-- Sets an objective to go to a certain place, structure, or character. Will continue to the next order.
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
			-- Experimental swimming outside the sub tests.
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
					AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
				end
			end)
			
			gotoObjective.Abandoned.add(function ()
				AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
			end)	
			
			local chatorder = GetOrCreateChatCommandsOrder(character, source)
			chatorder.AddNewSubObjective(gotoObjective, true)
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
-- If no target is found or is unknown, sets general repair a fix leaks orders.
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
		chatorder.AddNewSubObjective(getRepairObjective, true)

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


-- 1) Print identifiers of the items it found (in order)
local function PrintFoundItemIdentifiers(found_items)
    if not found_items or #found_items == 0 then
        print("[FindItem] No items found.")
        return
    end

    for i = 1, #found_items do
        local entry = found_items[i]
        local item = entry and entry.item

        local id = "<missing>"
        if item and item.Prefab and item.Prefab.Identifier then
            id = tostring(item.Prefab.Identifier.Value)
        end

        local score = entry and entry.matchScore or 0
        local dist  = entry and entry.distance or 0

        print(string.format("[FindItem] #%d: %s | score=%.2f | distance=%.3f", i, id, score, dist))
    end
end

local function BuildUniqueIdentifierTable(found_items)
    local set = {}
    local list = {}
	local unique_list = {}

    if not found_items then return unique_list, list end

    for i = 1, #found_items do
        local entry = found_items[i]
        local item = entry and entry.item
        if entry.matchScore >= 1 and item and item.Prefab and item.Prefab.Identifier then
			if entry.matchScore >= 2 then
				return { tostring(item.Prefab.Identifier.Value) }
			else
				local id = tostring(item.Prefab.Identifier.Value)
				table.insert(list, id)
				if not set[id] then
					set[id] = true
					table.insert(unique_list, id)
				end
			end
        end
    end

    return unique_list, list
end

local function GetItem(source, character, target, target_type, remaining_orders, first_order)
	-- TODO: Ability to get an item if one is already in inventory?
	local found_items = {}
	
	if target then
		found_items = AI_NPC.Utils.FindItemOnAnyFriendlySubmarine(character, target, target_type, 5000, false, true, false, false, false)
	end

	if #found_items > 0 then
		--PrintFoundItemIdentifiers(found_items)
		--local uniqueIdentifierlist, identifierList = BuildUniqueIdentifierTable(found_items)
		PrintOrdersDebugInfo(found_items[1].item)
		local OrderText = "Getting " .. string.lower(found_items[1].item.Prefab.Name.Value) .. "."
		DebugOrdersSpeak(character, OrderText)
		DismissOrders(character, true)
		local manager = character.AIController.ObjectiveManager


		--print(string.format("[GetWeapon] %s found_items=%d", character.Name, #found_items))
		--print(string.format("[GetWeapon] %s identifiers=%d", character.Name, #uniqueIdentifierlist))
		--[[for i=1, math.min(#uniqueIdentifierlist, 10) do
			print("[GetWeapon] id["..i.."]="..tostring(uniqueIdentifierlist[i]))
		end]]--

		-- Try to let the character find and get the closest item of the same type.
		--local getItemObjective = AIObjectiveGetItem(character, found_items[1].item.Prefab.Identifier, manager, true) --, true, 99, false)
		EntityReservations.Reserve(found_items[1].item, "getitem", character)
		local getItemObjective = AIObjectiveGetItem(character, found_items[1].item, manager, true) --, true, 99, false)
		getItemObjective.BasePriority = 100

		-- Strongly prefer the exact instance we originally found.
		-- Requires AppendLuaClrConverter.cs to work!
		getItemObjective.GetItemPriority = function(item)
			if item == found_items[1].item then 
				-- Skip items the character cannot access.
				if not item.HasAccess(character) then return 0 end

				-- Skip if item is in someone else's inventory.
				if character.IsItemTakenBySomeoneElse(item) then return 0 end
			
				return 100
			end
			return 1
		end

		-- Don't auto-equip handlocker items, only equip equipment.
		local MapEntityCategory = LuaUserData.CreateEnumTable("Barotrauma.MapEntityCategory")
		local AutoEquip = not found_items[1].item.HasTag("handlocker") and (bit32.band(found_items[1].item.Prefab.Category, MapEntityCategory.Equipment) ~= 0)

		getItemObjective.Wear = AutoEquip
		getItemObjective.Equip = AutoEquip
		
		--getItemObjective.AllowVariants = true
		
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
				chatorder.AddNewSubObjective(gotoItemObjective, true)
		end)
		
		local chatorder = GetOrCreateChatCommandsOrder(character, source)
		chatorder.AddNewSubObjective(getItemObjective, true)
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
		chatorder.AddNewSubObjective(gotoObjective, true)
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

local function Arrest(source, character, target, target_type, remaining_orders, first_order)
	local found_target = nil
	
	if target and target == "me" then
		found_target = source
	elseif target then
		found_target = FindCharacter(character, target, target_type, true, false)
	end

	if found_target then
		PrintOrdersDebugInfo(found_target)
		local OrderText = "Arresting " .. tostring(found_target.Name) .. "."
		DebugOrdersSpeak(character, OrderText)
		DismissOrders(character, true)
		
		local manager = character.AIController.ObjectiveManager
		local gotoObjective = AIObjectiveGoTo(found_target, character, manager)
		gotoObjective.BasePriority = 100
		gotoObjective.CloseEnoughMultiplier = Utils.RandomDecimal(1, 2, 1)
		
		gotoObjective.Completed.add(function ()
			character.AIController.AddCombatObjective(AIObjectiveCombat.CombatMode.Arrest, found_target)
		end)

		local chatorder = GetOrCreateChatCommandsOrder(character, source)
		chatorder.AddNewSubObjective(gotoObjective, true)
		UpdateOrderTooltip(chatorder.identifier, character, OrderText)
	else
		if target then
			DebugOrdersSpeak(character, "Could not find " .. target .. " to arrest. Accepting general fight intruder order instead.")
		else
			DebugOrdersSpeak(character, "No target specified. Accepting general fight intruder order instead.")
		end

		local orderPrefab = OrderPrefab.Prefabs["fightintruders"]
		local order = Order(orderPrefab, nil, source).WithManualPriority(CharacterInfo.HighestManualOrderPriority)
		SetOrder(order, character, source, first_order and not AI_NPC.Config.EnableChat)
	end
end


local function FindHandcuffsOnCharacter(targetCharacter)
	if not targetCharacter or not targetCharacter.Inventory or not targetCharacter.Inventory.AllItems then return nil end
	for item in targetCharacter.Inventory.AllItems do
		if item and not item.Removed then
			local identifier = item.Prefab and tostring(item.Prefab.Identifier) or ""
			local isHandcuffs = identifier == "handcuffs"
			local hasHandlockerTag = false
			pcall(function() hasHandlockerTag = item.HasTag and item.HasTag("handlocker") end)
			if isHandcuffs or hasHandlockerTag then
				return item
			end
		end
	end
	return nil
end

local function ReleaseCuffs(source, character, target, target_type, remaining_orders, first_order)
	local found_target = nil

	if target and target == "me" then
		found_target = source
	elseif target then
		found_target = FindCharacter(character, target, target_type, true, false)
	end

	if not found_target then
		if target then
			DebugOrdersSpeak(character, "Could not find " .. target .. " to release. Skipping.")
			PrintOrdersFailInfo("RELEASE target not found: " .. tostring(target) .. " " .. tostring(target_type))
		else
			DebugOrdersSpeak(character, "No target specified for release command. Skipping.")
			PrintOrdersFailInfo("RELEASE missing target")
		end
		AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
		return
	end

	PrintOrdersDebugInfo(found_target)
	local OrderText = "Releasing " .. tostring(found_target.Name) .. " and taking the handcuffs."
	DebugOrdersSpeak(character, OrderText)
	PrintOrdersStepInfo("RELEASE target=" .. tostring(found_target.Name))
	DismissOrders(character, true)

	local manager = character.AIController.ObjectiveManager
	local gotoObjective = AIObjectiveGoTo(found_target, character, manager)
	gotoObjective.BasePriority = 100
	gotoObjective.CloseEnoughMultiplier = Utils.RandomDecimal(1, 2, 1)

	local function TakeCuffsAndContinue()
		if not found_target or found_target.Removed then
			PrintOrdersFailInfo("RELEASE target removed before cuff transfer")
			AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
			return
		end

		local cuffs = FindHandcuffsOnCharacter(found_target)
		if not cuffs then
			DebugOrdersSpeak(character, tostring(found_target.Name) .. " is not wearing handcuffs.")
			PrintOrdersFailInfo("RELEASE no handcuffs found on target=" .. tostring(found_target.Name))
			AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
			return
		end

		PrintOrdersDebugInfo(cuffs)
		PrintOrdersStepInfo("RELEASE found cuffs item=" .. tostring(cuffs.Prefab and cuffs.Prefab.Identifier) .. " on target=" .. tostring(found_target.Name))

		local success = false
		pcall(function()
			character.SelectCharacter(found_target)
		end)

		if character.AIController and character.Inventory then
			local ok, result = pcall(function()
				return character.AIController.TakeItem(cuffs, character.Inventory, false, false)
			end)
			success = ok and result ~= false and cuffs.ParentInventory == character.Inventory
			if not ok then PrintOrdersFailInfo("RELEASE AIController.TakeItem error: " .. tostring(result)) end
		end

		if not success and character.Inventory then
			local ok, result = pcall(function()
				return character.Inventory.TryPutItem(cuffs, character, cuffs.AllowedSlots, true)
			end)
			success = ok and result ~= false and cuffs.ParentInventory == character.Inventory
			if not ok then PrintOrdersFailInfo("RELEASE Inventory.TryPutItem error: " .. tostring(result)) end
		end

		if success then
			DebugOrdersSpeak(character, "Removed handcuffs from " .. tostring(found_target.Name) .. ".")
			PrintOrdersStepInfo("RELEASE transferred cuffs to bot inventory: " .. tostring(character.Name))
		else
			DebugOrdersSpeak(character, "Could not take the handcuffs from " .. tostring(found_target.Name) .. ".")
			PrintOrdersFailInfo("RELEASE cuff transfer failed; parent inventory=" .. tostring(cuffs.ParentInventory))
		end

		AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
	end

	gotoObjective.Completed.add(function ()
		TakeCuffsAndContinue()
	end)

	gotoObjective.Abandoned.add(function ()
		PrintOrdersFailInfo("RELEASE goto abandoned target=" .. tostring(found_target.Name))
		AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
	end)

	local chatorder = GetOrCreateChatCommandsOrder(character, source)
	chatorder.AddNewSubObjective(gotoObjective, true)
	UpdateOrderTooltip(chatorder.identifier, character, OrderText)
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

	local function IsCloseEnoughToGive()
		if not source or not character or not source.WorldPosition or not character.WorldPosition then return false end
		local dx = source.WorldPosition.X - character.WorldPosition.X
		local dy = source.WorldPosition.Y - character.WorldPosition.Y
		return (dx * dx + dy * dy) < (180 * 180)
	end

	local function TransferItemAndContinue()
		if found_item and not found_item.Removed and found_item.ParentInventory == character.Inventory then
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
				else
					-- Local player / non-AI recipient fallback. Try direct placement before dropping.
					local success = source.Inventory.TryPutItem(found_item, source, found_item.AllowedSlots, true)
					if not success then
						found_item.DontCleanUp = true
						found_item.Drop(character)
					end
				end
			end
		end

		Timer.Wait(function () AI_NPC.Orders.ProcessOrder(source, character, remaining_orders) end, 100)
	end

	if found_item then
		PrintOrdersDebugInfo(found_item)
		local OrderText = "Giving " .. string.lower(found_item.Prefab.Name.Value) .. " to " .. source.Name .. "."
		DebugOrdersSpeak(character, OrderText)
		DismissOrders(character, true)

		if found_item.ParentInventory == character.Inventory then
			character.Inventory.TryPutItem(found_item, character, { InvSlotType.LeftHand, InvSlotType.RightHand }, true)
		end

		-- If the previous GIVE_ME already brought the bot to the player, don't create another
		-- AIObjectiveGoTo. It may complete immediately before/without firing our callback,
		-- which made multi-item "bring me" chains stop after handing over one item.
		if IsCloseEnoughToGive() then
			TransferItemAndContinue()
			return
		end

		local manager = character.AIController.ObjectiveManager
		local gotoObjective = AIObjectiveGoTo(source, character, manager)
		gotoObjective.BasePriority = 100
		--gotoObjective.AllowGoingOutside = true;

		gotoObjective.Completed.add(function ()
			TransferItemAndContinue()
		end)
		
		
		gotoObjective.Abandoned.add(function ()
			AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
		end)
		
		local chatorder = GetOrCreateChatCommandsOrder(character, source)
		chatorder.AddNewSubObjective(gotoObjective, true)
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
				character.AIController.TakeItem(found_item, character.Inventory, AutoEquip, AutoEquip)
			end
			
			AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
		end)
		
		gotoObjective.Abandoned.add(function ()
			AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
		end)
		
		local chatorder = GetOrCreateChatCommandsOrder(character, source)
		chatorder.AddNewSubObjective(gotoObjective, true)
		UpdateOrderTooltip(chatorder.identifier, character, OrderText)
	else
		DebugOrdersSpeak(character, "Could not find " .. target .. " for take command. Skipping.")
		AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
	end
end

local function FindUsableFabricatorCandidates(character)
	local regular = {}
	local medical = {}

	if not character or not character.Submarine then return regular, medical end

	local currentSub = character.Submarine

	local function isOnReachableSub(item)
		if not item or not item.Submarine then return false, false end
		if currentSub.IsEntityFoundOnThisSub and currentSub.IsEntityFoundOnThisSub(item, false) then return true, true end
		if currentSub.IsEntityFoundOnThisSub and currentSub.IsEntityFoundOnThisSub(item, true) then return true, false end
		if item.Submarine == currentSub then return true, true end
		if currentSub.IsConnectedTo and currentSub:IsConnectedTo(item.Submarine) then return true, false end
		return false, false
	end

	local function addCandidate(item)
		if not item or item.Removed or not item.Prefab or item.ParentInventory then return end
		if EntityReservations.IsReserved(item, "fabricate", character) then return end

		local reachable, sameSub = isOnReachableSub(item)
		if not reachable then return end

		local component = item.GetComponentString("Fabricator")
		if not component then return end

		local dx = item.WorldPosition.X - character.WorldPosition.X
		local dy = item.WorldPosition.Y - character.WorldPosition.Y
		local candidate = { item = item, component = component, sameSub = sameSub, distSq = dx * dx + dy * dy }

		if item.HasTag("medicalfabricator") then
			table.insert(medical, candidate)
		elseif item.HasTag("fabricator") then
			table.insert(regular, candidate)
		end
	end

	-- Scan Item.ItemList instead of only Item.RepairableItems so EK portable/placeable machines
	-- are considered even if their Repairable registration differs from vanilla machines.
	for _, item in pairs(Item.ItemList) do
		addCandidate(item)
	end

	local function sortCandidates(a, b)
		if a.sameSub ~= b.sameSub then return a.sameSub end
		return a.distSq < b.distSq
	end
	table.sort(regular, sortCandidates)
	table.sort(medical, sortCandidates)

	return regular, medical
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

	local fabricator_candidates, medical_fabricator_candidates = FindUsableFabricatorCandidates(character)

	local fabricator_to_use = nil
	local component_to_use = nil
	local recipe = nil

	for _, candidate in ipairs(fabricator_candidates) do
		PrintOrdersDebugInfo("Fabricator candidate: " .. candidate.item.ToString())
		recipe = GetCraftableRecipe(candidate.component, target, target_type, character)
		if recipe then
			fabricator_to_use = candidate.item
			component_to_use = candidate.component
			break
		end
	end

	if not fabricator_to_use then
		for _, candidate in ipairs(medical_fabricator_candidates) do
			PrintOrdersDebugInfo("Medical fabricator candidate: " .. candidate.item.ToString())
			recipe = GetCraftableRecipe(candidate.component, target, target_type, character)
			if recipe then
				fabricator_to_use = candidate.item
				component_to_use = candidate.component
				break
			end
		end
	end

	if recipe and fabricator_to_use and component_to_use then
		EntityReservations.Reserve(fabricator_to_use, "fabricate", character, 20000)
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

			-- TODO: If crafting multiple items in a row, just wait at fabricator until item completes?
			--[[local nextOrderIsCrafting = false
			if next(remaining_orders) then
				local order = string.upper(remaining_orders[1].order)
				if order == "CRAFT" then
					nextOrderIsCrafting = true
				end
			end]]--

			-- Release the fabricator reservation once the queued fabrication finishes
			-- or the timeout occurs. Do not dismiss movement orders here: after queueing
			-- fabrication we may already have continued into the next command.
			local function WaitUntilFabricationDone()
				Timer.Wait(function ()
					if not component_to_use.IsActive or elapsed >= timeout then
						EntityReservations.Release(fabricator_to_use, "fabricate", character)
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

			-- Do not create the vanilla Wait order after queueing fabrication.
			-- The item is already queued; release the reservation when the machine goes idle,
			-- and continue any remaining command chain immediately.
			WaitUntilFabricationDone()
			AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)

		end)
		
		local chatorder = GetOrCreateChatCommandsOrder(character, source)
		chatorder.AddNewSubObjective(gotoItemObjective, true)
		UpdateOrderTooltip(chatorder.identifier, character, OrderText)
	else
		if not recipe then
			PrintOrdersFailInfo("CRAFT " .. tostring(target) .. ": no recipe/fabricator path succeeded; skipping")
			DebugOrdersSpeak(character, "Failed to find a recipe for " .. target .. " at a fabricator with the required ingredients. Skipping.")
		else
			PrintOrdersFailInfo("CRAFT " .. tostring(target) .. ": recipe selected but fabricator/component missing or craft start failed; skipping")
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
	local ingredientFilterRejectsLogged = {}

	local function ToDebugString(value)
		if value == nil then return "nil" end
		local ok, result = pcall(function()
			if value.ToString then return value:ToString() end
			return tostring(value)
		end)
		if ok then return tostring(result) end
		return tostring(value)
	end

	local function ItemDebugName(item)
		if not item then return "nil item" end
		local id = "unknown"
		pcall(function()
			if item.Prefab and item.Prefab.Identifier then id = ToDebugString(item.Prefab.Identifier) end
		end)
		local name = id
		pcall(function()
			if item.Prefab and item.Prefab.Name and item.Prefab.Name.Value then name = tostring(item.Prefab.Name.Value) end
		end)
		local itemId = "?"
		pcall(function() itemId = tostring(item.ID) end)
		return string.format("%s/%s#%s", tostring(name), tostring(id), tostring(itemId))
	end

	local function IdentListDebug(list)
		local out = {}
		for _, v in ipairs(list or {}) do table.insert(out, ToDebugString(v)) end
		return table.concat(out, ", ")
	end

	local function LogIngredientStep(msg)
		PrintOrdersStepInfo("CRAFT " .. tostring(target) .. ": " .. tostring(msg))
	end

	local function LogIngredientFail(msg)
		PrintOrdersFailInfo("CRAFT " .. tostring(target) .. ": " .. tostring(msg))
	end

	local function LogFilterReject(item, tag, reason)
		local key = tostring(reason) .. "|" .. ItemDebugName(item) .. "|" .. tostring(tag)
		if ingredientFilterRejectsLogged[key] then return end
		ingredientFilterRejectsLogged[key] = true
		LogIngredientFail("ingredient ItemFilter rejected " .. ItemDebugName(item) .. " for tag " .. tostring(tag) .. ": " .. tostring(reason))
	end

	LogIngredientStep("starting ingredient-aware fabrication order; target_type=" .. tostring(target_type))

	-- Rules for whether an ingredient is obtainable.
	local function ShouldItemBeConsideredFetchable(item, character)
		if not item or item.Removed then LogIngredientFail("fetchable scan skipped removed/nil item"); return false end
		if not character or not character.Submarine then LogIngredientFail("fetchable scan failed: character has no submarine context"); return false end
		if not character.Submarine:IsEntityFoundOnThisSub(item, true) then return false end

		-- Access and ownership.
		if not item:HasAccess(character) then return false end
		if character:IsItemTakenBySomeoneElse(item) then return false end

		-- Team and legitimacy rules.
		if not character:IsOnFriendlyTeam(item.Submarine.TeamID) then return false end
		-- Do not reject Illegitimate items here. Explosives such as UEX are often
		-- flagged illegitimate, but they are still valid fabrication ingredients
		-- when they are already on the character's friendly/current submarine.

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

	local function NormalizeCraftText(value)
		if not value then return "" end
		local s = string.lower(tostring(value))
		-- Users/models often say "c-4" while the prefab id is "c4block" and
		-- the localized recipe name is "C-4 Block". Compare a punctuation-free
		-- form too so missing-ingredient fallback can still find the recipe.
		s = string.gsub(s, "[%s%-%_]+", "")
		return s
	end

	local function CanonicalCraftTarget(value)
		local normalized = NormalizeCraftText(value)
		if normalized == "c4" or normalized == "c4block" or normalized == "c4charge" or normalized == "c4explosive" then
			return "c4block"
		end
		return normalized
	end

	local function IsExactRecipeMatch(recipe, target, target_type)
		if not recipe or not target then return false end
		local name = string.lower(recipe.TargetItem.Name.Value)
		local id = ""
		pcall(function() id = string.lower(recipe.TargetItemPrefabIdentifier.ToString()) end)
		target = string.lower(target)
		local normalizedName = NormalizeCraftText(name)
		local normalizedId = NormalizeCraftText(id)
		local normalizedTarget = NormalizeCraftText(target)
		local canonicalTarget = CanonicalCraftTarget(target)
		if not target_type or target_type == "" then
			-- Exact/fallback match for missing-ingredient searches. Include prefab id
			-- and normalized aliases so "c-4" can match c4block / C-4 Block.
			return name == target
				or id == target
				or normalizedName == normalizedTarget
				or normalizedId == normalizedTarget
				or normalizedName == canonicalTarget
				or normalizedId == canonicalTarget
		end
		-- both target and target_type must appear in the recipe name/id after normalization
		local ttype = string.lower(target_type)
		local normalizedType = NormalizeCraftText(ttype)
		local haystack = normalizedName .. " " .. normalizedId
		return string.find(haystack, canonicalTarget, 1, true) and string.find(haystack, normalizedType, 1, true)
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
		EntityReservations.Reserve(fabricator_to_use, "fabricate", character, 20000)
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
						EntityReservations.Release(fabricator_to_use, "fabricate", character)
					else
						elapsed = elapsed + 1
						WaitUntilFabricationDone()
					end
				end, 1000)
			end

			component_to_use.user = character
			character.SelectedItem = component_to_use.Item
			TurnOnFabricator(component_to_use, 1, recipe, character)

			-- Do not create the vanilla Wait order after queueing fabrication.
			-- The item is already queued; release the reservation when the machine goes idle,
			-- and continue any remaining command chain immediately.
			WaitUntilFabricationDone()
			AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
		end)

		local chatorder = GetOrCreateChatCommandsOrder(character, source)
		chatorder.AddNewSubObjective(gotoItemObjective, true)
		UpdateOrderTooltip(chatorder.identifier, character, OrderText)
	end

	local fabricator_candidates, medical_fabricator_candidates = FindUsableFabricatorCandidates(character)
	local found_fabricator = fabricator_candidates[1] and fabricator_candidates[1].item or nil
	local found_medical_fabricator = medical_fabricator_candidates[1] and medical_fabricator_candidates[1].item or nil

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
			LogIngredientStep("fallback recipe selected; fetchable items on friendly/current sub=" .. tostring(#availableOnSub) .. "; shortages=" .. tostring(SumShortages(shortagesNow)))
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
				LogIngredientStep("desiredIdentifiers=[" .. IdentListDebug(desiredIdentifiers) .. "]")
				local mgr = character.AIController.ObjectiveManager
				local getItems = AIObjectiveGetItems(character, mgr, desiredIdentifiers)
				getItems.BasePriority = 120
				-- Ingredients like UEX can be marked Illegitimate. Allow the vanilla
				-- get-items objective to consider them. Do NOT assign getItems.ItemFilter
				-- here: in this LuaCs runtime, assigning a Lua function to the C#
				-- System.Func<Item,Identifier,bool> property throws "cannot convert a
				-- function to a clr type" and aborts Orders.lua loading.
				getItems.AllowStealing = true
				getItems.RequireAllItems = true
				getItems.Completed.add(function ()
					LogIngredientStep("AIObjectiveGetItems completed; refreshing fabricator ingredients")
					CleanupTempTags()
					component_to_use.user = character
					component_to_use:RefreshAvailableIngredients()
					local refreshed = GetExtendedIngredients(component_to_use, character)
					if not CanBeFabricated(component_to_use, recipe, refreshed, character) then
						LogIngredientFail("get-items completed but recipe still cannot be fabricated after refresh")
						DebugOrdersSpeak(character, "Couldn't acquire all ingredients for " .. recipe.TargetItem.Name.Value .. ". Skipping.")
						AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
						return
					end
					LogIngredientStep("ingredients verified after gathering; going to fabricator")
					GoToAndFabricate(source, character, remaining_orders, fabricator_to_use, component_to_use, recipe)
				end)
				getItems.Abandoned.add(function ()
					LogIngredientFail("AIObjectiveGetItems abandoned before all ingredients were gathered; desiredIdentifiers=[" .. IdentListDebug(desiredIdentifiers) .. "]")
				end)
				local chatorder = GetOrCreateChatCommandsOrder(character, source)
				chatorder.AddNewSubObjective(getItems, true)
				UpdateOrderTooltip(chatorder.identifier, character, "Gathering missing ingredients…")
				DebugOrdersSpeak(character, "Gathering missing ingredients before crafting.")
				return
			else
				LogIngredientFail("recipe has shortages but no desiredIdentifiers were generated")
			end
		end
	end

	if not recipe and found_medical_fabricator then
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
			LogIngredientStep("medical fallback recipe selected; fetchable items on friendly/current sub=" .. tostring(#availableOnSub) .. "; shortages=" .. tostring(SumShortages(shortagesNow)))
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
				LogIngredientStep("medical desiredIdentifiers=[" .. IdentListDebug(desiredIdentifiers) .. "]")
				local mgr = character.AIController.ObjectiveManager
				local getItems = AIObjectiveGetItems(character, mgr, desiredIdentifiers)
				getItems.BasePriority = 120
				-- Ingredients like UEX can be marked Illegitimate. Allow the vanilla
				-- get-items objective to consider them. Do NOT assign getItems.ItemFilter
				-- here: in this LuaCs runtime, assigning a Lua function to the C#
				-- System.Func<Item,Identifier,bool> property throws "cannot convert a
				-- function to a clr type" and aborts Orders.lua loading.
				getItems.AllowStealing = true
				getItems.RequireAllItems = true
				getItems.Completed.add(function ()
					LogIngredientStep("AIObjectiveGetItems completed; refreshing fabricator ingredients")
					CleanupTempTags()
					component_to_use.user = character
					component_to_use:RefreshAvailableIngredients()
					local refreshed = GetExtendedIngredients(component_to_use, character)
					if not CanBeFabricated(component_to_use, recipe, refreshed, character) then
						LogIngredientFail("get-items completed but recipe still cannot be fabricated after refresh")
						DebugOrdersSpeak(character, "Couldn't acquire all ingredients for " .. recipe.TargetItem.Name.Value .. ". Skipping.")
						AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
						return
					end
					LogIngredientStep("ingredients verified after gathering; going to fabricator")
					GoToAndFabricate(source, character, remaining_orders, fabricator_to_use, component_to_use, recipe)
				end)
				getItems.Abandoned.add(function ()
					LogIngredientFail("AIObjectiveGetItems abandoned before all ingredients were gathered; desiredIdentifiers=[" .. IdentListDebug(desiredIdentifiers) .. "]")
				end)
				local chatorder = GetOrCreateChatCommandsOrder(character, source)
				chatorder.AddNewSubObjective(getItems, true)
				UpdateOrderTooltip(chatorder.identifier, character, "Gathering missing ingredients…")
				DebugOrdersSpeak(character, "Gathering missing ingredients before crafting.")
				return
			else
				LogIngredientFail("medical recipe has shortages but no desiredIdentifiers were generated")
			end
		end
	end
	
	if recipe and fabricator_to_use and component_to_use then
		LogIngredientStep("recipe and fabricator/component ready; going to fabricator")
		GoToAndFabricate(source, character, remaining_orders, fabricator_to_use, component_to_use, recipe)
	else
		if not recipe then
			LogIngredientFail("no recipe/fabricator path succeeded; skipping")
			DebugOrdersSpeak(character, "Failed to find a recipe for " .. target .. " at a fabricator with the required ingredients. Skipping.")
		else
			LogIngredientFail("recipe selected but fabricator/component missing; skipping")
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
		EntityReservations.Reserve(found_target, "operate", character)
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
					EntityReservations.Release(found_target, "operate", character)
					PrintOrdersDebugInfo("Done waiting for completion.")
					chatorder.WaitForCompletion = ""
					chatorder.WaitForCompletionAction = nil
					AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
				end
			else
				AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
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
					EntityReservations.Release(found_target, "operate", character)
					PrintOrdersDebugInfo("Done waiting for completion.")
					chatorder.WaitForCompletion = ""
					chatorder.WaitForCompletionAction = nil
					AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
				end
			else
				AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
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
	chatorder.AddNewSubObjective(returnObjective, true)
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
		chatorder.AddNewSubObjective(cleanupObjective, true)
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
		chatorder.AddNewSubObjective(rescueObjective, true)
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

-- Assigns order for each of these options: maintainposition, navigateback, and navigatetodestination.
-- If there are more orders, continue them after dismissal.
local function Steer(source, character, option, remaining_orders, first_order)
	PrintOrdersStepInfo("STEER " .. tostring(option) .. ": requested by " .. OrdersEntityName(source) .. " for " .. OrdersEntityName(character))
	DismissOrders(character, true)

	-- If already operating a nav terminal, use it.
	local navterminal = GetOperatedNavTerminal(character)
	if navterminal then
		PrintOrdersStepInfo("STEER " .. tostring(option) .. ": using already-operated nav terminal " .. OrdersEntityName(navterminal))
	end
	if not navterminal then
		-- Otherwise, find the nav terminal for the current submarine.
		navterminal = FindNavTerminal(character, true)
		if navterminal then
			PrintOrdersStepInfo("STEER " .. tostring(option) .. ": found nav terminal " .. OrdersEntityName(navterminal))
		end
	end

	if navterminal then
		local steering = navterminal.GetComponentString("Steering")
		if not steering then
			PrintOrdersFailInfo("STEER " .. tostring(option) .. ": nav terminal has no Steering component: " .. OrdersEntityName(navterminal))
			DebugOrdersSpeak(character, "Nav terminal has no Steering component. Skipping.")
			AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
			return
		end

		EntityReservations.Reserve(navterminal, "operate", character)
		PrintOrdersStepInfo("STEER " .. tostring(option) .. ": reserved nav terminal " .. OrdersEntityName(navterminal))
		local OrderText = "Operating the " .. string.lower(navterminal.Prefab.Name.Value) .. "."
		DebugOrdersSpeak(character, OrderText)
		local chatorder = GetOrCreateChatCommandsOrder(character, source)
		local orderPrefab = OrderPrefab.Prefabs["steer"]
		local order = Order(orderPrefab, option, navterminal, steering, source).WithManualPriority(chatorder.Priority+1)
		SetOrder(order, character, source, first_order and not AI_NPC.Config.EnableChat)
		PrintOrdersStepInfo("STEER " .. tostring(option) .. ": steer order assigned; autopilot=" .. tostring(steering.AutoPilot) .. " controlledSub=" .. tostring(steering.ControlledSub))

		if next(remaining_orders) then
			chatorder.WaitForCompletion = "steer"
			OrderText = "Waiting for Steering order to complete."
			PrintOrdersStepInfo("STEER " .. tostring(option) .. ": waiting for steer completion before continuing queued orders")
			chatorder.WaitForCompletionAction = function()
				EntityReservations.Release(navterminal, "operate", character)
				PrintOrdersStepInfo("STEER " .. tostring(option) .. ": completion callback fired; released nav terminal and continuing orders")
				chatorder.WaitForCompletion = ""
				chatorder.WaitForCompletionAction = nil
				AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
			end
		else
			PrintOrdersStepInfo("STEER " .. tostring(option) .. ": no queued orders; leaving steering order active")
			AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
		end
		UpdateOrderTooltip(chatorder.identifier, character, OrderText)
	else
		PrintOrdersFailInfo("STEER " .. tostring(option) .. ": could not find an unoccupied navigation terminal")
		DebugOrdersSpeak(character, "Could not find unoccupied navigation terminal for steer command. Skipping.")
		AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
	end
end

-- Makes an NPC use a navigation terminal and set the autopilot to move the submarine a certain x/y offset from its current position.
local function MoveSubmarine(source, character, x, y, remaining_orders, first_order)

	local function MoveSubToCoords(source, character, navterminal, dxMeters, dyMeters, remaining_orders, first_order)
		PrintOrdersStepInfo(string.format("MOVE_SUBMARINE: preparing autopilot delta=(%.1fm, %.1fm) using %s", dxMeters, dyMeters, OrdersEntityName(navterminal)))
		local chatorder = GetOrCreateChatCommandsOrder(character, source)
		local OrderText = string.format("Moving submarine (%.1fm, %.1fm).", dxMeters, dyMeters)
		DebugOrdersSpeak(character, OrderText)
		UpdateOrderTooltip(chatorder.identifier, character, OrderText)

		local orderPrefab = OrderPrefab.Prefabs["steer"]
		local steering = navterminal.GetComponentString("Steering")

		if not steering then
			PrintOrdersFailInfo("MOVE_SUBMARINE: nav terminal has no Steering component: " .. OrdersEntityName(navterminal))
			return
		end

		local sub = steering.ControlledSub
		if not sub then
			PrintOrdersFailInfo("MOVE_SUBMARINE: Steering has no ControlledSub on " .. OrdersEntityName(navterminal))
			return
		end

		-- If there are no more orders, assign the Maintain Position order to keep the character at the nav terminal.
		-- Must be done BEFORE changing the autopilot target position. If done after, autopilot target is automatically set to current location.
		if not next(remaining_orders) then
			local order = Order(orderPrefab, "maintainposition", navterminal, steering, source).WithManualPriority(CharacterInfo.HighestManualOrderPriority)
			SetOrder(order, character, source, first_order and not AI_NPC.Config.EnableChat)
		end
		
		-- Calculate the target location.
		local dxWorld = dxMeters / Physics.DisplayToRealWorldRatio
		local dyWorld = dyMeters / Physics.DisplayToRealWorldRatio
		local targetPos = sub.WorldPosition + Vector2(dxWorld, dyWorld)

		-- Enable autopilot to make the sub maintain position.
		steering.AutoPilot = true
		-- Set the target location of the autopilot to the target location.
		steering.PosToMaintain = targetPos
		PrintOrdersStepInfo(string.format("MOVE_SUBMARINE: autopilot ON; subPos=%s targetPos=%s delta=(%.1fm, %.1fm)", OrdersVectorText(sub.WorldPosition), OrdersVectorText(targetPos), dxMeters, dyMeters))
	end

	DismissOrders(character, true)

	local dxMeters = tonumber(x) or 0
	local dyMeters = tonumber(y) or 0
	PrintOrdersStepInfo(string.format("MOVE_SUBMARINE: requested delta=(%.1fm, %.1fm) by %s for %s", dxMeters, dyMeters, OrdersEntityName(source), OrdersEntityName(character)))

	-- Skip if there's no valid values.
	if dxMeters == 0 and dyMeters == 0 then
		PrintOrdersFailInfo("MOVE_SUBMARINE: zero movement requested; skipping")
		AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
		return
	end

	-- If already operating a nav terminal, use it.
	local navterminal = GetOperatedNavTerminal(character)
	if navterminal then
		PrintOrdersStepInfo("MOVE_SUBMARINE: using already-operated nav terminal " .. OrdersEntityName(navterminal))
		EntityReservations.Reserve(navterminal, "operate", character)
		PrintOrdersStepInfo("MOVE_SUBMARINE: reserved nav terminal " .. OrdersEntityName(navterminal))
		MoveSubToCoords(source, character, navterminal, dxMeters, dyMeters, remaining_orders, first_order)
		AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
		return
	end

	-- Otherwise, find the nav terminal for the current submarine.
	navterminal = FindNavTerminal(character, true)
	if not navterminal then
		PrintOrdersFailInfo("MOVE_SUBMARINE: could not find an unoccupied navigation terminal")
		DebugOrdersSpeak(character, "Could not find a navigation terminal to move the submarine. Skipping.")
		AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
		return
	end

	-- Reserve the nav terminal.
	EntityReservations.Reserve(navterminal, "operate", character)
	PrintOrdersStepInfo("MOVE_SUBMARINE: reserved nav terminal " .. OrdersEntityName(navterminal))

	-- Go to the nav terminal.
	local OrderText = string.format("Going to navigation terminal to move submarine (%.1fm, %.1fm).", dxMeters, dyMeters)
	DebugOrdersSpeak(character, OrderText)

	local manager = character.AIController.ObjectiveManager
	local gotoObjective = AIObjectiveGoTo(navterminal, character, manager)
	gotoObjective.BasePriority = 100

	gotoObjective.Completed.add(function ()
		PrintOrdersStepInfo("MOVE_SUBMARINE: reached nav terminal " .. OrdersEntityName(navterminal))
		-- Move the submarine.
		MoveSubToCoords(source, character, navterminal, dxMeters, dyMeters, remaining_orders, first_order)
		AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
	end)

	gotoObjective.Abandoned.add(function ()
		PrintOrdersFailInfo("MOVE_SUBMARINE: goto nav terminal abandoned: " .. OrdersEntityName(navterminal))
		DebugOrdersSpeak(character, "Couldn't reach navigation terminal. Skipping.")
		AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
	end)

	local chatorder = GetOrCreateChatCommandsOrder(character, source)
	chatorder.AddNewSubObjective(gotoObjective, true)
	UpdateOrderTooltip(chatorder.identifier, character, OrderText)
end

-- Makes an NPC move the submarine to a target character.
local function MoveSubmarineToTarget(source, character, target, target_type, remaining_orders, first_order)
	DismissOrders(character, true)
	PrintOrdersStepInfo("MOVE_SUBMARINE_TO_TARGET: requested target=" .. tostring(target) .. " type=" .. tostring(target_type) .. " by " .. OrdersEntityName(source) .. " for " .. OrdersEntityName(character))

	local found_target = nil
	if target and target == "me" then
		found_target = source
	elseif target then
		found_target = FindCharacterOutsideSubmarine(target, target_type, false)
	end

	if not found_target then
		PrintOrdersFailInfo("MOVE_SUBMARINE_TO_TARGET: could not find friendly outside-sub target=" .. tostring(target) .. " type=" .. tostring(target_type))
		DebugOrdersSpeak(character, "Couldn't find a friendly character to approach. Skipping.")
		AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
		return
	end

	local function GetApproxTransducerCenter(navterminalItem)
		if navterminalItem and navterminalItem.Submarine then
			return navterminalItem.Submarine.WorldPosition
		end
		return navterminalItem.WorldPosition
	end

	-- Estimate a "radius of the sub" in the direction of a world point, using docked borders.
	local function GetSubRadiusTowardPointWorld(sub, worldPoint)
		if not sub then return 0 end

		local borders = sub.GetDockedBorders()
		if not borders then return 0 end

		local worldX = borders.X + sub.WorldPosition.X
		local worldY = borders.Y + sub.WorldPosition.Y
		local w = borders.Width
		local h = borders.Height

		-- Center of the rectangle.
		local center = Vector2(worldX + w * 0.5, worldY - h * 0.5)

		local v = worldPoint - center
		if v.LengthSquared() < 0.0001 then
			return math.max(w, h) * 0.5
		end

		local dir = Vector2.Normalize(v)

		-- Support function for axis-aligned rectangle:
		-- radius(dir) ≈ |dx|*(w/2) + |dy|*(h/2)
		local rx = w * 0.5
		local ry = h * 0.5
		return math.abs(dir.X) * rx + math.abs(dir.Y) * ry
	end

	local function DoApproachWithNavTerminal(navterminal, dxBufferMeters)
		PrintOrdersStepInfo("MOVE_SUBMARINE_TO_TARGET: preparing approach to " .. OrdersEntityName(found_target) .. " using " .. OrdersEntityName(navterminal))
		local chatorder = GetOrCreateChatCommandsOrder(character, source)

		local steering = navterminal.GetComponentString("Steering")
		local sonar    = navterminal.GetComponentString("Sonar")

		if not steering then
			PrintOrdersFailInfo("MOVE_SUBMARINE_TO_TARGET: nav terminal has no Steering component: " .. OrdersEntityName(navterminal))
			DebugOrdersSpeak(character, "Nav terminal has no Steering component. Skipping.")
			AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
			return
		end

		local sub = steering.ControlledSub
		if not sub then
			PrintOrdersFailInfo("MOVE_SUBMARINE_TO_TARGET: Steering has no ControlledSub on " .. OrdersEntityName(navterminal))
			DebugOrdersSpeak(character, "Steering has no ControlledSub. Skipping.")
			AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
			return
		end

		-- Sonar visibility gate.
		if not sonar then
			PrintOrdersFailInfo("MOVE_SUBMARINE_TO_TARGET: nav terminal has no Sonar component: " .. OrdersEntityName(navterminal))
			DebugOrdersSpeak(character, "Nav terminal has no Sonar component. Skipping.")
			AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
			return
		end

		local transducerCenter = GetApproxTransducerCenter(navterminal)

		-- Sonar uses Range as a world distance cutoff (dist² > Range² => not visible).
		local distSqr = Vector2.DistanceSquared(found_target.WorldPosition, transducerCenter)
		local range = sonar.Range or 0
		local visible = (range > 0) and (distSqr <= (range * range))

		-- Optional: allow "distant sonar" visibility too (long-range blips use DistantSonarRange).
		if not visible and found_target.Params and found_target.Params.DistantSonarRange and found_target.Params.DistantSonarRange > 0 then
			local dr = found_target.Params.DistantSonarRange
			visible = distSqr <= (dr * dr)
		end

		if not visible then
			PrintOrdersFailInfo(string.format("MOVE_SUBMARINE_TO_TARGET: target %s not visible on sonar; distSqr=%.1f range=%.1f", OrdersEntityName(found_target), tonumber(distSqr) or 0, tonumber(range) or 0))
			DebugOrdersSpeak(character, "Target isn't visible on sonar. Skipping.")
			AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
			return
		end

		-- Maintain-position order if this is the last command.
		if not next(remaining_orders) then
			local orderPrefab = OrderPrefab.Prefabs["steer"]
			local order = Order(orderPrefab, "maintainposition", navterminal, steering, source).WithManualPriority(CharacterInfo.HighestManualOrderPriority)
			SetOrder(order, character, source, first_order and not AI_NPC.Config.EnableChat)
		end

		-- Attempt to calculate a safe distance to the target character.
		local bufferMeters = tonumber(dxBufferMeters) or 1.0
		local extraCharMeters = 2.0
		-- Get an estimate of the radius of the sub in the direction of the target character.
		local radiusWorld = GetSubRadiusTowardPointWorld(sub, found_target.WorldPosition)
		local safeDistWorld = (radiusWorld + (bufferMeters + extraCharMeters) / Physics.DisplayToRealWorldRatio)

		-- Check that the sub needs to move.
		-- Get vector from sub center to target center.
		local diff = sub.WorldPosition - found_target.WorldPosition
		if diff.LengthSquared() < 0.0001 then
			PrintOrdersStepInfo("MOVE_SUBMARINE_TO_TARGET: already on top of target; holding position")
			DebugOrdersSpeak(character, "Already on top of target. Holding position.")
			AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
			return
		end

		local dist = diff.Length()
		local awayDir = diff / dist

		if dist <= safeDistWorld then
			PrintOrdersStepInfo(string.format("MOVE_SUBMARINE_TO_TARGET: already within safe distance; distWorld=%.1f safeDistWorld=%.1f", tonumber(dist) or 0, tonumber(safeDistWorld) or 0))
			DebugOrdersSpeak(character, "Already within safe distance. Holding position.")
			AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
			return
		end

		local desiredPos = found_target.WorldPosition + awayDir * safeDistWorld

		local OrderText = "Approaching " .. found_target.Name .. "."
		DebugOrdersSpeak(character, OrderText)
		UpdateOrderTooltip(chatorder.identifier, character, OrderText)

		-- Enable autopilot and set it to the calculated position.
		steering.AutoPilot = true
		steering.PosToMaintain = desiredPos
		PrintOrdersStepInfo(string.format("MOVE_SUBMARINE_TO_TARGET: autopilot ON; target=%s targetPos=%s subPos=%s desiredPos=%s safeDistWorld=%.1f", OrdersEntityName(found_target), OrdersVectorText(found_target.WorldPosition), OrdersVectorText(sub.WorldPosition), OrdersVectorText(desiredPos), tonumber(safeDistWorld) or 0))

		AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
	end

	-- If already operating a nav terminal, use it.
	local navterminal = GetOperatedNavTerminal(character)
	if navterminal then
		PrintOrdersStepInfo("MOVE_SUBMARINE_TO_TARGET: using already-operated nav terminal " .. OrdersEntityName(navterminal))
		EntityReservations.Reserve(navterminal, "operate", character)
		PrintOrdersStepInfo("MOVE_SUBMARINE_TO_TARGET: reserved nav terminal " .. OrdersEntityName(navterminal))
		DoApproachWithNavTerminal(navterminal, 1.0)
		return
	end

	-- Otherwise, find the nav terminal for the current submarine.
	navterminal = FindNavTerminal(character, true)
	if not navterminal then
		PrintOrdersFailInfo("MOVE_SUBMARINE_TO_TARGET: could not find an unoccupied navigation terminal")
		DebugOrdersSpeak(character, "Could not find a navigation terminal. Skipping.")
		AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
		return
	end

	-- Reserve the nav terminal.
	EntityReservations.Reserve(navterminal, "operate", character)
	PrintOrdersStepInfo("MOVE_SUBMARINE_TO_TARGET: reserved nav terminal " .. OrdersEntityName(navterminal))

	-- Go to the nav terminal.
	local chatorder = GetOrCreateChatCommandsOrder(character, source)
	local OrderText = "Going to navigation terminal to approach " .. found_target.Name .. "."
	DebugOrdersSpeak(character, OrderText)
	UpdateOrderTooltip(chatorder.identifier, character, OrderText)

	local manager = character.AIController.ObjectiveManager
	local gotoObjective = AIObjectiveGoTo(navterminal, character, manager)
	gotoObjective.BasePriority = 100

	gotoObjective.Completed.add(function()
		PrintOrdersStepInfo("MOVE_SUBMARINE_TO_TARGET: reached nav terminal " .. OrdersEntityName(navterminal))
		DoApproachWithNavTerminal(navterminal, 1.0)
	end)

	gotoObjective.Abandoned.add(function()
		PrintOrdersFailInfo("MOVE_SUBMARINE_TO_TARGET: goto nav terminal abandoned: " .. OrdersEntityName(navterminal))
		DebugOrdersSpeak(character, "Couldn't reach navigation terminal. Skipping.")
		AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
	end)

	chatorder.AddNewSubObjective(gotoObjective, true)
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


-- Waters planted seeds in planter boxes. The bot first gets/equips a watering can,
-- walks to each planter that contains a living seed below MaxWater, then aims/shoots
-- the watering can while topping the seed health up. This is intentionally limited
-- to placed planters on the character's current/connected submarine.
local function WaterPlants(source, character, target, remaining_orders, first_order)
	local function FindWateringCanInInventory()
		if not character or not character.Inventory then return nil end
		for inventory_item in character.Inventory.AllItems do
			if inventory_item.HasAccess(character) then
				local id = inventory_item.Prefab and inventory_item.Prefab.Identifier and string.lower(inventory_item.Prefab.Identifier.Value) or ""
				if id == "wateringcan" or inventory_item.HasTag("wateringcan") then
					return inventory_item
				end
			end
		end
		return nil
	end

	local function GetPlanterWaterNeed(planter)
		local living = 0
		local needsWater = false
		local lowestPercent = 1.0

		if not planter or not planter.GrowableSeeds then return false, living, lowestPercent end

		for seed in planter.GrowableSeeds do
			if seed and not seed.Decayed then
				living = living + 1
				local maxWater = seed.MaxWater or 100.0
				local health = seed.Health or 0.0
				if maxWater > 0 then
					lowestPercent = math.min(lowestPercent, health / maxWater)
				end
				-- Treat plants above 95% water as "watered" so bots don't fuss over tiny drain ticks.
				if maxWater > 0 and (health / maxWater) < 0.95 then
					needsWater = true
				end
			end
		end

		return needsWater, living, lowestPercent
	end

	local function LooksLikePlanter(item)
		if not item or item.Removed or not item.Prefab then return false end
		local id = string.lower(item.Prefab.Identifier.Value)
		if id == "smallplanter" or string.find(id, "planter", 1, true) then return true end
		if item.HasTag("planter") then return true end
		return false
	end

	local function FindPlanterNeedingWater()
		if not character or not character.Submarine then return nil end

		local bestItem = nil
		local bestScore = -999999999
		local currentSub = character.Submarine
		local scanned = 0
		local needing = 0

		-- Use the same broad scan pattern vanilla RepairTool.Use uses for watering.
		-- currentSub.GetItems(true) can miss some spawned/attached items depending on transfer state;
		-- Item.ItemList + item.Submarine == currentSub is slower but much more reliable for planters.
		for _, item in pairs(Item.ItemList) do
			if item and item.Submarine == currentSub and LooksLikePlanter(item) and not item.ParentInventory then
				scanned = scanned + 1
				local planter = item.GetComponentString("Planter")
				if planter then
					local holdable = item.GetComponent(Components.Holdable)
					if holdable and holdable.Attachable and not holdable.Attached then goto continue_planter end

					local needsWater, living, lowestPercent = GetPlanterWaterNeed(planter)
					if needsWater and living > 0 then
						needing = needing + 1
						local dx = item.WorldPosition.X - character.WorldPosition.X
						local dy = item.WorldPosition.Y - character.WorldPosition.Y
						local distSq = dx * dx + dy * dy
						-- Prefer drier planters first. Distance is only a tie-breaker; if it dominates,
						-- the bot can keep favoring the same local area and appear to ignore other plants.
						local score = (1.0 - lowestPercent) * 1000000.0 - (distSq / 10000.0)
						if score > bestScore then
							bestScore = score
							bestItem = item
						end
					end
				end
			end
			::continue_planter::
		end

		PrintOrdersDebugInfo("WATER_PLANTS scanned " .. tostring(scanned) .. " planter(s), " .. tostring(needing) .. " need water.")
		return bestItem
	end

	local function AimPositionFor(item)
		local pos = item.WorldPosition
		-- Character.CursorPosition is submarine-local when the character is on a submarine.
		if character.Submarine then
			return pos - character.Submarine.Position
		end
		return pos
	end

	local function FinishWatering()
		Globals.AimStates[character.ID] = nil
		if character.AIController then
			character.AIController.freezeAI = false
			character.AIController.Enabled = true
		end
	end

	local function DismissChatCommandsOrder()
		if not character or not character.AIController or not character.CurrentOrders then return end
		local manager = character.AIController.ObjectiveManager
		if not manager then return end
		for order in character.CurrentOrders do
			if order.identifier == "chat_commands" then
				-- Dismiss the active chat order, then remove its client-side previous-order icon.
				-- Source: previous icon right-click is GUI removal, not a second dismissal command.
				manager.DismissSelf(order)
				RemovePreviousChatCommandIcon(character)
			end
		end
	end

	local function FinishWaterPlantsOrder(message)
		FinishWatering()
		DismissChatCommandsOrder()
		if message then DebugOrdersSpeak(character, message) end
		Timer.Wait(function () AI_NPC.Orders.ProcessOrder(source, character, remaining_orders) end, 100)
	end

	local wateringCan = FindWateringCanInInventory()
	if not wateringCan then
		if target == "after_get_wateringcan" then
			FinishWaterPlantsOrder("Could not find a watering can for watering plants. Skipping.")
			return
		end
		DebugOrdersSpeak(character, "Getting a watering can before watering the plants.")
		table.insert(remaining_orders, 1, {order = "WATER_PLANTS", target = "after_get_wateringcan"})
		GetItem(source, character, "wateringcan", nil, remaining_orders, first_order)
		return
	end

	local planterItem = FindPlanterNeedingWater()
	if not planterItem then
		FinishWaterPlantsOrder("All plants are watered.")
		return
	end

	PrintOrdersDebugInfo(planterItem)
	DismissOrders(character, true)

	local manager = character.AIController.ObjectiveManager
	local gotoObjective = AIObjectiveGoTo(planterItem, character, manager)
	gotoObjective.BasePriority = 100
	gotoObjective.CloseEnough = 80

	local OrderText = "Watering plants."
	DebugOrdersSpeak(character, OrderText)
	local chatorder = GetOrCreateChatCommandsOrder(character, source)
	UpdateOrderTooltip(chatorder.identifier, character, OrderText)

	gotoObjective.Completed.add(function ()
		local planter = planterItem.GetComponentString("Planter")
		if not planter then
			FinishWaterPlantsOrder(nil)
			return
		end

		wateringCan = FindWateringCanInInventory()
		if not wateringCan then
			FinishWaterPlantsOrder("I lost the watering can. Skipping watering plants.")
			return
		end

		local repairTool = wateringCan.GetComponentString("RepairTool")
		character.AIController.TakeItem(wateringCan, character.Inventory, true, false, true, true, true)

		local ticks = 0
		local maxTicks = 80 -- 8 seconds per planter at 100 ms/tick; enough to fill from empty.
		local function WaterTick()
			if not character or character.Removed or character.IsDead or not planterItem or planterItem.Removed then
				FinishWaterPlantsOrder(nil)
				return
			end

			ticks = ticks + 1
			AI_NPC.Orders.SetCharacterState(character, true, AimPositionFor(planterItem), false, true, false, true, false)

			-- Try the vanilla watering-can Use path for particles/HUD; also top up directly so the order is reliable for bots.
			if repairTool then pcall(function() repairTool.Use(0.1, character) end) end

			local needsWater = false
			for seed in planter.GrowableSeeds do
				if seed and not seed.Decayed then
					local maxWater = seed.MaxWater or 100.0
					if seed.Health < maxWater then
						seed.Health = math.min(maxWater, seed.Health + 10.0)
					end
					if seed.Health < (maxWater - 0.5) then
						needsWater = true
					end
				end
			end

			if needsWater and ticks < maxTicks then
				Timer.Wait(WaterTick, 100)
			else
				FinishWatering()
				DismissChatCommandsOrder()
				-- Continue with a fresh chat_commands objective. The old one keeps completed
				-- subobjectives around in this mod, which made WATER_PLANTS linger/stick.
				if FindPlanterNeedingWater() then
					table.insert(remaining_orders, 1, {order = "WATER_PLANTS", target = "continue_watering"})
					Timer.Wait(function () AI_NPC.Orders.ProcessOrder(source, character, remaining_orders, false) end, 250)
				else
					FinishWaterPlantsOrder("All plants are watered.")
				end
			end
		end

		WaterTick()
	end)

	gotoObjective.Abandoned.add(function ()
		FinishWaterPlantsOrder("Couldn't reach a planter. Skipping watering plants.")
	end)

	chatorder.AddNewSubObjective(gotoObjective, true)
end

local AIObjectiveDeconstructItem = LuaUserData.CreateStatic("Barotrauma.AIObjectiveDeconstructItem")

-- Deconstructs a specific item when a target is supplied; otherwise gives the vanilla
-- "deconstruct marked items" order. The specific-item objective searches Item.ItemList
-- for any Deconstructor component, which includes EK portable/placeable deconstructors.
local function DeconstructItem(source, character, target, target_type, remaining_orders, first_order, max_count)
	if target and target ~= "unknown" then
		-- Include the bot's current inventory so chains like GET -> DECONSTRUCT can use
		-- the item already gathered. A plain DECONSTRUCT targets one item; explicit counts
		-- or consecutive DECONSTRUCT orders are batched up to the deconstructor's 3-slot input.
		local batch_requests = {}
		local requested_total = 0
		local first_count = math.min(tonumber(max_count) or 1, 3)
		if first_count < 1 then first_count = 1 end
		table.insert(batch_requests, { target = target, target_type = target_type, count = first_count })
		requested_total = requested_total + first_count

		-- Pull following targeted DECONSTRUCT orders into the same batch so the bot gathers
		-- all requested items before making a deconstructor trip. Leave unrelated orders alone.
		while requested_total < 3 and remaining_orders[1] and string.upper(remaining_orders[1].order or "") == "DECONSTRUCT" do
			local next_target = remaining_orders[1].target and string.lower(remaining_orders[1].target) or nil
			if not next_target or next_target == "unknown" then break end
			local next_type = remaining_orders[1].target_type and string.lower(remaining_orders[1].target_type) or nil
			local next_count = math.min(tonumber(remaining_orders[1].count) or 1, 3 - requested_total)
			if next_count < 1 then next_count = 1 end
			table.remove(remaining_orders, 1)
			table.insert(batch_requests, { target = next_target, target_type = next_type, count = next_count })
			requested_total = requested_total + next_count
		end

		local items_to_deconstruct = {}
		local seen = {}
		local missing_targets = {}

		for _, request in ipairs(batch_requests) do
			local found_items = AI_NPC.Utils.FindItemOnAnyFriendlySubmarine(character, request.target, request.target_type, 5000, false, true, true, false, false)
			PrintOrdersStepInfo("DECONSTRUCT search target=" .. tostring(request.target) .. " type=" .. tostring(request.target_type) .. " count=" .. tostring(request.count) .. " found=" .. tostring(#found_items))
			local selected_for_request = 0
			for _, entry in ipairs(found_items) do
				local item = entry.item
				if item and not item.Removed and not seen[item.ID] and not EntityReservations.IsReserved(item, "getitem", character) then
					seen[item.ID] = true
					table.insert(items_to_deconstruct, { item = item, target = request.target, prefab_id = tostring(item.Prefab.Identifier.Value), prefab_name = tostring(item.Prefab.Name.Value) })
					EntityReservations.Reserve(item, "getitem", character, 60000)
					selected_for_request = selected_for_request + 1
					if selected_for_request >= request.count or #items_to_deconstruct >= 3 then break end
				end
			end
			if selected_for_request == 0 then
				table.insert(missing_targets, request.target)
			end
			if #items_to_deconstruct >= 3 then break end
		end

		if #items_to_deconstruct == 0 then
			PrintOrdersFailInfo("DECONSTRUCT selected 0 items; continuing remaining orders")
			DebugOrdersSpeak(character, "Could not find items for deconstruct command. Skipping.")
			AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
			return
		end

		for _, missing in ipairs(missing_targets) do
			PrintOrdersFailInfo("DECONSTRUCT found no item for target=" .. tostring(missing))
			DebugOrdersSpeak(character, "Could not find " .. missing .. " for deconstruct command. Skipping item.")
		end

		DismissOrders(character, true)

		local manager = character.AIController.ObjectiveManager
		local chatorder = GetOrCreateChatCommandsOrder(character, source)

		local function DismissChatCommandsOrderForDeconstruct(reason)
			if not character or not character.AIController or not character.CurrentOrders then return end
			local objectiveManager = character.AIController.ObjectiveManager
			if not objectiveManager then return end
			for order in character.CurrentOrders do
				if order.identifier == "chat_commands" then
					PrintOrdersStepInfo("DECONSTRUCT dismissing stale chat_commands objective before " .. tostring(reason or "next step"))
					objectiveManager.DismissSelf(order)
					RemovePreviousChatCommandIcon(character)
					break
				end
			end
		end

		local function IsInBotInventory(item)
			if not item or not character.Inventory then return false end
			for inventory_item in character.Inventory.AllItems do
				if inventory_item == item then return true end
			end
			return false
		end

		local function FindBotInventoryMatchForEntry(entry)
			if not entry or not character.Inventory then return nil end
			if entry.item and IsInBotInventory(entry.item) then return entry.item end
			local wanted_id = entry.prefab_id
			if not wanted_id and entry.item and entry.item.Prefab and entry.item.Prefab.Identifier then
				wanted_id = tostring(entry.item.Prefab.Identifier.Value)
			end
			if not wanted_id then return nil end
			for inventory_item in character.Inventory.AllItems do
				if inventory_item and inventory_item.Prefab and inventory_item.Prefab.Identifier and tostring(inventory_item.Prefab.Identifier.Value) == wanted_id then
					return inventory_item
				end
			end
			return nil
		end

		local function DistanceSquared(a, b)
			if not a or not b then return nil end
			local dx = (tonumber(a.X) or 0) - (tonumber(b.X) or 0)
			local dy = (tonumber(a.Y) or 0) - (tonumber(b.Y) or 0)
			return dx * dx + dy * dy
		end

		local function ReleaseAllReservations()
			for _, entry in ipairs(items_to_deconstruct) do
				if entry.item then EntityReservations.Release(entry.item, "getitem", character) end
			end
		end

		local function FindUsableDeconstructorCandidate()
			local best = nil
			local bestDistSq = nil

			for _, item in pairs(Item.ItemList) do
				if item and not item.Removed and not item.ParentInventory then
					local component = item.GetComponentString("Deconstructor")
					if component and component.InputContainer and item.HasAccess(character) then
						local inv = component.InputContainer.Inventory
						local fitsAll = inv ~= nil
						if fitsAll then
							for _, entry in ipairs(items_to_deconstruct) do
								local inv_item = FindBotInventoryMatchForEntry(entry) or entry.item
								local canPut = inv_item and not inv_item.Removed
								if canPut and inv.CanBePut then
									local ok, result = pcall(function() return inv:CanBePut(inv_item) end)
									canPut = ok and result
								end
								if not canPut then
									fitsAll = false
									break
								end
							end
						end

						if fitsAll then
							local dx = item.WorldPosition.X - character.WorldPosition.X
							local dy = item.WorldPosition.Y - character.WorldPosition.Y
							local distSq = dx * dx + dy * dy
							if not best or distSq < bestDistSq then
								best = { item = item, component = component, distSq = distSq }
								bestDistSq = distSq
							end
						end
					end
				end
			end

			return best
		end

		local function StartDeconstructBatch()
			local deconstructor = FindUsableDeconstructorCandidate()
			if not deconstructor then
				PrintOrdersFailInfo("DECONSTRUCT found no usable deconstructor/input slot for gathered items")
				DebugOrdersSpeak(character, "Could not find a usable deconstructor. Skipping deconstruct command.")
				ReleaseAllReservations()
				AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
				return
			end

			local OrderText = "Taking " .. tostring(#items_to_deconstruct) .. " item(s) to " .. string.lower(deconstructor.item.Prefab.Name.Value) .. " for deconstruction."
			DebugOrdersSpeak(character, OrderText)
			UpdateOrderTooltip(chatorder.identifier, character, OrderText)
			PrintOrdersStepInfo("DECONSTRUCT manual delivery to deconstructor: " .. OrdersEntityName(deconstructor.item) .. " at " .. OrdersVectorText(deconstructor.item.WorldPosition))

			-- The gather phase added one or more GoTo subobjectives to the current
			-- chat_commands order. Completed subobjectives can remain attached and prevent
			-- the next GoTo from taking over, so start the deconstructor-delivery leg on a
			-- fresh chat_commands objective.
			DismissChatCommandsOrderForDeconstruct("deconstructor delivery")
			chatorder = GetOrCreateChatCommandsOrder(character, source)
			UpdateOrderTooltip(chatorder.identifier, character, OrderText)

			local function PutItemsIntoDeconstructor()
				local moved = 0
				local inputInventory = deconstructor.component.InputContainer and deconstructor.component.InputContainer.Inventory
				if not inputInventory then
					PrintOrdersFailInfo("DECONSTRUCT selected deconstructor has no input inventory")
					ReleaseAllReservations()
					AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
					return
				end

				for index, entry in ipairs(items_to_deconstruct) do
					local item_to_deconstruct = FindBotInventoryMatchForEntry(entry) or entry.item
					if item_to_deconstruct and not item_to_deconstruct.Removed then
						PrintOrdersStepInfo("DECONSTRUCT putting item " .. tostring(index) .. "/" .. tostring(#items_to_deconstruct) .. " into deconstructor input: " .. OrdersEntityName(item_to_deconstruct))
						local ok, result = pcall(function()
							return inputInventory:TryPutItem(item_to_deconstruct, character)
						end)
						if ok and result then
							moved = moved + 1
							EntityReservations.Release(item_to_deconstruct, "getitem", character)
						else
							PrintOrdersFailInfo("DECONSTRUCT TryPutItem failed for " .. OrdersEntityName(item_to_deconstruct) .. ": ok=" .. tostring(ok) .. " result=" .. tostring(result))
						end
					else
						PrintOrdersFailInfo("DECONSTRUCT item " .. tostring(index) .. " missing before deconstructor input move")
					end
				end

				if moved > 0 then
					PrintOrdersStepInfo("DECONSTRUCT activating deconstructor after manual input move; moved=" .. tostring(moved))
					local ok, err = pcall(function()
						deconstructor.component:SetActive(true, character, true)
					end)
					if not ok then
						PrintOrdersFailInfo("DECONSTRUCT SetActive failed: " .. tostring(err))
					end
					DebugOrdersSpeak(character, "Started deconstructing " .. tostring(moved) .. " item(s).")
				else
					PrintOrdersFailInfo("DECONSTRUCT moved zero gathered items into deconstructor")
					DebugOrdersSpeak(character, "Could not put the gathered item(s) into the deconstructor.")
					ReleaseAllReservations()
				end

				AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
			end

			if character.CanInteractWith and character:CanInteractWith(deconstructor.item) then
				PrintOrdersStepInfo("DECONSTRUCT already close enough to deconstructor; direct input move")
				PutItemsIntoDeconstructor()
				return
			end

			local gotoDeconstructorObjective = AIObjectiveGoTo(deconstructor.item, character, manager)
			gotoDeconstructorObjective.BasePriority = 100
			gotoDeconstructorObjective.CloseEnoughMultiplier = Utils.RandomDecimal(1, 2, 1)
			PrintOrdersStepInfo("DECONSTRUCT queued goto deconstructor objective: " .. OrdersEntityName(deconstructor.item))
			gotoDeconstructorObjective.Completed.add(function ()
				PrintOrdersStepInfo("DECONSTRUCT reached deconstructor; moving gathered items into input")
				PutItemsIntoDeconstructor()
			end)
			gotoDeconstructorObjective.Abandoned.add(function ()
				PrintOrdersFailInfo("DECONSTRUCT goto deconstructor abandoned: " .. OrdersEntityName(deconstructor.item))
				DebugOrdersSpeak(character, "Couldn't reach the deconstructor. Skipping deconstruct command.")
				ReleaseAllReservations()
				AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
			end)

			chatorder.AddNewSubObjective(gotoDeconstructorObjective, true)
		end

		local function GatherItemsBeforeDeconstruct(index)
			if index > #items_to_deconstruct then
				PrintOrdersStepInfo("DECONSTRUCT gather complete; delivering " .. tostring(#items_to_deconstruct) .. " item(s) to deconstructor input")
				StartDeconstructBatch()
				return
			end

			local entry = items_to_deconstruct[index]
			local item_to_get = entry.item
			if not item_to_get or item_to_get.Removed then
				PrintOrdersFailInfo("DECONSTRUCT gather item " .. tostring(index) .. " is missing/removed; skipping")
				table.remove(items_to_deconstruct, index)
				GatherItemsBeforeDeconstruct(index)
				return
			end

			if IsInBotInventory(item_to_get) then
				PrintOrdersStepInfo("DECONSTRUCT gather item " .. tostring(index) .. "/" .. tostring(#items_to_deconstruct) .. " already in bot inventory: " .. OrdersEntityName(item_to_get))
				GatherItemsBeforeDeconstruct(index + 1)
				return
			end

			local OrderText = "Getting " .. string.lower(item_to_get.Prefab.Name.Value) .. " for deconstruction"
			if #items_to_deconstruct > 1 then
				OrderText = OrderText .. " (" .. tostring(index) .. "/" .. tostring(#items_to_deconstruct) .. ")"
			end
			OrderText = OrderText .. "."
			DebugOrdersSpeak(character, OrderText)
			UpdateOrderTooltip(chatorder.identifier, character, OrderText)
			PrintOrdersStepInfo("DECONSTRUCT gather goto item " .. tostring(index) .. "/" .. tostring(#items_to_deconstruct) .. ": " .. OrdersEntityName(item_to_get) .. " at " .. OrdersVectorText(item_to_get.WorldPosition))

			local function TryTakeSelectedItem(reason)
				PrintOrdersStepInfo("DECONSTRUCT taking item " .. tostring(index) .. " after " .. tostring(reason) .. ": " .. OrdersEntityName(item_to_get))
				local ok, err = pcall(function()
					character.AIController.TakeItem(item_to_get, character.Inventory, false, false, true, true, true)
				end)
				if not ok then
					PrintOrdersFailInfo("DECONSTRUCT TakeItem threw for " .. OrdersEntityName(item_to_get) .. ": " .. tostring(err))
				end
				local inventory_item = FindBotInventoryMatchForEntry(entry)
				if inventory_item then
					entry.item = inventory_item
					PrintOrdersStepInfo("DECONSTRUCT item " .. tostring(index) .. " is now in bot inventory as " .. OrdersEntityName(inventory_item))
					GatherItemsBeforeDeconstruct(index + 1)
				else
					PrintOrdersFailInfo("DECONSTRUCT could not move " .. OrdersEntityName(item_to_get) .. " into bot inventory; skipping")
					EntityReservations.Release(item_to_get, "getitem", character)
					table.remove(items_to_deconstruct, index)
					GatherItemsBeforeDeconstruct(index)
				end
			end

			-- If the bot is already next to the next selected item, avoid queueing another
			-- GoTo. The second item in a batch can be at the same spot as the first and
			-- AIObjectiveGoTo may never fire Completed again.
			local dist2 = DistanceSquared(character.WorldPosition, item_to_get.WorldPosition)
			if dist2 and dist2 <= (180 * 180) then
				PrintOrdersStepInfo("DECONSTRUCT item " .. tostring(index) .. " is already close; direct TakeItem without GoTo")
				TryTakeSelectedItem("close-range fast path")
				return
			end

			DismissChatCommandsOrderForDeconstruct("gather goto item " .. tostring(index))
			chatorder = GetOrCreateChatCommandsOrder(character, source)
			UpdateOrderTooltip(chatorder.identifier, character, OrderText)

			local gotoItemObjective = AIObjectiveGoTo(item_to_get, character, manager)
			gotoItemObjective.BasePriority = 100
			PrintOrdersStepInfo("DECONSTRUCT queued gather goto item " .. tostring(index) .. ": " .. OrdersEntityName(item_to_get))
			gotoItemObjective.Completed.add(function ()
				PrintOrdersStepInfo("DECONSTRUCT goto completed for item " .. tostring(index))
				TryTakeSelectedItem("goto completed")
			end)
			gotoItemObjective.Abandoned.add(function ()
				PrintOrdersFailInfo("DECONSTRUCT goto abandoned for item " .. tostring(index) .. ": " .. OrdersEntityName(item_to_get))
				DebugOrdersSpeak(character, "Couldn't get " .. entry.target .. " before deconstructing. Skipping item.")
				EntityReservations.Release(item_to_get, "getitem", character)
				table.remove(items_to_deconstruct, index)
				GatherItemsBeforeDeconstruct(index)
			end)

			chatorder.AddNewSubObjective(gotoItemObjective, true)
		end

		DebugOrdersSpeak(character, "Gathering " .. tostring(#items_to_deconstruct) .. " item(s) before deconstruction.")
		GatherItemsBeforeDeconstruct(1)
		return
	end

	local orderPrefab = OrderPrefab.Prefabs["deconstructitems"]
	local order = Order(orderPrefab, Identifier.Empty, nil, nil).WithManualPriority(CharacterInfo.HighestManualOrderPriority)
	SetOrder(order, character, source, first_order and not AI_NPC.Config.EnableChat)

	DebugOrdersSpeak(character, "Accepting deconstruct marked items order.")
	AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
end

local function RechargeBatteries(source, character, target, target_type, remaining_orders, first_order)
	local LOW_BATTERY_THRESHOLD = 80.0
	local FULL_BATTERY_THRESHOLD = 95.0
	local INTERACT_DISTANCE_SQ = 180 * 180

	local manager = character.AIController.ObjectiveManager
	local chatorder = GetOrCreateChatCommandsOrder(character, source)

	local function DistanceSquared(a, b)
		if not a or not b then return nil end
		local dx = a.X - b.X
		local dy = a.Y - b.Y
		return dx * dx + dy * dy
	end

	local function IsMobileBattery(item)
		if not item or item.Removed or not item.Prefab then return false end
		local id = string.lower(tostring(item.Prefab.Identifier.Value))
		return id == "batterycell" or id == "fulguriumbatterycell" or item.HasTag("mobilebattery")
	end

	local function BatteryChargePercent(item)
		if not item then return 0 end
		local ok, value = pcall(function()
			return item.ConditionPercentage
		end)
		if ok and value then return tonumber(value) or 0 end
		ok, value = pcall(function()
			return item.Condition
		end)
		return (ok and tonumber(value)) or 0
	end

	local function SafeInventoryContainer(inv)
		if not inv then return nil end
		local ok, container = pcall(function() return inv.Container end)
		if ok then return container end
		return nil
	end

	local function SafeParentInventory(item, fallbackInventory)
		if not item then return fallbackInventory end
		local ok, parentInventory = pcall(function() return item.ParentInventory end)
		if ok and parentInventory then return parentInventory end
		return fallbackInventory
	end

	local function SafeIsRemoved(obj)
		if not obj then return true end
		local ok, removed = pcall(function() return obj.Removed end)
		if ok and removed ~= nil then return removed end
		ok, removed = pcall(function() return obj.Item and obj.Item.Removed end)
		if ok and removed ~= nil then return removed end
		return false
	end

	local function InventoryOwnerName(inv)
		if not inv then return "unknown inventory" end
		if inv == character.Inventory then return "bot inventory" end
		local container = SafeInventoryContainer(inv)
		if container then return OrdersEntityName(container) end
		return "container"
	end

	local function DismissChatCommandsOrderForRecharge(reason)
		if not character or not character.AIController or not character.CurrentOrders then return end
		local objectiveManager = character.AIController.ObjectiveManager
		if not objectiveManager then return end
		for order in character.CurrentOrders do
			if order.identifier == "chat_commands" then
				PrintOrdersStepInfo("RECHARGE_BATTERIES dismissing stale chat_commands objective before " .. tostring(reason or "next step"))
				objectiveManager.DismissSelf(order)
				RemovePreviousChatCommandIcon(character)
				break
			end
		end
	end

	local depleted = {}
	local seenBatteries = {}

	local function ScanInventoryForLowBatteries(inv, ownerLabel, depth)
		if not inv or not inv.AllItems or depth > 5 then return end
		for item in inv.AllItems do
			if item and not item.Removed then
				if IsMobileBattery(item) then
					local itemKey = tostring(item.ID or item)
					if not seenBatteries[itemKey] then
						seenBatteries[itemKey] = true
						local charge = BatteryChargePercent(item)
						if charge < LOW_BATTERY_THRESHOLD then
							local parentInventory = SafeParentInventory(item, inv)
							table.insert(depleted, {
								item = item,
								prefabId = string.lower(tostring(item.Prefab.Identifier.Value)),
								originalInventory = parentInventory,
								originalContainer = SafeInventoryContainer(parentInventory),
								charge = charge
							})
							PrintOrdersStepInfo("RECHARGE_BATTERIES found low battery " .. OrdersEntityName(item) .. " charge=" .. string.format("%.1f", charge) .. " in " .. InventoryOwnerName(parentInventory) .. " (scan owner=" .. tostring(ownerLabel) .. ")")
						end
					end
				end

				local container = item.GetComponentString and item.GetComponentString("ItemContainer")
				local nestedInventory = container and container.Inventory
				if nestedInventory then
					PrintOrdersStepInfo("RECHARGE_BATTERIES scanning nested inventory in " .. OrdersEntityName(item))
					ScanInventoryForLowBatteries(nestedInventory, OrdersEntityName(item), depth + 1)
				end
			end
		end
	end

	if character.Inventory then
		ScanInventoryForLowBatteries(character.Inventory, "bot inventory", 0)
	end

	if #depleted == 0 then
		PrintOrdersStepInfo("RECHARGE_BATTERIES found no low batteries below " .. tostring(LOW_BATTERY_THRESHOLD) .. "%")
		DebugOrdersSpeak(character, "I don't have any low batteries to recharge.")
		AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
		return
	end

	local function FindFullBatteryInChargingDock()
		local best = nil
		local bestDistSq = nil
		for _, dockItem in pairs(Item.ItemList) do
			if dockItem and not dockItem.Removed and dockItem.Submarine and dockItem.HasTag("batterycellrecharger") then
				local container = dockItem.GetComponentString and dockItem.GetComponentString("ItemContainer")
				local inv = container and container.Inventory
				if inv and inv.AllItems then
					for candidate in inv.AllItems do
						if IsMobileBattery(candidate) then
							local charge = BatteryChargePercent(candidate)
							if charge >= FULL_BATTERY_THRESHOLD then
								local dx = dockItem.WorldPosition.X - character.WorldPosition.X
								local dy = dockItem.WorldPosition.Y - character.WorldPosition.Y
								local distSq = dx * dx + dy * dy
								if not best or distSq < bestDistSq then
									best = { dock = dockItem, inventory = inv, battery = candidate, charge = charge, distSq = distSq }
									bestDistSq = distSq
								end
							end
						end
					end
				end
			end
		end
		return best
	end

	local function TryPutItemIntoInventory(item, inv, label)
		if not item or item.Removed or not inv then return false end
		local ok, result = pcall(function()
			return inv:TryPutItem(item, character)
		end)
		PrintOrdersStepInfo("RECHARGE_BATTERIES TryPutItem " .. OrdersEntityName(item) .. " -> " .. tostring(label) .. " ok=" .. tostring(ok) .. " result=" .. tostring(result))
		return ok and result
	end

	local function InventoryFindIndex(inv, item)
		if not inv or not item then return -1 end
		local ok, result = pcall(function() return inv:FindIndex(item) end)
		if ok and result then return tonumber(result) or -1 end
		return -1
	end

	local function TrySwapIntoInventorySlot(incomingItem, destinationInventory, destinationIndex, label)
		if not incomingItem or incomingItem.Removed or not destinationInventory or not destinationIndex or destinationIndex < 0 then return false end
		local ok, result = pcall(function()
			-- This mirrors Barotrauma's drag/drop replacement path:
			-- targetInventory.TryPutItem(draggedItem, targetSlot, allowSwapping=true, allowCombine=false, user)
			return destinationInventory:TryPutItem(incomingItem, destinationIndex, true, false, character)
		end)
		PrintOrdersStepInfo("RECHARGE_BATTERIES TrySwapIntoSlot " .. OrdersEntityName(incomingItem) .. " -> " .. tostring(label) .. "[" .. tostring(destinationIndex) .. "] ok=" .. tostring(ok) .. " result=" .. tostring(result))
		return ok and result
	end

	local function SwapOne(index)
		if index > #depleted then
			DebugOrdersSpeak(character, "Finished swapping low batteries for charged ones.")
			AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
			return
		end

		local entry = depleted[index]
		local lowBattery = entry.item
		if not lowBattery or lowBattery.Removed or not IsMobileBattery(lowBattery) then
			PrintOrdersFailInfo("RECHARGE_BATTERIES low battery " .. tostring(index) .. " is missing/removed; skipping")
			SwapOne(index + 1)
			return
		end

		local charge = BatteryChargePercent(lowBattery)
		if charge >= LOW_BATTERY_THRESHOLD then
			PrintOrdersStepInfo("RECHARGE_BATTERIES battery " .. tostring(index) .. " no longer low; skipping: " .. OrdersEntityName(lowBattery) .. " charge=" .. string.format("%.1f", charge))
			SwapOne(index + 1)
			return
		end

		local full = FindFullBatteryInChargingDock()
		if not full then
			PrintOrdersFailInfo("RECHARGE_BATTERIES found no full battery in a charging dock for " .. OrdersEntityName(lowBattery))
			DebugOrdersSpeak(character, "I couldn't find a full battery in a charging dock.")
			AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
			return
		end

		local OrderText = "Swapping low battery " .. tostring(index) .. "/" .. tostring(#depleted) .. " at " .. string.lower(OrdersEntityName(full.dock)) .. "."
		DebugOrdersSpeak(character, OrderText)
		UpdateOrderTooltip(chatorder.identifier, character, OrderText)
		PrintOrdersStepInfo("RECHARGE_BATTERIES selected full battery " .. OrdersEntityName(full.battery) .. " charge=" .. string.format("%.1f", full.charge) .. " from " .. OrdersEntityName(full.dock))

		local function DoSwapAtDock()
			local destinationInventory = entry.originalInventory or character.Inventory
			if entry.originalContainer and SafeIsRemoved(entry.originalContainer) then
				destinationInventory = character.Inventory
			end
			local destinationLabel = InventoryOwnerName(destinationInventory)

			local chargedBattery = full.battery
			if not chargedBattery or chargedBattery.Removed then
				PrintOrdersFailInfo("RECHARGE_BATTERIES selected full battery disappeared before swap")
				SwapOne(index)
				return
			end

			local lowIndex = InventoryFindIndex(destinationInventory, lowBattery)
			if lowIndex >= 0 and TrySwapIntoInventorySlot(chargedBattery, destinationInventory, lowIndex, destinationLabel) then
				PrintOrdersStepInfo("RECHARGE_BATTERIES swapped via Barotrauma inventory slot swap path at " .. destinationLabel .. "[" .. tostring(lowIndex) .. "]")
			else
				PrintOrdersFailInfo("RECHARGE_BATTERIES slot-swap failed for destination " .. destinationLabel .. " index=" .. tostring(lowIndex) .. "; trying manual low-first fallback")

				-- Put the low battery into the charger first. This frees the original tool/suit/bot slot,
				-- avoiding failures when the bot inventory is full and cannot temporarily hold the full cell.
				if not TryPutItemIntoInventory(lowBattery, full.inventory, OrdersEntityName(full.dock)) then
					PrintOrdersFailInfo("RECHARGE_BATTERIES could not put low battery into charging dock")
					AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
					return
				end

				if not TryPutItemIntoInventory(chargedBattery, destinationInventory, destinationLabel) then
					PrintOrdersFailInfo("RECHARGE_BATTERIES could not insert full battery into destination " .. destinationLabel .. "; trying bot inventory fallback")
					if not TryPutItemIntoInventory(chargedBattery, character.Inventory, "bot inventory") then
						PrintOrdersFailInfo("RECHARGE_BATTERIES could not take/place full battery after moving low battery into charger")
						AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
						return
					end
					destinationInventory = character.Inventory
					destinationLabel = "bot inventory"
				end
			end

			PrintOrdersStepInfo("RECHARGE_BATTERIES swapped " .. OrdersEntityName(lowBattery) .. " into charger and placed/kept " .. OrdersEntityName(chargedBattery) .. " in " .. destinationLabel)
			SwapOne(index + 1)
		end

		local dist2 = DistanceSquared(character.WorldPosition, full.dock.WorldPosition)
		if dist2 and dist2 <= INTERACT_DISTANCE_SQ then
			PrintOrdersStepInfo("RECHARGE_BATTERIES already close enough to charging dock; swapping directly")
			DoSwapAtDock()
			return
		end

		DismissChatCommandsOrderForRecharge("charging dock goto")
		chatorder = GetOrCreateChatCommandsOrder(character, source)
		UpdateOrderTooltip(chatorder.identifier, character, OrderText)

		local gotoDockObjective = AIObjectiveGoTo(full.dock, character, manager)
		gotoDockObjective.BasePriority = 100
		PrintOrdersStepInfo("RECHARGE_BATTERIES queued goto charging dock: " .. OrdersEntityName(full.dock) .. " at " .. OrdersVectorText(full.dock.WorldPosition))
		gotoDockObjective.Completed.add(function ()
			PrintOrdersStepInfo("RECHARGE_BATTERIES reached charging dock; swapping battery " .. tostring(index) .. "/" .. tostring(#depleted))
			DoSwapAtDock()
		end)
		gotoDockObjective.Abandoned.add(function ()
			PrintOrdersFailInfo("RECHARGE_BATTERIES goto charging dock abandoned: " .. OrdersEntityName(full.dock))
			DebugOrdersSpeak(character, "Couldn't reach the charging dock.")
			AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
		end)
		chatorder.AddNewSubObjective(gotoDockObjective, true)
	end

	PrintOrdersStepInfo("RECHARGE_BATTERIES starting swap for " .. tostring(#depleted) .. " low battery/batteries")
	SwapOne(1)
end


local function ReplaceOxygenTanks(source, character, target, target_type, remaining_orders, first_order)
	local LOW_OXYGEN_THRESHOLD = 80.0
	local FULL_OXYGEN_THRESHOLD = 95.0
	local INTERACT_DISTANCE_SQ = 180 * 180

	local manager = character.AIController.ObjectiveManager
	local chatorder = GetOrCreateChatCommandsOrder(character, source)

	local function DistanceSquared(a, b)
		if not a or not b then return nil end
		local dx = a.X - b.X
		local dy = a.Y - b.Y
		return dx * dx + dy * dy
	end

	local function IsOxygenTank(item)
		if not item or item.Removed or not item.Prefab then return false end
		local id = string.lower(tostring(item.Prefab.Identifier.Value))
		return id == "oxygentank" or id == "oxygenitetank" or item.HasTag("refillableoxygensource")
	end

	local function OxygenPercent(item)
		if not item then return 0 end
		local ok, value = pcall(function()
			return item.ConditionPercentage
		end)
		if ok and value then return tonumber(value) or 0 end
		ok, value = pcall(function()
			return item.Condition
		end)
		return (ok and tonumber(value)) or 0
	end

	local function SafeInventoryContainer(inv)
		if not inv then return nil end
		local ok, container = pcall(function() return inv.Container end)
		if ok then return container end
		return nil
	end

	local function SafeParentInventory(item, fallbackInventory)
		if not item then return fallbackInventory end
		local ok, parentInventory = pcall(function() return item.ParentInventory end)
		if ok and parentInventory then return parentInventory end
		return fallbackInventory
	end

	local function SafeIsRemoved(obj)
		if not obj then return true end
		local ok, removed = pcall(function() return obj.Removed end)
		if ok and removed ~= nil then return removed end
		ok, removed = pcall(function() return obj.Item and obj.Item.Removed end)
		if ok and removed ~= nil then return removed end
		return false
	end

	local function InventoryOwnerName(inv)
		if not inv then return "unknown inventory" end
		if inv == character.Inventory then return "bot inventory" end
		local container = SafeInventoryContainer(inv)
		if container then return OrdersEntityName(container) end
		return "container"
	end

	local function DismissChatCommandsOrderForOxygen(reason)
		if not character or not character.AIController or not character.CurrentOrders then return end
		local objectiveManager = character.AIController.ObjectiveManager
		if not objectiveManager then return end
		for order in character.CurrentOrders do
			if order.identifier == "chat_commands" then
				PrintOrdersStepInfo("REPLACE_OXYGEN_TANKS dismissing stale chat_commands objective before " .. tostring(reason or "next step"))
				objectiveManager.DismissSelf(order)
				RemovePreviousChatCommandIcon(character)
				break
			end
		end
	end

	local depleted = {}
	local seen = {}
	local function ScanInventoryForLowOxygen(inv, ownerLabel, depth)
		if not inv or not inv.AllItems or depth > 6 then return end
		for item in inv.AllItems do
			if item and not item.Removed then
				if IsOxygenTank(item) and not seen[item] then
					seen[item] = true
					local pct = OxygenPercent(item)
					if pct < LOW_OXYGEN_THRESHOLD then
						local parentInventory = SafeParentInventory(item, inv)
						table.insert(depleted, {
							item = item,
							originalInventory = parentInventory,
							originalContainer = SafeInventoryContainer(parentInventory),
							originalOwnerLabel = ownerLabel,
							prefabId = string.lower(tostring(item.Prefab.Identifier.Value))
						})
						PrintOrdersStepInfo("REPLACE_OXYGEN_TANKS found low tank " .. OrdersEntityName(item) .. " oxygen=" .. string.format("%.1f", pct) .. " in " .. InventoryOwnerName(parentInventory) .. " (scan owner=" .. tostring(ownerLabel) .. ")")
					end
				end
				local container = item.GetComponentString and item.GetComponentString("ItemContainer")
				local nestedInventory = container and container.Inventory
				if nestedInventory then
					PrintOrdersStepInfo("REPLACE_OXYGEN_TANKS scanning nested inventory in " .. OrdersEntityName(item))
					ScanInventoryForLowOxygen(nestedInventory, OrdersEntityName(item), depth + 1)
				end
			end
		end
	end

	if character.Inventory then
		ScanInventoryForLowOxygen(character.Inventory, "bot inventory", 0)
	end

	if #depleted == 0 then
		PrintOrdersStepInfo("REPLACE_OXYGEN_TANKS found no low oxygen tanks below " .. tostring(LOW_OXYGEN_THRESHOLD) .. "%")
		DebugOrdersSpeak(character, "I don't have any low oxygen tanks to replace.")
		AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
		return
	end

	local function FindFullTankInOxygenShelf(preferredPrefabId)
		local best = nil
		local bestScore = nil
		for _, dockItem in pairs(Item.ItemList) do
			if dockItem and not dockItem.Removed and dockItem.Submarine and (dockItem.HasTag("oxygentankrefiller") or dockItem.HasTag("oxygentankcontainer")) then
				local container = dockItem.GetComponentString and dockItem.GetComponentString("ItemContainer")
				local inv = container and container.Inventory
				if inv and inv.AllItems then
					for candidate in inv.AllItems do
						if IsOxygenTank(candidate) then
							local pct = OxygenPercent(candidate)
							if pct >= FULL_OXYGEN_THRESHOLD then
								local dx = dockItem.WorldPosition.X - character.WorldPosition.X
								local dy = dockItem.WorldPosition.Y - character.WorldPosition.Y
								local distSq = dx * dx + dy * dy
								local candidateId = string.lower(tostring(candidate.Prefab.Identifier.Value))
								local score = distSq
								if preferredPrefabId and candidateId == preferredPrefabId then score = score - 100000000 end
								if not best or score < bestScore then
									best = { dock = dockItem, inventory = inv, tank = candidate, oxygen = pct, distSq = distSq }
									bestScore = score
								end
							end
						end
					end
				end
			end
		end
		return best
	end

	local function TryPutItemIntoInventory(item, inv, label)
		if not item or item.Removed or not inv then return false end
		local ok, result = pcall(function()
			return inv:TryPutItem(item, character)
		end)
		PrintOrdersStepInfo("REPLACE_OXYGEN_TANKS TryPutItem " .. OrdersEntityName(item) .. " -> " .. tostring(label) .. " ok=" .. tostring(ok) .. " result=" .. tostring(result))
		return ok and result
	end

	local function InventoryFindIndex(inv, item)
		if not inv or not item then return -1 end
		local ok, result = pcall(function() return inv:FindIndex(item) end)
		if ok and result then return tonumber(result) or -1 end
		return -1
	end

	local function TrySwapIntoInventorySlot(incomingItem, destinationInventory, destinationIndex, label)
		if not incomingItem or incomingItem.Removed or not destinationInventory or not destinationIndex or destinationIndex < 0 then return false end
		local ok, result = pcall(function()
			return destinationInventory:TryPutItem(incomingItem, destinationIndex, true, false, character)
		end)
		PrintOrdersStepInfo("REPLACE_OXYGEN_TANKS TrySwapIntoSlot " .. OrdersEntityName(incomingItem) .. " -> " .. tostring(label) .. "[" .. tostring(destinationIndex) .. "] ok=" .. tostring(ok) .. " result=" .. tostring(result))
		return ok and result
	end

	local function SwapOne(index)
		if index > #depleted then
			DebugOrdersSpeak(character, "Finished replacing low oxygen tanks.")
			AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
			return
		end

		local entry = depleted[index]
		local lowTank = entry.item
		if not lowTank or lowTank.Removed or not IsOxygenTank(lowTank) then
			PrintOrdersFailInfo("REPLACE_OXYGEN_TANKS low tank " .. tostring(index) .. " is missing/removed; skipping")
			SwapOne(index + 1)
			return
		end

		local oxygen = OxygenPercent(lowTank)
		if oxygen >= LOW_OXYGEN_THRESHOLD then
			PrintOrdersStepInfo("REPLACE_OXYGEN_TANKS tank " .. tostring(index) .. " no longer low; skipping: " .. OrdersEntityName(lowTank) .. " oxygen=" .. string.format("%.1f", oxygen))
			SwapOne(index + 1)
			return
		end

		local full = FindFullTankInOxygenShelf(entry.prefabId)
		if not full then
			PrintOrdersFailInfo("REPLACE_OXYGEN_TANKS found no full oxygen tank in an oxygen shelf/refiller for " .. OrdersEntityName(lowTank))
			DebugOrdersSpeak(character, "I couldn't find a full oxygen tank in a shelf.")
			AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
			return
		end

		local OrderText = "Replacing low oxygen tank " .. tostring(index) .. "/" .. tostring(#depleted) .. " at " .. string.lower(OrdersEntityName(full.dock)) .. "."
		DebugOrdersSpeak(character, OrderText)
		UpdateOrderTooltip(chatorder.identifier, character, OrderText)
		PrintOrdersStepInfo("REPLACE_OXYGEN_TANKS selected full tank " .. OrdersEntityName(full.tank) .. " oxygen=" .. string.format("%.1f", full.oxygen) .. " from " .. OrdersEntityName(full.dock))

		local function DoSwapAtDock()
			local destinationInventory = entry.originalInventory or character.Inventory
			if entry.originalContainer and SafeIsRemoved(entry.originalContainer) then
				destinationInventory = character.Inventory
			end
			local destinationLabel = InventoryOwnerName(destinationInventory)

			local fullTank = full.tank
			if not fullTank or fullTank.Removed then
				PrintOrdersFailInfo("REPLACE_OXYGEN_TANKS selected full tank disappeared before swap")
				SwapOne(index)
				return
			end

			local lowIndex = InventoryFindIndex(destinationInventory, lowTank)
			if lowIndex >= 0 and TrySwapIntoInventorySlot(fullTank, destinationInventory, lowIndex, destinationLabel) then
				PrintOrdersStepInfo("REPLACE_OXYGEN_TANKS swapped via Barotrauma inventory slot swap path at " .. destinationLabel .. "[" .. tostring(lowIndex) .. "]")
			else
				PrintOrdersFailInfo("REPLACE_OXYGEN_TANKS slot-swap failed for destination " .. destinationLabel .. " index=" .. tostring(lowIndex) .. "; trying manual low-first fallback")

				if not TryPutItemIntoInventory(lowTank, full.inventory, OrdersEntityName(full.dock)) then
					PrintOrdersFailInfo("REPLACE_OXYGEN_TANKS could not put low tank into oxygen shelf/refiller")
					AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
					return
				end

				if not TryPutItemIntoInventory(fullTank, destinationInventory, destinationLabel) then
					PrintOrdersFailInfo("REPLACE_OXYGEN_TANKS could not insert full tank into destination " .. destinationLabel .. "; trying bot inventory fallback")
					if not TryPutItemIntoInventory(fullTank, character.Inventory, "bot inventory") then
						PrintOrdersFailInfo("REPLACE_OXYGEN_TANKS could not take/place full tank after moving low tank into shelf")
						AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
						return
					end
					destinationInventory = character.Inventory
					destinationLabel = "bot inventory"
				end
			end

			PrintOrdersStepInfo("REPLACE_OXYGEN_TANKS swapped " .. OrdersEntityName(lowTank) .. " into shelf/refiller and placed/kept " .. OrdersEntityName(fullTank) .. " in " .. destinationLabel)
			SwapOne(index + 1)
		end

		local dist2 = DistanceSquared(character.WorldPosition, full.dock.WorldPosition)
		if dist2 and dist2 <= INTERACT_DISTANCE_SQ then
			PrintOrdersStepInfo("REPLACE_OXYGEN_TANKS already close enough to oxygen shelf/refiller; swapping directly")
			DoSwapAtDock()
			return
		end

		DismissChatCommandsOrderForOxygen("oxygen shelf goto")
		chatorder = GetOrCreateChatCommandsOrder(character, source)
		UpdateOrderTooltip(chatorder.identifier, character, OrderText)

		local gotoDockObjective = AIObjectiveGoTo(full.dock, character, manager)
		gotoDockObjective.BasePriority = 100
		PrintOrdersStepInfo("REPLACE_OXYGEN_TANKS queued goto oxygen shelf/refiller: " .. OrdersEntityName(full.dock) .. " at " .. OrdersVectorText(full.dock.WorldPosition))
		gotoDockObjective.Completed.add(function ()
			PrintOrdersStepInfo("REPLACE_OXYGEN_TANKS reached oxygen shelf/refiller; swapping tank " .. tostring(index) .. "/" .. tostring(#depleted))
			DoSwapAtDock()
		end)
		gotoDockObjective.Abandoned.add(function ()
			PrintOrdersFailInfo("REPLACE_OXYGEN_TANKS goto oxygen shelf/refiller abandoned: " .. OrdersEntityName(full.dock))
			DebugOrdersSpeak(character, "Couldn't reach the oxygen tank shelf.")
			AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
		end)
		chatorder.AddNewSubObjective(gotoDockObjective, true)
	end

	PrintOrdersStepInfo("REPLACE_OXYGEN_TANKS starting swap for " .. tostring(#depleted) .. " low oxygen tank(s)")
	SwapOne(1)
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


-- Sends the character to the nearest usable bed/bunk/hospital bed, makes them use it, and leaves them there waiting.
local function LieInBed(source, character, target, remaining_orders, first_order)
	local function DismissChatCommandsOrder()
		if not character or not character.AIController or not character.CurrentOrders then return end
		local manager = character.AIController.ObjectiveManager
		if not manager then return end
		for order in character.CurrentOrders do
			if order.identifier == "chat_commands" then
				-- Dismiss the active chat order, then remove its client-side previous-order icon.
				-- Source: previous icon right-click is GUI removal, not a second dismissal command.
				manager.DismissSelf(order)
				RemovePreviousChatCommandIcon(character)
				break
			end
		end
	end

	local function normalize(value)
		if not value then return "" end
		return string.lower(tostring(value))
	end

	local requested = normalize(target)
	if requested == "unknown" or requested == "bed" or requested == "beds" or requested == "any" then requested = "" end

	local function LooksLikeUsableBed(item)
		if not item or item.Removed or not item.Prefab or item.ParentInventory then return false end
		if not character.Submarine or not item.Submarine then return false end
		if character.Submarine ~= item.Submarine and not character.Submarine.IsConnectedTo(item.Submarine) then return false end

		local id = normalize(item.Prefab.Identifier and item.Prefab.Identifier.Value)
		local name = normalize((item.Prefab.Name and item.Prefab.Name.Value) or item.Name)
		local combined = id .. " " .. name

		-- Prison beds are deliberately skipped unless explicitly requested.
		if requested ~= "prison" and string.find(combined, "prison", 1, true) then return false end

		local isBed = string.find(combined, "bed", 1, true) or string.find(combined, "bunk", 1, true) or string.find(combined, "stretcher", 1, true) or string.find(combined, "cot", 1, true)
		if not isBed then return false end

		local controller = item.GetComponent(Components.Controller)
		if not controller or controller.User ~= nil then return false end

		local interactable = false
		pcall(function() interactable = item.IsInteractable(character) end)
		if not interactable then return false end

		return true, controller, combined
	end

	local function ApplyWaitOrderAfterBed()
		-- After interacting with the bed, the vanilla bot AI may immediately pick a new
		-- movement/idling objective and stand back up. Before issuing Wait, dismiss all
		-- active non-chat orders so repair/leak/weapon/reactor standing orders don't
		-- keep higher priority than the bed Wait. DismissOrders preserves chat_commands.
		local orderPrefab = OrderPrefab.Prefabs["wait"]
		if not orderPrefab then return false end

		DismissOrders(character, false)
		local waitOrder = Order(orderPrefab, Identifier.Empty, nil, nil).WithManualPriority(CharacterInfo.HighestManualOrderPriority)
		SetOrder(waitOrder, character, source, false)
		return true
	end

	local function FindBed()
		local bestBed = nil
		local bestScore = -999999999
		local scanned = 0

		for _, item in pairs(Item.ItemList) do
			local ok, controller, combined = LooksLikeUsableBed(item)
			if ok then
				scanned = scanned + 1
				local dx = item.WorldPosition.X - character.WorldPosition.X
				local dy = item.WorldPosition.Y - character.WorldPosition.Y
				local distSq = dx * dx + dy * dy
				local score = -(distSq / 10000.0)

				-- Honor requested bed type if present: bunk, hospital, military, etc.
				if requested ~= "" and string.find(combined, requested, 1, true) then score = score + 100000.0 end
				-- Prefer beds on the exact current sub over connected outpost/shuttle beds.
				if item.Submarine == character.Submarine then score = score + 10000.0 end
				-- Hospital beds are usually the safest/best rest target.
				if string.find(combined, "hospital", 1, true) then score = score + 1000.0 end
				-- Prefer simple ship bunks over decorative multi-bunk scenery if otherwise tied.
				if combined == "bunk bunk" or string.find(combined, "identifier: bunk", 1, true) then score = score + 100.0 end

				if score > bestScore then
					bestScore = score
					bestBed = item
				end
			end
		end

		PrintOrdersDebugInfo("LIE_IN_BED scanned " .. tostring(scanned) .. " usable bed(s).")
		return bestBed
	end

	local bed = FindBed()
	if not bed then
		DebugOrdersSpeak(character, "Could not find a usable bed. Skipping.")
		AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
		return
	end

	PrintOrdersDebugInfo(bed)
	DismissOrders(character, true)

	local manager = character.AIController.ObjectiveManager
	local gotoObjective = AIObjectiveGoTo(bed, character, manager)
	gotoObjective.BasePriority = 100
	gotoObjective.CloseEnough = 80

	local OrderText = "Going to lie in a bed."
	if requested ~= "" then OrderText = "Going to lie in a " .. requested .. " bed." end
	DebugOrdersSpeak(character, OrderText)
	local chatorder = GetOrCreateChatCommandsOrder(character, source)
	UpdateOrderTooltip(chatorder.identifier, character, OrderText)

	gotoObjective.Completed.add(function ()
		if not bed or bed.Removed then
			DebugOrdersSpeak(character, "The bed is gone. Skipping.")
			AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
			return
		end

		local success = false
		pcall(function() success = bed.TryInteract(character, false, true, false) end)
		if not success then
			-- Some Controller beds do not report success consistently to Lua, so try the simpler interaction path too.
			pcall(function() success = bed.TryInteract(character, false, false, false) end)
		end

		if success then
			local waitApplied = ApplyWaitOrderAfterBed()
			UpdateOrderTooltip(chatorder.identifier, character, waitApplied and "Lying in bed with Wait order active." or "Lying in bed and waiting.")
			local wakeMessage = "Please don't forget to wake me up."
			local chatType = ChatMessageType.Default
			if character.Inventory.GetItemInLimbSlot(InvSlotType.Headset) then
				chatType = ChatMessageType.Radio
			end
			character.Speak(wakeMessage, chatType, 0, "ai_lieinbed", 0)
			PrintOrdersDebugInfo("LIE_IN_BED completed; dismissing chat_commands order after applying Wait.")
			DismissChatCommandsOrder()
			-- Leave only the vanilla Wait order active so the bot stays in bed without
			-- keeping the chat_commands order icon/objective around.
		else
			DebugOrdersSpeak(character, "Could not use the bed. Skipping.")
			DismissChatCommandsOrder()
			AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
		end
	end)

	gotoObjective.Abandoned.add(function ()
		DebugOrdersSpeak(character, "Could not reach a bed. Skipping.")
		AI_NPC.Orders.ProcessOrder(source, character, remaining_orders)
	end)

	-- Put the bed goto at the front of the chat-command task queue. If it is
	-- appended behind an existing WAIT/other subobjective, the bot can stall and
	-- never reach the bed interaction/wait state.
	chatorder.AddNewSubObjective(gotoObjective, true)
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
			-- TODO: Automatically dismiss?
			local manager = character.AIController.ObjectiveManager
			for order in character.CurrentOrders do
				if order.identifier == "chat_commands" then
					-- Dismiss the active chat order, then remove its client-side previous-order icon.
					-- Source: previous icon right-click is GUI removal, not a second dismissal command.
					manager.DismissSelf(order)
					RemovePreviousChatCommandIcon(character)
					break
				end
			end
		end
		return ""
	end

	local order = string.upper(remaining_orders[1].order)
	local target = remaining_orders[1].target and string.lower(remaining_orders[1].target) or nil
	local target_type = remaining_orders[1].target_type and string.lower(remaining_orders[1].target_type) or nil
	local count = remaining_orders[1].count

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
	elseif order == "ARREST" then
		Arrest(source, character, target, target_type, remaining_orders, first_order)
	elseif order == "RELEASE" then
		ReleaseCuffs(source, character, target, target_type, remaining_orders, first_order)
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
		DeconstructItem(source, character, target, target_type, remaining_orders, first_order, count)
	elseif order == "RECHARGE_BATTERIES" and not character.LockHands then
		RechargeBatteries(source, character, target, target_type, remaining_orders, first_order)
	elseif order == "REPLACE_OXYGEN_TANKS" and not character.LockHands then
		ReplaceOxygenTanks(source, character, target, target_type, remaining_orders, first_order)
	elseif order == "EXTINGUISH_FIRE" and not character.LockHands then
		ExtinguishFires(source, character, target, remaining_orders, first_order)
	elseif order == "WATER_PLANTS" and not character.LockHands then
		WaterPlants(source, character, target, remaining_orders, first_order)
	elseif order == "LIE_IN_BED" and not character.LockHands then
		LieInBed(source, character, target, remaining_orders, first_order)
	elseif order == "PLAY_MUSIC" and not character.LockHands then
		PlayMusic(source, character, target, remaining_orders, first_order)
	elseif order == "MAINTAIN_SUBMARINE_POSITION" and not character.LockHands then
		Steer(source, character, "maintainposition", remaining_orders, first_order)
	elseif order == "NAVIGATE_SUBMARINE_BACK" and not character.LockHands then
		Steer(source, character, "navigateback", remaining_orders, first_order)
	elseif order == "NAVIGATE_SUBMARINE_DESTINATION" and not character.LockHands then
		Steer(source, character, "navigatetodestination", remaining_orders, first_order)
	elseif order == "MOVE_SUBMARINE" and not character.LockHands then
		MoveSubmarine(source, character, target, target_type, remaining_orders, first_order)
	elseif order == "MOVE_SUBMARINE_TO_TARGET" and not character.LockHands then
		MoveSubmarineToTarget(source, character, target, target_type, remaining_orders, first_order)
	else
		AI_NPC.Orders.ProcessOrder(source, character, remaining_orders, first_order)
	--elseif order == "DOCK_SUBMARINE" and not character.LockHands then
	--	AutoDockWhenReady(source, character, target, target_type, remaining_orders, first_order)
	--elseif order == "EVADE_SUBMARINE_ENEMIES" and not character.LockHands then
	--	EvadeEnemiesOnSonar(source, character, target, target_type, remaining_orders, first_order)
	--elseif order == "REST" then
	--	Rest(source, character, target, remaining_orders, first_order)
	--elseif order == "IDENTIFY_NOISE" then
	--	IdentifyNoise(source, character, target, remaining_orders, first_order)
	--[[else
		if next(remaining_orders) then
			AI_NPC.Orders.ProcessOrder(source, character, remaining_orders, false)
		else
			local chatorder = GetChatCommandsOrder(character)
			if chatorder then
				UpdateOrderTooltip(chatorder.identifier, character, "Done.")
			end
			return ""
		end]]--
	end
	
	--return ", it contains an order that you will accept and then strive to achieve"
	return ", it contains a command that you will acknowledge and accept"
end

local function AssignOrder(source, character, msg, chatType, res, callback)
	local OrdersProvider = AI_NPC.AI_Providers.CreateForPurpose("orders")
	local message = OrdersProvider:ParseResponse(res)
	local OrderInfo = ""

	-- If the orders API returns a non-JSON network error (for example connection refused),
	-- ParseResponse returns nil. Do not crash on #message; report and abort this order parse.
	if not message or type(message) ~= "string" then
		DebugOrdersSpeak(character, "Could not parse order response; check the orders API endpoint/model.")
		PrintOrdersFailInfo("AssignOrder ParseResponse returned nil/non-string. Raw=" .. tostring(res))
		if callback then callback(false, "orders_parse_failed") end
		return ""
	end

	local function ExtractOrderRepeatCount(order, words)
		order = string.upper(order or "")
		if order ~= "GET" and order ~= "GIVE_ME" and order ~= "BRING_ME" and order ~= "DECONSTRUCT" then return 1, false end
		if not words or #words < 3 then return 1, false end

		for i = 2, #words do
			local word = string.lower(words[i] or "")
			if word == "all" then
				-- "all" means as many as the command safely supports, not infinite:
				-- GET/GIVE_ME/BRING_ME cap at 20; DECONSTRUCT caps at 3. The normal
				-- item finders stop early when no more matching items are available.
				local cap = (order == "DECONSTRUCT") and 3 or 20
				table.remove(words, i)
				return cap, true
			end

			local count = Utils.WordToNumber(words[i])
			if count and count > 1 then
				-- The orders model may emit compact counted lines such as:
				--   GET 5 oxygen
				--   GET oxygen 5
				--   GIVE_ME two fuel rods
				--   BRING_ME all morphine
				--   DECONSTRUCT all chitin
				-- Expand GET/GIVE_ME/BRING_ME into repeated orders, but cap at 20 so a
				-- bad parse cannot create an unbounded objective chain. DECONSTRUCT uses
				-- the returned count as a per-command queue limit capped at 3.
				local cap = (order == "DECONSTRUCT") and 3 or 20
				count = math.min(cap, math.floor(count))
				table.remove(words, i)
				return count, false
			end
		end

		return 1, false
	end
	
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
			local order = string.upper(words[1] or "")
			local repeatCount = ExtractOrderRepeatCount(order, words)
			local target = (words[2] and string.lower(words[2]) ~= "unknown") and string.lower(words[2]) or nil
			local target_type = (words[3] and string.lower(words[3]) ~= "unknown") and string.lower(words[3]) or nil

			-- Store the order and target in the orders table. Counted/all GET/GIVE_ME
			-- lines are expanded here; BRING_ME expands to GET(s) followed by GIVE_ME(s).
			-- Counted/all DECONSTRUCT stays as one command with a capped queue limit so
			-- one call can deconstruct up to 3 selected items.
			if order == "DECONSTRUCT" then
				table.insert(orders, {order = order, target = target, target_type = target_type, count = (repeatCount > 1 and repeatCount or nil)})
			elseif order == "BRING_ME" then
				for i = 1, repeatCount do
					table.insert(orders, {order = "GET", target = target, target_type = target_type})
				end
				for i = 1, repeatCount do
					table.insert(orders, {order = "GIVE_ME", target = target, target_type = target_type})
				end
			else
				for i = 1, repeatCount do
					table.insert(orders, {order = order, target = target, target_type = target_type})
				end
			end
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

	if not character.IsHuman or not character.IsBot or character.IsDead or character.IsUnconscious then callback("") return end

	-- If the bot was left on a vanilla Wait order (for example after LIE_IN_BED),
	-- clear it before asking the orders model to plan/activate the new chat command.
	DismissWaitOrderBeforeChatCommand(character)

	local prompt_header = ""
	if #AI_NPC.Config.OrderInstructions > 0 then
		prompt_header = AI_NPC.Config.OrderInstructions
	else
		local defaultConfig, defaultConfigDescription, defaultConfigType = dofile(AI_NPC.Path .. "/Lua/defaultconfig.lua")
		-- Default prompt.
		prompt_header = defaultConfig[OrderInstructions] or ""
	end
	
	local prompt = prompt_header .. "\"" .. msg .. "\""
	
	local OrdersProvider = AI_NPC.AI_Providers.CreateForPurpose("orders")
	local params = { text = prompt }
	local req, err = OrdersProvider:PrepareRequest(params)

	if not req then
		Utils.PrintErrorText(err or "Unable to prepare order request.")
		return false
	end

	File.Write(AI_NPC.Path .. "/Last_Prompt_Orders.txt", prompt)
	local savePath = AI_NPC.Path .. "/HTTP_Response_Orders.txt" -- Save HTTP response to a file for debugging purposes.
	Networking.HttpPost(req.endpoint, function(res) AssignOrder(source, character, msg, chatType, res, callback) end, req.body, req.content_type, req.headers, savePath)
end

local function AssignRoleOrder(source, roleId, msg, chatType, res, callback)
	local OrdersProvider = AI_NPC.AI_Providers.CreateForPurpose("orders")
	local message = OrdersProvider:ParseResponse(res)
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

		local crew, role_counts = Utils.GetCrewByRole(source, roleId)

		-- Loop through each crew member and assign the orders.
		for member in crew do
			if member.IsHuman and member.IsBot and not member.IsDead and not member.IsUnconscious then
				local crewmember_orders = Utils.DeepCopyTable(orders)
				-- Got rid of the wait because I wanted to be able to use the return value in the chat prompt.
				---- Process the first order. Wait a little bit so it's not instant.
				----local randomMilliseconds = math.random(1000, 3000)
				----Timer.Wait(function () AI_NPC.Orders.ProcessOrder(source, character, orders) end, randomMilliseconds)
				OrderInfo = AI_NPC.Orders.ProcessOrder(source, member, crewmember_orders, true)
			end
		end
	end
	
	callback(OrderInfo)
end

function AI_NPC.Orders.DetermineRoleOrder(source, roleId, msg, chatType, callback)
	if not AI_NPC.Config.EnableAPI or not AI_NPC.Config.EnableOrders then
		callback("") return
	end

	if #AI_NPC.Config.OrdersAPIEndpoint == 0 or not #AI_NPC.Config.OrdersModel == 0  then
		callback("") return
	end

	local crew, role_counts = Utils.GetCrewByRole(source, roleId)
	if (role_counts[string.lower(roleId)] or 0) <= 0 then
		callback("") return
	end

	-- Clear lingering Wait on each targeted bot before planning the role command.
	for member in crew do
		if member.IsHuman and member.IsBot and not member.IsDead and not member.IsUnconscious then
			DismissWaitOrderBeforeChatCommand(member)
		end
	end

	local prompt_header = ""
	if #AI_NPC.Config.OrderInstructions > 0 then
		prompt_header = AI_NPC.Config.OrderInstructions
	else
		local defaultConfig, defaultConfigDescription, defaultConfigType = dofile(AI_NPC.Path .. "/Lua/defaultconfig.lua")
		-- Default prompt.
		prompt_header = defaultConfig[OrderInstructions] or ""
	end
	
	local prompt = prompt_header .. "\"" .. msg .. "\""
	
	local ChatProvider = AI_NPC.AI_Providers.CreateForPurpose("orders")
	local params = { text = prompt }
	local req, err = ChatProvider:PrepareRequest(params)

	if not req then
		Utils.PrintErrorText(err or "Unable to prepare order request.")
		return false
	end

	File.Write(AI_NPC.Path .. "/Last_Prompt_Role_Orders.txt", prompt)
	local savePath = AI_NPC.Path .. "/HTTP_Response_Role_Orders.txt" -- Save HTTP response to a file for debugging purposes.
	Networking.HttpPost(req.endpoint, function(res) AssignRoleOrder(source, roleId, msg, chatType, res, callback) end, req.body, req.content_type, req.headers, savePath)
end