--[[
	Utils - Short utility functions.
--]]

AI_NPC.Utils = AI_NPC.Utils or {}

local EntityReservations = AI_NPC.EntityReservations

-- Lets this run if on the server-side, if it's multiplayer, doesn't let it run on the client, and if it's singleplayer, lets it run on the client.
--if CLIENT and Game.IsMultiplayer then return end

-- Register HumanPrefab so that NpcSetIdentifier can be accessed.
LuaUserData.RegisterType("Barotrauma.HumanPrefab")

local HumanAIController = LuaUserData.CreateStatic("Barotrauma.HumanAIController", false)

-- Used for NewMessage and printing colored messages to the console.
local DebugConsole = LuaUserData.CreateStatic('Barotrauma.DebugConsole')

-- Color the error string to make it more obvious on the console.
function AI_NPC.Utils.MakeErrorText(str)
	return "‖color:gui.red‖" .. str .. "‖end‖"
end

-- Color the error string to make it more obvious on the console.
function AI_NPC.Utils.PrintErrorText(str)
	if SERVER then
		print(AI_NPC.Utils.MakeErrorText(str))
	else
		DebugConsole.NewMessage(str, Color.Red)
	end
end

function AI_NPC.Utils.SendResponse(client, message, color)
	if SERVER and client then
		local clientMsg = ChatMessage.Create("", message, ChatMessageType.Console, nil, nil, nil, color)
        Game.SendDirectChatMessage(clientMsg, client)
	else
		DebugConsole.NewMessage(message, color)
	end
end

function AI_NPC.Utils.EscapeQuotes(str)
	return str:gsub("\"", "\\\"")
end

function AI_NPC.Utils.RemoveArticles(str)
    -- Pattern to match "a", "an", or "the" (case insensitive) followed by a space, at any position
    str = str:gsub("(%s)[Aa][Nn]?%s", "%1")  -- Matches " a " or " an " with trailing space
    str = str:gsub("(%s)[Tt][Hh][Ee]%s", "%1")  -- Matches " the " with trailing space
    return str
end

-- Removes double quotes which break HTTP Request.
function AI_NPC.Utils.RemoveQuotes(str)
	str = str:gsub("\"", "")
	str = str:gsub("[“”]", "")
	return str
end

function AI_NPC.Utils.CapitalizeFirstLetter(str)
  return str:gsub("^%l", string.upper)
end

function AI_NPC.Utils.TableHasValue(t, val)
    for _, v in ipairs(t) do
        if v == val then return true end
    end
    return false
end

-- Copies a table.
function AI_NPC.Utils.ShallowCopyTable(originalTable)
	local copiedTable = {}
	for key, value in pairs(originalTable) do
		copiedTable[key] = value
	end
	return copiedTable
end

function AI_NPC.Utils.DeepCopyTable(obj, seen)
  if type(obj) ~= "table" then
    return obj
  end

  -- handle shared references / cycles
  if seen and seen[obj] then
    return seen[obj]
  end

  local s = seen or {}
  local res = {}
  s[obj] = res

  for k, v in pairs(obj) do
    res[AI_NPC.Utils.DeepCopyTable(k, s)] = AI_NPC.Utils.DeepCopyTable(v, s)
  end

  -- copy metatable too
  return setmetatable(res, getmetatable(obj))
end

-- Returns true if the table contains the string.
function AI_NPC.Utils.FindStringInTable(tbl, str)
	for _, element in ipairs(tbl) do
		if (element == str) then
			return true
		end
	end
	return false
end

function AI_NPC.Utils.RandomDecimal(min, max, decimals)
    local factor = 10 ^ decimals
    return math.floor((min + math.random() * (max - min)) * factor + 0.5) / factor
end

function AI_NPC.Utils.HasFlag(variable, flagValue)
    if type(variable) ~= "number" or type(flagValue) ~= "number" then
        return false
    end
    return (variable % (flagValue * 2)) >= flagValue
end

function AI_NPC.Utils.TrimLeadingWhitespace(str)
	return str:match("^%s*(.-)$")
end

function AI_NPC.Utils.TrimSurroundingWhitespace(str)
  return string.match(str, "^%s*(.-)%s*$")
end

function AI_NPC.Utils.RemovePunctuation(str)
    return str:gsub("[%p%c]", "")
end

-- Count keys in a dictionary.
function AI_NPC.Utils.CountKeys(tbl)
    local count = 0
    for _ in pairs(tbl) do
        count = count + 1
    end
    return count
end

-- Function to print a table recursively.
function AI_NPC.Utils.PrintTable(tab, indent)
    indent = indent or 0
    for key, value in pairs(tab) do
        if type(value) == "table" then
            print(string.rep("  ", indent) .. key .. ":")
            AI_NPC.Utils.PrintTable(value, indent + 1)
        else
            print(string.rep("  ", indent) .. key .. ": " .. tostring(value))
        end
    end
end

function AI_NPC.Utils.Round(num, numDecimalPlaces)
    local mult = 10^(numDecimalPlaces or 0)
    return math.floor(num * mult + 0.5) / mult
end

-- More verbose console output in debug mode.
function AI_NPC.Utils.PrintDebugInfo(msg)
	if AI_NPC.Config.DebugMode then
		print(msg)
	end
end

-- Returns a character whose name contains targetname.
-- If canspeak is true, it only looks for characters who are able to speak.
function AI_NPC.Utils.FindValidCharacter(targetname, canspeak)
	for _, entity in pairs(Character.CharacterList) do
		local nameMatch = string.find(string.lower(entity.Name), targetname)
		-- Only look for human bots with a partial name match.
		if nameMatch and entity.IsHuman and entity.IsBot then
			-- Only look at characters that are alive and can speak, if canspeak is true.
			if not canspeak or (not entity.IsDead and not entity.IsUnconscious and entity.CanSpeak) then
				return entity
			end
		end
	end
	return nil
end

function AI_NPC.Utils.FindCrewBotToOrder(source, roleId)
	local best_character = nil
	local best_character_priority = 0

	for other in Character.GetFriendlyCrew(source) do
		local role = string.lower(other.JobIdentifier.Value)
		
		-- Find a matching human bot that's alive and can speak and can hear the message.
		if (roleId == "crew" or role == roleId)
			and other.IsHuman 
			and other.IsBot 
			and not other.IsDead 
			and not other.IsUnconscious 
			and other.CanHearCharacter(source) 
		then
			local sameRoom = other.IsInSameRoomAs(source)

			local idle = other.AIController and LuaUserData.IsTargetType(other.AIController, "Barotrauma.HumanAIController") 
						and LuaUserData.IsTargetType(other.AIController.ObjectiveManager.CurrentObjective, "Barotrauma.AIObjectiveIdle")

			local canSpeak = other.CanSpeak

			local current_priority = 1
			if sameRoom then current_priority = current_priority + 1 end
			-- Prioritize idle characters.
			if idle then current_priority = current_priority + 2 end
			-- Prioritize characters that aren't handcuffed.
			if not other.LockHands then current_priority = current_priority + 1 end
			if canSpeak then current_priority = current_priority + 1 end

			-- Update best character.
			if current_priority > best_character_priority then
				best_character = other
				best_character_priority = current_priority
			end
		end
	end

	return best_character
end

function AI_NPC.Utils.FindBestBotToSpeakTo(source, target)
	local best_character = nil
	local best_character_priority = 0

	target = string.lower(target)

	for _, entity in pairs(Character.CharacterList) do
		local nameMatch = string.find(string.lower(entity.Name), target)
		
		-- Find a matching human bot that's alive and can speak and can hear the message.
		if nameMatch 
			and entity.IsHuman 
			and entity.IsBot 
			and not entity.IsDead 
			and not entity.IsUnconscious 
			and entity.CanSpeak 
			and entity.CanHearCharacter(source) 
		then
			local current_priority = 0

			local sameRoom = entity.IsInSameRoomAs(source)
			local sameCrew = HumanAIController.IsFriendly(source, entity, true) -- Checks only same team.
			local friendly = HumanAIController.IsFriendly(source, entity, false)
			
			local firstName, lastName = string.match(string.lower(entity.Name), "(%S+)%s*(%S*)")
			if firstName == "" then firstName = nil end
			if lastName == "" then lastName = nil end

			-- Crewmembers with exact matching first or last name have top priority.
			if sameCrew and ((firstName and firstName == target) or (lastName and lastName == target)) then
				current_priority = 6
			-- Followed by friendly NPCs with exact matching first or last name.
			elseif friendly and ((firstName and firstName == target) or (lastName and lastName == target)) then
				current_priority = 5
			-- Followed by crewmembers in the same room.
			elseif sameCrew and sameRoom then
				current_priority = 4
			-- Followed by other crew members.
			elseif sameCrew then
				current_priority = 3
			-- Followed by friendly NPCs.
			elseif friendly then
				current_priority = 2
			-- And lastly, anyone with a matching name.
			else
				current_priority = 1
			end

			-- Update best character.
			if current_priority > best_character_priority then
				best_character = entity
				best_character_priority = current_priority
			end
		end
	end
	
	return best_character
end

-- Parses a player chat command like "!John hello" or "!John Doe hello" and
-- returns the addressed bot plus the remaining message text. This accepts the
-- full character name, the first word of the name, or the last word of the name.
function AI_NPC.Utils.FindAddressedBotMessage(source, message, usePrefix)
	if not message or #message == 0 then return nil, nil end

	local content = AI_NPC.Utils.TrimSurroundingWhitespace(message)
	if usePrefix then
		if #content <= 1 or content:sub(1, 1) ~= "!" then return nil, nil end
		content = content:sub(2)
	else
		-- In singleplayer without prefix, also tolerate a leading ! if the player types one.
		if content:sub(1, 1) == "!" then content = content:sub(2) end
	end

	content = AI_NPC.Utils.TrimSurroundingWhitespace(content)
	if #content == 0 then return nil, nil end

	local contentLower = string.lower(content)
	local best_character = nil
	local best_message = nil
	local best_priority = 0

	local function getRestIfAliasMatches(alias)
		if not alias or alias == "" then return nil end
		if contentLower:sub(1, #alias) ~= alias then return nil end

		-- Require a word boundary after the alias so "Ann" doesn't match "Anna".
		local nextChar = contentLower:sub(#alias + 1, #alias + 1)
		if nextChar ~= "" and not nextChar:match("[%s%p]") then return nil end

		local rest = content:sub(#alias + 1)
		-- Allow natural addressing punctuation: "!John, status" / "!John: status".
		rest = rest:gsub("^[%s%p]+", "")
		rest = AI_NPC.Utils.TrimSurroundingWhitespace(rest)
		if #rest == 0 then return nil end
		return rest
	end

	for _, entity in pairs(Character.CharacterList) do
		if entity.IsHuman
			and entity.IsBot
			and not entity.IsDead
			and not entity.IsUnconscious
			and entity.CanSpeak
			and entity.CanHearCharacter(source)
		then
			local sameRoom = entity.IsInSameRoomAs(source)
			local sameCrew = HumanAIController.IsFriendly(source, entity, true)
			local friendly = HumanAIController.IsFriendly(source, entity, false)

			local base_priority = 1
			if friendly then base_priority = 2 end
			if sameCrew then base_priority = 3 end
			if sameCrew and sameRoom then base_priority = 4 end

			local fullName = string.lower(entity.Name)
			local firstName, lastName = string.match(fullName, "(%S+)%s*(%S*)")
			if firstName == "" then firstName = nil end
			if lastName == "" then lastName = nil end

			local aliases = {
				{ name = fullName, priority = 20 },
				{ name = firstName, priority = 10 },
				{ name = lastName, priority = 10 }
			}

			for _, alias in ipairs(aliases) do
				local rest = getRestIfAliasMatches(alias.name)
				if rest then
					local current_priority = alias.priority + base_priority
					if current_priority > best_priority then
						best_character = entity
						best_message = rest
						best_priority = current_priority
					end
				end
			end
		end
	end

	return best_character, best_message
end

function AI_NPC.Utils.ExtractTextBetweenSecondQuotes(message)
    local quoteCount = 0
    local startPos, endPos
    for pos = 1, #message do
        if message:sub(pos, pos) == "\"" then
            quoteCount = quoteCount + 1
            if quoteCount == 3 then
                startPos = pos + 1
            elseif quoteCount == 4 then
                endPos = pos - 1
                break
            end
        end
    end

    if quoteCount == 4 then
        return message:sub(startPos, endPos)
    else
        return message
    end
end

-- TODO: See if there is a better way to do this.
function AI_NPC.Utils.GetCharacterFaction(character)
	local character_submarine = nil
	for submarine in Submarine.Loaded do
		if submarine.TeamID == character.TeamID then
			character_submarine = submarine
			break;
		end
	end
				
	local location = Game.GameSession.StartLocation
	if character_submarine and character_submarine.Info and character_submarine.Info.IsOutpost and location and location.Faction then
		return tostring(location.Faction.Prefab.Name.Value)
	else
		return ""
	end
end

function AI_NPC.Utils.GetCrewByRole(character, roleId)
	local crew = {}
	local role_counts = {}
	for other in Character.GetFriendlyCrew(character) do
		local role = string.lower(other.JobIdentifier.Value)
		if roleId == "crew" or role == roleId then
			table.insert(crew, other)
		end
		role_counts[roleId] = (role_counts[roleId] or 0) + 1
	end
	return crew, role_counts
end

-- Splits a block of text into more manageable size chunks. Attempts to split on periods, question marks, or exclamation points.
function AI_NPC.Utils.SplitBySentences(text, max_length)
    local chunks = {}
    local start = 1
    local text_length = #text

    while start <= text_length do
        if text_length - start + 1 <= max_length then
            -- If remaining text is less than or equal to max_length, take it whole.
            chunks[#chunks + 1] = text:sub(start, text_length)
            break
        end

        -- Define the initial search range.
        local end_pos = math.min(start + max_length - 1, text_length)
        
        -- Look for the last period within this range.
        local last_period = text:sub(start, end_pos):match(".*()[%.?!]")
        if last_period then
            last_period = start + last_period - 1 -- Adjust relative index to absolute.
        else
            -- If no period found, extend search to the next period beyond max_length.
            local extended_end = text:sub(end_pos + 1):match("()[%.?!]") 
            if extended_end then
                last_period = end_pos + extended_end -- Adjust index as it's from end_pos.
            else
                last_period = text_length -- Take the rest if no more periods or question marks found.
            end
        end

        -- Add the chunk to the list.
        chunks[#chunks + 1] = text:sub(start, last_period)
        start = last_period + 2 -- Skip the period and any space after it.
    end

    return chunks
end

function AI_NPC.Utils.GetRole(character)
	local role = ""
	local use_skill = false

	if character.HumanPrefab and character.HumanPrefab.NpcSetIdentifier then
		local identifier = character.HumanPrefab.NpcSetIdentifier

		if identifier == "outpostnpcs1" then
			-- Wanted to use character.Info.HumanPrefabIds to determine what kind of outpost NPC,
			-- but that is not possible in Lua so I have to go by their clothing...
			local clothing = character.Inventory.GetItemInLimbSlot(InvSlotType.InnerClothes)
			local helmet = character.Inventory.GetItemInLimbSlot(InvSlotType.Head)
			
			local commoner_attire = { "commonerclothes1", "commonerclothes2", "commonerclothes3", "commonerclothes4", "commonerclothes5" }
			local miner_attire = { "minerclothes" }
			local clown_attire = { "clowncostume" }
			local clown_mask = { "clownmask" }
			local researcher_attire = { "researcherclothes" }
			local husk_attire = { "cultistrobes", "zealotrobes" }

			if clothing then
				if clothing.HasIdentifierOrTags(commoner_attire) then
					role = "civilian"
				elseif clothing.HasIdentifierOrTags(miner_attire) then
					role = "miner"
				elseif clothing.HasIdentifierOrTags(clown_attire) or (helmet and helmet.HasIdentifierOrTags(clown_mask)) then
					role = "clown"
				elseif clothing.HasIdentifierOrTags(researcher_attire) then
					role = "researcher"
				elseif clothing.HasIdentifierOrTags(husk_attire) then
					role = "husk cultist"
				end
			end
		end
	end

	-- If it's a bandit or hostage.
	if role == "" and character.HumanPrefab then
		if character.HumanPrefab.Identifier == "bandit" then
			role = "bandit"
		elseif character.HumanPrefab.Identifier == "hostage" then
			role = "hostage"
		end
	end

	-- If it has a hidden job.
	if role == "" and character.Info and character.Info.Job then
		if character.Info.Job.Prefab.HiddenJob then
			local job = tostring(character.Info.Job.Prefab.Identifier.Value)
			if job == "outpostsecurityofficer" then
				role = "security officer"
			elseif job == "vipsecurityofficer" then
				role = "security officer"
				--role = "vip's bodyguard"
			end
		end
	end
	
	-- Fallback to regular job assignment.
	if role == "" then 
		role = string.lower(character.JobIdentifier.Value)
		use_skill = true

		-- Change these to be more AI friendly.
		if role == "engineer" then
			role = "electrician"
		elseif role == "securityofficer" then
			role = "security officer"
		elseif role == "medicaldoctor" then
			role = "doctor"
		end
	end

	return role, use_skill
end

-- Used to locate an item that can be picked up by name or tag.
-- TODO: Change target to a list strings?
-- TODO: Add parameter for list of tags to exclude?
function AI_NPC.Utils.FindItemOnAnyFriendlySubmarine(character, target, target_type, range, allowIllegitimate, includeAmmo, useInventory, exact_match_only, illegitimate_only)

	local function IsAmmoMatch(item, target, target_type)
		if not item.HasTag("handheldammo") then return true end
		if not target or not target_type then return false end

		local name = string.lower(item.Prefab.Name.Value)
		local id = string.lower(item.Prefab.Identifier.Value)

		local name_match = string.find(name, target) and string.find(name, target_type)
		local id_match = string.find(id, target) and string.find(id, target_type)

		return name_match or id_match
	end

	local found_items = {}
	
	if not character or not character.Submarine or not target or target == "unknown" then
        return found_items
    end
	
	local MapEntityCategory = LuaUserData.CreateEnumTable("Barotrauma.MapEntityCategory")

	local exact_match = nil
	
	-- Iterate over all items.
	for _, item in ipairs(Item.ItemList) do
		local distance = nil
		local matchScore = 0
		local name = string.lower(item.Prefab.Name.Value)
		local id = string.lower(item.Prefab.Identifier.Value)

		-- Skip items that can't be picked up or are attached to the submarine.
		local pickable = item.GetComponent(Components.Pickable)
		local projectile = item.GetComponent(Components.Projectile)
		local holdable = item.GetComponent(Components.Holdable) -- This excludes body armor.
		local wire = item.GetComponent(Components.Wire)
		
		if not pickable or pickable.IsAttached then goto continue end
		if holdable and holdable.IsAttached then goto continue end
		-- Exclude attached wires.
		if wire and #wire.Connections > 0 then goto continue end

		-- Exclude doors.
		if pickable.GetType() == Components.Door then goto continue end

		-- Temporary exclude wire.
		--if string.find(string.lower(item.Name), "wire") then goto continue end

		--Exclude reserved.
		if EntityReservations.IsReserved(item, "getitem", character) then goto continue end

		-- Skip if ammo is excluded and the item is ammo.
		-- This looks for bullets in gun magazines like assaultrifleround.
		if projectile and
			item.ParentInventory and
			LuaUserData.IsTargetType(item.ParentInventory, "Barotrauma.ItemInventory") and
			item.ParentInventory.Container and
			item.ParentInventory.Container.DrawInventory == false then
			goto continue 
		end
		if not includeAmmo and not IsAmmoMatch(item, target, target_type) then goto continue end

		-- Prepare name/tag match scoring.
		if string.find(name, target) or string.find(id, target) or item.HasTag(target) then matchScore = matchScore + 1 end
		if target_type and (string.find(name, target_type) or string.find(id, target_type) or item.HasTag(target_type)) then matchScore = matchScore + 1 end

		-- Penalize ammo items slightly unless explicitly allowed
		if item.HasTag("handheldammo") then
			matchScore = matchScore - 0.5
		end

		-- Apply matching filters.
		if matchScore <= 0 and not exact_match_only then
			goto continue
		end

		if exact_match_only and id ~= target then
			goto continue
		end

		-- If the requested item exactly matches a display name or prefab identifier,
		-- keep only that exact prefab. This prevents substring matches such as
		-- "Titanium-Aluminum Alloy" winning over plain "Titanium" because of price.
		if name == target or id == target then
			exact_match = item.Prefab.Identifier.Value
		end

		if useInventory then
			-- If there's a match in their own inventory, use that one.
			if item.GetRootInventoryOwner() == character then
				table.insert(found_items, {item = item, distance = 1.0, matchScore = matchScore})
				goto continue
			end
		else
			-- Skip items in own inventory.
			if item.GetRootInventoryOwner() == character then
				goto continue
			end
		end

		-- Skip items the character cannot access.
		if not item.HasAccess(character) then goto continue end

		-- Skip if item is in someone else's inventory.
		if character.IsItemTakenBySomeoneElse(item) then goto continue end

		-- Check for illegitimacy if required.
		if item.Illegitimate and not allowIllegitimate then goto continue end

		-- Skip legitimate items if illegitimate_only is set.
		if not item.Illegitimate and illegitimate_only then goto continue end
		-- Only steal expensive items.
		if illegitimate_only and item.Prefab.DefaultPrice and item.Prefab.DefaultPrice.Price < 125 then goto continue end

		-- Check if the item is on a friendly submarine.
		if not item.Submarine then goto continue end

		-- Skip stolen items already on the submarine.
		if item.Illegitimate and item.Submarine.TeamID == character.TeamID then goto continue end

		if not character.IsOnFriendlyTeam(item.Submarine.TeamID) then goto continue end
		
		distance = AIObjective.GetDistanceFactor(character.WorldPosition, item.WorldPosition, 0.0, 5.0, range, 1.0)

		-- Ignore items outside the range.
		if distance <= 0.0 then goto continue end

		table.insert(found_items, {item = item, distance = distance, matchScore = matchScore})

		::continue::
	end
	
	-- Print all the found items in debug mode. Remove any non-exact matches if an exact match was found.
	for i = #found_items, 1, -1 do
		if exact_match and found_items[i].item.Prefab.Identifier.Value ~= exact_match then
			table.remove(found_items, i)
		--else
		--	PrintOrdersDebugInfo(found_items[i].item.ToString() .. ", " .. tostring(found_items[i].distance))
		end
	end

	-- Sort the items by matchScore, then quality (if weapon/tool), then price (if equipment), then distance.
	table.sort(found_items, function(a, b)
		local ai, bi = a.item, b.item

		if a.matchScore ~= b.matchScore then
			return a.matchScore > b.matchScore
		end

		local aiIsWepTool = ai.HasTag("weapon") or ai.HasTag("tool")
		local biIsWepTool = bi.HasTag("weapon") or bi.HasTag("tool")

		--local aiIsEquip = AI_NPC.Utils.HasFlag(ai.Prefab.Category, MapEntityCategory.Equipment)
		--local biIsEquip = AI_NPC.Utils.HasFlag(bi.Prefab.Category, MapEntityCategory.Equipment)

		local aiIsEquip = bit32.band(ai.Prefab.Category, MapEntityCategory.Equipment) ~= 0
		local biIsEquip = bit32.band(bi.Prefab.Category, MapEntityCategory.Equipment) ~= 0

		-- If both are weapons/tools: sort by quality.
		if aiIsWepTool and biIsWepTool and ai.Quality ~= bi.Quality then
			return ai.Quality > bi.Quality
		end

		-- If both are equipment: sort by price.
		if aiIsEquip and biIsEquip 
		and ai.Prefab.DefaultPrice and bi.Prefab.DefaultPrice 
		and ai.Prefab.DefaultPrice.Price ~= bi.Prefab.DefaultPrice.Price then
			return ai.Prefab.DefaultPrice.Price > bi.Prefab.DefaultPrice.Price
		end

		-- Fallback: sort by distance.
		return a.distance > b.distance
	end)


	-- Sort the items so that the closest one is on top.
	--[[table.sort(found_items, function(a, b)
		return a.distance > b.distance
	end)]]--

	return found_items
end

function AI_NPC.Utils.WordToNumber(input)
    local map = {
        one = 1,
        two = 2,
        three = 3,
        four = 4,
        five = 5,
        six = 6,
        seven = 7,
        eight = 8,
        nine = 9,
        ten = 10,
        eleven = 11,
        twelve = 12,
        thirteen = 13,
        fourteen = 14,
        fifteen = 15,
        sixteen = 16,
        seventeen = 17,
        eighteen = 18,
        nineteen = 19,
        twenty = 20
    }

    -- Normalize input: convert to string, lowercase, trim spaces.
    local str = tostring(input):lower():gsub("^%s*(.-)%s*$", "%1")

    -- Check if it's already a number.
    local num = tonumber(str)
    if num and num >= 1 and num <= 20 then
        return math.floor(num)
    end

    -- Otherwise try lookup.
    return map[str]
end

function AI_NPC.Utils.JsonStr(x)
    if x == nil then return "" end

    local t = type(x)
    if t == "string" then return x end
    if t == "number" or t == "boolean" then return tostring(x) end

    local function scrub(s)
        s = tostring(s or "")
        if s:match("^userdata") then return "" end
        if #s >= 2 and s:sub(1,1) == '"' and s:sub(-1) == '"' then
            s = s:sub(2, -2)
        end
        return s
    end

    if t == "userdata" then
        -- Try .ToString()
        local ok, s = pcall(function() return x:ToString() end)
        if ok and s ~= nil then
            s = scrub(s)
            if s ~= "" then return s end
        end

        -- Try .Value (and recurse, because Value can also be userdata)
        local ok2, v = pcall(function() return x.Value end)
        if ok2 and v ~= nil then
            local s2 = AI_NPC.Utils.JsonStr(v)
            if s2 ~= "" then return s2 end
        end

        -- Some JSON libs expose .String or .Text (optional)
        local ok3, v3 = pcall(function() return x.String end)
        if ok3 and v3 ~= nil then
            local s3 = scrub(v3)
            if s3 ~= "" then return s3 end
        end

        return ""
    end

    return tostring(x)
end
