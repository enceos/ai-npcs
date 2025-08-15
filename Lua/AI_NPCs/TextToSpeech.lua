--[[
	TextToSpeech
--]]

if not CLIENT then return end

local Utils = AI_NPC.Utils
local SaveData = AI_NPC.SaveData

LuaUserData.RegisterType("AI_NPCs.TTSHelper")
AI_NPC.TextToSpeech.TTSHelper = LuaUserData.CreateStatic("AI_NPCs.TTSHelper", true)

function AI_NPC.TextToSpeech.GenerateSpeechAndPlayAsync(text, character, voice, radio, range)
    if not CLIENT then return end
    if not AI_NPC.Config.EnableAPI or not AI_NPC.Config.EnableTextToSpeech then return end
    if (#AI_NPC.Config.TextToSpeechAPIEndpoint == 0) or (#AI_NPC.Config.TextToSpeechModel == 0) then return end
    -- TODO: Right now only activate text to speech for the server host.
    --if not (Game.IsSingleplayer or (Game.IsMultiplayer and Game.Client.IsServerOwner)) then return end
    -- TODO: Right now only activate text to speech in Singleplayer.
    if Game.IsMultiplayer then return end

    local function GetTTSEndpoint(voice)
        if AI_NPC.Config.TextToSpeechAPIEndpoint then
            if string.find(AI_NPC.Config.TextToSpeechAPIEndpoint, "api.elevenlabs.io") then
                return AI_NPC.Config.TextToSpeechAPIEndpoint .. "/" .. voice
            elseif string.find(AI_NPC.Config.TextToSpeechAPIEndpoint, "api.openai.com") then
                return AI_NPC.Config.TextToSpeechAPIEndpoint
            end
        else
            return nil
        end
    end

    local function GetTTSAuthHeader()
        if AI_NPC.Config.TextToSpeechAPIKey then
            if string.find(AI_NPC.Config.TextToSpeechAPIEndpoint, "api.elevenlabs.io") then
                return { ["xi-api-key"] = AI_NPC.Config.TextToSpeechAPIKey }
            elseif string.find(AI_NPC.Config.TextToSpeechAPIEndpoint, "api.openai.com") then
                return { ["Authorization"] = "Bearer " .. AI_NPC.Config.TextToSpeechAPIKey }
            end
        else
            return nil
        end
    end

    local function GetTTSPromptJSON(text, voice)
        if string.find(AI_NPC.Config.TextToSpeechAPIEndpoint, "api.elevenlabs.io") then
            local data = {
                text = text,
                voice_id = voice,
                output_format = "opus_48000_32",
                voice_settings = {
                    stability = 0.25,
                    similarity_boost = 0.75,
                    speed = 1.2
                }
            }
            
            -- Only add model_id if it's not empty.
            -- It defaults to "eleven_multilingual_v2" if not included.
            if AI_NPC.Config.TextToSpeechModel and AI_NPC.Config.TextToSpeechModel ~= "" then
                data.model_id = AI_NPC.Config.TextToSpeechModel
            end
            
            return json.serialize(data)
        elseif string.find(AI_NPC.Config.TextToSpeechAPIEndpoint, "api.openai.com") then
            return json.serialize({
                model = AI_NPC.Config.TextToSpeechModel,
                input = text,
                voice = voice,
                response_format = "opus",
                instructions = "",
                speed = 1.0
            })
        else
            return nil
        end
    end
    --voice = "NOpBlnGInO9m6vDvFkFC"
	local character_directory = string.format("%s/%s - %s", SaveData.CurrentSaveDirectory, tostring(character.Info.GetIdentifierUsingOriginalName()), character.Info.OriginalName)
	local filename = character_directory .. "/LastMessage.opus"

    -- Debug Code that let's you test the same sound over and over instead of making a new one each time.
    --AI_NPC.TextToSpeech.TTSHelper.PlayOggSpeech(character, character_directory .. "/LastMessage.ogg", radio, AI_NPC.Config.DebugMode, range)
    Networking.HttpPost(GetTTSEndpoint(voice), function(response)
        if response and string.len(response) > 0 then
            AI_NPC.TextToSpeech.TTSHelper.ConvertOpusToOggAndPlayAtCharacter(character, SaveData.CurrentSaveDirectory, radio, AI_NPC.Config.DebugMode, range, 3.0)
            --Timer.Wait(function () AI_NPC.TextToSpeech.TTSHelper.ConvertOpusToOggAndPlayAtCharacter(character, SaveData.CurrentSaveDirectory, radio, AI_NPC.Config.DebugMode, 3.0) end, 500)
        else
            Utils.PrintDebugInfo("TTS request failed or empty response.")
        end
    end, GetTTSPromptJSON(text, voice), "application/json", GetTTSAuthHeader(), filename)
end