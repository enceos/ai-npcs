--[[
    MarkdownHelp - filesystem-backed help browser for the AI NPCs options screen.

    The Lua side owns topic discovery, navigation, renderer selection, and a
    deliberately small fallback renderer. The primary document renderer lives
    in CSharp/Client/MarkdownHelpRenderer.cs.
--]]

local MarkdownHelp = {}

local MAX_TOPICS = 64
local MAX_DOCUMENT_BYTES = 512 * 1024
local MAX_TOTAL_DOCUMENT_BYTES = 4 * 1024 * 1024
local MAX_FRONT_MATTER_LINES = 64
local MAX_TOPIC_TITLE_BYTES = 160
local MAX_FALLBACK_BLOCKS = 4096
local MAX_FALLBACK_TABLE_ROWS = 256
local MAX_FALLBACK_TABLE_COLUMNS = 12
local FALLBACK_TEXT_CHUNK_CHARACTERS = 12000
local FALLBACK_CODE_CHUNK_CHARACTERS = 10000
local FALLBACK_CODE_CHUNK_LINES = 90

local selectedTopicKey = nil
local csharpInitializationAttempted = false
local csharpRenderer = nil
local csharpUnavailableReason = nil
local fallbackDiagnosticLogged = false
local clipboardInitializationAttempted = false
local clipboardStatic = nil

local function Trim(value)
    return (tostring(value or ""):gsub("^%s+", ""):gsub("%s+$", ""))
end

local function CollapseWhitespace(value)
    return Trim(tostring(value or ""):gsub("%s+", " "))
end

local function TruncateUtf8Bytes(value, maximumBytes)
    value = tostring(value or "")
    maximumBytes = math.max(8, tonumber(maximumBytes) or MAX_TOPIC_TITLE_BYTES)
    if #value <= maximumBytes then return value end

    local cut = maximumBytes - 3
    while cut > 0 do
        local nextByte = string.byte(value, cut + 1)
        if not nextByte or nextByte < 128 or nextByte >= 192 then break end
        cut = cut - 1
    end
    return value:sub(1, math.max(1, cut)) .. "..."
end

local function NormalizePath(value)
    value = tostring(value or ""):gsub("\\", "/")
    value = value:gsub("/+", "/"):gsub("/$", "")
    return string.lower(value)
end

local function NormalizeDocument(value)
    value = tostring(value or "")
    if value:sub(1, 3) == "\239\187\191" then
        value = value:sub(4)
    end
    return value:gsub("\r\n", "\n"):gsub("\r", "\n")
end

local function SplitLines(value)
    local lines = {}
    value = NormalizeDocument(value)
    if value == "" then return { "" } end
    for line in (value .. "\n"):gmatch("(.-)\n") do
        table.insert(lines, line)
    end
    return lines
end


local function SplitTextChunks(value, maximumCharacters)
    value = tostring(value or "")
    maximumCharacters = math.max(256, tonumber(maximumCharacters) or FALLBACK_TEXT_CHUNK_CHARACTERS)
    if #value <= maximumCharacters then return { value } end

    local chunks = {}
    local offset = 1
    while offset <= #value do
        local finish = math.min(#value, offset + maximumCharacters - 1)
        if finish < #value then
            local minimumSplit = offset + math.floor(maximumCharacters / 2)
            local candidate = finish
            while candidate > minimumSplit do
                local character = value:sub(candidate, candidate)
                if character == "\n" or character == " " or character == "\t" then
                    finish = candidate
                    break
                end
                candidate = candidate - 1
            end
        end
        table.insert(chunks, value:sub(offset, finish))
        offset = finish + 1
    end
    return chunks
end

local function SplitCodeChunks(value)
    local chunks = {}
    local current = {}
    local currentCharacters = 0
    for line in (tostring(value or "") .. "\n"):gmatch("(.-)\n") do
        local addedCharacters = #line + (#current > 0 and 1 or 0)
        if #current > 0 and
            (#current >= FALLBACK_CODE_CHUNK_LINES or
             currentCharacters + addedCharacters > FALLBACK_CODE_CHUNK_CHARACTERS) then
            table.insert(chunks, table.concat(current, "\n"))
            current = {}
            currentCharacters = 0
        end
        table.insert(current, line)
        currentCharacters = currentCharacters + addedCharacters
    end
    if #current > 0 then table.insert(chunks, table.concat(current, "\n")) end
    if #chunks == 0 then table.insert(chunks, "") end
    return chunks
end

local function SetFixedHeight(component, height)
    if not component or not component.RectTransform then return end
    height = math.max(1, math.floor(tonumber(height) or 1))
    component.RectTransform.MinSize = Point(0, height)
    component.RectTransform.MaxSize = Point(100000, height)
end

local function EstimateWrappedHeight(text, minimumHeight, charactersPerLine, lineHeight, padding)
    local lines = 0
    text = tostring(text or "")
    charactersPerLine = math.max(20, tonumber(charactersPerLine) or 82)
    lineHeight = math.max(12, tonumber(lineHeight) or 18)
    padding = math.max(0, tonumber(padding) or 8)
    for line in (text .. "\n"):gmatch("(.-)\n") do
        lines = lines + math.max(1, math.ceil(math.max(1, #line) / charactersPerLine))
    end
    return math.max(tonumber(minimumHeight) or 24, padding + lines * lineHeight)
end

local function FitWrappedText(block, text, minimumHeight, padding, charactersPerLine, lineHeight)
    local calculatedHeight = nil
    local ok = pcall(function()
        block.CalculateHeightFromText(tonumber(padding) or 8, false)
        calculatedHeight = block.Rect.Height
    end)
    if not ok or not calculatedHeight or calculatedHeight <= 0 then
        calculatedHeight = EstimateWrappedHeight(
            text, minimumHeight, charactersPerLine, lineHeight, padding)
    end
    SetFixedHeight(block, math.max(tonumber(minimumHeight) or 24, calculatedHeight))
end

local function AddFallbackText(parent, text, options)
    options = options or {}
    local font = options.font
    local block = GUI.TextBlock(
        GUI.RectTransform(Vector2(1, 0), parent),
        tostring(text or ""),
        nil,
        font,
        options.alignment or GUI.Alignment.TopLeft
    )
    block.CanBeFocused = false
    block.Wrap = options.wrap ~= false
    block.AutoScaleHorizontal = false
    block.AutoScaleVertical = false
    if options.color then block.TextColor = options.color end
    if options.textScale then block.TextScale = options.textScale end
    FitWrappedText(
        block,
        text,
        options.minimumHeight or 24,
        options.padding or 8,
        options.charactersPerLine or 82,
        options.lineHeight or 18)
    if options.heightScale then
        SetFixedHeight(block, block.Rect.Height * options.heightScale)
    end
    return block
end

local function TryCopyTextToClipboard(value)
    value = tostring(value or "")

    if csharpRenderer then
        local ok, copied = pcall(function()
            return csharpRenderer.CopyTextToClipboard(value)
        end)
        if ok and copied == true then return true end
    end

    if not clipboardInitializationAttempted then
        clipboardInitializationAttempted = true
        pcall(function()
            LuaUserData.RegisterType("Microsoft.Xna.Framework.Clipboard")
        end)
        local ok, result = pcall(function()
            return LuaUserData.CreateStatic("Microsoft.Xna.Framework.Clipboard", true)
        end)
        if ok then clipboardStatic = result end
    end

    if not clipboardStatic then return false end
    local ok = pcall(function() clipboardStatic.SetText(value) end)
    return ok
end

local function AddFallbackCodeHeader(parent, label, code)
    local copyToolTip = "Copy this complete code block to the clipboard."
    local header = GUI.LayoutGroup(
        GUI.RectTransform(Vector2(1, 0), parent), nil)
    header.isHorizontal = true
    header.Stretch = true
    header.AbsoluteSpacing = 6
    header.CanBeFocused = false
    SetFixedHeight(header, 24)

    local labelBlock = GUI.TextBlock(
        GUI.RectTransform(Vector2(0.82, 1), header.RectTransform),
        label,
        nil,
        GUIStyle and GUIStyle.SmallFont or nil,
        GUI.Alignment.CenterLeft)
    labelBlock.CanBeFocused = false
    labelBlock.Wrap = false
    labelBlock.TextColor = Color(220, 210, 150)

    local copySlot = GUI.Frame(
        GUI.RectTransform(Vector2(0.18, 1), header.RectTransform),
        nil)
    copySlot.CanBeFocused = false

    local copyButton = GUI.Button(
        GUI.RectTransform(Vector2(0.6, 0.6), copySlot.RectTransform, GUI.Anchor.Center),
        "",
        GUI.Alignment.Center,
        nil)
    copyButton.ToolTip = copyToolTip
    copyButton.Color = Color.Transparent
    copyButton.HoverColor = Color.Transparent
    copyButton.SelectedColor = Color.Transparent
    copyButton.PressedColor = Color.Transparent

    local copyText = GUI.TextBlock(
        GUI.RectTransform(Vector2(1, 1), copyButton.RectTransform),
        "[COPY]",
        nil,
        GUIStyle and GUIStyle.SmallFont or nil,
        GUI.Alignment.Center)
    copyText.CanBeFocused = false
    copyText.Wrap = false
    copyText.TextColor = Color(220, 210, 150)
    copyText.HoverTextColor = Color(235, 230, 185)

    local copyStateRevision = 0
    copyButton.OnClicked = function(button)
        copyStateRevision = copyStateRevision + 1
        local revision = copyStateRevision
        local copied = TryCopyTextToClipboard(code)
        copyText.Text = copied and "[COPIED]" or "[FAILED]"
        button.ToolTip = copied and
            "The complete code block was copied to the clipboard." or
            "The operating-system clipboard was unavailable."
        pcall(function()
            button.Flash(
                copied and Color(44, 208, 150) or Color(230, 90, 75),
                0.8)
        end)
        Timer.Wait(function()
            if revision ~= copyStateRevision then return end
            pcall(function()
                copyText.Text = "[COPY]"
                button.ToolTip = copyToolTip
            end)
        end, 800)
        return true
    end

    return header
end

local function AddFallbackSpacer(parent, height)
    local spacer = GUI.Frame(GUI.RectTransform(Vector2(1, 0), parent), nil)
    spacer.CanBeFocused = false
    SetFixedHeight(spacer, height or 8)
    return spacer
end

local function AddFallbackRule(parent)
    AddFallbackSpacer(parent, 4)
    local rule = GUI.Frame(
        GUI.RectTransform(Vector2(1, 0), parent),
        nil,
        Color(105, 128, 118, 180))
    rule.CanBeFocused = false
    SetFixedHeight(rule, 2)
    AddFallbackSpacer(parent, 4)
end

local function ReplaceBreakTags(value)
    value = tostring(value or "")
    return value:gsub("<[bB][rR]%s*/?>", "\n")
end

local function SimplifyInlineMarkdown(value)
    value = ReplaceBreakTags(value)
    value = value:gsub("\\([%p])", "%1")
    value = value:gsub("!%[([^%]]-)%]%(([^%)]+)%)", "%1")
    value = value:gsub("%[([^%]]-)%]%(([hH][tT][tT][pP][sS]?://[^%)]+)%)", "%1 (%2)")
    value = value:gsub("%[([^%]]-)%]%(([^%)]+)%)", "%1 (%2)")
    value = value:gsub("``+([^`]-)``+", "%1")
    value = value:gsub("`([^`]-)`", "%1")
    value = value:gsub("%*%*%*([^%*]-)%*%*%*", "%1")
    value = value:gsub("___([^_]-)___", "%1")
    value = value:gsub("%*%*([^%*]-)%*%*", "%1")
    value = value:gsub("__([^_]-)__", "%1")
    value = value:gsub("%*([^%*]-)%*", "%1")
    value = value:gsub("_([^_]-)_", "%1")
    value = value:gsub("~~([^~]-)~~", "%1")
    return value
end

local function CleanHeadingText(value)
    value = Trim(value)
    value = value:gsub("%s+#+%s*$", "")
    return CollapseWhitespace(SimplifyInlineMarkdown(value))
end

local function ParseFrontMatter(lines)
    local metadata = {}
    local contentStart = 1
    if Trim(lines[1]) ~= "---" then return metadata, contentStart end

    local closingIndex = nil
    for index = 2, math.min(#lines, MAX_FRONT_MATTER_LINES) do
        if Trim(lines[index]) == "---" then
            closingIndex = index
            break
        end
        local key, value = lines[index]:match("^%s*([%w_%-]+)%s*:%s*(.-)%s*$")
        if key then
            value = Trim(value)
            if (value:sub(1, 1) == '"' and value:sub(-1) == '"') or
               (value:sub(1, 1) == "'" and value:sub(-1) == "'") then
                value = value:sub(2, -2)
            end
            metadata[string.lower(key)] = value
        end
    end
    if closingIndex then contentStart = closingIndex + 1 end
    return metadata, contentStart
end

local function CleanFilenameTitle(filename)
    local title = tostring(filename or "")
    title = title:gsub("%.[mM][dD]$", "")
    title = title:gsub("^%s*%d+%s*[%.%-%_%)]+%s*", "")
    title = title:gsub("[_%-]+", " ")
    title = CollapseWhitespace(title)
    return title ~= "" and title or "Untitled topic"
end

local function ResolveTopicMetadata(path, content)
    local filename = tostring(path or ""):match("([^/\\]+)$") or tostring(path or "")
    local lines = SplitLines(content or "")
    local frontMatter, contentStart = ParseFrontMatter(lines)
    local title = Trim(frontMatter.title)

    if title == "" then
        for index = contentStart, #lines do
            local h1 = lines[index]:match("^%s*#%s+(.+)$")
            if h1 then
                title = CleanHeadingText(h1)
                if title ~= "" then break end
            end
        end
    end
    if title == "" then title = CleanFilenameTitle(filename) end
    title = TruncateUtf8Bytes(CollapseWhitespace(title), MAX_TOPIC_TITLE_BYTES)

    local order = tonumber(frontMatter.order)
    if not order then
        order = tonumber(filename:match("^%s*(%d+)")) or 100000
    end

    return title, order, filename
end

local function SafeReadTopic(path)
    local ok, result = pcall(function() return File.Read(path) end)
    if not ok then
        return nil, "Could not read this topic: " .. tostring(result)
    end
    if type(result) ~= "string" then
        return nil, "Could not read this topic: the filesystem API returned no text."
    end
    result = NormalizeDocument(result)
    if #result > MAX_DOCUMENT_BYTES then
        return nil, string.format(
            "This topic is too large to display safely (%d KiB; limit %d KiB).",
            math.ceil(#result / 1024), math.floor(MAX_DOCUMENT_BYTES / 1024))
    end
    return result, nil
end

local function DiscoverTopics()
    local wikiPath = tostring(AI_NPC.Path or "") .. "/Wiki"
    local existsOk, directoryExists = pcall(function() return File.DirectoryExists(wikiPath) end)
    if not existsOk or not directoryExists then
        return {}, "No help topics are installed. The Wiki folder is missing:\n" .. wikiPath
    end

    local filesOk, files = pcall(function() return File.GetFiles(wikiPath) end)
    if not filesOk or files == nil then
        return {}, "The Wiki folder could not be enumerated."
    end

    local candidates = {}
    local normalizedWikiPath = NormalizePath(wikiPath)
    for index = 1, #files do
        local path = tostring(files[index] or "")
        local filename = path:match("([^/\\]+)$")
        local parentPath = path:match("^(.*)[/\\][^/\\]+$")
        local extensionMatches = filename and string.lower(filename):sub(-3) == ".md"
        local topLevel = not parentPath or NormalizePath(parentPath) == normalizedWikiPath
        if extensionMatches and topLevel then
            table.insert(candidates, path)
        end
    end

    table.sort(candidates, function(left, right)
        local leftLower = string.lower(tostring(left))
        local rightLower = string.lower(tostring(right))
        return leftLower == rightLower and tostring(left) < tostring(right) or leftLower < rightLower
    end)

    local topics = {}
    local totalBytes = 0
    local acceptedCount = math.min(#candidates, MAX_TOPICS)
    for index = 1, acceptedCount do
        local path = candidates[index]
        local content, readError = SafeReadTopic(path)
        if content and totalBytes + #content > MAX_TOTAL_DOCUMENT_BYTES then
            readError = string.format(
                "This topic was skipped because the combined help-document limit (%d MiB) was reached.",
                math.floor(MAX_TOTAL_DOCUMENT_BYTES / (1024 * 1024)))
            content = nil
        end
        if content then totalBytes = totalBytes + #content end

        local title, order, filename = ResolveTopicMetadata(path, content)
        table.insert(topics, {
            key = NormalizePath(path),
            path = path,
            filename = filename,
            title = title,
            displayTitle = title,
            order = order,
            content = content,
            error = readError
        })
    end

    table.sort(topics, function(left, right)
        if left.order ~= right.order then return left.order < right.order end
        local leftName = string.lower(left.filename or "")
        local rightName = string.lower(right.filename or "")
        if leftName ~= rightName then return leftName < rightName end
        return string.lower(left.path or "") < string.lower(right.path or "")
    end)

    local duplicateCounts = {}
    for _, topic in ipairs(topics) do
        local normalizedTitle = string.lower(topic.title or "")
        duplicateCounts[normalizedTitle] = (duplicateCounts[normalizedTitle] or 0) + 1
        if duplicateCounts[normalizedTitle] > 1 then
            topic.displayTitle = topic.title .. " (" .. tostring(duplicateCounts[normalizedTitle]) .. ")"
        end
    end

    if #topics == 0 then
        return {}, "No Markdown help topics were found in:\n" .. wikiPath
    end

    if #candidates > MAX_TOPICS then
        return topics, string.format(
            "Showing the first %d Markdown topics. %d additional files were ignored for safety.",
            MAX_TOPICS, #candidates - MAX_TOPICS)
    end
    return topics, nil
end

local function TryInitializeCSharpRenderer()
    if csharpInitializationAttempted then return csharpRenderer end
    csharpInitializationAttempted = true

    local ok, result = pcall(function()
        LuaUserData.RegisterType("AI_NPCs.Client.MarkdownHelpRenderer")
        return LuaUserData.CreateStatic("AI_NPCs.Client.MarkdownHelpRenderer", true)
    end)

    if ok and result then
        csharpRenderer = result
    else
        csharpRenderer = nil
        csharpUnavailableReason = ok and
            "The C# Markdown renderer type was not available." or tostring(result)
    end
    return csharpRenderer
end

local function LogFallbackDiagnostic(reason)
    if fallbackDiagnosticLogged then return end
    fallbackDiagnosticLogged = true
    local message = "[AI_NPC MarkdownHelp/FALLBACK] " .. CollapseWhitespace(reason or "C# renderer unavailable.")
    if AI_NPC.Utils and type(AI_NPC.Utils.PrintErrorText) == "function" then
        pcall(AI_NPC.Utils.PrintErrorText, message)
    else
        print(message)
    end
end

local function IsFence(line)
    local fence, info = tostring(line or ""):match("^%s*([`~]+)%s*(.-)%s*$")
    if not fence or #fence < 3 then return nil end
    if not fence:match("^`+$") and not fence:match("^~+$") then return nil end
    return fence, info
end

local function IsFenceCloser(line, openingFence)
    local trimmed = Trim(line)
    if not openingFence or trimmed:sub(1, 1) ~= openingFence:sub(1, 1) then return false end
    local repeated = trimmed:match("^([`~]+)%s*$")
    return repeated ~= nil and repeated:sub(1, 1) == openingFence:sub(1, 1) and
        #repeated >= #openingFence
end

local function IsHorizontalRule(line)
    local compact = Trim(line):gsub("%s", "")
    return compact:match("^%*%*%*+%**$") ~= nil or
        compact:match("^%-%-%-+%-*$") ~= nil or
        compact:match("^___+_*$") ~= nil
end

local function SplitPipeRow(line)
    line = Trim(line)
    if line:sub(1, 1) == "|" then line = line:sub(2) end
    if line:sub(-1) == "|" then line = line:sub(1, -2) end

    local cells = {}
    local current = {}
    local escaped = false
    local inCode = false
    for index = 1, #line do
        local character = line:sub(index, index)
        if escaped then
            table.insert(current, character)
            escaped = false
        elseif character == "\\" then
            escaped = true
            table.insert(current, character)
        elseif character == "`" then
            inCode = not inCode
            table.insert(current, character)
        elseif character == "|" and not inCode then
            table.insert(cells, Trim(table.concat(current)))
            current = {}
        else
            table.insert(current, character)
        end
    end
    if escaped then table.insert(current, "\\") end
    table.insert(cells, Trim(table.concat(current)))
    return cells
end

local function IsTableSeparator(line)
    local cells = SplitPipeRow(line)
    if #cells == 0 then return false end
    for _, cell in ipairs(cells) do
        local compact = Trim(cell):gsub("%s", "")
        if compact:match("^:?-+:?$") == nil or compact:gsub(":", ""):len() < 3 then
            return false
        end
    end
    return true
end

local function IsListItem(line)
    local indent, marker, text = tostring(line or ""):match("^(%s*)([-+*])%s+(.+)$")
    if indent then return indent, marker, text, false end
    local orderedIndent, number, orderedText = tostring(line or ""):match("^(%s*)(%d+)[%.)]%s+(.+)$")
    if orderedIndent then return orderedIndent, number, orderedText, true end
    return nil
end

local function ParseHeading(line)
    local hashes, text = tostring(line or ""):match("^%s*(#+)%s+(.+)$")
    if not hashes or #hashes > 6 then return nil end
    return hashes, text
end

local function StartsBlock(lines, index)
    local line = lines[index] or ""
    if Trim(line) == "" then return true end
    if IsFence(line) then return true end
    if ParseHeading(line) then return true end
    if line:match("^%s*>%s?") then return true end
    if IsListItem(line) then return true end
    if IsHorizontalRule(line) then return true end
    if line:find("|", 1, true) and lines[index + 1] and IsTableSeparator(lines[index + 1]) then return true end
    return false
end

local function JoinParagraphLines(lines, firstIndex, lastIndex)
    local pieces = {}
    for index = firstIndex, lastIndex do
        local line = tostring(lines[index] or "")
        local hardBreak = line:match("  %s*$") ~= nil or line:match("\\%s*$") ~= nil
        line = line:gsub("  %s*$", ""):gsub("\\%s*$", "")
        table.insert(pieces, Trim(line))
        if index < lastIndex then table.insert(pieces, hardBreak and "\n" or " ") end
    end
    return SimplifyInlineMarkdown(table.concat(pieces))
end

local function RenderFallbackTable(parent, headers, rows)
    AddFallbackText(parent, "TABLE", {
        font = GUIStyle and GUIStyle.SmallFont or nil,
        color = Color(220, 210, 150),
        minimumHeight = 22,
        padding = 4
    })

    local widestRow = #headers
    for _, row in ipairs(rows) do widestRow = math.max(widestRow, #row) end
    local columnCount = math.min(MAX_FALLBACK_TABLE_COLUMNS, math.max(1, widestRow))
    if #rows == 0 then
        local headerValues = {}
        for columnIndex = 1, columnCount do
            table.insert(headerValues, SimplifyInlineMarkdown(headers[columnIndex] or ""))
        end
        for _, headerChunk in ipairs(SplitTextChunks(
            table.concat(headerValues, " | "), FALLBACK_TEXT_CHUNK_CHARACTERS)) do
            AddFallbackText(parent, headerChunk, {
                font = GUIStyle and GUIStyle.MonospacedFont or nil,
                color = Color(190, 215, 205),
                minimumHeight = 28
            })
        end
        return
    end

    local rowLimit = math.min(#rows, MAX_FALLBACK_TABLE_ROWS)
    for rowIndex = 1, rowLimit do
        local row = rows[rowIndex]
        local values = {}
        for columnIndex = 1, columnCount do
            local label = SimplifyInlineMarkdown(headers[columnIndex] or ("Column " .. tostring(columnIndex)))
            local value = SimplifyInlineMarkdown(row[columnIndex] or "")
            table.insert(values, label .. ": " .. value)
        end
        for _, rowChunk in ipairs(SplitTextChunks(
            table.concat(values, "\n"), FALLBACK_TEXT_CHUNK_CHARACTERS)) do
            AddFallbackText(parent, rowChunk, {
                font = GUIStyle and GUIStyle.MonospacedFont or nil,
                color = rowIndex % 2 == 0 and Color(180, 205, 196) or Color(205, 220, 214),
                minimumHeight = 34,
                padding = 10,
                charactersPerLine = 72,
                lineHeight = 17
            })
        end
        AddFallbackSpacer(parent, 2)
    end
    local omittedRows = math.max(0, tonumber(rows.omitted) or 0) + math.max(0, #rows - rowLimit)
    if omittedRows > 0 then
        AddFallbackText(parent,
            tostring(omittedRows) .. " additional table row(s) were omitted for safety.", {
                font = GUIStyle and GUIStyle.SmallFont or nil,
                color = Color(169, 196, 184),
                minimumHeight = 26,
                padding = 6
            })
    end
end

local function RenderLuaFallback(contentList, markdown)
    local parent = contentList.Content.RectTransform
    local lines = SplitLines(markdown)
    local _, contentStart = ParseFrontMatter(lines)
    local index = contentStart
    local renderedBlocks = 0

    while index <= #lines and renderedBlocks < MAX_FALLBACK_BLOCKS do
        renderedBlocks = renderedBlocks + 1
        local line = lines[index]
        local trimmed = Trim(line)

        if trimmed == "" then
            index = index + 1
        else
            local fence, language = IsFence(line)
            if fence then
                local codeLines = {}
                index = index + 1
                while index <= #lines and not IsFenceCloser(lines[index], fence) do
                    table.insert(codeLines, lines[index])
                    index = index + 1
                end
                if index <= #lines then index = index + 1 end
                local label = Trim(language)
                local completeCode = table.concat(codeLines, "\n")
                AddFallbackCodeHeader(
                    parent,
                    label ~= "" and ("CODE · " .. string.upper(label)) or "CODE",
                    completeCode)
                for _, codeChunk in ipairs(SplitCodeChunks(completeCode)) do
                    AddFallbackText(parent, codeChunk, {
                        font = GUIStyle and GUIStyle.MonospacedFont or nil,
                        color = Color(225, 225, 215),
                        minimumHeight = 26,
                        padding = 10,
                        charactersPerLine = 90,
                        lineHeight = 14,
                        textScale = 0.80,
                        heightScale = 0.80
                    })
                    AddFallbackSpacer(parent, 3)
                end
                AddFallbackSpacer(parent, 5)
            else
                local hashes, headingText = ParseHeading(line)
                if hashes then
                    local level = #hashes
                    local font = level <= 2 and (GUIStyle and GUIStyle.SubHeadingFont or nil) or
                        (GUIStyle and GUIStyle.Font or nil)
                    local colors = {
                        Color(255, 255, 255), Color(225, 232, 226), Color(210, 235, 245),
                        Color(190, 210, 202), Color(180, 202, 194), Color(170, 194, 186)
                    }
                    local cleanHeading = CleanHeadingText(headingText)
                    for _, headingChunk in ipairs(SplitTextChunks(
                        cleanHeading, FALLBACK_TEXT_CHUNK_CHARACTERS)) do
                        AddFallbackText(parent, headingChunk, {
                            font = font,
                            color = colors[level] or colors[6],
                            minimumHeight = level == 1 and 44 or (level == 2 and 38 or 30),
                            padding = level <= 2 and 8 or 6,
                            charactersPerLine = 66,
                            lineHeight = level <= 2 and 24 or 19,
                            textScale = level == 3 and 1.20 or nil,
                            heightScale = level == 3 and 1.20 or nil
                        })
                    end
                    index = index + 1
                elseif IsHorizontalRule(line) then
                    AddFallbackRule(parent)
                    index = index + 1
                elseif line:match("^%s*>%s?") then
                    local quoteLines = {}
                    while index <= #lines do
                        local quote = lines[index]:match("^%s*>%s?(.*)$")
                        if quote == nil then break end
                        table.insert(quoteLines, quote)
                        index = index + 1
                    end
                    local quoteText = SimplifyInlineMarkdown(table.concat(quoteLines, "\n"))
                    for _, quoteChunk in ipairs(SplitTextChunks(quoteText, FALLBACK_TEXT_CHUNK_CHARACTERS)) do
                        AddFallbackText(parent, "▌ " .. quoteChunk, {
                            font = GUIStyle and GUIStyle.SmallFont or nil,
                            color = Color(169, 212, 187),
                            minimumHeight = 30,
                            padding = 10,
                            charactersPerLine = 76,
                            lineHeight = 18
                        })
                    end
                    AddFallbackSpacer(parent, 6)
                elseif line:find("|", 1, true) and lines[index + 1] and IsTableSeparator(lines[index + 1]) then
                    local headers = SplitPipeRow(line)
                    local rows = {}
                    local totalRows = 0
                    index = index + 2
                    while index <= #lines and Trim(lines[index]) ~= "" and lines[index]:find("|", 1, true) do
                        totalRows = totalRows + 1
                        if #rows < MAX_FALLBACK_TABLE_ROWS then
                            table.insert(rows, SplitPipeRow(lines[index]))
                        end
                        index = index + 1
                    end
                    rows.omitted = math.max(0, totalRows - #rows)
                    RenderFallbackTable(parent, headers, rows)
                    AddFallbackSpacer(parent, 8)
                else
                    local indent, marker, itemText, ordered = IsListItem(line)
                    if indent then
                        local depth = math.min(6, math.floor(#indent / 2))
                        local continuation = { itemText }
                        index = index + 1
                        while index <= #lines and Trim(lines[index]) ~= "" and not IsListItem(lines[index]) and
                            not StartsBlock(lines, index) do
                            table.insert(continuation, Trim(lines[index]))
                            index = index + 1
                        end
                        local prefix = ordered and (tostring(marker) .. ". ") or "• "
                        local rendered = string.rep("    ", depth) .. prefix ..
                            SimplifyInlineMarkdown(table.concat(continuation, " "))
                        for chunkIndex, renderedChunk in ipairs(
                            SplitTextChunks(rendered, FALLBACK_TEXT_CHUNK_CHARACTERS)) do
                            AddFallbackText(parent,
                                chunkIndex == 1 and renderedChunk or
                                    (string.rep("    ", depth + 1) .. renderedChunk), {
                                font = GUIStyle and GUIStyle.Font or nil,
                                color = Color(225, 230, 226),
                                minimumHeight = 26,
                                padding = 6,
                                charactersPerLine = math.max(48, 82 - depth * 5)
                            })
                        end
                    else
                        local paragraphStart = index
                        index = index + 1
                        while index <= #lines and Trim(lines[index]) ~= "" and not StartsBlock(lines, index) do
                            index = index + 1
                        end
                        local paragraph = JoinParagraphLines(lines, paragraphStart, index - 1)
                        if Trim(paragraph) ~= "" then
                            for _, paragraphChunk in ipairs(
                                SplitTextChunks(paragraph, FALLBACK_TEXT_CHUNK_CHARACTERS)) do
                                AddFallbackText(parent, paragraphChunk, {
                                    font = GUIStyle and GUIStyle.Font or nil,
                                    color = Color(230, 232, 230),
                                    minimumHeight = 28,
                                    padding = 8,
                                    charactersPerLine = 82,
                                    lineHeight = 18
                                })
                            end
                            AddFallbackSpacer(parent, 5)
                        end
                    end
                end
            end
        end
    end
    if index <= #lines then
        AddFallbackText(parent,
            "The rest of this document was omitted because it contains too many blocks.", {
                font = GUIStyle and GUIStyle.SmallFont or nil,
                color = Color(169, 196, 184),
                minimumHeight = 32,
                padding = 8
            })
    end
    contentList.BarScroll = 0
end

local function ClearListContent(listBox)
    if not listBox or not listBox.Content then return end
    pcall(function() listBox.Content.ClearChildren() end)
end

local function AddContentMessage(contentList, text, color)
    ClearListContent(contentList)
    AddFallbackText(contentList.Content.RectTransform, text, {
        font = GUIStyle and GUIStyle.Font or nil,
        color = color or Color(200, 210, 205),
        minimumHeight = 60,
        padding = 14,
        charactersPerLine = 76,
        lineHeight = 19
    })
    contentList.BarScroll = 0
end

function MarkdownHelp.Build(parent)
    if not parent then return end

    local topics, discoveryMessage = DiscoverTopics()
    local rootLayout = GUI.LayoutGroup(
        GUI.RectTransform(Vector2(1, 1), parent), nil)
    rootLayout.isHorizontal = true
    rootLayout.Stretch = true
    rootLayout.AbsoluteSpacing = 8

    local navigationFrame = GUI.Frame(
        GUI.RectTransform(Vector2(0.28, 1), rootLayout.RectTransform), "GUIFrame")
    navigationFrame.CanBeFocused = false
    local navigationLayout = GUI.LayoutGroup(
        GUI.RectTransform(Vector2(0.96, 0.96), navigationFrame.RectTransform, GUI.Anchor.Center), nil)
    navigationLayout.isHorizontal = false
    navigationLayout.Stretch = true
    navigationLayout.AbsoluteSpacing = 4

    local navigationTitle = GUI.TextBlock(
        GUI.RectTransform(Vector2(1, 0.065), navigationLayout.RectTransform),
        "TOPICS", nil, GUIStyle and GUIStyle.SubHeadingFont or nil, GUI.Alignment.Center)
    navigationTitle.CanBeFocused = false
    navigationTitle.TextColor = Color(255, 255, 255)
    SetFixedHeight(navigationTitle, 34)

    local navigationList = GUI.ListBox(
        GUI.RectTransform(Vector2(1, 0.935), navigationLayout.RectTransform))
    navigationList.ContentBackground.Color = Color(0, 0, 0, 0)
    navigationList.AutoHideScrollBar = true
    navigationList.Spacing = 2

    local contentFrame = GUI.Frame(
        GUI.RectTransform(Vector2(0.72, 1), rootLayout.RectTransform), "GUIFrame")
    contentFrame.CanBeFocused = false
    local contentLayout = GUI.LayoutGroup(
        GUI.RectTransform(Vector2(0.97, 0.96), contentFrame.RectTransform, GUI.Anchor.Center), nil)
    contentLayout.isHorizontal = false
    contentLayout.Stretch = true
    contentLayout.AbsoluteSpacing = 4

    local headerRow = GUI.LayoutGroup(
        GUI.RectTransform(Vector2(1, 0.065), contentLayout.RectTransform), nil)
    headerRow.isHorizontal = true
    headerRow.Stretch = true
    headerRow.AbsoluteSpacing = 6
    SetFixedHeight(headerRow, 34)

    local selectedTitleText = GUI.TextBlock(
        GUI.RectTransform(Vector2(0.76, 1), headerRow.RectTransform),
        "HELP", nil, GUIStyle and GUIStyle.SubHeadingFont or nil, GUI.Alignment.CenterLeft)
    selectedTitleText.CanBeFocused = false
    selectedTitleText.TextColor = Color(255, 255, 255)
    selectedTitleText.Wrap = true

    local rendererStatusText = GUI.TextBlock(
        GUI.RectTransform(Vector2(0.24, 1), headerRow.RectTransform),
        "", nil, GUIStyle and GUIStyle.SmallFont or nil, GUI.Alignment.CenterRight)
    rendererStatusText.CanBeFocused = false
    rendererStatusText.TextColor = Color(169, 212, 187)

    local contentList = GUI.ListBox(
        GUI.RectTransform(Vector2(1, 0.935), contentLayout.RectTransform))
    contentList.ContentBackground.Color = Color(0, 0, 0, 0)
    contentList.AutoHideScrollBar = false
    contentList.KeepSpaceForScrollBar = true
    contentList.Spacing = 4
    pcall(function() contentList.UpdateDimensions() end)

    local topicButtons = {}

    local function RefreshTopicSelection()
        for key, button in pairs(topicButtons) do
            local isSelected = key == selectedTopicKey
            button.Selected = isSelected
            button.ExternalHighlight = isSelected
        end
    end

    local function RenderTopic(topic)
        selectedTopicKey = topic.key
        selectedTitleText.Text = topic.displayTitle or topic.title or "Help"
        RefreshTopicSelection()
        ClearListContent(contentList)
        contentList.BarScroll = 0

        if not topic.content then
            rendererStatusText.Text = "unavailable"
            AddContentMessage(
                contentList,
                (topic.error or "This topic could not be read.") .. "\n\n" .. tostring(topic.path or ""),
                Color(255, 150, 130))
            return
        end

        local renderer = TryInitializeCSharpRenderer()
        local fallbackReason = csharpUnavailableReason
        if renderer then
            local ok, result = pcall(function()
                return renderer.Render(contentList, topic.content, topic.path)
            end)
            local renderSucceeded = ok and (result == true or tostring(result or "") == "")
            if renderSucceeded then
                rendererStatusText.Text = "native"
                contentList.BarScroll = 0
                return
            end
            fallbackReason = ok and tostring(result or "C# renderer returned failure.") or tostring(result)
        end

        ClearListContent(contentList)
        rendererStatusText.Text = "Lua fallback"
        LogFallbackDiagnostic(fallbackReason)
        local fallbackOk, fallbackError = pcall(RenderLuaFallback, contentList, topic.content)
        if not fallbackOk then
            AddContentMessage(
                contentList,
                "Both Markdown renderers failed.\n\n" .. tostring(fallbackError),
                Color(255, 130, 110))
        end
    end

    for _, topic in ipairs(topics) do
        local capturedTopic = topic
        local button = GUI.Button(
            GUI.RectTransform(Vector2(1, 0), navigationList.Content.RectTransform),
            capturedTopic.displayTitle,
            GUI.Alignment.CenterLeft,
            "MainMenuGUIButton")
        button.RectTransform.MinSize = Point(0, 39)
        button.RectTransform.MaxSize = Point(100000, 39)
        button.TextBlock.Wrap = true
        pcall(function() button.ForceUpperCase = ForceUpperCase.Yes end)
        button.ToolTip = capturedTopic.error and
            (capturedTopic.error .. "\n" .. capturedTopic.path) or capturedTopic.path
        button.OnClicked = function()
            RenderTopic(capturedTopic)
            return true
        end
        topicButtons[capturedTopic.key] = button
    end

    local initialTopic = nil
    if selectedTopicKey then
        for _, topic in ipairs(topics) do
            if topic.key == selectedTopicKey then
                initialTopic = topic
                break
            end
        end
    end
    if not initialTopic then
        for _, topic in ipairs(topics) do
            if topic.content then
                initialTopic = topic
                break
            end
        end
    end
    initialTopic = initialTopic or topics[1]

    if initialTopic then
        RenderTopic(initialTopic)
        if discoveryMessage then
            rendererStatusText.ToolTip = discoveryMessage
            navigationTitle.ToolTip = discoveryMessage
        end
    else
        selectedTitleText.Text = "HELP"
        rendererStatusText.Text = ""
        AddContentMessage(contentList, discoveryMessage or "No help topics are available.", Color(200, 210, 205))
    end
end

return MarkdownHelp
