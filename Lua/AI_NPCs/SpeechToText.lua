--[[
	SpeechToText
--]]

if not CLIENT then return end

LuaUserData.RegisterType("AI_NPCs.PushToTalkSTT")
AI_NPC.SpeechToText.PushToTalkSTT = LuaUserData.CreateStatic("AI_NPCs.PushToTalkSTT", true)

LuaUserData.RegisterType('Barotrauma.GameMain')
GameMain = LuaUserData.CreateStatic('Barotrauma.GameMain')

local Utils = AI_NPC.Utils
local SaveData = AI_NPC.SaveData

-- Clear this file on startup so that it doesn't grow forever.
local WhisperLog = AI_NPC.Path .. "/Whisper/whisper_log.txt"
if File.Exists(WhisperLog) then
    File.Delete(WhisperLog)
end

-- Detect when the push-to-talk key has been held and released.
local wasPressed = false
local isToggled = false

local uselocal = false

Hook.Add("think", "SpeechToText.PTT_Monitor", function()
    if not AI_NPC.Config.EnableSpeechToText or (#AI_NPC.Config.SpeechToTextMode == 0) then return end
    if not Keys[AI_NPC.Config.SpeechToTextKey] then return end

    local keyPressed = PlayerInput.KeyDown(Keys[AI_NPC.Config.SpeechToTextKey])
    local keyHit = PlayerInput.KeyHit(Keys[AI_NPC.Config.SpeechToTextKey])
    local otherInputAreaActive = GUI.KeyboardDispatcher.Subscriber ~= nil
    local screenActive = GameMain.WindowActive and GUI.Screen.Selected == GameMain.GameScreen

    if AI_NPC.Config.SpeechToTextMode == "Push to Talk" then
        if screenActive and keyPressed and not wasPressed and not AI_NPC.SpeechToText.PushToTalkSTT.IsRecording and not otherInputAreaActive then
            -- Key just pressed.
            -- Get the microphone device name.
            local microphone = GameSettings.CurrentConfig.Audio.VoiceCaptureDevice
            microphone = string.gsub(microphone, "^OpenAL Soft on ", "")

            if #microphone > 0 then
                AI_NPC.SpeechToText.PushToTalkSTT.UseWhisper = AI_NPC.Config.UseLocalSpeechToText or not AI_NPC.Config.EnableAPI
                AI_NPC.SpeechToText.PushToTalkSTT.APIEndpoint = AI_NPC.Config.SpeechToTextAPIEndpoint
                AI_NPC.SpeechToText.PushToTalkSTT.APIModel = AI_NPC.Config.SpeechToTextModel
                AI_NPC.SpeechToText.PushToTalkSTT.APIKey = AI_NPC.Config.SpeechToTextAPIKey
                AI_NPC.SpeechToText.PushToTalkSTT.StartRecording(microphone, AI_NPC.Config.DebugMode)
            else
                Utils.PrintErrorText("No microphone found. Go to the Audio tab in Game Settings, click the Refresh Devices button under Input Device, select your microphone, and then click the Apply button.")
            end      
        elseif not keyPressed and wasPressed and AI_NPC.SpeechToText.PushToTalkSTT.IsRecording then
            -- Key just released.
            AI_NPC.SpeechToText.PushToTalkSTT.StopRecording(AI_NPC.Config.DebugMode)
        end

        wasPressed = keyPressed
    elseif screenActive and AI_NPC.Config.SpeechToTextMode == "Toggle On/Off" and not otherInputAreaActive then
        if keyHit then
            isToggled = not isToggled

            if isToggled and not AI_NPC.SpeechToText.PushToTalkSTT.IsRecording then
                local microphone = GameSettings.CurrentConfig.Audio.VoiceCaptureDevice
                microphone = string.gsub(microphone, "^OpenAL Soft on ", "")

                if #microphone > 0 then
                    AI_NPC.SpeechToText.PushToTalkSTT.StartRecording(microphone, AI_NPC.Config.DebugMode)
                else
                    Utils.PrintErrorText("No microphone found. Check your audio input settings.")
                end
            elseif not isToggled and AI_NPC.SpeechToText.PushToTalkSTT.IsRecording then
                AI_NPC.SpeechToText.PushToTalkSTT.StopRecording(AI_NPC.Config.DebugMode)
            end
        end
    end
end)

-- Draw microphone icon above character's head when ffmpeg is recording.
local micAvailableSprite = Sprite("Content/UI/UIAtlasGeneral.png", Rectangle(124,528,30,31))
local micUnavailableSprite = Sprite("Content/UI/UIAtlasGeneral.png", Rectangle(124,497,30,31))

Hook.Patch("Barotrauma.GUI", "Draw", function(instance, ptable)
    if not AI_NPC.Config.EnableSpeechToText then return end
    if not AI_NPC.SpeechToText.PushToTalkSTT.IsRecording then return end

    local character = Character.Controlled
    if not character or character.Removed then return end

    local info = character.Info
    if info == nil then return end

    local pos = character.WorldPosition + Vector2(0, 100)
    local screenPos = Game.GameScreen.Cam:WorldToScreen(pos)

    if AI_NPC.SpeechToText.PushToTalkSTT.HasStartedRecording then
        micAvailableSprite.Draw(ptable["spriteBatch"], screenPos)
    else
        micUnavailableSprite.Draw(ptable["spriteBatch"], screenPos)
    end
end, Hook.HookMethodType.After)

-- Function to read and delete the transcription file output by Whisper.
local function readWhisperOutput()
    local path = AI_NPC.Path .. "/Whisper/output.txt"
    if not File.Exists(path) then return nil end

    local content = File.Read(path)
    File.Delete(path)
    if not content or content:match("^%s*$") then return nil end

    -- Look for the first non-blank line
    for line in content:gmatch("[^\r\n]+") do
        line = line:match("^%s*(.-)%s*$")
        if line ~= "" then
            return line
        end
    end

    return nil
end

-- Hook to constantly check for Whisper transcription output.
Hook.Add("think", "SpeechToText.WhisperCommandMonitor", function()
    if not AI_NPC.Config.EnableSpeechToText then return end
    if AI_NPC.SpeechToText.PushToTalkSTT.IsRecording or AI_NPC.SpeechToText.PushToTalkSTT.IsTranscribing then return end
    
    local message = readWhisperOutput()
    if not message then return end

    local source = Game.Client and Game.Client.Character or Character.Controlled
    local chatType = source.Inventory.GetItemInLimbSlot(InvSlotType.Headset) and ChatMessageType.Radio or ChatMessageType.Default

    local words = {}
    for word in message:gmatch("%S+") do table.insert(words, word) end

    local msg = Utils.RemoveQuotes(Utils.TrimLeadingWhitespace(table.concat(words, " ", 2)))
    if msg == "" then return end

    local npcName = Utils.RemovePunctuation(words[1])
    local logEntry

    local character = nil
    if #npcName > 0 and #msg > 0 then
        character = Utils.FindBestBotToSpeakTo(source, string.lower(npcName))
    end

    if character then
        logEntry = string.format("[%s] %s", character.Name, msg)
        if Game.IsSingleplayer then
            AI_NPC.Globals.SendPlayerMessage(Game.Client, character, msg, chatType, source)
        else
            local firstName = string.match(character.Name, "%S+")
            Game.Client.SendChatMessage("!" .. firstName .. " " .. msg, chatType)
        end
    else
        logEntry = string.format("[N/A] %s", message)
        if Game.IsSingleplayer then
            local chat_message = ChatMessage.Create(source.Name, message, chatType, Game.Client)
            Game.GameSession.CrewManager.AddSinglePlayerChatMessage(chat_message)
            -- Create the speech bubble if that setting is enabled.
            if GameSettings.CurrentConfig.ChatSpeechBubbles then
                source.ShowSpeechBubble(ChatMessage.MessageColor[chatType+1], chat_message.Text)
            end
        else
            Game.Client.SendChatMessage(message, chatType)
        end
    end

    if File.Exists(WhisperLog) then
        -- Append to existing file.
        local existing = File.Read(WhisperLog)
        if existing:match("%S") then
            -- If the file exists, but is not empty, prefix new data with a line break.
            File.Write(WhisperLog, existing .. "\r" .. logEntry)
        else
            File.Write(WhisperLog, logEntry)
        end
    else
        File.Write(WhisperLog, logEntry)
    end
end)