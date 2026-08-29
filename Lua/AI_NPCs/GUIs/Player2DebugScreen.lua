--[[
    Player2DebugScreen - Screen for selecting log bundles to upload to Player2.
--]]

AI_NPC.Player2DebugScreen = AI_NPC.Player2DebugScreen or {}

local AI_Providers = AI_NPC.AI_Providers
local Utils = AI_NPC.Utils

-- For closing the debug console after typing the command.
local DebugConsole = LuaUserData.CreateStatic('Barotrauma.DebugConsole')

if CLIENT then
    local dialogRoot = nil
    local selected = {} -- [itemKey] = true/false

    Hook.Patch("Barotrauma.GameScreen", "AddToGUIUpdateList", function()
        if dialogRoot and dialogRoot.Visible then
            dialogRoot.AddToGUIUpdateList()
        end
    end)

    local function closeDialog()
        if dialogRoot ~= nil then
            if dialogRoot.RemoveFromGUIUpdateList then
                dialogRoot:RemoveFromGUIUpdateList(true)
            else
                dialogRoot.Visible = false
            end
            dialogRoot = nil
        end
    end

    local function urlEncode(s)
        s = tostring(s or "")
        return (s:gsub("([^%w%-%_%.%~])", function(c)
            return string.format("%%%02X", string.byte(c))
        end))
    end

    -- Resolve the "latest" crash log file by picking the highest (N) suffix.
    -- Examples:
    --   crashreport.log           -> number 0
    --   crashreport (99).log      -> number 99
    local function resolveHighestNumberedFile(dirPath, baseName, ext)
        local extEsc = tostring(ext or ""):gsub("%.", "%%.")
        local files = File.GetFiles(dirPath)
        if files == nil then return nil end

        local bestPath = nil
        local bestNum = -1

        for i = 1, #files do
            local p = tostring(files[i] or "")
            if #p > 0 then
                local name = p:match("([^\\/]+)$") or p

                local n = nil
                if name:match("^" .. baseName .. extEsc .. "$") then
                    n = 0
                else
                    local num = name:match("^" .. baseName .. " %((%d+)%)" .. extEsc .. "$")
                    if num ~= nil then n = tonumber(num) end
                end

                if n ~= nil and n > bestNum then
                    bestNum = n
                    bestPath = p
                end
            end
        end

        return bestPath
    end

    local function openDialog()
        if DebugConsole and DebugConsole.IsOpen then
            DebugConsole.Toggle()
        end

        closeDialog()
        selected = {}

        -- Use the game install directory.
        local crashDir = "./"

        -- Resolve latest crash reports at screen-load.
        local latestCrash = resolveHighestNumberedFile(crashDir, "crashreport", ".log")
        local latestServerCrash = resolveHighestNumberedFile(crashDir, "servercrashreport", ".log")

        local items = {
            {
                Key = "Chat",
                UploadName = "HTTP_Response.txt",
                Description = "Chat",
                Tags = "chat",
                Files = {
                    { Label = "Last_Prompt.txt", Path = (AI_NPC.Path .. "\\Last_Prompt.txt") },
                    { Label = "HTTP_Response.txt", Path = (AI_NPC.Path .. "\\HTTP_Response.txt") },
                }
            },
            {
                Key = "Orders",
                UploadName = "Orders_Response_Bundle.txt",
                Description = "Orders",
                Tags = "orders",
                Files = {
                    { Label = "Last_Prompt_Orders.txt", Path = (AI_NPC.Path .. "\\Last_Prompt_Orders.txt") },
                    { Label = "HTTP_Response_Orders.txt", Path = (AI_NPC.Path .. "\\HTTP_Response_Orders.txt") },
                }
            },
        }

        -- Add crash items only if a matching file exists.
        if latestCrash ~= nil then
            table.insert(items, {
                Key = "Latest Client Crash Report",
                UploadName = "crashreport.log",
                Description = "Last Client Crash Log",
                Tags = "client_crash",
                Files = {
                    { Label = (latestCrash:match("([^\\/]+)$") or latestCrash), Path = latestCrash },
                }
            })
        end

        if latestServerCrash ~= nil then
            table.insert(items, {
                Key = "Latest Server Crash Report",
                UploadName = "servercrashreport.log",
                Description = "Last Server Crash Log",
                Tags = "server_crash",
                Files = {
                    { Label = (latestServerCrash:match("([^\\/]+)$") or latestServerCrash), Path = latestServerCrash },
                }
            })
        end

        dialogRoot = GUI.Frame(GUI.RectTransform(Vector2(1, 1)), nil)
        dialogRoot.CanBeFocused = false

        local window = GUI.Frame(
            GUI.RectTransform(Vector2(0.42, 0.36), dialogRoot.RectTransform, GUI.Anchor.Center),
            "GUIFrame"
        )

        local vLayout = GUI.LayoutGroup(
            GUI.RectTransform(Vector2(0.95, 0.95), window.RectTransform, GUI.Anchor.Center),
            nil
        )
        vLayout.isHorizontal = false
        vLayout.AbsoluteSpacing = 6

        local hint = GUI.TextBlock(
            GUI.RectTransform(Vector2(1.0, 0.14), vLayout.RectTransform),
            "Check what data to include in your upload.",
            nil, nil,
            GUI.Alignment.TopLeft
        )
        hint.CanBeFocused = false
        hint.Wrap = true
        hint.AutoScaleHorizontal = false
        hint.AutoScaleVertical = false

        local gridFrame = GUI.Frame(
            GUI.RectTransform(Vector2(1.0, 0.58), vLayout.RectTransform),
            nil
        )
        gridFrame.CanBeFocused = false

        local grid = GUI.LayoutGroup(
            GUI.RectTransform(Vector2(0.98, 0.98), gridFrame.RectTransform, GUI.Anchor.Center),
            nil
        )
        grid.isHorizontal = false
        grid.AbsoluteSpacing = 6

        -- Build rows with 2 columns.
        local i = 1
        while i <= #items do
            local row = GUI.LayoutGroup(GUI.RectTransform(Vector2(1.0, 0.0), grid.RectTransform), nil)
            row.isHorizontal = true
            row.AbsoluteSpacing = 10

            pcall(function() row.RectTransform.MinSize = Point(0, 34) end)

            for col = 1, 2 do
                local item = items[i]
                if item then
                    local key = tostring(item.Key or ("Item " .. tostring(i)))
                    local desc = tostring(item.Description or key)

                    selected[key] = false

                    local cell = GUI.Frame(GUI.RectTransform(Vector2(0.5, 1.0), row.RectTransform), nil)
                    cell.CanBeFocused = false

                    pcall(function() cell.RectTransform.MinSize = Point(0, 34) end)

                    local tick = GUI.TickBox(
                        GUI.RectTransform(Vector2(1.0, 1.0), cell.RectTransform),
                        desc,
                        nil
                    )


                    pcall(function() tick.RectTransform.MinSize = Point(0, 34) end)

                    tick.OnSelected = function(tb)
                        selected[key] = tb.Selected and true or false
                        return true
                    end
                else
                    local filler = GUI.Frame(GUI.RectTransform(Vector2(0.5, 1.0), row.RectTransform), nil)
                    filler.CanBeFocused = false
                end

                i = i + 1
            end
        end

        -- Buttons row.
        local btnRow = GUI.LayoutGroup(GUI.RectTransform(Vector2(1.0, 0.16), vLayout.RectTransform), nil)
        btnRow.isHorizontal = true
        btnRow.AbsoluteSpacing = 6

        local uploadBtn = GUI.Button(
            GUI.RectTransform(Vector2(0.5, 1.0), btnRow.RectTransform),
            "Upload",
            GUI.Alignment.Center,
            "GUIButton"
        )
        uploadBtn.Enabled = true

        local cancelBtn = GUI.Button(
            GUI.RectTransform(Vector2(0.5, 1.0), btnRow.RectTransform),
            "Cancel",
            GUI.Alignment.Center,
            "GUIButton"
        )

        uploadBtn.OnClicked = function()
            local headers = AI_Providers.Player2:GetAuthHeader(nil) or {}
            headers["accept"] = "application/json"

            -- Combine selected files into one.
            local combinedParts = {}
            local tagSet = {}
            local anySelected = false

            local function addTags(tags)
                for t in tostring(tags or ""):gmatch("[^,]+") do
                    t = (t:gsub("^%s+", ""):gsub("%s+$", ""))
                    if #t > 0 then tagSet[t] = true end
                end
            end

            for _, item in ipairs(items) do
                local key = tostring(item.Key or "")
                if selected[key] then
                    anySelected = true
                    addTags(item.Tags)

                    table.insert(combinedParts, "######## " .. key .. " ########")

                    for _, f in ipairs(item.Files or {}) do
                        local label = tostring(f.Label or f.Path or "file")
                        local path = tostring(f.Path or "")

                        local content = File.Read(path)
                        if type(content) ~= "string" then
                            Utils.PrintErrorText("[Player2DebugScreen] Could not read file: " .. label)
                            table.insert(combinedParts, "===== " .. label .. " =====\n<FAILED TO READ>")
                        else
                            table.insert(combinedParts, "===== " .. label .. " =====\n" .. content)
                        end
                    end
                end
            end

            if not anySelected then
                print("[Player2DebugScreen] No bundles selected.")
                closeDialog()
                return true
            end

            -- Build combined tag string.
            local tagsList = {}
            for t, _ in pairs(tagSet) do table.insert(tagsList, t) end
            table.sort(tagsList)
            local tagsCombined = table.concat(tagsList, ",")

            local uploadName = "Player2_Debug_Logs.txt"
            --local desc = "Combined debug bundle"
            local combinedData = table.concat(combinedParts, "\n\n")

            local debug_endpoint =
                AI_Providers.Player2.Meta.endpoints.debug .. "?" ..
                "name=" .. urlEncode(uploadName) ..
                "&tags=" .. urlEncode(tagsCombined) ..
                "&game_id=" .. urlEncode(AI_Providers.Player2.Meta.game_key)
                --"&description=" .. urlEncode(desc)

            Networking.HttpPost(
                debug_endpoint,
                function(responseBody, statusCode, respHeaders)
                    if statusCode == 200 then
                        print("[Player2DebugScreen] Upload OK: " .. uploadName)
                    else
                        Utils.PrintErrorText("[Player2DebugScreen] Upload FAILED: " .. uploadName .. ", status: " .. tostring(statusCode))
                        if type(responseBody) == "string" and #responseBody > 0 then
                            local snippet = responseBody
                            if #snippet > 600 then snippet = snippet:sub(1, 600) .. "..." end
                            Utils.PrintErrorText("[Player2DebugScreen] Response: " .. snippet)
                        end
                    end
                end,
                combinedData,
                "text/plain",
                headers,
                nil
            )

            closeDialog()
            return true
        end

        cancelBtn.OnClicked = function()
            closeDialog()
            return true
        end
    end

    function AI_NPC.Player2DebugScreen.OpenLocal()
        openDialog()
    end
end
