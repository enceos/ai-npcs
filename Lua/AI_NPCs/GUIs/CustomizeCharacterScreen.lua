--[[
    CustomizeCharacterScreen - Screen for customizing a character's profile and TTS voice.
--]]

AI_NPC.CustomizeCharacterScreen = AI_NPC.CustomizeCharacterScreen or {}

local Profiles = AI_NPC.Profiles
local AI_Providers = AI_NPC.AI_Providers
local Utils = AI_NPC.Utils

-- For closing the debug console after typing the command.
local DebugConsole = LuaUserData.CreateStatic('Barotrauma.DebugConsole')

local MSG_OPEN        = "AI_NPC.OpenCustomizeCharacterScreen"
local MSG_APPLY       = "AI_NPC.ApplyCustomizeCharacterScreen"
local MSG_REQUEST     = "AI_NPC.RequestCustomizeCharacterScreen"

local function roundToStep(value, step)
    local inv = 1.0 / step
    return math.floor(value * inv + 0.5) / inv
end

-- GUI code only runs client-side.
if CLIENT then
    function AI_NPC.CustomizeCharacterScreen.GenerateRandomDescription(character)
        local role, use_skill = Utils.GetRole(character)
        local personality = Profiles.GetPersonalityKey(character)
        if personality == "" then return "", "" end
        local description, style = Profiles.GetRandomProfile(personality, role, character.IsOnPlayerTeam, true)
        return description, style
    end

    local dialogRoot = nil
    local selectedVoiceId = nil
    local selectedDescText = nil
    local pendingRefreshDraft = nil
    local discardRefreshCharacterId = nil
    local escapeWasDown = false
    local previousPreventPauseMenuToggle = false
    local hasPreviousPreventPauseMenuToggle = false

    -- Preserve the prior GUI state so closing this dialog does not affect other overlays.
    local function setPauseMenuSuppression(suppress)
        local guiStatic = GUI and GUI.GUI
        if guiStatic == nil then return end

        if suppress then
            if not hasPreviousPreventPauseMenuToggle then
                previousPreventPauseMenuToggle = guiStatic.PreventPauseMenuToggle
                hasPreviousPreventPauseMenuToggle = true
            end
            guiStatic.PreventPauseMenuToggle = true
            return
        end

        if hasPreviousPreventPauseMenuToggle then
            guiStatic.PreventPauseMenuToggle = previousPreventPauseMenuToggle
            hasPreviousPreventPauseMenuToggle = false
        end
    end

    Hook.Patch("Barotrauma.GameScreen", "AddToGUIUpdateList", function()
        if dialogRoot and dialogRoot.Visible then
            dialogRoot.AddToGUIUpdateList(false, 1)
        end
    end)
 
    local function closeDialog()
        if dialogRoot ~= nil then
            if dialogRoot.RemoveFromGUIUpdateList then
                dialogRoot:RemoveFromGUIUpdateList(true)
            else
                dialogRoot.Visible = false
            end
            if dialogRoot.RectTransform then
                dialogRoot.RectTransform.Parent = nil
            end
            dialogRoot = nil
        end
        if pendingRefreshDraft then
            -- A late multiplayer refresh response must not reopen a dialog the user closed.
            discardRefreshCharacterId = pendingRefreshDraft.characterId
        end
        pendingRefreshDraft = nil
        setPauseMenuSuppression(false)
    end

    -- Poll Escape on the game update so it behaves as Cancel without toggling the pause menu.
    Hook.Patch("Barotrauma.GameScreen", "Update", function()
        local escapeDown = PlayerInput.KeyDown(Keys.Escape)
        local escapeHit = escapeDown and not escapeWasDown
        escapeWasDown = escapeDown

        if dialogRoot ~= nil and escapeHit then
            closeDialog()
        end
    end, Hook.HookMethodType.After)

    local function openDialog(
        character,
        providedVoices,
        voiceSpeedRange,
        currentVoiceId,
        currentDescription,
        currentAliases,
        currentStyle,
        currentSpeed,
        currentInstructions
    )
        if DebugConsole and DebugConsole.IsOpen then
            DebugConsole.Toggle()
        end

        closeDialog()

        -- Normalise current values / defaults.
        currentVoiceId      = tostring(currentVoiceId or "")
        currentDescription  = currentDescription  or ""
        currentAliases      = currentAliases      or ""
        currentStyle        = currentStyle        or ""
        currentSpeed        = tonumber(currentSpeed) or 1.0
        currentInstructions = currentInstructions or ""

        if currentSpeed < voiceSpeedRange.min then currentSpeed = voiceSpeedRange.min end
        if currentSpeed > voiceSpeedRange.max then currentSpeed = voiceSpeedRange.max end

        local activeTTSProvider = AI_Providers.CreateForPurpose("tts")
        local providerMeta = activeTTSProvider and activeTTSProvider.Meta or {}
        local providerName = tostring(providerMeta.displayName or providerMeta.id or "TTS unavailable")
        local ttsControls = type(providerMeta.ttsControls) == "table" and providerMeta.ttsControls or {}
        local speedSupported = ttsControls.speed ~= false
        local instructionsSupported = ttsControls.instructions ~= false

        local voices = {}
        local voiceById = {}
        local availableVoiceIds = {}
        local customVoiceItem = "__AI_NPC_CUSTOM_VOICE_ITEM__"
        local updatingVoiceSelection = false
        local updatingVoiceIdBox = false

        selectedVoiceId  = currentVoiceId
        selectedDescText = ""

        dialogRoot = GUI.Frame(GUI.RectTransform(Vector2(1, 1)), nil)
        dialogRoot.CanBeFocused = false

        -- Keep the established window width; scrolling handles compact resolutions.
        local window = GUI.Frame(
            GUI.RectTransform(Vector2(0.40, 0.82), dialogRoot.RectTransform, GUI.Anchor.Center),
            "GUIFrame"
        )

        -- Keep the title and actions fixed while the form scrolls independently.
        local title = GUI.TextBlock(
            GUI.RectTransform(Vector2(0.95, 0.05), window.RectTransform, GUI.Anchor.TopCenter),
            "Customize NPC: " .. tostring(character.Name),
            nil, nil,
            GUI.Alignment.Center
        )
        title.CanBeFocused = false
        title.textScale = 1.15

        local formList = GUI.ListBox(
            GUI.RectTransform(Vector2(0.95, 0.80), window.RectTransform, GUI.Anchor.Center)
        )
        local formContent = formList.Content.RectTransform
        local helperTextColor = Color(169, 212, 187)

        local function addSpacer(height)
            local spacer = GUI.TextBlock(
                GUI.RectTransform(Vector2(1.0, height), formContent),
                "",
                nil, nil,
                GUI.Alignment.CenterLeft
            )
            spacer.CanBeFocused = false
            return spacer
        end

        -- Match the framed section headings used by the AI NPCs settings menu.
        local function addSectionHeader(text, addTopSpacer)
            if addTopSpacer then addSpacer(0.03) end

            local headerFont = GUIStyle and GUIStyle.SubHeadingFont or nil
            local frame = GUI.Frame(
                GUI.RectTransform(Vector2(1.0, 0.048), formContent),
                "GUIFrame"
            )
            frame.CanBeFocused = false

            local header = GUI.TextBlock(
                GUI.RectTransform(Vector2(1.0, 1.0), frame.RectTransform),
                string.upper(text),
                nil, headerFont,
                GUI.Alignment.Center
            )
            header.CanBeFocused = false
            header.textScale = headerFont and 1.0 or 1.25
            return frame
        end

        addSectionHeader("Profile", false)

        -- Character Description
        local charDescHeader = GUI.LayoutGroup(
            GUI.RectTransform(Vector2(1.0, 0.065), formContent),
            nil
        )
        charDescHeader.isHorizontal    = true
        charDescHeader.AbsoluteSpacing = 6

        local charDescLabel = GUI.TextBlock(
            GUI.RectTransform(Vector2(0.90, 1.0), charDescHeader.RectTransform),
            "Character Description",
            nil, nil,
            GUI.Alignment.CenterLeft
        )
        charDescLabel.CanBeFocused = false

        -- Compact dice button randomizes both the description and speaking style.
        local diceRT = GUI.RectTransform(
            Point(32, 32),
            charDescHeader.RectTransform
        )

        local randomDescButton = GUI.Button(
            diceRT,
            "",
            GUI.Alignment.Center,
            "RandomizeButton"
        )
        randomDescButton.ToolTip = "Randomize Description/Style"

        local charDescBox = AI_NPC.MultiLineTextBox(formContent, tostring(currentDescription), 0.20)

        -- Aliases and nicknames
        local aliasesLabel = GUI.TextBlock(
            GUI.RectTransform(Vector2(1.0, 0.04), formContent),
            "Aliases and nicknames separated by a comma",
            nil, nil,
            GUI.Alignment.BottomLeft
        )
        aliasesLabel.CanBeFocused = false

        local aliasesBox = GUI.TextBox(
            GUI.RectTransform(Vector2(1.0, 0.052), formContent),
            tostring(currentAliases)
        )
        aliasesBox.ToolTip =
            "Use short, unique names that are not common words. Avoid professions, crew groups, and aliases used by another bot. Do not include !."

        -- Speaking Style
        local styleLabel = GUI.TextBlock(
            GUI.RectTransform(Vector2(1.0, 0.04), formContent),
            "Speaking Style",
            nil, nil,
            GUI.Alignment.BottomLeft
        )
        styleLabel.CanBeFocused = false

        local styleBox = GUI.TextBox(
            GUI.RectTransform(Vector2(1.0, 0.052), formContent),
            tostring(currentStyle)
        )

        -- Wire up the randomize button now that we have both description and style controls.
        if randomDescButton ~= nil then
            randomDescButton.OnClicked = function()
                local newDesc, newStyle = AI_NPC.CustomizeCharacterScreen.GenerateRandomDescription(character)

                if newDesc ~= nil then
                    charDescBox.Text = tostring(newDesc)
                end
                if newStyle ~= nil then
                    styleBox.Text = tostring(newStyle)
                end

                return true
            end
        end

        addSectionHeader("Voice", true)

        -- Keep provider identity and voice refresh visible in one compact row.
        local providerStatusRow = GUI.LayoutGroup(
            GUI.RectTransform(Vector2(1.0, 0.052), formContent),
            nil
        )
        providerStatusRow.isHorizontal = true
        providerStatusRow.AbsoluteSpacing = 6

        local providerStatusText = GUI.TextBlock(
            GUI.RectTransform(Vector2(0.70, 1.0), providerStatusRow.RectTransform),
            providerName .. " · loading voices...",
            nil, nil,
            GUI.Alignment.CenterLeft
        )
        providerStatusText.CanBeFocused = false
        providerStatusText.TextColor = helperTextColor

        local refreshVoicesButton = GUI.Button(
            GUI.RectTransform(Vector2(0.30, 1.0), providerStatusRow.RectTransform),
            "Refresh Voices",
            GUI.Alignment.Center,
            "GUIButton"
        )
        refreshVoicesButton.ToolTip = Game.IsSingleplayer and
            "Request the current voice list from the selected TTS provider." or
            "Ask the server to refresh the selected TTS provider's voice list."

        -- Voice Dropdown
        local voiceLabel = GUI.TextBlock(
            GUI.RectTransform(Vector2(1.0, 0.04), formContent),
            "Voice",
            nil, nil,
            GUI.Alignment.BottomLeft
        )
        voiceLabel.CanBeFocused = false

        local dd = GUI.DropDown(
            GUI.RectTransform(Vector2(1.0, 0.052), formContent),
            "Choose voice...",
            6,
            nil,
            false
        )
        dd.MustSelectAtLeastOne = true

        -- The exact voice ID remains editable for servers that cannot enumerate their voices.
        local voiceIdLabel = GUI.TextBlock(
            GUI.RectTransform(Vector2(1.0, 0.04), formContent),
            "Voice ID (editable)",
            nil, nil,
            GUI.Alignment.BottomLeft
        )
        voiceIdLabel.CanBeFocused = false

        local voiceIdBox = GUI.TextBox(
            GUI.RectTransform(Vector2(1.0, 0.052), formContent),
            currentVoiceId,
            nil, nil,
            GUI.Alignment.CenterLeft
        )
        voiceIdBox.ToolTip =
            "Enter the exact voice name, filename, speaker ID, or voice reference expected by the TTS server."

        -- Voice Description
        local desc = GUI.TextBlock(
            GUI.RectTransform(Vector2(1.0, 0.08), formContent),
            "Loading voices...",
            nil, nil,
            GUI.Alignment.TopLeft
        )
        desc.CanBeFocused       = false
        desc.Wrap               = true
        desc.AutoScaleHorizontal = false
        desc.AutoScaleVertical   = false
        desc.TextColor           = helperTextColor

        -- Voice Speed Slider
        local speedLabel = GUI.TextBlock(
            GUI.RectTransform(Vector2(1.0, 0.04), formContent),
            string.format("Base Voice Speed (%.2f - %.2f)", voiceSpeedRange.min, voiceSpeedRange.max),
            nil, nil,
            GUI.Alignment.BottomLeft
        )
        speedLabel.CanBeFocused = false

        local speedRow = GUI.LayoutGroup(
            GUI.RectTransform(Vector2(1.0, 0.052), formContent),
            nil
        )
        speedRow.isHorizontal = true
        speedRow.AbsoluteSpacing = 6

        local speedSlider = GUI.ScrollBar(
            GUI.RectTransform(Vector2(0.76, 1.0), speedRow.RectTransform),
            0.1,       -- barSize
            nil,       -- color
            "GUISlider",        -- style (default frame/handle styling)
            true       -- isHorizontal
        )

        -- Configure slider numeric range and step.
        speedSlider.Range     = Vector2(voiceSpeedRange.min, voiceSpeedRange.max)
        speedSlider.StepValue = 0.05
        speedSlider.BarScrollValue = currentSpeed
        speedSlider.ToolTip = string.format("x%.2f", speedSlider.BarScrollValue)

        -- Keep the selected speed visible without requiring the slider tooltip.
        local speedValue = GUI.TextBlock(
            GUI.RectTransform(Vector2(0.22, 1.0), speedRow.RectTransform),
            string.format("x%.2f", speedSlider.BarScrollValue),
            nil, nil,
            GUI.Alignment.Center
        )
        speedValue.CanBeFocused = false

        -- Update both the tooltip and persistent value while the slider moves.
        speedSlider.OnMoved = function(scrollBar, _)
            speedSlider.ToolTip = string.format("x%.2f", scrollBar.BarScrollValue)
            speedValue.Text = speedSlider.ToolTip
            return true
        end
        speedSlider.OnReleased = function(scrollBar, _)
            speedSlider.ToolTip = string.format("x%.2f", scrollBar.BarScrollValue)
            speedValue.Text = speedSlider.ToolTip
            return true
        end

        -- Voice Instructions
        local instrLabel = GUI.TextBlock(
            GUI.RectTransform(Vector2(1.0, 0.04), formContent),
            "Base Voice Instructions",
            nil, nil,
            GUI.Alignment.BottomLeft
        )
        instrLabel.CanBeFocused = false

        local instrHint = GUI.TextBlock(
            GUI.RectTransform(Vector2(1.0, 0.035), formContent),
            "Only supported with some models/providers.",
            nil, nil,
            GUI.Alignment.CenterLeft
        )
        instrHint.CanBeFocused = false
        instrHint.TextColor = helperTextColor

        local instrBox = AI_NPC.MultiLineTextBox(formContent, tostring(currentInstructions), 0.14)

        -- Unsupported controls stay visible for layout consistency, but are dimmed
        -- and non-interactive so their saved values survive a later provider switch.
        speedLabel.Enabled = speedSupported
        speedRow.Enabled = speedSupported
        speedSlider.Enabled = speedSupported
        speedValue.Enabled = speedSupported
        instrLabel.Enabled = instructionsSupported
        instrHint.Enabled = instructionsSupported
        instrBox.Enabled = instructionsSupported
        if not speedSupported then
            local message = providerName .. " does not support voice speed."
            speedLabel.ToolTip = message
            speedRow.ToolTip = message
        end
        if not instructionsSupported then
            instrHint.Text = "Not supported by " .. providerName .. "."
            local message = providerName .. " does not support voice instructions."
            instrLabel.ToolTip = message
            instrHint.ToolTip = message
            instrBox.ToolTip = message
        end

        -- Apply and Cancel remain available even when the form is scrolled.
        local btnRow = GUI.LayoutGroup(
            GUI.RectTransform(Vector2(0.95, 0.075), window.RectTransform, GUI.Anchor.BottomCenter),
            nil
        )
        btnRow.isHorizontal   = true
        btnRow.AbsoluteSpacing = 6

        local applyBtn = GUI.Button(
            GUI.RectTransform(Vector2(0.5, 1.0), btnRow.RectTransform),
            "Apply",
            GUI.Alignment.Center,
            "GUIButton"
        )

        local cancelBtn = GUI.Button(
            GUI.RectTransform(Vector2(0.5, 1.0), btnRow.RectTransform),
            "Cancel",
            GUI.Alignment.Center,
            "GUIButton"
        )

        -- Apply Button Clicked
        applyBtn.OnClicked = function()
            -- Read values from UI.
            local newDescription  = charDescBox and charDescBox.Text or currentDescription
            local newAliases      = Profiles.NormalizeAliases(
                aliasesBox and aliasesBox.Text or currentAliases)
            local newStyle        = styleBox   and styleBox.Text   or currentStyle
            local newInstructions = instrBox   and instrBox.Text   or currentInstructions
            local newVoiceId      = Utils.TrimSurroundingWhitespace(
                voiceIdBox and voiceIdBox.Text or selectedVoiceId or "")
            selectedVoiceId       = newVoiceId

            -- Read speed and make sure it's within valid range.
            local newSpeed = speedSlider.BarScrollValue or currentSpeed
            if newSpeed < voiceSpeedRange.min then newSpeed = voiceSpeedRange.min end
            if newSpeed > voiceSpeedRange.max then newSpeed = voiceSpeedRange.max end
            newSpeed = roundToStep(newSpeed, 0.05)

            if Game.IsSingleplayer then
                -- Apply directly in singleplayer.
                Profiles.SetProfile(
                    character,
                    newDescription,
                    newStyle,
                    newVoiceId,
                    newSpeed,
                    newInstructions,
                    newAliases
                )
            else
                -- In Multiplayer, send all data to server so that it can write it to character profile.
                local netMsg = Networking.Start(MSG_APPLY)
                netMsg.WriteUInt16(character.ID)
                netMsg.WriteString(newDescription or "")
                netMsg.WriteString(newStyle or "")
                netMsg.WriteString(newVoiceId)
                netMsg.WriteString(tostring(newSpeed))
                netMsg.WriteString(newInstructions or "")
                netMsg.WriteString(newAliases or "")
                Networking.Send(netMsg)
            end

            closeDialog()
            return true
        end

        -- Cancel Button Clicked
        cancelBtn.OnClicked = function()
            closeDialog()
            return true
        end

        -- Set the voice description helper.
        local function setDescFor(id)
            local sid = tostring(id or "")
            local voice = voiceById[sid]
            if voice then
                selectedDescText = voice.Description or ""
            elseif sid == "" then
                selectedDescText = "No voice."
            else
                selectedDescText = "Saved/custom voice ID; not currently reported by the TTS server."
            end
            desc.Text = selectedDescText
        end

        local function selectDropDownForId(id)
            local sid = tostring(id or "")
            local item = availableVoiceIds[sid] and sid or customVoiceItem
            updatingVoiceSelection = true
            pcall(function() dd.SelectItem(item) end)
            updatingVoiceSelection = false
        end

        -- Selecting a discovered voice copies its exact server value into the editable field.
        dd.OnSelected = function(_, userData)
            if updatingVoiceSelection then return true end

            if userData ~= customVoiceItem then
                selectedVoiceId = tostring(userData or "")
                updatingVoiceIdBox = true
                voiceIdBox.Text = selectedVoiceId
                updatingVoiceIdBox = false
            else
                selectedVoiceId = Utils.TrimSurroundingWhitespace(voiceIdBox.Text or "")
            end
            setDescFor(selectedVoiceId)
            return true
        end

        voiceIdBox.OnTextChangedDelegate = function(component)
            if updatingVoiceIdBox then return end
            selectedVoiceId = Utils.TrimSurroundingWhitespace(component.Text or "")
            setDescFor(selectedVoiceId)
            selectDropDownForId(selectedVoiceId)
        end

        -- Populate dropdown after voices are loaded.
        local function onVoicesLoaded(v)
            updatingVoiceSelection = true
            local ok, err = pcall(function()
                voices = type(v) == "table" and v or {}
                voiceById = {}
                availableVoiceIds = {}
                local discoveredCount = 0
                dd.ClearChildren()

                -- Every provider supports the empty value as the mod's explicit no-voice option.
                local noneVoice = { Id = "", Name = "None", Description = "No voice." }
                dd.AddItem(noneVoice.Name, noneVoice.Id)
                voiceById[noneVoice.Id] = noneVoice
                availableVoiceIds[noneVoice.Id] = true

                for _, voice in ipairs(voices) do
                    local id = tostring(voice.Id or "")
                    if id ~= "" and not availableVoiceIds[id] then
                        dd.AddItem(voice.Name or id, id)
                        voiceById[id] = voice
                        availableVoiceIds[id] = true
                        discoveredCount = discoveredCount + 1
                    end
                end

                -- Keep an existing custom choice visible even when discovery no longer reports it.
                if selectedVoiceId ~= "" and not availableVoiceIds[selectedVoiceId] then
                    local savedVoice = {
                        Id = selectedVoiceId,
                        Name = selectedVoiceId .. " (saved/custom)",
                        Description = "Saved/custom voice ID; not currently reported by the TTS server.",
                    }
                    dd.AddItem(savedVoice.Name, savedVoice.Id)
                    voiceById[savedVoice.Id] = savedVoice
                    availableVoiceIds[savedVoice.Id] = true
                end

                dd.AddItem("Custom / entered voice ID...", customVoiceItem)

                -- Preserve the current selection; a new profile starts explicitly at None.
                selectedVoiceId = tostring(selectedVoiceId or "")
                pcall(function() dd.SelectItem(selectedVoiceId) end)

                setDescFor(selectedVoiceId)
                if discoveredCount > 0 then
                    providerStatusText.Text = providerName .. " · " .. tostring(discoveredCount) ..
                        (discoveredCount == 1 and " voice" or " voices")
                else
                    providerStatusText.Text = providerName .. " · no voices reported; manual ID available"
                end
            end)
            updatingVoiceSelection = false
            refreshVoicesButton.Enabled = activeTTSProvider ~= nil and
                type(activeTTSProvider.LoadVoices) == "function"

            if not ok then
                Utils.PrintErrorText("[CustomizeCharacterScreen] onVoicesLoaded error: " .. tostring(err))
                desc.Text = "Failed to load voices."
                providerStatusText.Text = providerName .. " · voice refresh failed"
            end
        end

        refreshVoicesButton.Enabled = activeTTSProvider ~= nil and
            type(activeTTSProvider.LoadVoices) == "function"
        refreshVoicesButton.OnClicked = function()
            if not refreshVoicesButton.Enabled then return true end
            refreshVoicesButton.Enabled = false
            providerStatusText.Text = providerName .. " · refreshing voices..."

            if Game.IsSingleplayer then
                local ok, err = pcall(function()
                    activeTTSProvider:LoadVoices(onVoicesLoaded)
                end)
                if not ok then
                    Utils.PrintErrorText("[CustomizeCharacterScreen] voice refresh error: " .. tostring(err))
                    providerStatusText.Text = providerName .. " · voice refresh failed"
                    refreshVoicesButton.Enabled = true
                end
                return true
            end

            -- Preserve the unsaved form while the existing open-message protocol
            -- asks the server to rebuild and resend its voice list.
            pendingRefreshDraft = {
                characterId = character.ID,
                voiceId = Utils.TrimSurroundingWhitespace(voiceIdBox.Text or ""),
                description = charDescBox.Text or "",
                aliases = aliasesBox.Text or "",
                style = styleBox.Text or "",
                speed = speedSlider.BarScrollValue or currentSpeed,
                instructions = instrBox.Text or "",
            }
            if not AI_NPC.CustomizeCharacterScreen.RequestOpenFromClient(character) then
                pendingRefreshDraft = nil
                providerStatusText.Text = providerName .. " · server refresh unavailable"
                refreshVoicesButton.Enabled = true
            end
            return true
        end

        -- Load the voices.
        -- If they were provided by the server, load them from that.
        if providedVoices ~= nil then
            local ok, err2 = pcall(function()
                onVoicesLoaded(providedVoices)
            end)
            if not ok then
                Utils.PrintErrorText("[CustomizeCharacterScreen] onVoicesLoaded (provided) error: " .. tostring(err2))
                desc.Text = "Failed to load voices."
            end
        else
            -- If they weren't provided by a server, that means we're in Singleplayer and can load them directly.
            if activeTTSProvider then
                activeTTSProvider:LoadVoices(onVoicesLoaded)
            else
                desc.Text = "Failed to create TTS provider."
                providerStatusText.Text = "TTS provider unavailable"
            end
        end

        -- Snapshot the key state and suppress the vanilla pause toggle for this dialog's lifetime.
        escapeWasDown = PlayerInput.KeyDown(Keys.Escape)
        setPauseMenuSuppression(true)
    end

    -- Client function for receiving all the data from the server and opening the screen.
    Networking.Receive(MSG_OPEN, function(netMsg)
        local characterID         = netMsg.ReadUInt16()
        local currentVoiceId      = netMsg.ReadString()
        local currentDescription  = netMsg.ReadString()
        local currentStyle        = netMsg.ReadString()
        local currentSpeedStr     = netMsg.ReadString()
        local currentInstructions = netMsg.ReadString()
        local currentAliases      = netMsg.ReadString()
        local minSpeedStr         = netMsg.ReadString()
        local maxSpeedStr         = netMsg.ReadString()

        local count  = netMsg.ReadUInt16()
        local voices = {}
        for i = 1, count do
            local id    = netMsg.ReadString()
            local name  = netMsg.ReadString()
            local vdesc = netMsg.ReadString()
            table.insert(voices, { Id = id, Name = name, Description = vdesc })
        end

        local character = Entity.FindEntityByID(characterID)
        if character == nil then return end

        if discardRefreshCharacterId ~= nil and
            tonumber(discardRefreshCharacterId) == tonumber(characterID) then
            discardRefreshCharacterId = nil
            return
        end

        local draft = pendingRefreshDraft
        if draft and tonumber(draft.characterId) == tonumber(characterID) then
            currentVoiceId = tostring(draft.voiceId or currentVoiceId)
            currentDescription = tostring(draft.description or currentDescription)
            currentAliases = tostring(draft.aliases or currentAliases)
            currentStyle = tostring(draft.style or currentStyle)
            currentSpeedStr = tostring(draft.speed or currentSpeedStr)
            currentInstructions = tostring(draft.instructions or currentInstructions)
            pendingRefreshDraft = nil
        end

        local currentSpeed = tonumber(currentSpeedStr) or 1.0
        local speedRange = { min = tonumber(minSpeedStr), max = tonumber(maxSpeedStr) }

        openDialog(
            character,
            voices,
            speedRange,
            currentVoiceId,
            currentDescription,
            currentAliases,
            currentStyle,
            currentSpeed,
            currentInstructions
        )
    end)

    -- Singleplayer function for getting the data and opening the screen.
    function AI_NPC.CustomizeCharacterScreen.OpenLocal(character)
        local currentVoiceId      = ""
        local currentDescription  = ""
        local currentAliases      = ""
        local currentStyle        = ""
        local currentSpeed        = 1.0
        local currentInstructions = ""

        local profile = Profiles.GetCharacterProfile(character)
        if not profile then
            profile = Profiles.AssignProfile(character, false)
        end

        if profile then
            currentVoiceId      = tostring(profile.Voice or "")
            currentDescription  = profile.Description       or ""
            currentAliases      = profile.Aliases           or ""
            currentStyle        = profile.Style             or ""
            currentSpeed        = tonumber(profile.VoiceSpeed) or 1.0
            currentInstructions = profile.VoiceInstructions or ""
        end

        local TTSProvider = AI_Providers.CreateForPurpose("tts")
        local speedMin, speedMax = TTSProvider:GetVoiceSpeedRange()

        openDialog(
            character,
            nil, -- openDialog will load the voices locally.
            { min = speedMin, max = speedMax },
            currentVoiceId,
            currentDescription,
            currentAliases,
            currentStyle,
            currentSpeed,
            currentInstructions
        )
    end

    function AI_NPC.CustomizeCharacterScreen.RequestOpenFromClient(character)
        if not Game.IsMultiplayer or not Game.Client or not Game.Client.IsServerOwner then
            return false
        end
        if character == nil then return false end

        local netMsg = Networking.Start(MSG_REQUEST)
        netMsg.WriteUInt16(character.ID)
        Networking.Send(netMsg)
        return true
    end
end

-- Server functions for multiplayer.
if SERVER then
    -- Server received client request to apply changes.
    -- Write all the data to the character's profile.
    Networking.Receive(MSG_APPLY, function(netMsg, client)
        -- Only server owner can apply the changes.
        local isOwner = client and (client.Connection == Game.Server.OwnerConnection)
        if not isOwner then return end

        local characterID  = netMsg.ReadUInt16()
        local description  = netMsg.ReadString()
        local style        = netMsg.ReadString()
        local voiceId      = netMsg.ReadString()
        local speedStr     = netMsg.ReadString()
        local instructions = netMsg.ReadString()
        local aliases      = netMsg.ReadString()

        local character = Entity.FindEntityByID(characterID)
        if character == nil then return end

        local TTSProvider = AI_Providers.CreateForPurpose("tts")
        local speedMin, speedMax = TTSProvider:GetVoiceSpeedRange()

        local speed = tonumber(speedStr) or 1.0
        if speed < speedMin then speed = speedMin end
        if speed > speedMax then speed = speedMax end
        speed = roundToStep(speed, 0.05)

        Profiles.SetProfile(
            character,
            description,
            style,
            voiceId,
            speed,
            instructions,
            aliases
        )
    end)

    -- Server received client request to open the screen.
    function AI_NPC.CustomizeCharacterScreen.RequestOpen(client, character)
        if client == nil or character == nil then return end
        if not client.Connection then return end

        -- Only server owner can open the dialog.
        local isOwner = client.Connection == Game.Server.OwnerConnection
        if not isOwner then return end

        -- Gather current profile data on the server.
        local currentVoiceId      = ""
        local currentDescription  = ""
        local currentAliases      = ""
        local currentStyle        = ""
        local currentSpeed        = 1.0
        local currentInstructions = ""

        local profile = Profiles.GetCharacterProfile(character)
        if not profile then profile = Profiles.AssignProfile(character, false) end
        if profile then
            currentVoiceId      = tostring(profile.Voice or "")
            currentDescription  = profile.Description       or ""
            currentAliases      = profile.Aliases           or ""
            currentStyle        = profile.Style             or ""
            currentSpeed        = tonumber(profile.VoiceSpeed) or 1.0
            currentInstructions = profile.VoiceInstructions or ""
        end

        local TTSProvider = AI_Providers.CreateForPurpose("tts")
        if TTSProvider == nil then
            return
        end

        local speedMin, speedMax = TTSProvider:GetVoiceSpeedRange()

        -- Wait for the server to pull the list of voices before sending everything to client.
        TTSProvider:LoadVoices(function(voices)
            voices = voices or {}

            local netMsg = Networking.Start(MSG_OPEN)
            netMsg.WriteUInt16(character.ID)
            netMsg.WriteString(currentVoiceId)
            netMsg.WriteString(currentDescription)
            netMsg.WriteString(currentStyle)
            netMsg.WriteString(tostring(currentSpeed))
            netMsg.WriteString(currentInstructions)
            netMsg.WriteString(currentAliases)
            netMsg.WriteString(tostring(speedMin))
            netMsg.WriteString(tostring(speedMax))

            netMsg.WriteUInt16(#voices)
            for _, v in ipairs(voices) do
                netMsg.WriteString(tostring(v.Id or ""))
                netMsg.WriteString(tostring(v.Name or ""))
                netMsg.WriteString(tostring(v.Description or ""))
            end

            Networking.Send(netMsg, client.Connection)
        end)
    end

    Networking.Receive(MSG_REQUEST, function(netMsg, client)
        if client == nil or client.Connection ~= Game.Server.OwnerConnection then return end

        local characterID = netMsg.ReadUInt16()
        local character = Entity.FindEntityByID(characterID)
        if character == nil or
            not character.IsHuman or
            not character.IsOnPlayerTeam then
            return
        end

        AI_NPC.CustomizeCharacterScreen.RequestOpen(client, character)
    end)
end
