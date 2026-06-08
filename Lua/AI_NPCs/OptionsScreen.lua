--[[
	OptionsScreen - GUI screen for editing config settings.
--]]

LuaUserData.RegisterType('Barotrauma.GameMain')
GameMain = LuaUserData.CreateStatic('Barotrauma.GameMain')

AI_NPC.Globals.CachedModels = AI_NPC.Globals.CachedModels or {}
local Utils = AI_NPC.Utils
local AI_Providers = AI_NPC.AI_Providers

-- Server only needs these networking events for sending/receiving configuration data.
if SERVER then 
	-- If the client opens the Options Screen, send it the latest copy of the configuration file.
	Networking.Receive("clientOpenedOptionsScreen", function (message, client)
		if client.Connection == Game.Server.OwnerConnection then
			local configMessage = Networking.Start("receiveConfigFromServer")
			configMessage.WriteString(json.serialize(AI_NPC.Config))
			Networking.Send(configMessage, client.Connection)
		end
	end)

	-- If the client has sent an updated configuration file, load it and overwrite the current one.
	Networking.Receive("loadConfigFromClient", function (message, client)
		if client.Connection == Game.Server.OwnerConnection then
			local config = message.ReadString()

			local success, info = pcall(json.parse, config)
			if success then
				-- If the config file is coming from the server owner, use it as-is.
				AI_NPC.Config = info
				File.Write(AI_NPC.ConfigPath, json.serialize(info))
			end
		end
	end)
	
	-- If the client has requested for the config to be reverted to default, use the default config from the server and send it to the client.
	Networking.Receive("resetConfig", function (message, client)
		if client.Connection == Game.Server.OwnerConnection then
			AI_NPC.Config, AI_NPC.ConfigDescription, AI_NPC.ConfigType = dofile(AI_NPC.Path .. "/Lua/defaultconfig.lua")
			AI_NPC.DefaultConfig = AI_NPC.Config
			File.Write(AI_NPC.ConfigPath, json.serialize(AI_NPC.Config))

			-- Send the new config to the client.
			local configMessage = Networking.Start("receiveConfigFromServer")
			configMessage.WriteString(json.serialize(AI_NPC.Config))

			Networking.Send(configMessage, client.Connection)
		end
	end)

	-- Do not need to load anything else for the server.
	return 
end

local function FormatConfigLabel(input)
    -- Insert space between lowercase letter followed by uppercase (e.g., PromptInstructions → Prompt Instructions)
    input = input:gsub("(%l)(%u)", "%1 %2")

    -- Insert space between all-uppercase acronym and next capitalized word (e.g., APIKey → API Key)
    input = input:gsub("(%u)(%u%l)", "%1 %2")

    return input
end

-- Build a configKey -> purpose map from Base's shared mapping
local function BuildConfigKeyToPurpose()
    local map = {}
    local p2k = AI_NPC.AI_Providers and AI_NPC.AI_Providers.PurposeToEndpointConfigKey
    if not p2k then return map end

    for purpose, key in pairs(p2k) do
        -- Prefer chat over vision when both map to APIEndpoint
        if key == "APIEndpoint" then
            if purpose == "chat" then map[key] = "chat" end
        else
            map[key] = map[key] or purpose
        end
    end
    return map
end

local CONFIGKEY_TO_PURPOSE = BuildConfigKeyToPurpose()

local function IsEndpointConfigKey(configKey)
    return CONFIGKEY_TO_PURPOSE[configKey] ~= nil
end

local function GetProvidersForPurpose(purpose)
    local items = {}
    for id, Provider in pairs(AI_NPC.AI_Providers or {}) do
        if type(Provider) == "table" and Provider.Meta and Provider.Meta.id ~= "Base" then
            local meta = Provider.Meta
            local supported =
                (meta.capabilities and meta.capabilities[purpose] == true) or
                (meta.endpoints and meta.endpoints[purpose] ~= nil)

            if supported then
                table.insert(items, { id = id, name = meta.displayName or id })
            end
        end
    end
    table.sort(items, function(a, b) return a.name < b.name end)
    return items
end


local function InferProviderId(purpose, endpoint)
    return AI_NPC.AI_Providers.GetProviderIdForEndpoint(purpose, endpoint) or "OpenAICompatible"
end

local function GetProviderMeta(providerId)
    local p = AI_NPC.AI_Providers and AI_NPC.AI_Providers[providerId]
    return p and p.Meta or nil
end

-- Temporary config copy that gets edited in-memory and then applied.
-- If client to a server, this will be sent to the server.
-- If singleplayer, this just gets written to the config file path.
local TemporaryConfigCopy = {}

-- menu frame
local menu = nil
local configButton = nil

-- returns the children of a component
local function GetChildren(comp)
    local tbl = {}
    for value in comp.GetAllChildren() do
        table.insert(tbl, value)
    end
    return tbl
end

-- Setup config menu
local function setupConfigMenu()
	if not menu then return end

	-- Add a button that goes behind the menu content, so we can close it when we click outside.
	local closeButton = GUI.Button(GUI.RectTransform(Vector2(1, 1), menu.RectTransform, GUI.Anchor.Center), "", GUI.Alignment.Center, nil)
	closeButton.OnClicked = function ()
		menu.Visible = not menu.Visible
	end

	-- Menu frame and menu list.
	local menuContent = GUI.Frame(GUI.RectTransform(Vector2(1, 1), menu.RectTransform), "GUIFrame")
	local menuList = GUI.ListBox(GUI.RectTransform(Vector2(0.95, 0.9), menuContent.RectTransform, GUI.Anchor.Center))
	
	-- Title text.
	local textTitle = GUI.TextBlock(GUI.RectTransform(Vector2(1, 0.05), menuContent.RectTransform), "AI NPCs Options", nil, nil, GUI.Alignment.Center)
	textTitle.CanBeFocused = false
	textTitle.textScale = 1.25
	
	-- Begin special options.
	local moderationCheckbox -- Moderation checkbox.
	--local apiKeyCheckbox -- API Key checkbox.
	local linkButton -- OpenRouter helper link.

	-- ----------------------------
	-- OpenRouter models (global cache, load-once)
	-- ----------------------------
	AI_NPC.Globals.CachedModels = AI_NPC.Globals.CachedModels or {}
	local openRouterModelsLoading = false

	local function EnsureOpenRouterModelsLoaded(onDone)
		onDone = onDone or function() end
		if AI_NPC.Globals.CachedModels and #AI_NPC.Globals.CachedModels > 0 then
			onDone(true)
			return
		end
		if openRouterModelsLoading then return end
		openRouterModelsLoading = true

		Networking.HttpRequest(
			"https://openrouter.ai/api/v1/models",
			function(res)
				openRouterModelsLoading = false
				local ok, parsed = pcall(json.parse, res)
				if not ok or not parsed then
					AI_NPC.Utils.PrintErrorText("OpenRouter models: JSON parse failed.")
					AI_NPC.Utils.PrintErrorText("Raw: " .. tostring(res))
					onDone(false)
					return
				end
				if parsed.error then
					AI_NPC.Utils.PrintErrorText("OpenRouter models error: " .. tostring(parsed.error.message or parsed.error))
					onDone(false)
					return
				end
				if type(parsed.data) ~= "table" then
					AI_NPC.Utils.PrintErrorText("OpenRouter models: missing data[]")
					onDone(false)
					return
				end
				AI_NPC.Globals.CachedModels = parsed.data
				onDone(true)
			end,
			nil,
			"GET",
			"application/json",
			nil,
			AI_NPC.Path .. "/HTTP_Models.txt"
		)
	end

	-- ----------------------------
	-- Provider selector
	-- ----------------------------

	local function AddProviderSelector(endpointConfigKey, purpose, opts)
		opts = opts or {}

		local text = GUI.TextBlock(
			GUI.RectTransform(Vector2(1, 0.06), menuList.Content.RectTransform),
			FormatConfigLabel(endpointConfigKey) .. " - " .. (AI_NPC.ConfigDescription[endpointConfigKey] or ""),
			nil, nil, GUI.Alignment.BottomLeft
		)
		text.CanBeFocused = false

		local row = GUI.LayoutGroup(GUI.RectTransform(Vector2(1, 0.04), menuList.Content.RectTransform), nil)
		row.isHorizontal = true

		local providers = GetProvidersForPurpose(purpose)
		local dd = GUI.DropDown(GUI.RectTransform(Vector2(0.35, 1), row.RectTransform), "Select provider", #providers + 1, nil, false)
		dd.MustSelectAtLeastOne = true
		for _, item in ipairs(providers) do
			dd.AddItem(item.name, item.id)
		end

		local tb = GUI.TextBox(
			GUI.RectTransform(Vector2(0.65, 1), row.RectTransform),
			tostring(TemporaryConfigCopy[endpointConfigKey] or ""),
			nil, nil, GUI.Alignment.CenterLeft
		)
		tb.Visible = false

		local suppressEndpointChanged = false
		local suppressProviderSelected = false

		local state = {
			purpose = purpose,
			endpointConfigKey = endpointConfigKey,
			row = row,
			dropdown = dd,
			endpointTextBox = tb,
			providerId = nil,
			providerMeta = nil,
		}

		local function Apply(providerId, applyDefaults)
			state.providerId = providerId
			state.providerMeta = GetProviderMeta(providerId)
			local meta = state.providerMeta

			local allowsCustom = (meta and meta.allowsCustomEndpoint == true)

			if allowsCustom or not meta then
				tb.Visible = true
				tb.Enabled = true
				TemporaryConfigCopy[endpointConfigKey] = Utils.TrimSurroundingWhitespace(tb.Text)
			else
				local ep = meta.endpoints and meta.endpoints[purpose]
				TemporaryConfigCopy[endpointConfigKey] = ep or ""

				suppressEndpointChanged = true
				tb.Text = TemporaryConfigCopy[endpointConfigKey]
				suppressEndpointChanged = false

				tb.Visible = false
				tb.Enabled = false
			end

			if opts.onProviderChanged then
				opts.onProviderChanged(providerId, meta, applyDefaults, state)
			end
		end

		tb.OnTextChangedDelegate = function(comp)
			if suppressEndpointChanged then return end

			TemporaryConfigCopy[endpointConfigKey] = Utils.TrimSurroundingWhitespace(comp.Text)
			local pid = InferProviderId(purpose, TemporaryConfigCopy[endpointConfigKey]) or "OpenAICompatible"

			suppressProviderSelected = true
			pcall(function() dd.SelectItem(pid) end)
			suppressProviderSelected = false

			Apply(pid, false)
		end

		local initialPid = InferProviderId(purpose, TemporaryConfigCopy[endpointConfigKey] or "") or "OpenAICompatible"
		pcall(function() dd.SelectItem(initialPid) end)
		Apply(initialPid, false)

		dd.OnSelected = function(_, providerId)
			if suppressProviderSelected then return end
			Apply(providerId, true)
		end

		state.Apply = Apply
		return state
	end

	-- ----------------------------
	-- Per-purpose provider section
	-- ----------------------------

	local SKIP_KEYS = {}

	local function MarkSkipKey(k)
		if k and k ~= "" then SKIP_KEYS[k] = true end
	end

	-- mark all provider-bound config keys (so the generic loop doesn't also render them)
	for _, k in pairs(AI_Providers.PurposeToEndpointConfigKey or {}) do MarkSkipKey(k) end
	for _, k in pairs(AI_Providers.PurposeToApiKeyConfigKey or {}) do MarkSkipKey(k) end
	for _, k in pairs(AI_Providers.PurposeToModelConfigKey or {}) do MarkSkipKey(k) end
	--MarkSkipKey("UseAPIKey")
	MarkSkipKey("Moderation")

	local function AddPurposeProviderSection(purpose, opts)
		opts = opts or {}

		local endpointKey = AI_Providers.GetEndpointConfigKeyForPurpose(purpose)
		local apiKeyKey  = AI_Providers.GetApiKeyConfigKeyForPurpose(purpose)
		local modelKey   = AI_Providers.GetModelConfigKeyForPurpose(purpose)

		local section = {
			purpose = purpose,
			endpointKey = endpointKey,
			apiKeyKey = apiKeyKey,
			modelKey = modelKey,
			providerId = nil,
			providerMeta = nil,

			-- controls
			providerState = nil,
			apiKeyTitle = nil,
			apiKeyRow = nil,
			apiKeyTextBox = nil,
			modelRowTitle = nil,
			modelRow = nil,
			modelTextBox = nil,
			modelInfoText = nil,

			moderationTitle = nil,
			moderationRow = nil,

			-- OpenRouter picker controls (created on-demand)
			orDropDown = nil,
			orFreeOnly = nil,
			orRefresh = nil,
		}

		local function DestroyOpenRouterPicker()
			if section.orDropDown and section.orDropDown.RectTransform then section.orDropDown.RectTransform.Parent = nil end
			if section.orFreeOnly and section.orFreeOnly.RectTransform then section.orFreeOnly.RectTransform.Parent = nil end
			if section.orRefresh and section.orRefresh.RectTransform then section.orRefresh.RectTransform.Parent = nil end
			section.orDropDown = nil
			section.orFreeOnly = nil
			section.orRefresh = nil
			if section.modelTextBox and section.modelTextBox.RectTransform then
				section.modelTextBox.RectTransform.RelativeSize = Vector2(1, 1)
			end
		end

		local function PopulateOpenRouterModelDropDown()
			if not section.orDropDown then return end
			section.orDropDown.ClearChildren()

			local any = false
			for _, model in ipairs(AI_NPC.Globals.CachedModels or {}) do
				local isFree = model.pricing and model.pricing.prompt == "0" and model.pricing.completion == "0"
				if (not section.orFreeOnly.Selected) or isFree then
					section.orDropDown.AddItem(model.name, model.name)
					any = true
				end
			end

			section.orDropDown.Enabled = any
			section.orDropDown.Text = any and "Select a model." or "No models (filter?)"
		end

		local function EnsureOpenRouterPicker()
			if not section.modelRow or section.orDropDown then return end

			-- shrink model textbox to make room for picker widgets
			if section.modelTextBox and section.modelTextBox.RectTransform then
				section.modelTextBox.RectTransform.RelativeSize = Vector2(0.35, 1)
			end

			section.orDropDown = GUI.DropDown(
				GUI.RectTransform(Vector2(0.35, 1), section.modelRow.RectTransform),
				"Loading models...",
				12,
				nil,
				false
			)
			section.orDropDown.MustSelectAtLeastOne = true
			section.orDropDown.Enabled = false

			section.orFreeOnly = GUI.TickBox(GUI.RectTransform(Vector2(0.10, 1), section.modelRow.RectTransform), "Free only?")
			section.orFreeOnly.Selected = true
			section.orFreeOnly.OnSelected = function() PopulateOpenRouterModelDropDown() end

			section.orRefresh = GUI.Button(GUI.RectTransform(Vector2(0.20, 1), section.modelRow.RectTransform), "Reload", GUI.Alignment.Center, "GUIButton")
			section.orRefresh.Visible = false
			section.orRefresh.OnClicked = function()
				AI_NPC.Globals.CachedModels = {}
				EnsureOpenRouterModelsLoaded(function(ok)
					if ok then PopulateOpenRouterModelDropDown() end
				end)
			end

			section.orDropDown.OnSelected = function(_, selectedName)
				for _, model in ipairs(AI_NPC.Globals.CachedModels or {}) do
					if model.name == selectedName then
						TemporaryConfigCopy[modelKey] = model.id
						if section.modelTextBox then section.modelTextBox.Text = model.id end

						-- Show OpenRouter helper link (chat-only)
						if linkButton then
							linkButton.Visible = true
							linkButton.Enabled = true
						end

						-- Render model info.
						if section.modelInfoText then
							local prompt = model.pricing and model.pricing.prompt or "0"
							local completion = model.pricing and model.pricing.completion or "0"
							local promptN = tonumber(prompt) or 0
							local completionN = tonumber(completion) or 0
							local promptPrice = (promptN == 0 and "Free") or string.format("$%.4f per 10k tokens", promptN * 10000)
							local completionPrice = (completionN == 0 and "Free") or string.format("$%.4f per 10k tokens", completionN * 10000)

							local ctx = model.context_length or "N/A"
							local moderated = (model.top_provider and model.top_provider.is_moderated ~= nil) and tostring(model.top_provider.is_moderated) or "N/A"

							section.modelInfoText.Visible = true
							section.modelInfoText.Text = string.format(
								"%s\nContext: %s tokens\nPrompt: %s\nCompletion: %s\nModerated: %s",
								tostring(model.description or "No description provided."),
								tostring(ctx),
								tostring(promptPrice),
								tostring(completionPrice),
								tostring(moderated)
							)
						end
						break
					end
				end
			end

			EnsureOpenRouterModelsLoaded(function(ok)
				if ok then PopulateOpenRouterModelDropDown() end
			end)
		end

		local function ApplySectionUI(providerId, meta, applyDefaults)
			section.providerId = providerId
			section.providerMeta = meta

			-- ---- API key policy ----
			local forcedUseApiKey = nil
			if meta and meta.defaults and meta.defaults.useApiKey ~= nil then
				forcedUseApiKey = meta.defaults.useApiKey
			end

			-- chat-only "UseAPIKey" checkbox behavior
			--[[if purpose == "chat" and apiKeyCheckbox then
				if forcedUseApiKey == true or forcedUseApiKey == false then
					TemporaryConfigCopy["UseAPIKey"] = forcedUseApiKey
					apiKeyCheckbox.Selected = forcedUseApiKey
					apiKeyCheckbox.Visible = false
					apiKeyCheckbox.Enabled = false
				else
					apiKeyCheckbox.Visible = true
					apiKeyCheckbox.Enabled = true
					apiKeyCheckbox.Selected = TemporaryConfigCopy["UseAPIKey"] or false
				end
			end]]--

			local wantApiKeyBox = (forcedUseApiKey == true) or (forcedUseApiKey == nil and (providerId == "OpenAICompatible"))

			if apiKeyKey then
				if forcedUseApiKey == false then
					wantApiKeyBox = false
				elseif purpose == "chat" and forcedUseApiKey == nil then
    				wantApiKeyBox = (providerId == "OpenAICompatible")
				else
					-- required OR optional -> show
					wantApiKeyBox = true
				end
			end

			if section.apiKeyRow then
				section.apiKeyRow.Visible = wantApiKeyBox
				section.apiKeyRow.Enabled = wantApiKeyBox
			end
			if section.apiKeyTitle then
				section.apiKeyTitle.Visible = wantApiKeyBox
				section.apiKeyTitle.Enabled = wantApiKeyBox
			end
			-- OpenRouter helper link, chat onl.
			if purpose == "chat" and linkButton and section.apiKeyTextBox then
				local showLink = (providerId == "OpenRouter") and wantApiKeyBox
				linkButton.Visible = showLink
				linkButton.Enabled = showLink
				if showLink then
					section.apiKeyTextBox.RectTransform.RelativeSize = Vector2(0.65, 1)
					linkButton.RectTransform.RelativeSize = Vector2(0.35, 1)
				else
					section.apiKeyTextBox.RectTransform.RelativeSize = Vector2(1, 1)
					linkButton.RectTransform.RelativeSize = Vector2(0.001, 1)
				end
				pcall(function() section.apiKeyRow:Recalculate() end)
			end
			if not wantApiKeyBox and apiKeyKey then
				TemporaryConfigCopy[apiKeyKey] = ""
				if section.apiKeyTextBox then section.apiKeyTextBox.Text = "" end
			end

			-- ---- Model policy ----
			local forcedUseModel = meta and meta.defaults and meta.defaults.useModel
			local wantModel = (modelKey ~= nil) and (forcedUseModel ~= false)

			if section.modelRowTitle then section.modelRowTitle.Visible = wantModel end
			if section.modelRow then
				section.modelRow.Visible = wantModel
				section.modelRow.Enabled = wantModel
			end
			if not wantModel and modelKey then
				TemporaryConfigCopy[modelKey] = ""
				if section.modelTextBox then section.modelTextBox.Text = "" end
				DestroyOpenRouterPicker()
				if section.modelInfoText then section.modelInfoText.Visible = false end
			end

			-- ---- OpenRouter special: model dropdown + OpenRouter link (chat row) ----
			local isOpenRouter = (providerId == "OpenRouter")
			if isOpenRouter and wantModel then
				EnsureOpenRouterPicker()
				if section.modelInfoText then section.modelInfoText.Visible = true end
			else
				DestroyOpenRouterPicker()
				if section.modelInfoText then section.modelInfoText.Visible = false end
			end

			-- ---- Moderation (chat-only, OpenAI-only) ----
			if purpose == "chat" and moderationCheckbox then
				local showModeration = (providerId == "OpenAI")
				-- Hide/show the whole moderation row based on provider.
				if section.moderationRow then
					section.moderationRow.Visible = showModeration
					section.moderationRow.Enabled = showModeration
				end
				moderationCheckbox.Visible = showModeration
				moderationCheckbox.Enabled = showModeration

				if not showModeration then
					TemporaryConfigCopy["Moderation"] = false
					moderationCheckbox.Selected = false
				else
					if applyDefaults and meta and meta.defaults and meta.defaults.moderation ~= nil then
						TemporaryConfigCopy["Moderation"] = meta.defaults.moderation
					end
					moderationCheckbox.Selected = TemporaryConfigCopy["Moderation"] or false
				end

				-- Remove the separate header unless moderation is enabled.
				if section.moderationTitle then
					section.moderationTitle.Visible = showModeration
					section.moderationTitle.Enabled = showModeration
				end
			end
		end

		-- Provider selector row.
		section.providerState = AddProviderSelector(endpointKey, purpose, {
			onProviderChanged = function(providerId, meta, applyDefaults, _state)
				ApplySectionUI(providerId, meta, applyDefaults)
				if opts.onProviderChanged then opts.onProviderChanged(providerId, meta, applyDefaults, section) end
			end
		})

		-- UseAPIKey checkbox, chat only.
		--[[if purpose == "chat" then
			apiKeyCheckbox = GUI.TickBox(GUI.RectTransform(Vector2(0.2, 1), section.providerState.row.RectTransform), FormatConfigLabel("UseAPIKey") .. "?")
			apiKeyCheckbox.Selected = TemporaryConfigCopy["UseAPIKey"] or false
			apiKeyCheckbox.OnSelected = function()
				TemporaryConfigCopy["UseAPIKey"] = apiKeyCheckbox.Selected
				if not apiKeyCheckbox.Selected and apiKeyKey then
					TemporaryConfigCopy[apiKeyKey] = ""
				end
				-- re-apply current provider UI
				local pid = section.providerState.providerId or InferProviderId(purpose, TemporaryConfigCopy[endpointKey] or "") or "OpenAICompatible"
				ApplySectionUI(pid, GetProviderMeta(pid), false)
			end
		end]]--

		-- Model controls.
		if modelKey then
			section.modelRowTitle = GUI.TextBlock(
				GUI.RectTransform(Vector2(1, 0.06), menuList.Content.RectTransform),
				FormatConfigLabel(modelKey) .. " - " .. (AI_NPC.ConfigDescription[modelKey] or ""),
				nil, nil, GUI.Alignment.BottomLeft
			)
			section.modelRowTitle.CanBeFocused = false

			section.modelRow = GUI.LayoutGroup(GUI.RectTransform(Vector2(1, 0.04), menuList.Content.RectTransform), nil)
			section.modelRow.isHorizontal = true

			section.modelTextBox = GUI.TextBox(
				GUI.RectTransform(Vector2(1, 1), section.modelRow.RectTransform),
				tostring(TemporaryConfigCopy[modelKey] or ""),
				nil, nil, GUI.Alignment.CenterLeft
			)
			section.modelTextBox.OnTextChangedDelegate = function(comp)
				TemporaryConfigCopy[modelKey] = Utils.TrimSurroundingWhitespace(comp.Text)
			end

			section.modelInfoText = GUI.TextBlock(
				GUI.RectTransform(Vector2(1, 0.08), menuList.Content.RectTransform),
				"",
				nil, nil, GUI.Alignment.TopLeft
			)
			section.modelInfoText.Visible = false
			section.modelInfoText.CanBeFocused = false
			section.modelInfoText.Wrap = true
		end

		-- API Key controls.
		if apiKeyKey then
			section.apiKeyTitle = GUI.TextBlock(
				GUI.RectTransform(Vector2(1, 0.06), menuList.Content.RectTransform),
				FormatConfigLabel(apiKeyKey) .. " - " .. (AI_NPC.ConfigDescription[apiKeyKey] or ""),
				nil, nil, GUI.Alignment.BottomLeft
			)
			section.apiKeyTitle.CanBeFocused = false

			section.apiKeyRow = GUI.LayoutGroup(GUI.RectTransform(Vector2(1, 0.04), menuList.Content.RectTransform), nil)
			section.apiKeyRow.isHorizontal = true

			section.apiKeyTextBox = GUI.TextBox(
				GUI.RectTransform(Vector2(1, 1), section.apiKeyRow.RectTransform),
				tostring(TemporaryConfigCopy[apiKeyKey] or ""),
				nil, nil, GUI.Alignment.CenterLeft
			)
			section.apiKeyTextBox.OnTextChangedDelegate = function(comp)
				TemporaryConfigCopy[apiKeyKey] = Utils.TrimSurroundingWhitespace(comp.Text)
			end

			-- OpenRouter key helper link, chat only.
			if purpose == "chat" then
				linkButton = GUI.Button(GUI.RectTransform(Vector2(0.001, 1), section.apiKeyRow.RectTransform), "", GUI.Alignment.CenterLeft, nil)
				linkButton.Text = ""
				linkButton.CanBeFocused = true
				linkButton.Color = Color.Transparent
				linkButton.HoverColor = Color.Transparent
				linkButton.PressedColor = Color.Transparent
				linkButton.Visible = false

				local linkText = GUI.TextBlock(GUI.RectTransform(Vector2(1, 1), linkButton.RectTransform), "Click here to get your API key from OpenRouter.ai!", nil, nil, GUI.Alignment.Left)
				linkText.CanBeFocused = false
				linkText.TextColor = Color(100, 180, 255)
				linkText.HoverTextColor = Color(140, 220, 255)

				linkButton.OnClicked = function()
					local msg = GameMain.ShowOpenUriPrompt(
						"https://openrouter.ai/docs/quickstart",
						"Do you want to open OpenRouter.ai in your browser to create an account and get your API key?")
					msg.DrawOnTop = true
					return true
				end
			end
		end

		-- Moderation, chat only.
		if purpose == "chat" then
			section.moderationTitle = GUI.TextBlock(
				GUI.RectTransform(Vector2(1, 0.06), menuList.Content.RectTransform),
				FormatConfigLabel("Moderation"),
				nil, nil, GUI.Alignment.BottomLeft
			)
			section.moderationTitle.CanBeFocused = false

			section.moderationRow = GUI.LayoutGroup(GUI.RectTransform(Vector2(1, 0.04), menuList.Content.RectTransform), nil)
			section.moderationRow.isHorizontal = true

			moderationCheckbox = GUI.TickBox(GUI.RectTransform(Vector2(1, 1), section.moderationRow.RectTransform), AI_NPC.ConfigDescription["Moderation"] or "Enable Moderation")
			moderationCheckbox.Selected = TemporaryConfigCopy["Moderation"] or false
			moderationCheckbox.Visible = false
			moderationCheckbox.Enabled = false
			moderationCheckbox.OnSelected = function()
				TemporaryConfigCopy["Moderation"] = moderationCheckbox.Selected
				-- Re-apply to refresh header visibility.
				local pid = section.providerState and section.providerState.providerId or InferProviderId(purpose, TemporaryConfigCopy[endpointKey] or "") or "OpenAICompatible"
				ApplySectionUI(pid, GetProviderMeta(pid), false)
			end
		end

		-- Initial apply for visibility and special controls.
		do
			local pid = section.providerState.providerId or InferProviderId(purpose, TemporaryConfigCopy[endpointKey] or "") or "OpenAICompatible"
			ApplySectionUI(pid, GetProviderMeta(pid), false)
		end

		return section
	end

	-- Custom dropdown for SpeechToTextKey (push-to-talk).
	-- Displays friendly labels but stores the Keys.cs ID.
	local function AddSpeechToTextKeySelector(configSetting, configValue)
		-- Title text.
		local text = GUI.TextBlock(
			GUI.RectTransform(Vector2(1, 0.06), menuList.Content.RectTransform),
			FormatConfigLabel(configSetting) .. " - " .. AI_NPC.ConfigDescription[configSetting],
			nil, nil, GUI.Alignment.BottomLeft
		)
		text.CanBeFocused = false

		local row = GUI.LayoutGroup(GUI.RectTransform(Vector2(1, 0.04), menuList.Content.RectTransform), nil)
		row.isHorizontal = true
		local buttonSize = 0.13

		local dropdown = GUI.DropDown(
			GUI.RectTransform(Vector2(0.25, 1), row.RectTransform),
			"",
			30,
			nil,
			false
		)
		dropdown.MustSelectAtLeastOne = true

		-- Reasonable choices for a push-to-talk key.
		local keyChoices = {
			{ "Disabled", "None" },

			{ "` / ~ (Backtick / Tilde)", "OemTilde" },
			{ "- / _", "OemMinus" },
			{ "= / +", "OemPlus" },
			{ "[ / {", "OemOpenBrackets" },
			{ "] / }", "OemCloseBrackets" },
			{ "\\ / |", "OemPipe" },
			{ "; / :", "OemSemicolon" },
			{ "' / \"", "OemQuotes" },
			{ ", / <", "OemComma" },
			{ ". / >", "OemPeriod" },
			{ "/ / ?", "OemQuestion" },

			{ "V", "V" },
			{ "B", "B" },
			{ "N", "N" },
			{ "T", "T" },
			{ "G", "G" },
			{ "C", "C" },
			{ "X", "X" },
			{ "Z", "Z" },

			{ "Space", "Space" },
			{ "Tab", "Tab" },
			{ "Caps Lock", "CapsLock" },

			{ "Left Shift", "LeftShift" },
			{ "Left Ctrl", "LeftControl" },
			{ "Left Alt", "LeftAlt" },
			{ "Right Shift", "RightShift" },
			{ "Right Ctrl", "RightControl" },
			{ "Right Alt", "RightAlt" },

			{ "F1", "F1" },
			{ "F2", "F2" },
			{ "F3", "F3" },
			{ "F4", "F4" },
			{ "F5", "F5" },
			{ "F6", "F6" },
			{ "F7", "F7" },
			{ "F8", "F8" },
			{ "F9", "F9" },
			{ "F10", "F10" },
			{ "F11", "F11" },
			{ "F12", "F12" },

			{ "1", "D1" },
			{ "2", "D2" },
			{ "3", "D3" },
			{ "4", "D4" },
			{ "5", "D5" },
			{ "6", "D6" },
			{ "7", "D7" },
			{ "8", "D8" },
			{ "9", "D9" },
			{ "0", "D0" },
		}

		for _, item in ipairs(keyChoices) do
			dropdown.AddItem(item[1], item[2])
		end

		dropdown.OnSelected = function(_, keyId)
			TemporaryConfigCopy[configSetting] = keyId
		end

		local currentValue = tostring(configValue or TemporaryConfigCopy[configSetting] or "None")
		if currentValue == "" then currentValue = "None" end
		pcall(function() dropdown.SelectItem(currentValue) end)
	end

	-- Loop through configuration settings to dynamically create fields for them based on their type.
	-- Provider sections are inserted where their endpoint key appears, to preserve config-file ordering.
	if not AI_NPC.ConfigType or not AI_NPC.ConfigDescription or not AI_NPC.DefaultConfig then
		Utils.PrintErrorText("OptionsScreen: config metadata was missing; reloading default config metadata.")
		local defaultConfig, defaultConfigDescription, defaultConfigType = dofile(AI_NPC.Path .. "/Lua/defaultconfig.lua")
		AI_NPC.DefaultConfig = AI_NPC.DefaultConfig or defaultConfig
		AI_NPC.ConfigDescription = AI_NPC.ConfigDescription or defaultConfigDescription
		AI_NPC.ConfigType = AI_NPC.ConfigType or defaultConfigType
	end
	local builtProviderSections = {}
	for configSetting, configValue in pairs(TemporaryConfigCopy) do
		if IsEndpointConfigKey(configSetting) then
			local purpose = CONFIGKEY_TO_PURPOSE[configSetting]
			if purpose and not builtProviderSections[purpose] then
				builtProviderSections[purpose] = AddPurposeProviderSection(purpose)
			end
		elseif SKIP_KEYS[configSetting] then
			-- handled by the provider sections
		elseif AI_NPC.ConfigType[configSetting] == "string" then
		
			if type(TemporaryConfigCopy[configSetting]) ~= "string" then
				Utils.PrintErrorText("Invalid value for " .. configSetting .. ", reverting to default.")
				TemporaryConfigCopy[configSetting] = AI_NPC.DefaultConfig[configSetting]
			end
			if configSetting == "SpeechToTextKey" then
				AddSpeechToTextKeySelector(configSetting, configValue)
			else
				-- Title text.
				local text = GUI.TextBlock(GUI.RectTransform(Vector2(1, 0.06), menuList.Content.RectTransform), FormatConfigLabel(configSetting) .. ' - ' .. AI_NPC.ConfigDescription[configSetting], nil, nil, GUI.Alignment.BottomLeft)
				text.CanBeFocused = false
			
				local row = GUI.LayoutGroup(GUI.RectTransform(Vector2(1, 0.04), menuList.Content.RectTransform), nil)
				row.isHorizontal = true
				local buttonSize = 0.13
			
				-- Textbox for strings.
				local input = GUI.TextBox(GUI.RectTransform(Vector2(1 - buttonSize, 0.05), row.RectTransform), tostring(configValue), nil, nil, GUI.Alignment.CenterLeft)
				input.OnTextChangedDelegate = function (guiComponent)
					local value = guiComponent.Text
					TemporaryConfigCopy[configSetting] = Utils.TrimSurroundingWhitespace(value)
				end
			end
		elseif AI_NPC.ConfigType[configSetting] == "multiline-string" then
		
			if type(TemporaryConfigCopy[configSetting]) ~= "string" then
				Utils.PrintErrorText("Invalid value for " .. configSetting .. ", reverting to default.")
				TemporaryConfigCopy[configSetting] = AI_NPC.DefaultConfig[configSetting]
			end
		
			-- Title text.
			local text = GUI.TextBlock(GUI.RectTransform(Vector2(1, 0.06), menuList.Content.RectTransform), FormatConfigLabel(configSetting) .. ' - ' .. AI_NPC.ConfigDescription[configSetting], nil, nil, GUI.Alignment.BottomLeft)
			text.CanBeFocused = false
				
			-- Textbox for multi-line strings.
			local input = AI_NPC.MultiLineTextBox(menuList.Content.RectTransform, tostring(configValue), 0.2)
			input.OnTextChangedDelegate = function (guiComponent)
				local value = guiComponent.Text
				TemporaryConfigCopy[configSetting] = Utils.TrimSurroundingWhitespace(value)
			end
		elseif AI_NPC.ConfigType[configSetting] == "number" then
		
			if type(TemporaryConfigCopy[configSetting]) ~= "number" then
				Utils.PrintErrorText("Invalid value for " .. configSetting .. ", reverting to default.")
				TemporaryConfigCopy[configSetting] = AI_NPC.DefaultConfig[configSetting]
			end
		
			-- Title text.
			local text = GUI.TextBlock(GUI.RectTransform(Vector2(1, 0.06), menuList.Content.RectTransform), FormatConfigLabel(configSetting) .. ' - ' .. AI_NPC.ConfigDescription[configSetting], nil, nil, GUI.Alignment.BottomLeft)
			text.CanBeFocused = false
			
			local row = GUI.LayoutGroup(GUI.RectTransform(Vector2(1, 0.04), menuList.Content.RectTransform), nil)
			row.isHorizontal = true
			local buttonSize = 0.13
			
			-- Number box for numbers.
			local input = GUI.NumberInput(GUI.RectTransform(Vector2(0.25, 0.05), row.RectTransform), NumberType.Int, "", GUI.Alignment.CenterLeft)-- tostring(configValue), nil, nil, GUI.Alignment.CenterLeft)
			
			-- Max Values
			if configSetting == "ChanceForNPCSpeach" then
				input.MaxValueInt = 100
			elseif configSetting == "LocalSpeechToTextBeamSize" then
				input.MaxValueInt = 5
			end
			
			-- Min Values
			if configSetting == "SessionTokenCap" or configSetting == "ResponseChunkSize" then
				input.MinValueInt = -1
			elseif configSetting == "LocalSpeechToTextBeamSize" then
				input.MinValueInt = 1
			else
				input.MinValueInt = 0
			end
			
			input.IntValue = tonumber(configValue)
			
			input.OnValueChanged = function (guiComponent)
				TemporaryConfigCopy[configSetting] = input.IntValue
			end
		elseif AI_NPC.ConfigType[configSetting] == "boolean" then
		
			if type(TemporaryConfigCopy[configSetting]) ~= "boolean" then
				Utils.PrintErrorText("Invalid value for " .. configSetting .. ", reverting to default.")
				TemporaryConfigCopy[configSetting] = AI_NPC.DefaultConfig[configSetting]
			end
		
			-- Title text.
			local text = GUI.TextBlock(GUI.RectTransform(Vector2(1, 0.06), menuList.Content.RectTransform), FormatConfigLabel(configSetting), nil, nil, GUI.Alignment.BottomLeft)
			text.CanBeFocused = false
		
			local row = GUI.LayoutGroup(GUI.RectTransform(Vector2(1, 0.04), menuList.Content.RectTransform), nil)
			row.isHorizontal = true
			local buttonSize = 0.13
			
			-- Checkbox for booleans.
			local input = GUI.TickBox(GUI.RectTransform(Vector2(1, 1), row.RectTransform), AI_NPC.ConfigDescription[configSetting])
			--input.RectTransform.AbsoluteOffset = Point(25, 55)
			input.Selected = configValue
			input.OnSelected = function ()
				TemporaryConfigCopy[configSetting] = input.Selected
			end
		elseif AI_NPC.ConfigType[configSetting] and string.find(AI_NPC.ConfigType[configSetting], "dropdown") then
			-- Get the items for the dropdown list.
			local dropDownItems = {}
			-- Using string.gmatch to iterate over the substrings separated by commas
			for substring in AI_NPC.ConfigType[configSetting]:gmatch("([^:,]+)") do
				-- Skip the first substring (dropdown:)
				if substring ~= "dropdown" then
					table.insert(dropDownItems, substring)
				end
			end
		
			-- If there's no items to display, something is wrong with the setup so don't display anything.
			if #dropDownItems == 0 then
				return
			end
			
			if type(TemporaryConfigCopy[configSetting]) ~= "string" then
				Utils.PrintErrorText("Invalid value for " .. configSetting .. ", reverting to default.")
				TemporaryConfigCopy[configSetting] = AI_NPC.DefaultConfig[configSetting]
			end
			
			-- Title text.
			local text = GUI.TextBlock(GUI.RectTransform(Vector2(1, 0.06), menuList.Content.RectTransform), FormatConfigLabel(configSetting) .. ' - ' .. AI_NPC.ConfigDescription[configSetting], nil, nil, GUI.Alignment.BottomLeft)
			text.CanBeFocused = false
		
			local row = GUI.LayoutGroup(GUI.RectTransform(Vector2(1, 0.04), menuList.Content.RectTransform), nil)
			row.isHorizontal = true
			local buttonSize = 0.13

			local dropdown = GUI.DropDown(GUI.RectTransform(Vector2(0.25, 0.9), row.RectTransform), AI_NPC.Config[configSetting], #dropDownItems, nil, false)
			dropdown.MustSelectAtLeastOne = true
			--dropdown.ButtonTextColor = Color(169, 212, 187)
			
			-- Add the dropdown list items.
			for item in dropDownItems do
				dropdown.AddItem(tostring(item),item)
			end
			
			dropdown.OnSelected = function (guiComponent, object)
				TemporaryConfigCopy[configSetting] = object
			end
		end
	end

	-- Spacing
	local text = GUI.TextBlock(GUI.RectTransform(Vector2(1, 0.015), menuList.Content.RectTransform), '', nil, nil, GUI.Alignment.BottomLeft)
	text.CanBeFocused = false

	-- Reset to default button.
	local button = GUI.Button(GUI.RectTransform(Vector2(1, 0.015),  menuList.Content.RectTransform), "Reset to Defaults", GUI.Alignment.Center, "GUITextBox")
	button.OnClicked = function ()
		if Game.IsMultiplayer and Game.Client.IsServerOwner then
			-- Client in a multiplayer server lets the server reset the configuration to default values and then send it back.
			local message = Networking.Start("resetConfig")
			Networking.Send(message)
			message = Networking.Start("clientOpenedOptionsScreen")
			Networking.Send(message)
		else
			AI_NPC.Config, AI_NPC.ConfigDescription, AI_NPC.ConfigType = dofile(AI_NPC.Path .. "/Lua/defaultconfig.lua")
			AI_NPC.DefaultConfig = AI_NPC.Config
			File.Write(AI_NPC.ConfigPath, json.serialize(AI_NPC.Config))
			setupConfigMenu();
		end
	end
	button.TextColor = Color(255, 100, 100)
	button.HoverTextColor = Color(255, 150, 150)
	button.SelectedTextColor = Color(200, 0, 0)
	button.Color = Color(255, 100, 100)
	button.HoverColor = Color(255, 150, 150)
	button.PressedColor = Color(200, 50, 50)

	-- Apply Button.
	local applyButton = GUI.Button(GUI.RectTransform(Vector2(1, 0.05), menuList.Content.RectTransform), "Apply", GUI.Alignment.Center, "GUIButton")
	applyButton.OnClicked = function ()
		if Game.IsMultiplayer and Game.Client.IsServerOwner then
			-- Send an updated config string to the server.
			local message = Networking.Start("loadConfigFromClient")
			message.WriteString(json.serialize(TemporaryConfigCopy))
			Networking.Send(message)

			message = Networking.Start("clientOpenedOptionsScreen")
			Networking.Send(message)
		else
			File.Write(AI_NPC.ConfigPath, json.serialize(TemporaryConfigCopy))
			AI_NPC.Config = Utils.ShallowCopyTable(TemporaryConfigCopy)
		end

		AI_Providers.Player2:PingHealth()
	end

	-- Close Button.
	local closeButton = GUI.Button(GUI.RectTransform(Vector2(1, 0.05), menuList.Content.RectTransform), "Close", GUI.Alignment.Center, "GUIButton")
	closeButton.OnClicked = function ()
		menu.Visible = not menu.Visible
	end
end

-- Show button to open menu
Hook.Patch("Barotrauma.GUI", "TogglePauseMenu", {}, function ()
    --if not Game.IsMultiplayer or (Game.IsMultiplayer and Game.Client.IsServerOwner) then
        if GUI.GUI.PauseMenuOpen then
            local pauseMenu = GUI.GUI.PauseMenu
            local buttonContainer = GetChildren(GetChildren(pauseMenu)[2])[1]

            -- Check if the button already exists in the container (by text, for example)
            local exists = false
            for child in buttonContainer.Children do
                if child.Text == "AI NPCs Options" then
                    exists = true
                    break
                end
            end

            if not exists then
                local button = GUI.Button(GUI.RectTransform(Vector2(1, 0.1), buttonContainer.RectTransform), 'AI NPCs Options', GUI.Alignment.Center, "GUIButton")

                button.OnClicked = function ()
                    if Game.IsMultiplayer and Game.Client.IsServerOwner then
                        local message = Networking.Start("clientOpenedOptionsScreen")
                        Networking.Send(message)
                    else
                        TemporaryConfigCopy = Utils.ShallowCopyTable(AI_NPC.Config)
						if menu then
							menu.RectTransform.Parent = nil
						end
						menu = GUI.Frame(GUI.RectTransform(Vector2(0.95, 0.95), GUI.GUI.PauseMenu.RectTransform, GUI.Anchor.Center), "GUIFrame")
						setupConfigMenu()
						menu.Visible = true
                    end
                end
            end
        end
    --end
end, Hook.HookMethodType.After)

if Game.IsMultiplayer then
	-- After receiving configuration from server, launch the Options screen.
	Networking.Receive("receiveConfigFromServer", function (message)
		local config = message.ReadString()
		local success, info = pcall(json.parse, config)
		if not success then return end

		TemporaryConfigCopy = info
		File.Write(AI_NPC.ConfigPath, json.serialize(TemporaryConfigCopy))
		AI_NPC.Config = Utils.ShallowCopyTable(TemporaryConfigCopy)

		-- Clean up old menu if needed
		if menu then
			menu.RectTransform.Parent = nil
		end

		-- Recreate and attach the new menu to the pause menu
		menu = GUI.Frame(GUI.RectTransform(Vector2(0.95, 0.95), GUI.GUI.PauseMenu.RectTransform, GUI.Anchor.Center), "GUIFrame")

		setupConfigMenu()
		menu.Visible = true
	end)
end