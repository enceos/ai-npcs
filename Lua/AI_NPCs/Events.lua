--[[
	Events - Unprompted actions.
--]]

-- Lets this run if on the server-side, if it's multiplayer, doesn't let it run on the client, and if it's singleplayer, lets it run on the client.
if CLIENT and Game.IsMultiplayer then return end

local Globals = AI_NPC.Globals
local Reactions = AI_NPC.Reactions

local function getAimAngle(pos, entity)
    local direction = Vector2.Normalize(pos - entity.WorldPosition)
    local facing = Vector2(math.cos(entity.body.TransformedRotation), math.sin(entity.body.TransformedRotation))
    local angleRad = math.acos(Vector2.Dot(facing, direction))
    return math.deg(angleRad)
end

local Direction = LuaUserData.CreateEnumTable("Barotrauma.Direction")
local checkAimTimer = 0

Hook.Add("think", "CheckAimedCharacters", function()
    -- TODO: Remove or add hook whenever setting is toggled?
    if not AI_NPC.Config.EnableChat or not AI_NPC.Config.EnableReactions then return end

    if checkAimTimer > Timer.GetTime() then return end

    for _, character in pairs(Character.CharacterList) do
        -- Loop through each living player character that's aiming something...
        if character.IsPlayer and not character.IsDead and character.AnimController.IsAiming then
            -- Saving this outside the loop for performance reasons.
            local limbBodies = character.AnimController.LimbBodies

            -- Loop through each item in their hands...
            for item in character.HeldItems do
                -- If it's a ranged weapon...
                if item.GetComponent(Components.RangedWeapon) and not item.GetComponent(Components.RepairTool) then
                    local weapon = item
                    
                    -- Static values that won't change, getting them before the loop.
                    local weaponPos = weapon.WorldPosition
                    local simFrom = weapon.SimPosition

                    -- Save information about the closest target that fits the criteria.
                    local closestTarget = nil
                    local closestDist = math.huge

                    for _, otherChar in pairs(Character.CharacterList) do
                        -- Loop through all of the full health living human bots that are friendly with the current player...
                        if otherChar ~= character and otherChar.IsBot and not otherChar.IsDead and otherChar.IsHuman and (otherChar.HealthPercentage == 100) and otherChar.IsOnFriendlyTeam(character) then

                            local facingDir = otherChar.AnimController.TargetDir
                            local dirToShooter = character.WorldPosition.X - otherChar.WorldPosition.X
                            -- If the bot is facing the shooter (and can see the weapon)...
                            if (facingDir == Direction.Right and dirToShooter > 0) or
                                (facingDir == Direction.Left and dirToShooter < 0) then

                                local angle = getAimAngle(otherChar.WorldPosition, weapon)
                                -- If they are within the 35 degree aiming cone of the weapon...
                                if angle < 35 then
                                    --print(string.format("Aiming at %s, angle: %.2f", otherChar.Name, angle))
                                    local toTarget = otherChar.WorldPosition - weaponPos
                                    local dist = toTarget.Length()
                                    local simTo = Submarine.GetRelativeSimPosition(weapon, otherChar)

                                    -- Cast a ray from the weapon and see if it hits this bot or something else.
                                    local hitBody = Submarine.PickBody(simFrom, simTo, limbBodies, bit32.bor(Physics.CollisionCharacter, Physics.CollisionWall))

                                    if hitBody and hitBody.UserData then
                                        local hitChar = nil
                                        if LuaUserData.IsTargetType(hitBody.UserData, "Barotrauma.Limb") then
                                            hitChar = hitBody.UserData.character
                                        elseif LuaUserData.IsTargetType(hitBody.UserData, "Barotrauma.Character") then
                                            hitChar = hitBody.UserData
                                        end

                                        -- If the ray hit this bot and this bot is the closest bot so far... save its information.
                                        if hitChar and hitChar.ID == otherChar.ID and dist < closestDist then
                                            closestTarget = hitChar
                                            closestDist = dist
                                        end
                                    end
                                end
                            end
                        end
                    end

                    -- Make the closest living friendly bot that is facing the player and within their weapon's aiming cone say something about it.
                    if closestTarget then
                        Reactions.DetermineEventReaction(character, closestTarget, character.Name .. " is aiming a " .. string.lower(item.Prefab.Name.Value) .. " at you.", Identifier("aimingat_" .. tostring(closestTarget.ID)), 45.0)
                        --print(string.format("%s is aiming at %s (not blocked)", character.Name, closestTarget.Name))
                        --Globals.NPCSpeak(closestTarget, ChatMessageType.Default, "Stop threatening me!", Identifier("aimingat_" .. tostring(character.ID)), 45.0, character.Name .. " is aiming a " .. string.lower(item.Prefab.Name.Value) .. " at you.", true)
                        break
                    end
                end
            end
        end
    end

    checkAimTimer = Timer.GetTime() + 3
end)