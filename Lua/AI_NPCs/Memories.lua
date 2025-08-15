--[[
	Memories - System for storing and retrieving memories using embeddings from an API.
--]]

-- Lets this run if on the server-side, if it's multiplayer, doesn't let it run on the client, and if it's singleplayer, lets it run on the client.
if CLIENT and Game.IsMultiplayer then return end

local Utils = AI_NPC.Utils
local SaveData = AI_NPC.SaveData

-- More verbose console output for orders debug mode.
local function PrintMemoryDebugInfo(msg)
	if AI_NPC.Config.DebugMemories then
		print("[Memory] " .. msg)
	end
end

-- Helper to get full memory path for a character.
local function GetMemoryFile(character)
    local character_directory = string.format("%s/%s - %s", SaveData.CurrentSaveDirectory, tostring(character.Info.GetIdentifierUsingOriginalName()), character.Info.OriginalName)
    return character_directory .. "/memories.json"
end

local function GetMemoryAuthHeader()
	if AI_NPC.Config.MemoryAPIKey then
		return { ["Authorization"] = "Bearer " .. AI_NPC.Config.MemoryAPIKey }
	else
		return nil
	end
end

-- Compute cosine similarity between two vectors.
local function CosineSimilarity(v1, v2)
    local dot, norm1, norm2 = 0, 0, 0
    for i = 1, #v1 do
        dot = dot + v1[i] * v2[i]
        norm1 = norm1 + v1[i]^2
        norm2 = norm2 + v2[i]^2
    end
    return dot / (math.sqrt(norm1) * math.sqrt(norm2))
end

local function GetEmbeddingFromAPIResponse(endpoint, str)
    local success, data = pcall(json.parse, str)
    if not success then
        print(AI_NPC.Utils.MakeErrorText("Error parsing embedding JSON: " .. tostring(data)))
        print(AI_NPC.Utils.MakeErrorText("Raw response: " .. tostring(str)))
        return nil
    end

    if data["error"] then
        print(AI_NPC.Utils.MakeErrorText("Error from embedding API: " .. data["error"]["message"]))
        if data["error"]["code"] == "insufficient_quota" then
            print(AI_NPC.Utils.MakeErrorText("You are out of credits on your API or proxy account."))
        end
        return nil
    end

    if not data["data"] or not data["data"][1] or not data["data"][1]["embedding"] then
        print(AI_NPC.Utils.MakeErrorText("Embedding missing in API response. Full response:\n" .. tostring(str)))
        return nil
    end
    
	if data["usage"] and data["usage"]["prompt_tokens"] then
		local prompt_tokens = data["usage"]["prompt_tokens"]
        AI_NPC.Globals.tokens_used_this_session[endpoint] = (AI_NPC.Globals.tokens_used_this_session[endpoint] or 0) + prompt_tokens

		-- Print token usage information to console.
		print("Prompt Tokens: " .. prompt_tokens)
		print("Total for " .. endpoint .. ": " .. tostring(AI_NPC.Globals.tokens_used_this_session[endpoint]))
	end

    return data["data"][1]["embedding"]
end

local function GetEmbeddingAsync(text, callback)
    local jsonBody = json.serialize({ input = text, model = AI_NPC.Config.MemoryEmbeddingModel, dimensions = tonumber(AI_NPC.Config.MemoryVectorDimensions) })

    local savePath = AI_NPC.Path .. "/HTTP_Memory_Embedding.txt" -- Save HTTP response to a file for debugging purposes.
    Networking.HttpPost(AI_NPC.Config.MemoryAPIEndpoint, function(res)
        local embeddings = GetEmbeddingFromAPIResponse(AI_NPC.Config.MemoryAPIEndpoint, res)
        if embeddings then
            callback(embeddings)
        else
            callback(nil)
        end
    end, jsonBody, "application/json", GetMemoryAuthHeader(), savePath)
end

-- Gets an embedding for a given text, writes it into a single character's memory file.
function AI_NPC.Memories.AddMemoryAsync(character, text, importance, type)
    if not AI_NPC.Config.EnableAPI or not AI_NPC.Config.EnableNPCMemories then return end

    GetEmbeddingAsync(text, function(vector)
        if not vector then
            PrintMemoryDebugInfo("Failed to get embedding for memory: " .. text)
        end

        local memory = {
            text = text,
            vector = vector,
            importance = importance or "M",
            type = type or "E",
            level = Game.GameSession and Game.GameSession.Campaign and Game.GameSession.Campaign.TotalPassedLevels or 0
        }

        local path = GetMemoryFile(character)
        local list = File.Exists(path) and json.parse(File.Read(path)) or {}
        table.insert(list, memory)
        File.Write(path, json.serialize(list))
        PrintMemoryDebugInfo("Memory added for " .. character.Name .. ": " .. text)
    end)
end

-- Gets an embedding for a given text, writes it into a multiple character's memory files.
function AI_NPC.Memories.AddSharedMemoryAsync(characters, text, importance, type, level)
    if not AI_NPC.Config.EnableAPI or not AI_NPC.Config.EnableNPCMemories then return end

    if not characters or #characters == 0 then return end

    -- Get the embedding once.
    GetEmbeddingAsync(text, function(vector)
        if not vector then
            PrintMemoryDebugInfo("Failed to embed shared memory: " .. text)
            return
        end

        local memory = {
            text = text,
            vector = vector,
            importance = importance or "M",
            type = type or "E",
            level = level or (Game.GameSession and Game.GameSession.Campaign and Game.GameSession.Campaign.TotalPassedLevels or 0)
        }

        -- Write into each character's memory file.
        for _, character in ipairs(characters) do
            local path = GetMemoryFile(character)
            local list = File.Exists(path) and json.parse(File.Read(path)) or {}
            table.insert(list, memory)
            File.Write(path, json.serialize(list))
            PrintMemoryDebugInfo("Shared memory added to " .. character.Name .. ": " .. text)
        end
    end)
end

-- Builds the memory prompt by using cosine similarity to find matching memories.
-- Returns prompt back to callback function.
function AI_NPC.Memories.BuildMemoryPromptAsync(character, source, msg, callback)
    if not AI_NPC.Config.EnableNPCMemories then
        callback("") return
    end

    local memory_file = GetMemoryFile(character)
    if not File.Exists(memory_file) then
        callback("") return
    end

    -- Get embedding asynchronously
    GetEmbeddingAsync(msg, function(queryVector)
        if not queryVector then
            callback("") return
        end

        local list = json.parse(File.Read(memory_file))
        local results = {}

        for _, mem in ipairs(list) do
            local score = CosineSimilarity(mem.vector, queryVector)
            Utils.PrintDebugInfo(string.format("[%.3f] %s", score, mem.text))
            table.insert(results, {
                score = score,
                text = mem.text,
                importance = mem.importance or "M",
                type = mem.type or "E"
            })
        end

        table.sort(results, function(a, b) return a.score > b.score end)

        local importanceMap = { P = "Permanent", H = "High", M = "Medium", L = "Low" }
        local typeMap = { E = "Event", C = "Conversation" }

        local memories = ""
        for i = 1, math.min(3, #results) do
            local match = results[i]
            if match.score >= 0.3 then
                local importance = importanceMap[match.importance or "M"]
                local mtype = typeMap[match.type or "E"]
                memories = memories .. string.format("\n%d. [%s][%s] %s", i, importance, mtype, match.text)
            end
        end

        if #memories > 0 then
            callback("\n\nYou recall the following memories: " .. memories)
        else
            callback("")
        end
    end)
end

function AI_NPC.Memories.RemoveMemories(character, level)
    local path = GetMemoryFile(character)
    if not File.Exists(path) then return end

    if level == nil then
        File.Delete(path)
        PrintMemoryDebugInfo("Deleted all memories for " .. character.Name)
        return
    end

    local success, list = pcall(json.parse, File.Read(path))
    if not success or type(list) ~= "table" then
        PrintMemoryDebugInfo("Failed to parse memory file for " .. character.Name)
        return
    end

    local filtered = {}
    for _, memory in ipairs(list) do
        if memory.level ~= level then
            table.insert(filtered, memory)
        end
    end

    File.Write(path, json.serialize(filtered))
    PrintMemoryDebugInfo("Removed " .. character.Name .. "'s memories for level " .. tostring(level) .. ".")
end

-- Builds a string containing information about a character's cause of death.
-- Note: May not work for custom afflictions if they don't follow similar format for their cause of death descriptions.
local function BuildDeathMemory(name, causeText, weaponName, killerName)

    -- All of the vanilla cause of death texts.
    --[[Died of internal injuries.
    Bled to death.
    Burned to death.
    Suffocated.
    Bled to death.
    Crushed by water pressure.
    Taken over by a husk parasite.
    Died of alcohol poisoning.
    Died of opiate withdrawal.
    Died of opiate overdose.
    Shot to death.
    Died of morbusine poisoning.
    Died of sufforin poisoning.
    Died of cyanide poisoning.
    Died of blunt force trauma.
    Died of lacerations.
    Mauled to death.
    Perished as a result of internal organ failure.
    Succumbed to deep tissue injuries.
    Choked on vomit.
    Stared to death by a Watcher.
    The Reaper took his toll.]]--

    if not causeText or causeText == "" then
        causeText = "died from unknown causes"
    end

    local cleaned = causeText:gsub("[%.%s]+$", "")
    local lower = cleaned:lower()

    local base

    if lower:match("^died of") or lower:match("^succumbed to") or lower:match("^perished") then
        -- Cause already has a suitable verb phrase.
        base = string.format("%s %s", name, lower)
    elseif lower:match(" to death$") or lower:match(" suffocated$") or lower:match("^choked ") or lower:match("^shot ") or lower:match("^stared ") or lower:match("^mauled ") then
        base = string.format("%s was %s", name, lower)
    elseif lower:match(" by ") or lower:match(" with ") or not lower:find(" ") then
        base = string.format("%s was %s", name, lower)
    else
        -- Fallback.
        base = string.format("%s died of %s", name, lower)
    end

    if weaponName and weaponName ~= "" then
        base = base .. string.format(" with a %s", weaponName)
    end

    if killerName and killerName ~= "" then
        base = base .. string.format(" by %s", killerName)
    end

    return base .. "."
end

-- Hook for recording character death memories.
Hook.Add("character.death", "AI_NPC.SaveCharacterDeathMemory", function(character)
    if not AI_NPC.Config.EnableNPCMemories then return end

    local human_crew_bots = {}
    for entity in Character.GetFriendlyCrew(character) do
        if entity.IsHuman and entity.IsBot and entity.IsOnPlayerTeam and not entity.IsDead then
            table.insert(human_crew_bots, entity)
        end
    end

    if #human_crew_bots > 0 then
        local killername = ""
        if character.CauseOfDeath and character.CauseOfDeath.Killer and string.len(character.CauseOfDeath.Killer.Name) > 0 then
            killername = character.CauseOfDeath.Killer.Name
        end

        local weapon = ""
        if character.CauseOfDeath and character.CauseOfDeath.DamageSource and LuaUserData.IsTargetType(character.CauseOfDeath.DamageSource, "Barotrauma.Item") then
            local projectile = character.CauseOfDeath.DamageSource.GetComponent(Components.Projectile)
            if projectile and projectile.Launcher then
                weapon = string.lower(projectile.Launcher.Prefab.Name.Value)
            else
                weapon = string.lower(character.CauseOfDeath.DamageSource.Name)
            end
        end

        local affliction_description = ""
        if character.CauseOfDeath and character.CauseOfDeath.Affliction and character.CauseOfDeath.Affliction.CauseOfDeathDescription 
          and string.len(character.CauseOfDeath.Affliction.CauseOfDeathDescription.Value) > 0 
          and character.CauseOfDeath.Affliction.Identifier ~= "reaperstax" then
            affliction_description = character.CauseOfDeath.Affliction.CauseOfDeathDescription.Value
        end

        local memory = BuildDeathMemory(character.Name, affliction_description, weapon, killername);
        local current_level = Game.GameSession and Game.GameSession.Campaign and Game.GameSession.Campaign.TotalPassedLevels or 0
        AI_NPC.Memories.AddSharedMemoryAsync(human_crew_bots, memory, "P", "E", current_level)
    end
end)