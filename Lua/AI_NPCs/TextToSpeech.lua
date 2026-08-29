--[[
	TextToSpeech
--]]

AI_NPC.TextToSpeech = AI_NPC.TextToSpeech or {}
-- Banter uses tracked C# conversion jobs. Their callback fires only after
-- local playback starts or a multiplayer client acknowledges that start.
AI_NPC.TextToSpeech.SupportsCancellableAutonomousPlayback = true

local Utils = AI_NPC.Utils
local SaveData = AI_NPC.SaveData
local requestSequence = 0
local AUTONOMOUS_PLAYBACK_STARTED_MESSAGE = "BotTTSAutonomousStarted"
local connectionTestRunning = false

AI_NPC.TextToSpeech.SendOgg = nil
AI_NPC.TextToSpeech.TTSHelper = nil
AI_NPC.TextToSpeech.ReceiveOgg = nil

if SERVER then
    LuaUserData.RegisterType("AI_NPCs.SendOgg")
    AI_NPC.TextToSpeech.SendOgg = LuaUserData.CreateStatic("AI_NPCs.SendOgg", true)

	-- A dedicated server has no sound channel of its own. The first client that
	-- actually starts the decoded clip reports that moment and its real length;
	-- only then may the server-side conversation begin its 70% reply timer.
	Networking.Receive(AUTONOMOUS_PLAYBACK_STARTED_MESSAGE, function(message, client)
		if not client or not AI_NPC.TextToSpeech.SendOgg then return end
		local sessionToken = message.ReadInt32()
		local jobToken = message.ReadInt32()
		local durationMilliseconds = message.ReadInt32()
		pcall(AI_NPC.TextToSpeech.SendOgg.ReportAutonomousPlaybackStarted,
			sessionToken, jobToken, durationMilliseconds)
	end)
else
    LuaUserData.RegisterType("AI_NPCs.TTSHelper")
    AI_NPC.TextToSpeech.TTSHelper = LuaUserData.CreateStatic("AI_NPCs.TTSHelper", true)

    LuaUserData.RegisterType("AI_NPCs.ReceiveOgg")
    AI_NPC.TextToSpeech.ReceiveOgg = LuaUserData.CreateStatic("AI_NPCs.ReceiveOgg", true)

    Networking.Receive("BotTTSOgg", function(msg, client)
        if AI_NPC.Config.EnableTextToSpeech then
			AI_NPC.TextToSpeech.ReceiveOgg.Handle(msg, AI_NPC.Config.DebugTTS)
        end
    end)

    Networking.Receive("BotSoundEffectOgg", function(msg, client)
        if AI_NPC.Config.EnableTextToSoundEffects then
			AI_NPC.TextToSpeech.ReceiveOgg.Handle(msg, AI_NPC.Config.DebugTTS)
        end
    end)

	local function ReportAutonomousPlaybackStarted(sessionToken, jobToken,
			durationMilliseconds)
		if not Game.IsMultiplayer then return end
		local message = Networking.Start(AUTONOMOUS_PLAYBACK_STARTED_MESSAGE)
		message.WriteInt32(sessionToken)
		message.WriteInt32(jobToken)
		message.WriteInt32(math.max(0, math.floor(tonumber(durationMilliseconds) or 0)))
		Networking.Send(message)
	end

	Networking.Receive("BotTTSAutonomousOgg", function(msg, client)
		if AI_NPC.Config.EnableTextToSpeech then
			AI_NPC.TextToSpeech.ReceiveOgg.HandleAutonomous(msg,
				AI_NPC.Config.DebugTTS, ReportAutonomousPlaybackStarted)
		end
	end)

    -- Cancellation is handled even if TTS was toggled off while a clip was
    -- being assembled or played, so stale banter cannot survive that change.
    Networking.Receive("BotTTSAutonomousCancel", function(msg, client)
		AI_NPC.TextToSpeech.ReceiveOgg.HandleAutonomousCancel(msg, AI_NPC.Config.DebugTTS)
    end)
end

local function statusSucceeded(statusCode)
    local code = tonumber(statusCode)
    -- Older LuaCs builds omit the status code for successful requests.
    return code == nil or (code >= 200 and code < 300)
end

local function deleteFileIfPresent(path)
    if not path or path == "" then return end
    pcall(function()
        if File.Exists(path) then File.Delete(path) end
    end)
end

local function savedFilePresent(path)
    -- C# validates the real byte length before FFmpeg; Lua only needs existence here.
    return path and path ~= "" and File.Exists(path)
end

local function getConfiguredOutputGain()
    local gain = tonumber(AI_NPC.Config.TTSOutputGain) or 3.0
    return math.max(0.5, math.min(8.0, gain))
end

local function normalizeResponseSpec(req, provider)
    local response = type(req.response) == "table" and req.response or {}
    local meta = provider and provider.Meta or nil

    if not response.mode or response.mode == "" then
        response.mode = (meta and meta.returnsTTSDirectly == false) and "base64_json" or "binary"
    end

    response.format = tostring(response.format or "opus"):lower()
    local extension = tostring(response.extension or ""):lower()
    if extension == "" then
        local formatRoot = response.format:match("^([%w]+)") or "audio"
        local knownExtensions = {
            mpeg = ".mp3", mp3 = ".mp3", opus = ".opus", wav = ".wav",
            flac = ".flac", aac = ".aac", ogg = ".ogg"
        }
        extension = knownExtensions[formatRoot] or ".audio"
    elseif extension:sub(1, 1) ~= "." then
        extension = "." .. extension
    end

    -- Extensions become part of a local path, so accept only a simple suffix.
    if not extension:match("^%.[a-z0-9]+$") then extension = ".audio" end
    response.extension = extension
    req.response = response
    return response
end

local function makeUniqueAudioPath(directory, extension)
    requestSequence = requestSequence + 1
    local now = "0"
    local ok, value = pcall(function() return Timer.GetTime() end)
    if ok then now = tostring(value or 0):gsub("[^0-9]", "") end
    if now == "" then now = "0" end
    return string.format("%s/TTS_%s_%06d%s", directory, now, requestSequence, extension)
end

local function responseHasContent(raw, responseSpec, savedPath)
    if type(raw) == "string" and string.len(raw) > 0 then return true end
    return responseSpec.mode == "binary" and savedFilePresent(savedPath)
end

local function parseTTSResponse(provider, raw, statusCode, responseHeaders, req, savedPath)
    local parser = provider and provider.ParseTTSResponse
    if type(parser) == "function" then
        local ok, parsed, parseError = pcall(parser, provider, raw, statusCode, responseHeaders, req, savedPath)
        if not ok then
            return nil, "TTS provider response parser failed."
        end

        if parsed == true then
            return savedPath, nil
        elseif type(parsed) == "string" and parsed ~= "" then
            return parsed, nil
        elseif type(parsed) == "table" then
            local path = parsed.path or parsed.savedPath or parsed.file
            if type(path) == "string" and path ~= "" then return path, nil end
        end

        -- Keep direct-audio providers usable until their inherited Base parser is loaded.
        if parseError == "not_implemented" and req.response.mode == "binary" then
            return savedPath, nil
        end
        return nil, parseError or "TTS provider returned no audio."
    end

    if req.response.mode == "binary" then return savedPath, nil end
    return nil, "TTS provider has no response parser."
end

function AI_NPC.TextToSpeech.GenerateSpeechAndPlayAsync(
    text, character, voice, voice_speed, voice_instructions, radio, options)
    -- The lifecycle table is optional so every existing caller retains the old
    -- fire-and-forget API. Autonomous speech can use it to invalidate audio
    -- independently from the preceding Chat LLM request.
    options = type(options) == "table" and options or {}
    local completed = false
    local phase = "setup"
    local autonomousSessionToken = tonumber(options.autonomousSessionToken)
    local autonomousJobToken = tonumber(options.autonomousJobToken)
    local trackedAutonomous = autonomousSessionToken and autonomousSessionToken > 0 and
        autonomousJobToken and autonomousJobToken > 0

    local function reportError(message)
        pcall(function() Utils.PrintErrorText(tostring(message)) end)
    end

    local function isCurrent()
        if type(options.isCurrent) ~= "function" then return true end
        local ok, current = pcall(options.isCurrent)
        return ok and current == true
    end

    local function complete(success, reason, durationMilliseconds)
        if completed then return false end
        completed = true
        if type(options.onComplete) == "function" then
            -- A lifecycle observer must not be able to re-enter or break the
            -- networking callback after this request has been finalized.
            pcall(options.onComplete, success == true, reason,
                tonumber(durationMilliseconds) or 0)
        end
        return true
    end

    local function immediateFailure(reason, message)
        if message then reportError(message) end
        complete(false, reason)
        return false
    end

    -- Check the token before provider creation, save-directory lookup, or any
    -- other request work. Errors inside an isCurrent predicate fail closed.
    if not isCurrent() then return immediateFailure("stale") end
    if CLIENT and Game.IsMultiplayer then return immediateFailure("client_multiplayer") end
    if not AI_NPC.Config.EnableAPI or not AI_NPC.Config.EnableTextToSpeech then
        return immediateFailure("disabled")
    end
    if not voice or voice == "" then return immediateFailure("missing_voice") end

    local directoryOk, characterDirectory = pcall(SaveData.GetCharacterSaveDirectory, character)
    if not directoryOk or not characterDirectory then
        return immediateFailure("missing_character_directory")
    end

    local providerOk, TTSProvider = pcall(AI_NPC.AI_Providers.CreateForPurpose, "tts")
    if not providerOk or not TTSProvider then
        return immediateFailure("provider_creation_failed",
            "Unable to create the tts provider: " .. tostring(TTSProvider))
    end

    local params = {
        input = text,
        voice = voice,
        speed = tonumber(voice_speed),
        instructions = voice_instructions
    }
    local prepareOk, req, err = pcall(function()
        return TTSProvider:PrepareRequest(params)
    end)
    if not prepareOk or not req then
        return immediateFailure("request_preparation_failed",
            tostring((prepareOk and err) or req or "Unable to prepare tts request."))
    end

    local setupOk, responseSpec, filename, httpSavePath, outputGain = pcall(function()
        local normalized = normalizeResponseSpec(req, TTSProvider)
        local path = makeUniqueAudioPath(characterDirectory, normalized.extension)
        return normalized, path, normalized.mode == "binary" and path or nil,
            getConfiguredOutputGain()
    end)
    if not setupOk then
        return immediateFailure("response_setup_failed",
            "Unable to prepare the local tts response: " .. tostring(responseSpec))
    end

    local function cleanup(extraPath)
        deleteFileIfPresent(filename)
        if extraPath and extraPath ~= filename then deleteFileIfPresent(extraPath) end
    end

    local function fail(reason, message, extraPath)
        cleanup(extraPath)
        if message then reportError(message) end
        complete(false, reason)
    end

    local function getAutonomousRoute()
        if Game.IsSingleplayer then return AI_NPC.TextToSpeech.TTSHelper end
        if SERVER then return AI_NPC.TextToSpeech.SendOgg end
        return nil
    end

    local function cancelTrackedRoute()
        if not trackedAutonomous then return false end
        local route = getAutonomousRoute()
        if not route or not route.CancelAutonomousSpeech then return false end
        local ok, result = pcall(route.CancelAutonomousSpeech,
            autonomousSessionToken)
        return ok and result == true
    end

    local callbackEntered = false
    local function processResponse(response, statusCode, responseHeaders)
        callbackEntered = true

        -- A timeout or earlier duplicate may have completed before this HTTP
        -- callback. Delete any bytes the late callback just streamed to disk.
        if completed then cleanup() return end
        if not isCurrent() then fail("stale") return end

        if not statusSucceeded(statusCode) then
            fail("http_failed",
                "TTS request failed (HTTP " .. tostring(statusCode or "unknown") .. ").")
            return
        end

        if not responseHasContent(response, responseSpec, filename) then
            fail("empty_response", "TTS API returned an empty response.")
            return
        end

        -- Providers turn their wire format into one validated local audio file.
        local audioPath, parseError = parseTTSResponse(
            TTSProvider, response, statusCode, responseHeaders, req, filename)
        if not audioPath then
            fail("parse_failed", parseError or "Unable to parse the TTS response.")
            return
        end

        if not savedFilePresent(audioPath) then
            fail("no_playable_audio", "TTS provider produced no playable audio.", audioPath)
            return
        end

        -- Parsing can be expensive. Revalidate immediately before the only
        -- side-effect that players can hear or receive over the network.
        if not isCurrent() then fail("stale", nil, audioPath) return end

        local routed = false
        phase = "conversion"
        local playOk, playError = pcall(function()
            local route = getAutonomousRoute()
            if trackedAutonomous and route then
                local function conversionComplete()
                    if completed then
                        pcall(route.ForgetAutonomousJobResult, autonomousJobToken)
                        return
                    end
                    local resultOk, status, durationMilliseconds = pcall(function()
                        local resultStatus = route.GetAutonomousJobStatus(autonomousJobToken)
                        local resultDuration = route.GetAutonomousJobDurationMilliseconds(
                            autonomousJobToken)
                        route.ForgetAutonomousJobResult(autonomousJobToken)
                        return resultStatus, resultDuration
                    end)
                    if not resultOk then
                        fail("conversion_result_failed",
                            "Unable to read autonomous TTS completion: " .. tostring(status))
                        return
                    end
                    if not isCurrent() then
                        cancelTrackedRoute()
                        fail("stale")
                    elseif tonumber(status) == 1 then
                        complete(true, nil, durationMilliseconds)
                    elseif tonumber(status) == -2 then
                        fail("stale")
                    else
                        fail("playback_failed", "Autonomous TTS conversion or playback failed.")
                    end
                end

                if Game.IsSingleplayer and route.ConvertAudioToOggAndPlayAutonomous then
                    routed = route.ConvertAudioToOggAndPlayAutonomous(
						character, audioPath, radio, AI_NPC.Config.DebugTTS,
                        outputGain, autonomousSessionToken, autonomousJobToken,
                        conversionComplete) ~= false
                elseif SERVER and route.ConvertAudioToOggAndSendAutonomous then
                    routed = route.ConvertAudioToOggAndSendAutonomous(
						character, audioPath, radio, AI_NPC.Config.DebugTTS,
                        outputGain, autonomousSessionToken, autonomousJobToken,
                        math.max(0, tonumber(options.estimatedDurationMs) or 0),
                        conversionComplete) ~= false
                end
            elseif Game.IsSingleplayer and AI_NPC.TextToSpeech.TTSHelper then
                routed = true
                AI_NPC.TextToSpeech.TTSHelper.ConvertAudioToOggAndPlayAtCharacter(
					character, audioPath, radio, AI_NPC.Config.DebugTTS, outputGain)
            elseif SERVER and AI_NPC.TextToSpeech.SendOgg then
                routed = true
                AI_NPC.TextToSpeech.SendOgg.ConvertAudioToOggAndSendToClients(
					character, audioPath, radio, AI_NPC.Config.DebugTTS, true, outputGain)
            end
        end)
        if not playOk then
            fail("playback_failed",
                "Unable to dispatch tts playback: " .. tostring(playError), audioPath)
            return
        end
        if not routed then
            fail("no_playback_route", "No tts playback route is available.", audioPath)
            return
        end

        if trackedAutonomous then
            -- The HTTP watchdog no longer applies after a valid audio response.
            -- Bound the C#/FFmpeg phase separately; cancellation suppresses any
            -- conversion completion or playback that arrives after this limit.
            if Timer and type(Timer.Wait) == "function" then
                pcall(Timer.Wait, function()
                    if completed or phase ~= "conversion" then return end
                    cancelTrackedRoute()
                    fail("conversion_timeout", "Autonomous TTS conversion timed out.")
                end, math.max(1000, tonumber(options.conversionTimeoutMs) or 150000))
            end
            return
        end

        complete(true, nil, 0)
    end

    local function httpCallback(response, statusCode, responseHeaders)
        -- Networking callbacks execute later in production and synchronously
        -- in several test/bridge implementations, so contain every error here.
        local ok, callbackError = pcall(processResponse, response, statusCode, responseHeaders)
        if not ok then
            callbackEntered = true
            fail("response_handler_failed",
                "TTS response handler failed: " .. tostring(callbackError))
        end
    end

    phase = "http"
    local timeoutMs = tonumber(options.timeoutMs)
    if options.timeoutMs ~= nil and timeoutMs and
        Timer and type(Timer.Wait) == "function"
    then
        -- Timer.Wait itself is optional for compatibility with old LuaCs test
        -- harnesses. A failure to schedule the optional timer does not prevent
        -- the otherwise valid HTTP request from being sent.
        pcall(Timer.Wait, function()
            if completed or phase ~= "http" then return end
            fail("timeout", "TTS request timed out.")
        end, math.max(0, timeoutMs))
    end

    -- A synchronous Timer.Wait implementation may already have timed out.
    if completed then return false end

    local sendOk, sendResult = pcall(Networking.HttpPost, req.endpoint, httpCallback,
        req.body, req.content_type, req.headers, httpSavePath)
    if not sendOk or sendResult == false then
        -- If a synchronous callback ran, dispatch indisputably started even if
        -- the bridge subsequently threw or returned false. Do not complete it
        -- a second time.
        if callbackEntered then return true end
        fail("http_dispatch_failed",
            "Unable to dispatch tts request: " .. tostring(sendResult))
        return false
    end

    return true
end

-- Refreshes the active provider's voices exactly like the crew customization
-- screen, then proves synthesis works by speaking a short phrase with the first
-- non-empty voice returned by that provider.
function AI_NPC.TextToSpeech.CheckConnectionAsync(character, callback)
    local startedAt = Timer.GetTime()
    local completed = false
    local ownsConnectionTest = false
    local providerName = "TTS provider"

    local function finish(result, message, voiceCount, voiceName)
        if completed then return false end
        completed = true
        if ownsConnectionTest then connectionTestRunning = false end
        local responseTimeMs = math.max(0,
            math.floor((Timer.GetTime() - startedAt) * 1000 + 0.5))
        if type(callback) == "function" then
            pcall(callback, {
                Result = result,
                Message = tostring(message or ""),
                ProviderName = providerName,
                VoiceCount = math.max(0, tonumber(voiceCount) or 0),
                VoiceName = tostring(voiceName or ""),
                ResponseTimeMs = responseTimeMs,
            })
        end
        return true
    end

    if connectionTestRunning then
        finish("busy", "Another TTS connection check is already running.", 0, "")
        return false
    end
    connectionTestRunning = true
    ownsConnectionTest = true

    if CLIENT and Game.IsMultiplayer then
        finish("error", "The multiplayer server must run the TTS connection check.", 0, "")
        return false
    end
    if not AI_NPC.Config.EnableAPI then
        finish("error", "Enable API calls before checking the TTS connection.", 0, "")
        return false
    end
    if not AI_NPC.Config.EnableTextToSpeech then
        finish("error", "Enable Text To Speech before checking the connection.", 0, "")
        return false
    end
    if not character or character.Removed then
        finish("error", "Enter a round with a controlled character to hear the TTS test.", 0, "")
        return false
    end

    local providerOk, provider = pcall(AI_NPC.AI_Providers.CreateForPurpose, "tts")
    if not providerOk or not provider then
        finish("error", providerOk and "The TTS provider is unavailable." or tostring(provider), 0, "")
        return false
    end
    local meta = provider.Meta or {}
    providerName = tostring(meta.displayName or meta.id or "TTS provider")
    if type(provider.LoadVoices) ~= "function" then
        finish("error", providerName .. " cannot enumerate voices.", 0, "")
        return false
    end

    local function voicesLoaded(voices)
        if completed then return end
        voices = type(voices) == "table" and voices or {}
        local seen = {}
        local voiceCount = 0
        local defaultVoiceId = nil
        local defaultVoiceName = nil
        for _, voice in ipairs(voices) do
            local id = Utils.TrimSurroundingWhitespace(tostring(voice.Id or ""))
            if id ~= "" and not seen[id] then
                seen[id] = true
                voiceCount = voiceCount + 1
                if not defaultVoiceId then
                    defaultVoiceId = id
                    defaultVoiceName = tostring(voice.Name or id)
                end
            end
        end

        if voiceCount == 0 or not defaultVoiceId then
            finish("error", providerName .. " reported no usable voices.", voiceCount, "")
            return
        end

        local reasonMessages = {
            disabled = "API calls or Text To Speech are disabled.",
            missing_character_directory = "The test character has no writable voice directory.",
            provider_creation_failed = "The TTS provider could not be created.",
            request_preparation_failed = "The TTS request could not be prepared.",
            response_setup_failed = "The TTS response could not be prepared locally.",
            http_failed = "The TTS server rejected the synthesis request.",
            empty_response = "The TTS server returned no audio.",
            parse_failed = "The TTS server returned unusable audio.",
            no_playable_audio = "The TTS server produced no playable audio.",
            playback_failed = "The connection worked, but playback could not start.",
            no_playback_route = "No TTS playback route is available.",
            timeout = "The TTS server did not respond before the timeout.",
        }
        local callOk, started = pcall(AI_NPC.TextToSpeech.GenerateSpeechAndPlayAsync,
            "Connection established", character, defaultVoiceId, 1.0, "", false, {
                timeoutMs = 10000,
                isCurrent = function() return not completed end,
                onComplete = function(success, reason)
                    if success then
                        finish("success", "Connection established.", voiceCount, defaultVoiceName)
                    else
                        local key = tostring(reason or "")
                        finish("error", reasonMessages[key] or
                            ("TTS synthesis failed (" .. (key ~= "" and key or "unknown error") .. ")."),
                            voiceCount, defaultVoiceName)
                    end
                end,
            })
        if not callOk then
            finish("error", "The TTS test could not start: " .. tostring(started),
                voiceCount, defaultVoiceName)
        elseif started == false and not completed then
            finish("error", "The TTS test request could not start.", voiceCount, defaultVoiceName)
        end
    end

    local loadOk, loadError = pcall(function()
        provider:LoadVoices(voicesLoaded)
    end)
    if not loadOk then
        finish("error", "Voice refresh failed: " .. tostring(loadError), 0, "")
        return false
    end

    if Timer and type(Timer.Wait) == "function" then
        pcall(Timer.Wait, function()
            finish("error", "The TTS connection check timed out.", 0, "")
        end, 20000)
    end
    return true
end

function AI_NPC.TextToSpeech.CancelAutonomousSpeech(sessionToken)
    sessionToken = tonumber(sessionToken)
    if not sessionToken or sessionToken <= 0 then return false end
    local route = Game.IsSingleplayer and AI_NPC.TextToSpeech.TTSHelper or
        (SERVER and AI_NPC.TextToSpeech.SendOgg or nil)
    if not route or not route.CancelAutonomousSpeech then return false end
    local ok, result = pcall(route.CancelAutonomousSpeech, sessionToken)
    return ok and result == true
end

function AI_NPC.TextToSpeech.CancelAllAutonomousSpeech()
    local route = Game.IsSingleplayer and AI_NPC.TextToSpeech.TTSHelper or
        (SERVER and AI_NPC.TextToSpeech.SendOgg or nil)
    if not route or not route.CancelAllAutonomousSpeech then return false end
    local ok, result = pcall(route.CancelAllAutonomousSpeech)
    return ok and result == true
end

-- Generates a sound effect from a text prompt and sends it to multiplayer clients.
function AI_NPC.TextToSpeech.GenerateSoundAndPlayAsync(text, character, duration)
    if not SERVER then return end
    if not AI_NPC.Config.EnableAPI or not AI_NPC.Config.EnableTextToSoundEffects then return end

    local characterDirectory = SaveData.GetCharacterSaveDirectory(character)
    if not characterDirectory then return end

    local SFXProvider = AI_NPC.AI_Providers.CreateForPurpose("soundfx")
    local req, err = SFXProvider:PrepareRequest({ text = text, duration_seconds = duration })
    if not req then
        Utils.PrintErrorText(err or "Unable to prepare sfx request.")
        return
    end

    local responseSpec = normalizeResponseSpec(req, SFXProvider)
    local filename = makeUniqueAudioPath(characterDirectory, responseSpec.extension)

    Networking.HttpPost(req.endpoint, function(response, statusCode)
        if not statusSucceeded(statusCode) then
            deleteFileIfPresent(filename)
            Utils.PrintErrorText("Sound effect request failed (HTTP " .. tostring(statusCode or "unknown") .. ").")
            return
        end
        if responseSpec.mode ~= "binary" or not responseHasContent(response, responseSpec, filename)
            or not savedFilePresent(filename) then
            deleteFileIfPresent(filename)
            Utils.PrintErrorText("Sound effect API returned no playable audio.")
            return
        end

        if AI_NPC.TextToSpeech.SendOgg then
            AI_NPC.TextToSpeech.SendOgg.ConvertAudioToOggAndSendToClients(
				character, filename, false, AI_NPC.Config.DebugTTS, false, 1.0)
        end
    end, req.body, req.content_type, req.headers, filename)
end
