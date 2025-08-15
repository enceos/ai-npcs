--[[
	OptionsScreen - GUI screen for editing config settings.
--]]

LuaUserData.RegisterType('Barotrauma.GameMain')
GameMain = LuaUserData.CreateStatic('Barotrauma.GameMain')

AI_NPC.Globals.CachedModels = AI_NPC.Globals.CachedModels or {}
local Utils = AI_NPC.Utils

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
			AI_NPC.Config, AI_NPC.ConfigDescription = dofile(AI_NPC.Path .. "/Lua/defaultconfig.lua")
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

local function IsOpenAI(endpoint)
	return endpoint == "https://api.openai.com/v1/chat/completions"
end

local function IsOpenRouter(endpoint)
	return endpoint == "https://openrouter.ai/api/v1/chat/completions"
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

	-- Menu frame and menu list
	local menuContent = GUI.Frame(GUI.RectTransform(Vector2(1, 1), menu.RectTransform), "GUIFrame")
	local menuList = GUI.ListBox(GUI.RectTransform(Vector2(0.95, 0.9), menuContent.RectTransform, GUI.Anchor.Center))
	
	-- Text
	local textTitle = GUI.TextBlock(GUI.RectTransform(Vector2(1, 0.05), menuContent.RectTransform), "AI NPCs Options", nil, nil, GUI.Alignment.Center)
	textTitle.CanBeFocused = false
	textTitle.textScale = 1.25
	
	-- Begin special options.
	local endpointTextBox
	local modelDropDown, modelTextBox, modelInfoText
	local moderationCheckbox
	local apiKeyCheckbox
	local linkButton, apiKeyTextBox

	-- API Endpoint
	local configSetting = "APIEndpoint"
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

	-- Textbox for strings.
	endpointTextBox = GUI.TextBox(GUI.RectTransform(Vector2(0.5, 1), row.RectTransform), tostring(TemporaryConfigCopy[configSetting]), nil, nil, GUI.Alignment.CenterLeft)
	endpointTextBox.OnTextChangedDelegate = function (guiComponent)
		configSetting = "APIEndpoint"
		local value = guiComponent.Text
		TemporaryConfigCopy[configSetting] = Utils.TrimSurroundingWhitespace(value)

		local isOpenAI = IsOpenAI(value)
		local isOpenRouter = IsOpenRouter(value)
		TemporaryConfigCopy["Moderation"] = isOpenAI
		moderationCheckbox.Enabled = isOpenAI

		linkButton.Visible = isOpenRouter

		if isOpenAI or isOpenRouter then
			apiKeyCheckbox.Selected = true
		end

		if not isOpenAI then
			moderationCheckbox.Selected = false
		end
	end

	-- Use API Key
	configSetting = "UseAPIKey"
	apiKeyCheckbox = GUI.TickBox(GUI.RectTransform(Vector2(0.2, 1), row.RectTransform), FormatConfigLabel(configSetting) .. '?')
	apiKeyCheckbox.Selected = TemporaryConfigCopy[configSetting] or false
	apiKeyCheckbox.OnSelected = function ()
		configSetting = "UseAPIKey"
		TemporaryConfigCopy[configSetting] = apiKeyCheckbox.Selected
	end

	-- Model
	configSetting = "Model"
	
	local text = GUI.TextBlock(GUI.RectTransform(Vector2(1, 0.06), menuList.Content.RectTransform), FormatConfigLabel(configSetting) .. ' - ' .. AI_NPC.ConfigDescription[configSetting], nil, nil, GUI.Alignment.BottomLeft)
	text.CanBeFocused = false

	local row = GUI.LayoutGroup(GUI.RectTransform(Vector2(1, 0.04), menuList.Content.RectTransform), nil)
	row.isHorizontal = true

	modelTextBox = GUI.TextBox(GUI.RectTransform(Vector2(0.35, 1), row.RectTransform), tostring(TemporaryConfigCopy[configSetting]) or "", nil, nil, GUI.Alignment.CenterLeft)
	modelTextBox.OnTextChangedDelegate = function(comp)
		configSetting = "Model"
		TemporaryConfigCopy[configSetting] = Utils.TrimSurroundingWhitespace(comp.Text)
	end

	modelDropDown = GUI.DropDown(GUI.RectTransform(Vector2(0.35, 1), row.RectTransform), "No models loaded.", 10, nil, false)
	modelDropDown.Visible = true
	modelDropDown.Enabled = #AI_NPC.Globals.CachedModels > 0
	modelDropDown.MustSelectAtLeastOne = true

	modelInfoText = GUI.TextBlock(GUI.RectTransform(Vector2(1, 0.1), menuList.Content.RectTransform), "Click 'Refresh' to load models from OpenRouter. Selecting one of these will automatically change your API Endpoint.", nil, nil, GUI.Alignment.TopLeft)
	modelInfoText.CanBeFocused = false
	modelInfoText.Wrap = true

	local freeOnlyCheckbox = GUI.TickBox(GUI.RectTransform(Vector2(0.10, 1), row.RectTransform), "Free only?")
	freeOnlyCheckbox.Selected = true
	freeOnlyCheckbox.OnSelected = function()
		modelDropDown.ClearChildren()
		for _, model in ipairs(AI_NPC.Globals.CachedModels or {}) do
			local isFree = model.pricing.prompt == "0" and model.pricing.completion == "0"
			if not freeOnlyCheckbox.Selected or isFree then
				modelDropDown.AddItem(model.name, model.name)
			end
		end
	end

	if #AI_NPC.Globals.CachedModels > 0 then
		modelDropDown.ClearChildren()
		for _, model in ipairs(AI_NPC.Globals.CachedModels) do
			local isFree = model.pricing.prompt == "0" and model.pricing.completion == "0"
			if not freeOnlyCheckbox.Selected or isFree then
				modelDropDown.AddItem(model.name, model.name)
			end
		end
		modelDropDown.Enabled = true
		modelDropDown.Text = "Select a model."
		modelInfoText.Text = "Models already loaded. Select one or type manually."
		modelInfoText.TextColor = Color(120, 255, 120)
	else
		modelDropDown.Enabled = false
	end

	modelDropDown.OnSelected = function(_, selectedName)
		configSetting = "Model"
		for _, model in ipairs(AI_NPC.Globals.CachedModels or {}) do
			if model.name == selectedName then
				TemporaryConfigCopy[configSetting] = model.id
				modelTextBox.Text = model.id

				-- Set endpoint to OpenRouter.
				local openrouterEndpoint = "https://openrouter.ai/api/v1/chat/completions"
				TemporaryConfigCopy["APIEndpoint"] = openrouterEndpoint
				endpointTextBox.Text = openrouterEndpoint

				-- Turn on Use API Key.
				apiKeyCheckbox.Selected = true

				-- Disable moderation. (only works with OpenAI)
				TemporaryConfigCopy["Moderation"] = false
				moderationCheckbox.Selected = false
				moderationCheckbox.Enabled = false

				linkButton.Visible = true

				local promptPrice = (model.pricing.prompt == "0" and "Free" or string.format("$%.4f per 10k tokens", tonumber(model.pricing.prompt) * 10000))
				local completionPrice = (model.pricing.completion == "0" and "Free" or string.format("$%.4f per 10k tokens", tonumber(model.pricing.completion) * 10000))

				modelInfoText.Text = string.format(
					"%s\nContext: %s tokens\nPrompt: %s\nCompletion: %s\nModerated: %s",
					model.description or "No description provided.",
					tostring(model.context_length or "N/A"),
					promptPrice,
					completionPrice,
					tostring(model.top_provider.is_moderated)
				)
				break
			end
		end
	end

	local refreshButton = GUI.Button(GUI.RectTransform(Vector2(0.15, 1), row.RectTransform), "Refresh", GUI.Alignment.Center, "GUIButton")
	refreshButton.Enabled = #AI_NPC.Globals.CachedModels == 0

	refreshButton.OnClicked = function()
		local savePath = AI_NPC.Path .. "/HTTP_Models.txt"
		Networking.HttpRequest("https://openrouter.ai/api/v1/models", function(res)
			local success, parsed = pcall(json.parse, res)
			if not success then
				Utils.PrintErrorText("Error parsing JSON: " .. tostring(parsed))
				Utils.PrintErrorText("Raw Response: " .. res)
				return
			end

			if parsed["error"] then
				local errMsg = parsed["error"]["message"] or "Unknown error"
				Utils.PrintErrorText("Error from API: " .. errMsg)
				return
			end

			if not parsed.data or type(parsed.data) ~= "table" then
				Utils.PrintErrorText("Invalid or missing 'data' field in API response.")
				return
			end

			AI_NPC.Globals.CachedModels = parsed.data
			modelDropDown.ClearChildren()

			if #AI_NPC.Globals.CachedModels > 0 then
				for _, model in ipairs(AI_NPC.Globals.CachedModels) do
					local isFree = model.pricing.prompt == "0" and model.pricing.completion == "0"
					if not freeOnlyCheckbox.Selected or isFree then
						modelDropDown.AddItem(model.name, model.name)
					end
				end
				modelDropDown.Enabled = true
				modelDropDown.Text = "Select a model."
				modelInfoText.Text = "Models loaded. Select one or type manually."
				modelInfoText.TextColor = Color(120, 255, 120)
			else
				modelDropDown.Enabled = false
				modelDropDown.Text = "No models found."
				modelInfoText.Text = "No models returned from API."
			end

			-- Disable refresh permanently after first load
			refreshButton.Enabled = false
		end, nil, "GET", "application/json", nil, savePath)
	end

	-- Moderation
	configSetting = "Moderation"
	if type(TemporaryConfigCopy[configSetting]) ~= "boolean" then
		Utils.PrintErrorText("Invalid value for " .. configSetting .. ", reverting to default.")
		TemporaryConfigCopy[configSetting] = AI_NPC.DefaultConfig[configSetting]
	end

	-- Title text.
	local text = GUI.TextBlock(GUI.RectTransform(Vector2(1, 0.06), menuList.Content.RectTransform), FormatConfigLabel(configSetting), nil, nil, GUI.Alignment.BottomLeft)
	text.CanBeFocused = false

	local row = GUI.LayoutGroup(GUI.RectTransform(Vector2(1, 0.04), menuList.Content.RectTransform), nil)
	row.isHorizontal = true
	
	-- Checkbox for booleans.
	moderationCheckbox = GUI.TickBox(GUI.RectTransform(Vector2(1, 1), row.RectTransform), AI_NPC.ConfigDescription[configSetting])
	moderationCheckbox.Enabled = TemporaryConfigCopy["APIEndpoint"] == "https://api.openai.com/v1/chat/completions"
	moderationCheckbox.Selected = TemporaryConfigCopy[configSetting]
	moderationCheckbox.OnSelected = function ()
		configSetting = "Moderation"
		TemporaryConfigCopy[configSetting] = moderationCheckbox.Selected
	end

	-- API Key
	configSetting = "APIKey"

	-- Title text.
	local text = GUI.TextBlock(GUI.RectTransform(Vector2(1, 0.06), menuList.Content.RectTransform), FormatConfigLabel(configSetting) .. ' - ' .. AI_NPC.ConfigDescription[configSetting], nil, nil, GUI.Alignment.BottomLeft)
	text.CanBeFocused = false

	local row = GUI.LayoutGroup(GUI.RectTransform(Vector2(1, 0.04), menuList.Content.RectTransform), nil)
	row.isHorizontal = true

	-- Textbox for strings.
	apiKeyTextBox = GUI.TextBox(GUI.RectTransform(Vector2(0.5, 1), row.RectTransform), tostring(TemporaryConfigCopy[configSetting]), nil, nil, GUI.Alignment.CenterLeft)
	apiKeyTextBox.OnTextChangedDelegate = function (guiComponent)
		configSetting = "APIKey"
		local value = guiComponent.Text
		TemporaryConfigCopy[configSetting] = Utils.TrimSurroundingWhitespace(value)
	end

	-- OpenRouter URL Text
	linkButton = GUI.Button(GUI.RectTransform(Vector2(0.5, 1), row.RectTransform), "", GUI.Alignment.Center, nil)
	linkButton.Text = ""
	linkButton.CanBeFocused = true
	linkButton.Visible = IsOpenRouter(endpointTextBox.Text)
	linkButton.Color = Color.Transparent
	linkButton.HoverColor = Color.Transparent
	linkButton.PressedColor = Color.Transparent

	local linkText = GUI.TextBlock(GUI.RectTransform(Vector2(1, 1), linkButton.RectTransform), "Click here to get your API key from OpenRouter.ai!", nil, nil, GUI.Alignment.Left)
	linkText.CanBeFocused = false
	linkText.TextColor = Color(100, 180, 255)
	linkText.HoverTextColor = Color(140, 220, 255)

	linkButton.OnClicked = function ()
		local msg = GameMain.ShowOpenUriPrompt(
			"https://openrouter.ai/docs/quickstart",
			"Do you want to open OpenRouter.ai in your browser to create an account and get your API key?")
		msg.DrawOnTop = true
		return true
	end

	-- Loop through configuration settings to dynamically create fields for them based on their type.
	for configSetting, configValue in pairs(TemporaryConfigCopy) do
		if configSetting == "APIEndpoint" or configSetting == "UseAPIKey" or configSetting == "Model" or configSetting == "Moderation" or configSetting == "APIKey" then
			-- Skip these settings because they are already setup above.
		elseif AI_NPC.ConfigType[configSetting] == "string" then
		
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
		
			-- Textbox for strings.
			local input = GUI.TextBox(GUI.RectTransform(Vector2(1 - buttonSize, 0.05), row.RectTransform), tostring(configValue), nil, nil, GUI.Alignment.CenterLeft)
			input.OnTextChangedDelegate = function (guiComponent)
				local value = guiComponent.Text
				TemporaryConfigCopy[configSetting] = Utils.TrimSurroundingWhitespace(value)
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
		elseif string.find(AI_NPC.ConfigType[configSetting], "dropdown") then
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
			AI_NPC.Config, AI_NPC.ConfigDescription = dofile(AI_NPC.Path .. "/Lua/defaultconfig.lua")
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