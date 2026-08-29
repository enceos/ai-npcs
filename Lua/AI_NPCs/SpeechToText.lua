--[[
	SpeechToText
--]]

AI_NPC.SpeechToText = AI_NPC.SpeechToText or {}

if not CLIENT then return end

LuaUserData.RegisterType("AI_NPCs.PushToTalkSTT")
AI_NPC.SpeechToText.PushToTalkSTT = LuaUserData.CreateStatic("AI_NPCs.PushToTalkSTT", true)

LuaUserData.RegisterType("AI_NPCs.Utils")
local CSUtils = LuaUserData.CreateStatic("AI_NPCs.Utils", true)

LuaUserData.RegisterType('Barotrauma.GameMain')
GameMain = LuaUserData.CreateStatic('Barotrauma.GameMain')

local Utils = AI_NPC.Utils
local RoleParser = AI_NPC.RoleParser
local AI_Providers = AI_NPC.AI_Providers

-- Clear this file on startup so that it doesn't grow forever.
local WhisperLog = AI_NPC.Path .. "/Whisper/whisper_log.txt"
if File.Exists(WhisperLog) then
    File.Delete(WhisperLog)
end

local WhisperPrompt = AI_NPC.Path .. "/Whisper/stt_prompt.txt"
local LastWhisperPromptSignature = nil
local LastWhisperPromptUpdate = 0

local function CleanPromptText(value)
    if value == nil then return "" end
    value = tostring(value)
    value = value:gsub("[\r\n,;]+", " ")
    value = value:gsub("%s+", " ")
    value = value:match("^%s*(.-)%s*$") or ""
    return value
end

local function AddUniquePromptEntry(entries, seen, value)
    value = CleanPromptText(value)
    if value == "" then return end
    local key = string.lower(value)
    if seen[key] then return end
    seen[key] = true
    table.insert(entries, value)
end

local function GetLocalRosterReferenceCharacter()
    if Game and Game.Client and Game.Client.Character then
        return Game.Client.Character
    end
    if Character and Character.Controlled then
        return Character.Controlled
    end
    return nil
end

local function IsLocalCrewForSTTPrompt(character)
    if not character or character.Removed or not character.IsHuman then return false end

    local reference = GetLocalRosterReferenceCharacter()
    if reference and character == reference then return true end

    if reference and character.TeamID and reference.TeamID and character.TeamID ~= reference.TeamID then
        return false
    end

    if character.IsOnPlayerTeam then return true end

    if reference and HumanAIController then
        local ok, sameCrew = pcall(function()
            return HumanAIController.IsFriendly(reference, character, true)
        end)
        if ok and sameCrew then return true end
    end

    return false
end

local function BuildLocalSTTRosterPrompt()
    local entries = {}
    local seen = {}

    if Character and Character.CharacterList then
        for character in Character.CharacterList do
            if IsLocalCrewForSTTPrompt(character) then
                local name = CleanPromptText(character.Name)
                if name ~= "" then
                    AddUniquePromptEntry(entries, seen, name)
                end
            end
        end
    end

    if #entries == 0 then return "" end
    return "Transcribe Barotrauma character names exactly when spoken. Current roster: " .. table.concat(entries, ", ") .. ", Everyone, Everybody. The spoken addressee comes first in the sentence."
end

local function UpdateLocalSTTRosterPrompt(force)
    if not AI_NPC.Config or not AI_NPC.Config.EnableSpeechToText then return end
    if not (AI_NPC.Config.UseLocalSpeechToText or not AI_NPC.Config.EnableAPI) then return end

    local now = Timer.GetTime()
    if not force and LastWhisperPromptUpdate > 0 and (now - LastWhisperPromptUpdate) < 5.0 then return end
    LastWhisperPromptUpdate = now

    local prompt = BuildLocalSTTRosterPrompt()
    if not force and prompt == LastWhisperPromptSignature then return end

    if prompt == "" then
        if File.Exists(WhisperPrompt) then
            File.Delete(WhisperPrompt)
        end
    else
        File.Write(WhisperPrompt, prompt)
    end

    LastWhisperPromptSignature = prompt
end

local function GetSTTRosterPrompt()
    local prompt = BuildLocalSTTRosterPrompt()
    if prompt == "" then return nil end
    return prompt
end

Hook.Add("roundStart", "SpeechToText.UpdateLocalSTTRosterPrompt", function()
    LastWhisperPromptSignature = nil
    LastWhisperPromptUpdate = 0
    UpdateLocalSTTRosterPrompt(true)
end)

-- Detect when the push-to-talk key has been held and released.
local wasPressed = false
local isToggled = false
-- For AI providers that use a start/stop endpoint. (Player2)
local StartStopIsRecording = false

local function SerializeSpecToText(spec)
    local lines = {}

    local function add(k, v)
        if v == nil then return end
        v = tostring(v)
        if v == "" then return end
        table.insert(lines, k .. "=" .. v)
    end

    add("endpoint", spec.endpoint)
    add("method", spec.method or "POST")
    add("kind", spec.kind or "multipart")
    add("accept", spec.accept or "text/plain")

    if spec.headers then
        for hk, hv in pairs(spec.headers) do
            add("header." .. tostring(hk), hv)
        end
    end

    if spec.multipart then
        if spec.multipart.fields then
            for fk, fv in pairs(spec.multipart.fields) do
                add("multipart.field." .. tostring(fk), fv)
            end
        end
        if spec.multipart.file then
            add("multipart.file.fieldName", spec.multipart.file.fieldName or "file")
            add("multipart.file.fileName", spec.multipart.file.fileName) -- optional
            add("multipart.file.mimeType", spec.multipart.file.mimeType or "audio/wav")
        end
    end

    if spec.response and spec.response.jsonField then
        add("response.jsonField", spec.response.jsonField)
    end

    return table.concat(lines, "\n")
end

-- The options screen uses the same serialization path when it feeds the bundled
-- Whisper/test.wav through the active STT provider.
AI_NPC.SpeechToText.SerializeRequestSpec = SerializeSpecToText

function AI_NPC.SpeechToText.GetCurrentLanguageCode()
    local ok, languageCode = pcall(function()
        return CSUtils.GetLanguageCode(GameSettings.CurrentConfig.Language.ToString())
    end)
    return ok and tostring(languageCode or "") or ""
end

Hook.Add("think", "SpeechToText.PTT_Monitor", function()
    if not AI_NPC.Config.EnableSpeechToText or (#AI_NPC.Config.SpeechToTextMode == 0) then return end
    if not Keys[AI_NPC.Config.SpeechToTextKey] then return end

    local keyPressed = PlayerInput.KeyDown(Keys[AI_NPC.Config.SpeechToTextKey])
    local keyHit = PlayerInput.KeyHit(Keys[AI_NPC.Config.SpeechToTextKey])
    local otherInputAreaActive = GUI.KeyboardDispatcher.Subscriber ~= nil
    local screenActive = GameMain.WindowActive and GUI.Screen.Selected == GameMain.GameScreen
    local useWhisper = AI_NPC.Config.UseLocalSpeechToText or not AI_NPC.Config.EnableAPI

    local STTProvider = nil
    if not useWhisper then
        STTProvider = AI_Providers.CreateForPurpose("stt")
    end
    local isRemoteStartStopSTT =
        not useWhisper
        and STTProvider
        and STTProvider.Meta
        and STTProvider.Meta.sttMode == "remote_start_stop"

    -- For AI providers that use a start/stop endpoint. (Player2)
    if isRemoteStartStopSTT then
        if AI_NPC.Config.SpeechToTextMode == "Push to Talk" then
            if screenActive and keyPressed and not wasPressed and not StartStopIsRecording and not otherInputAreaActive then
                -- Key just pressed.
                STTProvider:STTStart()
                StartStopIsRecording = true
            elseif not keyPressed and wasPressed and StartStopIsRecording then
                -- Key just released.
                STTProvider:STTStop()
                StartStopIsRecording = false
            end

            wasPressed = keyPressed
        elseif screenActive and AI_NPC.Config.SpeechToTextMode == "Toggle On/Off" and not otherInputAreaActive then
            if keyHit then
                isToggled = not isToggled

                if isToggled and not StartStopIsRecording then
                    STTProvider:STTStart()
                    StartStopIsRecording = true
                elseif not isToggled and StartStopIsRecording then
                    STTProvider:STTStop()
                    StartStopIsRecording = false
                end
            end
        end
    else
        -- For local and other AI Providers.
        if AI_NPC.Config.SpeechToTextMode == "Push to Talk" then
            if screenActive and keyPressed and not wasPressed and not AI_NPC.SpeechToText.PushToTalkSTT.IsRecording and not otherInputAreaActive then
                -- Key just pressed.
                -- Get the microphone device name.
                local microphone = GameSettings.CurrentConfig.Audio.VoiceCaptureDevice
                microphone = string.gsub(microphone, "^OpenAL Soft on ", "")

                if #microphone > 0 then
                    AI_NPC.SpeechToText.PushToTalkSTT.UseWhisper = useWhisper

                    if not AI_NPC.SpeechToText.PushToTalkSTT.UseWhisper and STTProvider then
                        local lang = "en"
                        if CSUtils then
                            lang = CSUtils.GetLanguageCode(GameSettings.CurrentConfig.Language.ToString())
                        end

                        local spec, err = STTProvider:PrepareRequest( {language = lang, prompt = GetSTTRosterPrompt()} )
                        if not spec then
                            Utils.PrintErrorText(err or "Unable to build STT request spec.")
                            return
                        end

                        AI_NPC.SpeechToText.PushToTalkSTT.ConfigureRequestSpecJson(SerializeSpecToText(spec))
                    else
                        UpdateLocalSTTRosterPrompt(true)
                    end

                    AI_NPC.SpeechToText.PushToTalkSTT.StartRecording(
                        microphone,
						AI_NPC.Config.DebugSTT,
                        tonumber(AI_NPC.Config.LocalSpeechToTextBeamSize) or 3
                    )
                else
                    Utils.PrintErrorText("No microphone found. Go to the Audio tab in Game Settings, click the Refresh Devices button under Input Device, select your microphone, and then click the Apply button.")
                end
            elseif not keyPressed and wasPressed and AI_NPC.SpeechToText.PushToTalkSTT.IsRecording then
                -- Key just released.
				AI_NPC.SpeechToText.PushToTalkSTT.StopRecording(AI_NPC.Config.DebugSTT)
            end

            wasPressed = keyPressed
        elseif screenActive and AI_NPC.Config.SpeechToTextMode == "Toggle On/Off" and not otherInputAreaActive then
            if keyHit then
                isToggled = not isToggled

                if isToggled and not AI_NPC.SpeechToText.PushToTalkSTT.IsRecording then
                    local microphone = GameSettings.CurrentConfig.Audio.VoiceCaptureDevice
                    microphone = string.gsub(microphone, "^OpenAL Soft on ", "")

                    if #microphone > 0 then
                        AI_NPC.SpeechToText.PushToTalkSTT.UseWhisper = useWhisper

                        if not AI_NPC.SpeechToText.PushToTalkSTT.UseWhisper and STTProvider then
                            local lang = "en"
                            if CSUtils then
                                lang = CSUtils.GetLanguageCode(GameSettings.CurrentConfig.Language.ToString())
                            end

                            local spec, err = STTProvider:PrepareRequest( {language = lang, prompt = GetSTTRosterPrompt()} )
                            if not spec then
                                Utils.PrintErrorText(err or "Unable to build STT request spec.")
                                return
                            end
                            AI_NPC.SpeechToText.PushToTalkSTT.ConfigureRequestSpecJson(SerializeSpecToText(spec))
                        else
                            UpdateLocalSTTRosterPrompt(true)
                        end

                        AI_NPC.SpeechToText.PushToTalkSTT.StartRecording(
                            microphone,
							AI_NPC.Config.DebugSTT,
                            tonumber(AI_NPC.Config.LocalSpeechToTextBeamSize) or 3
                        )
                    else
                        Utils.PrintErrorText("No microphone found. Go to the Audio tab in Game Settings, click the Refresh Devices button under Input Device, select your microphone, and then click the Apply button.")
                    end
                elseif not isToggled and AI_NPC.SpeechToText.PushToTalkSTT.IsRecording then
					AI_NPC.SpeechToText.PushToTalkSTT.StopRecording(AI_NPC.Config.DebugSTT)
                end
            end
        end
    end
end)

-- Draw microphone icon above character's head when ffmpeg is recording.
local micAvailableSprite = Sprite("Content/UI/UIAtlasGeneral.png", Rectangle(124,528,30,31))
local micUnavailableSprite = Sprite("Content/UI/UIAtlasGeneral.png", Rectangle(124,497,30,31))

Hook.Patch("Barotrauma.GUI", "Draw", function(instance, ptable)
    if not AI_NPC.Config.EnableSpeechToText then return end
    if not AI_NPC.SpeechToText.PushToTalkSTT.IsRecording and not StartStopIsRecording then return end

    local character = Character.Controlled
    if not character or character.Removed then return end

    local info = character.Info
    if info == nil then return end

    local pos = character.WorldPosition + Vector2(0, 100)
    local screenPos = Game.GameScreen.Cam:WorldToScreen(pos)

    if AI_NPC.SpeechToText.PushToTalkSTT.HasStartedRecording or StartStopIsRecording then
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

    local first_word = Utils.RemovePunctuation(words[1])
    local logEntry

    local character = nil
    local role = nil
    local roleAlias = nil
    local amount = nil
    local matched_words = nil

    local deferMultipleReferencesToResolver = false
    if AI_NPC.Config.ResolveAddressedCrewThroughLLM
        and AI_NPC.ClosestCrewAddressing
        and type(AI_NPC.ClosestCrewAddressing.CountRosterReferences)
            == "function"
    then
        local ok, referenceCount = pcall(
            AI_NPC.ClosestCrewAddressing.CountRosterReferences,
            source,
            message)
        deferMultipleReferencesToResolver = ok
            and tonumber(referenceCount) ~= nil
            and tonumber(referenceCount) > 1
    end

    -- A single deterministic name/role keeps the fast ! route. A voice line
    -- mentioning several roster targets stays intact for the LLM resolver,
    -- which can preserve the whole address list and its one shared command.
    if not deferMultipleReferencesToResolver then
        -- true, { scope=scope, roleId=entry.roleId, command=cmd, matched=phrase }
        local ret, data = RoleParser.Parse(Utils.RemovePunctuation(message))
        if ret then
            role = data.roleId
            roleAlias = data.matched
            amount = data.amount
            matched_words = data.matched_words
        elseif #first_word > 0 and #msg > 0 then
            character = Utils.FindBestBotToSpeakTo(source, first_word)
        end
    end

    if role then
        logEntry = string.format("[%s] %s", role, msg)
        if Game.IsSingleplayer then
            local text =  Utils.RemoveQuotes(Utils.TrimLeadingWhitespace(table.concat(words, " ", matched_words+1)))
            print(text)
            AI_NPC.Globals.SendRoleMessage(
                client, amount, role, roleAlias, text, chatType, source,
                false, true)
        else
            Game.Client.SendChatMessage("!" .. message, chatType)
        end
    elseif character then
        logEntry = string.format("[%s] %s", character.Name, msg)
        if Game.IsSingleplayer then
            if AI_NPC.AddresseeResolver then
                AI_NPC.AddresseeResolver.Invalidate(source)
            end
            AI_NPC.Globals.TakeScreenshot(
                Game.Client, character, msg, chatType, source,
                false, nil, false, true)
            --AI_NPC.Globals.SendPlayerMessage(Game.Client, character, msg, chatType, source)
        else
            local firstName = string.match(character.Name, "%S+")
            Game.Client.SendChatMessage("!" .. firstName .. " " .. msg, chatType)
        end
    else
        local submittedMessage = message
        local closestCharacter = nil
        if AI_NPC.ClosestCrewAddressing
            and type(AI_NPC.ClosestCrewAddressing.RewriteSubmittedMessage)
                == "function"
        then
            submittedMessage, closestCharacter =
                AI_NPC.ClosestCrewAddressing.RewriteSubmittedMessage(
                    source, message)
        end
        if closestCharacter then
            logEntry = string.format(
                "[%s] %s", closestCharacter.Name, message)
        else
            logEntry = string.format("[N/A] %s", message)
        end
        if Game.IsSingleplayer then
            if closestCharacter then
                if AI_NPC.AddresseeResolver then
                    AI_NPC.AddresseeResolver.Invalidate(source)
                end
                AI_NPC.Globals.TakeScreenshot(
                    Game.Client,
                    closestCharacter,
                    message,
                    chatType,
                    source,
                    false,
                    nil,
                    false,
                    true)
            else
                local chat_message = ChatMessage.Create(
                    source.Name, submittedMessage, chatType, Game.Client)
                Game.GameSession.CrewManager.AddSinglePlayerChatMessage(chat_message)
                -- Create the speech bubble if that setting is enabled.
                if GameSettings.CurrentConfig.ChatSpeechBubbles then
                    source.ShowSpeechBubble(
                        ChatMessage.MessageColor[chatType+1],
                        chat_message.Text)
                end
                if AI_NPC.Globals.TryResolveAddressedCrewMessage then
                    AI_NPC.Globals.TryResolveAddressedCrewMessage(
                        Game.Client, source, submittedMessage, chatType)
                end
            end
        else
            Game.Client.SendChatMessage(submittedMessage, chatType)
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
