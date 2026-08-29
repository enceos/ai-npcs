using Barotrauma;
using Microsoft.Xna.Framework;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace AI_NPCs.Client;

/// <summary>
/// A deliberately self-contained Markdown renderer for the in-menu AI NPCs help browser.
/// It parses the subset used by the bundled Wiki documents into native Barotrauma GUI
/// components instead of treating GUITextBlock rich text as HTML or Markdown.
/// </summary>
public static class MarkdownHelpRenderer
{
    private const int MaxDocumentCharacters = 512 * 1024;
    private const int MaxBlocks = 4096;
    private const int MaxTableRows = 256;
    private const int MaxTableColumns = 12;
    private const int MaxInlineRecursion = 8;
    private const int MaxNativeTableCellCharacters = 4000;
    private const int MaxNativeTableCellBreaks = 24;
    private const int ParagraphChunkCharacters = 12000;
    private const int CodeChunkCharacters = 10000;
    private const int CodeChunkLines = 90;
    private const float CodeTextScale = 0.80f;
    private const float CodeHeightScale = 0.80f;

    private static readonly Color BodyColor = new(230, 232, 230);
    private static readonly Color MutedColor = new(169, 196, 184);
    private static readonly Color QuoteColor = new(169, 212, 187);
    private static readonly Color HeadingColor = Color.White;
    private static readonly Color SubHeadingColor = new(220, 230, 224);
    private static readonly Color LevelThreeHeadingColor = new(210, 235, 245);
    private static readonly Color CodeColor = new(230, 225, 205);
    private static readonly Color CodeBackground = new(14, 20, 18, 210);
    private static readonly Color TableHeaderBackground = new(42, 58, 51, 235);
    private static readonly Color TableOddBackground = new(24, 34, 30, 215);
    private static readonly Color TableEvenBackground = new(30, 42, 37, 215);
    private static readonly Color RuleColor = new(105, 128, 118, 185);

    /// <summary>
    /// Returns an empty string on success. Any non-empty return value is a diagnostic
    /// that tells Lua to discard partial output and invoke the fallback renderer.
    /// </summary>
    public static string Render(GUIListBox target, string markdown, string sourcePath)
    {
        if (target == null) { return "The Markdown target list was null."; }

        try
        {
            target.Content.ClearChildren();
            target.Spacing = 4;
            target.AutoHideScrollBar = false;
            target.KeepSpaceForScrollBar = true;
            target.UpdateDimensions();
            target.BarScroll = 0f;

            markdown = NormalizeDocument(markdown);
            if (markdown.Length > MaxDocumentCharacters)
            {
                return $"The document exceeds the native renderer limit ({MaxDocumentCharacters / 1024} KiB).";
            }

            List<MarkdownBlock> blocks = MarkdownParser.Parse(markdown);
            var renderer = new NativeRenderer(target);
            renderer.Render(blocks);
            target.BarScroll = 0f;
            return string.Empty;
        }
        catch (Exception exception)
        {
            try { target.Content.ClearChildren(); }
            catch { }
            string source = string.IsNullOrWhiteSpace(sourcePath)
                ? string.Empty
                : " [" + sourcePath + "]";
            return exception.GetType().Name + ": " + exception.Message + source;
        }
    }

    /// <summary>
    /// Copies Markdown code through MonoGame's SDL-backed platform clipboard.
    /// Kept public so the Lua fallback renderer can reuse the same guarded path.
    /// </summary>
    public static bool CopyTextToClipboard(string text)
    {
        try
        {
            Clipboard.SetText(text ?? string.Empty);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string NormalizeDocument(string? value)
    {
        value ??= string.Empty;
        if (value.Length > 0 && value[0] == '\uFEFF') { value = value[1..]; }
        return value.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
    }

    private enum BlockKind
    {
        Heading,
        Paragraph,
        Quote,
        ListItem,
        Code,
        Rule,
        Table
    }

    private sealed class MarkdownBlock
    {
        public BlockKind Kind { get; init; }
        public string Text { get; init; } = string.Empty;
        public string Info { get; init; } = string.Empty;
        public int Level { get; init; }
        public int Depth { get; init; }
        public int Number { get; init; }
        public bool Ordered { get; init; }
        public int OmittedCount { get; init; }
        public List<List<string>> Rows { get; init; } = new();
    }

    private static class MarkdownParser
    {
        private static readonly Regex HeadingRegex = new(
            @"^\s*(#{1,6})\s+(.+?)\s*$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex UnorderedListRegex = new(
            @"^(\s*)[-+*]\s+(.+)$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex OrderedListRegex = new(
            @"^(\s*)(\d+)[.)]\s+(.+)$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        public static List<MarkdownBlock> Parse(string markdown)
        {
            string[] lines = markdown.Split('\n');
            int index = SkipFrontMatter(lines);
            var blocks = new List<MarkdownBlock>();

            while (index < lines.Length && blocks.Count < MaxBlocks)
            {
                string line = lines[index];
                if (string.IsNullOrWhiteSpace(line))
                {
                    index++;
                    continue;
                }

                if (TryGetFence(line, out string fence, out string language))
                {
                    var code = new StringBuilder();
                    index++;
                    while (index < lines.Length && !IsFenceCloser(lines[index], fence))
                    {
                        if (code.Length > 0) { code.Append('\n'); }
                        code.Append(lines[index]);
                        index++;
                    }
                    if (index < lines.Length) { index++; }
                    blocks.Add(new MarkdownBlock
                    {
                        Kind = BlockKind.Code,
                        Text = code.ToString(),
                        Info = language.Trim()
                    });
                    continue;
                }

                Match heading = HeadingRegex.Match(line);
                if (heading.Success)
                {
                    string text = Regex.Replace(heading.Groups[2].Value, @"\s+#+\s*$", string.Empty);
                    blocks.Add(new MarkdownBlock
                    {
                        Kind = BlockKind.Heading,
                        Level = heading.Groups[1].Value.Length,
                        Text = text.Trim()
                    });
                    index++;
                    continue;
                }

                if (IsHorizontalRule(line))
                {
                    blocks.Add(new MarkdownBlock { Kind = BlockKind.Rule });
                    index++;
                    continue;
                }

                if (IsTableStart(lines, index))
                {
                    List<List<string>> rows = new()
                    {
                        SplitPipeRow(lines[index])
                    };
                    index += 2;
                    int omittedRows = 0;
                    while (index < lines.Length &&
                           !string.IsNullOrWhiteSpace(lines[index]) &&
                           lines[index].Contains('|'))
                    {
                        if (rows.Count < MaxTableRows)
                        {
                            rows.Add(SplitPipeRow(lines[index]));
                        }
                        else
                        {
                            omittedRows++;
                        }
                        index++;
                    }
                    blocks.Add(new MarkdownBlock
                    {
                        Kind = BlockKind.Table,
                        Rows = rows,
                        OmittedCount = omittedRows
                    });
                    continue;
                }

                if (TryParseQuote(lines, ref index, out string quoteText))
                {
                    blocks.Add(new MarkdownBlock
                    {
                        Kind = BlockKind.Quote,
                        Text = quoteText
                    });
                    continue;
                }

                if (TryParseListItem(lines, ref index, out MarkdownBlock? listBlock))
                {
                    blocks.Add(listBlock!);
                    continue;
                }

                int paragraphStart = index;
                index++;
                while (index < lines.Length &&
                       !string.IsNullOrWhiteSpace(lines[index]) &&
                       !StartsBlock(lines, index))
                {
                    index++;
                }
                blocks.Add(new MarkdownBlock
                {
                    Kind = BlockKind.Paragraph,
                    Text = JoinParagraphLines(lines, paragraphStart, index - 1)
                });
            }

            if (index < lines.Length && blocks.Count >= MaxBlocks)
            {
                blocks.Add(new MarkdownBlock
                {
                    Kind = BlockKind.Quote,
                    Text = "The rest of this document was omitted because it contains too many blocks."
                });
            }

            return blocks;
        }

        private static int SkipFrontMatter(string[] lines)
        {
            if (lines.Length == 0 || !string.Equals(lines[0].Trim(), "---", StringComparison.Ordinal))
            {
                return 0;
            }
            int limit = Math.Min(lines.Length, 64);
            for (int index = 1; index < limit; index++)
            {
                if (string.Equals(lines[index].Trim(), "---", StringComparison.Ordinal))
                {
                    return index + 1;
                }
            }
            return 0;
        }

        private static bool StartsBlock(string[] lines, int index)
        {
            if (index < 0 || index >= lines.Length) { return true; }
            string line = lines[index];
            if (string.IsNullOrWhiteSpace(line)) { return true; }
            if (TryGetFence(line, out _, out _)) { return true; }
            if (HeadingRegex.IsMatch(line)) { return true; }
            if (IsHorizontalRule(line)) { return true; }
            if (Regex.IsMatch(line, @"^\s*>\s?")) { return true; }
            if (UnorderedListRegex.IsMatch(line) || OrderedListRegex.IsMatch(line)) { return true; }
            if (IsTableStart(lines, index)) { return true; }
            return false;
        }

        private static bool TryParseQuote(string[] lines, ref int index, out string text)
        {
            text = string.Empty;
            if (index >= lines.Length || !Regex.IsMatch(lines[index], @"^\s*>\s?")) { return false; }

            var quoteLines = new List<string>();
            while (index < lines.Length)
            {
                Match match = Regex.Match(lines[index], @"^\s*>\s?(.*)$");
                if (!match.Success) { break; }
                quoteLines.Add(match.Groups[1].Value);
                index++;
            }
            text = JoinParagraphLines(quoteLines.ToArray(), 0, quoteLines.Count - 1);
            return true;
        }

        private static bool TryParseListItem(
            string[] lines,
            ref int index,
            out MarkdownBlock? block)
        {
            block = null;
            if (index >= lines.Length) { return false; }

            string line = lines[index];
            Match unordered = UnorderedListRegex.Match(line);
            Match ordered = OrderedListRegex.Match(line);
            if (!unordered.Success && !ordered.Success) { return false; }

            string indent;
            string itemText;
            bool isOrdered;
            int number;
            if (ordered.Success)
            {
                indent = ordered.Groups[1].Value;
                int.TryParse(ordered.Groups[2].Value, out number);
                itemText = ordered.Groups[3].Value;
                isOrdered = true;
            }
            else
            {
                indent = unordered.Groups[1].Value;
                itemText = unordered.Groups[2].Value;
                isOrdered = false;
                number = 0;
            }

            int originalIndent = indent.Replace("\t", "    ", StringComparison.Ordinal).Length;
            var parts = new List<string> { itemText };
            index++;
            while (index < lines.Length && !string.IsNullOrWhiteSpace(lines[index]))
            {
                if (UnorderedListRegex.IsMatch(lines[index]) || OrderedListRegex.IsMatch(lines[index]))
                {
                    break;
                }
                if (StartsBlock(lines, index)) { break; }

                int continuationIndent = lines[index].TakeWhile(char.IsWhiteSpace).Count();
                if (continuationIndent <= originalIndent && !string.IsNullOrWhiteSpace(lines[index]))
                {
                    break;
                }
                parts.Add(lines[index].Trim());
                index++;
            }

            block = new MarkdownBlock
            {
                Kind = BlockKind.ListItem,
                Text = string.Join(" ", parts),
                Ordered = isOrdered,
                Number = number,
                Depth = Math.Min(6, originalIndent / 2)
            };
            return true;
        }

        private static string JoinParagraphLines(string[] lines, int first, int last)
        {
            if (first > last || first < 0 || last >= lines.Length) { return string.Empty; }
            var builder = new StringBuilder();
            for (int index = first; index <= last; index++)
            {
                string line = lines[index];
                bool hardBreak = Regex.IsMatch(line, @"(?: {2,}|\\)\s*$");
                line = Regex.Replace(line, @"(?: {2,}|\\)\s*$", string.Empty).Trim();
                builder.Append(line);
                if (index < last) { builder.Append(hardBreak ? '\n' : ' '); }
            }
            return builder.ToString();
        }

        private static bool TryGetFence(string line, out string fence, out string info)
        {
            fence = string.Empty;
            info = string.Empty;
            Match match = Regex.Match(line, @"^\s*([`~]{3,})\s*(.*?)\s*$");
            if (!match.Success) { return false; }
            string candidate = match.Groups[1].Value;
            if (candidate.Any(character => character != candidate[0])) { return false; }
            fence = candidate;
            info = match.Groups[2].Value;
            return true;
        }

        private static bool IsFenceCloser(string line, string openingFence)
        {
            string trimmed = line.Trim();
            if (trimmed.Length < openingFence.Length || trimmed[0] != openingFence[0]) { return false; }
            int repeated = 0;
            while (repeated < trimmed.Length && trimmed[repeated] == openingFence[0]) { repeated++; }
            return repeated >= openingFence.Length && string.IsNullOrWhiteSpace(trimmed[repeated..]);
        }

        private static bool IsHorizontalRule(string line)
        {
            string compact = new(line.Where(character => !char.IsWhiteSpace(character)).ToArray());
            if (compact.Length < 3) { return false; }
            char marker = compact[0];
            if (marker is not ('*' or '-' or '_')) { return false; }
            return compact.All(character => character == marker);
        }

        private static bool IsTableStart(string[] lines, int index)
        {
            if (index < 0 || index + 1 >= lines.Length || !lines[index].Contains('|')) { return false; }
            return IsTableSeparator(lines[index + 1]);
        }

        private static bool IsTableSeparator(string line)
        {
            List<string> cells = SplitPipeRow(line);
            if (cells.Count == 0) { return false; }
            foreach (string cell in cells)
            {
                string compact = new(cell.Where(character => !char.IsWhiteSpace(character)).ToArray());
                if (!Regex.IsMatch(compact, @"^:?-{3,}:?$") ) { return false; }
            }
            return true;
        }

        private static List<string> SplitPipeRow(string line)
        {
            string value = line.Trim();
            if (value.StartsWith('|')) { value = value[1..]; }
            if (value.EndsWith('|') && !value.EndsWith("\\|", StringComparison.Ordinal))
            {
                value = value[..^1];
            }

            var cells = new List<string>();
            var current = new StringBuilder();
            bool escaped = false;
            bool inCode = false;
            int codeFenceLength = 0;

            for (int index = 0; index < value.Length; index++)
            {
                char character = value[index];
                if (escaped)
                {
                    current.Append(character);
                    escaped = false;
                    continue;
                }
                if (character == '\\')
                {
                    current.Append(character);
                    escaped = true;
                    continue;
                }
                if (character == '`')
                {
                    int run = 1;
                    while (index + run < value.Length && value[index + run] == '`') { run++; }
                    current.Append('`', run);
                    index += run - 1;
                    if (!inCode)
                    {
                        inCode = true;
                        codeFenceLength = run;
                    }
                    else if (run == codeFenceLength)
                    {
                        inCode = false;
                        codeFenceLength = 0;
                    }
                    continue;
                }
                if (character == '|' && !inCode)
                {
                    cells.Add(current.ToString().Trim());
                    current.Clear();
                    continue;
                }
                current.Append(character);
            }
            cells.Add(current.ToString().Trim());
            return cells.Take(MaxTableColumns).ToList();
        }
    }

    [Flags]
    private enum InlineStyle
    {
        None = 0,
        Bold = 1,
        Italic = 2,
        Code = 4,
        Link = 8
    }

    private sealed class InlineSpan
    {
        public string Text { get; init; } = string.Empty;
        public InlineStyle Style { get; init; }
        public string Url { get; init; } = string.Empty;
    }

    private sealed class RichInlineResult
    {
        public string RichText { get; init; } = string.Empty;
        public string PlainText { get; init; } = string.Empty;
        public Dictionary<string, string> Links { get; init; } = new(StringComparer.Ordinal);
    }

    private static class InlineParser
    {
        private static readonly Regex BreakTagRegex = new(
            @"<br\s*/?>",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static RichInlineResult Build(string input)
        {
            input = BreakTagRegex.Replace(input ?? string.Empty, "\n");
            List<InlineSpan> spans = ParseRange(input, InlineStyle.None, 0);
            var rich = new StringBuilder();
            var plain = new StringBuilder();
            var links = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (InlineSpan span in spans)
            {
                if (span.Text.Length == 0) { continue; }
                string safeText = span.Text.Replace('‖', '¦');
                plain.Append(safeText);

                string? color = ColorForStyle(span.Style);
                string? token = null;
                if (span.Style.HasFlag(InlineStyle.Link) && TryGetSafeHttpUri(span.Url, out Uri? uri))
                {
                    token = "mdlink:" + links.Count;
                    links[token] = uri!.AbsoluteUri;
                }

                if (color == null && token == null)
                {
                    rich.Append(safeText);
                    continue;
                }

                rich.Append('‖');
                bool wroteAttribute = false;
                if (color != null)
                {
                    rich.Append("color:").Append(color);
                    wroteAttribute = true;
                }
                if (token != null)
                {
                    if (wroteAttribute) { rich.Append(';'); }
                    rich.Append("metadata:").Append(token);
                }
                rich.Append('‖').Append(safeText).Append("‖end‖");
            }

            return new RichInlineResult
            {
                RichText = rich.ToString(),
                PlainText = plain.ToString(),
                Links = links
            };
        }

        private static List<InlineSpan> ParseRange(string text, InlineStyle inherited, int recursion)
        {
            if (recursion >= MaxInlineRecursion)
            {
                return new List<InlineSpan>
                {
                    new() { Text = text, Style = inherited }
                };
            }

            var result = new List<InlineSpan>();
            var plain = new StringBuilder();

            void flushPlain()
            {
                if (plain.Length == 0) { return; }
                AddSpan(result, plain.ToString(), inherited, string.Empty);
                plain.Clear();
            }

            int index = 0;
            while (index < text.Length)
            {
                char current = text[index];

                if (current == '\\' && index + 1 < text.Length && IsEscapable(text[index + 1]))
                {
                    plain.Append(text[index + 1]);
                    index += 2;
                    continue;
                }

                if (current == '`')
                {
                    int fenceLength = CountRun(text, index, '`');
                    string delimiter = new('`', fenceLength);
                    int close = FindUnescaped(text, delimiter, index + fenceLength);
                    if (close >= 0)
                    {
                        flushPlain();
                        string code = text.Substring(index + fenceLength, close - index - fenceLength)
                            .Replace('\n', ' ')
                            .Trim();
                        AddSpan(result, code, inherited | InlineStyle.Code, string.Empty);
                        index = close + fenceLength;
                        continue;
                    }
                }

                if (current == '!' && index + 1 < text.Length && text[index + 1] == '[' &&
                    TryParseLink(text, index + 1, out string imageLabel, out string imageUrl, out int imageEnd))
                {
                    flushPlain();
                    if (TryGetSafeHttpUri(imageUrl, out _))
                    {
                        foreach (InlineSpan span in ParseRange(imageLabel, inherited | InlineStyle.Link, recursion + 1))
                        {
                            AddSpan(result, span.Text, span.Style, imageUrl);
                        }
                    }
                    else
                    {
                        AddSpan(result, imageLabel, inherited, string.Empty);
                    }
                    index = imageEnd;
                    continue;
                }

                if (current == '[' && TryParseLink(text, index, out string label, out string url, out int linkEnd))
                {
                    flushPlain();
                    if (TryGetSafeHttpUri(url, out _))
                    {
                        foreach (InlineSpan span in ParseRange(label, inherited | InlineStyle.Link, recursion + 1))
                        {
                            AddSpan(result, span.Text, span.Style | InlineStyle.Link, url);
                        }
                    }
                    else
                    {
                        foreach (InlineSpan span in ParseRange(label, inherited, recursion + 1))
                        {
                            AddSpan(result, span.Text, span.Style, span.Url);
                        }
                        AddSpan(result, " (" + url + ")", inherited, string.Empty);
                    }
                    index = linkEnd;
                    continue;
                }

                if ((current == '*' || current == '_') && IsPotentialEmphasisStart(text, index))
                {
                    int run = Math.Min(3, CountRun(text, index, current));
                    int delimiterLength = run >= 3 ? 3 : run >= 2 ? 2 : 1;
                    string delimiter = new(current, delimiterLength);
                    int close = FindEmphasisClose(text, delimiter, index + delimiterLength);
                    if (close >= 0)
                    {
                        flushPlain();
                        InlineStyle addedStyle = delimiterLength switch
                        {
                            3 => InlineStyle.Bold | InlineStyle.Italic,
                            2 => InlineStyle.Bold,
                            _ => InlineStyle.Italic
                        };
                        string content = text.Substring(
                            index + delimiterLength,
                            close - index - delimiterLength);
                        foreach (InlineSpan span in ParseRange(content, inherited | addedStyle, recursion + 1))
                        {
                            AddSpan(result, span.Text, span.Style, span.Url);
                        }
                        index = close + delimiterLength;
                        continue;
                    }
                }

                plain.Append(current);
                index++;
            }

            flushPlain();
            return result;
        }

        private static void AddSpan(
            List<InlineSpan> spans,
            string text,
            InlineStyle style,
            string url)
        {
            if (text.Length == 0) { return; }
            InlineSpan? previous = spans.Count > 0 ? spans[^1] : null;
            if (previous != null && previous.Style == style &&
                string.Equals(previous.Url, url, StringComparison.Ordinal))
            {
                spans[^1] = new InlineSpan
                {
                    Text = previous.Text + text,
                    Style = style,
                    Url = url
                };
                return;
            }
            spans.Add(new InlineSpan { Text = text, Style = style, Url = url });
        }

        private static bool TryParseLink(
            string text,
            int openBracket,
            out string label,
            out string url,
            out int endIndex)
        {
            label = string.Empty;
            url = string.Empty;
            endIndex = openBracket;
            if (openBracket < 0 || openBracket >= text.Length || text[openBracket] != '[') { return false; }

            int closeBracket = FindUnescaped(text, "]", openBracket + 1);
            if (closeBracket < 0 || closeBracket + 1 >= text.Length || text[closeBracket + 1] != '(')
            {
                return false;
            }

            int targetStart = closeBracket + 2;
            int depth = 0;
            bool escaped = false;
            int closeParen = -1;
            for (int index = targetStart; index < text.Length; index++)
            {
                char character = text[index];
                if (escaped)
                {
                    escaped = false;
                    continue;
                }
                if (character == '\\')
                {
                    escaped = true;
                    continue;
                }
                if (character == '(') { depth++; }
                else if (character == ')')
                {
                    if (depth == 0)
                    {
                        closeParen = index;
                        break;
                    }
                    depth--;
                }
            }
            if (closeParen < 0) { return false; }

            label = text.Substring(openBracket + 1, closeBracket - openBracket - 1);
            string target = text.Substring(targetStart, closeParen - targetStart).Trim();
            if (target.StartsWith('<') && target.EndsWith('>') && target.Length > 2)
            {
                target = target[1..^1].Trim();
            }
            int titleSeparator = FindWhitespaceOutsideEscapes(target);
            if (titleSeparator >= 0) { target = target[..titleSeparator].Trim(); }
            target = target.Replace("\\(", "(", StringComparison.Ordinal)
                .Replace("\\)", ")", StringComparison.Ordinal);
            if (label.Length == 0 || target.Length == 0) { return false; }

            url = target;
            endIndex = closeParen + 1;
            return true;
        }

        private static int FindWhitespaceOutsideEscapes(string value)
        {
            bool escaped = false;
            for (int index = 0; index < value.Length; index++)
            {
                if (escaped)
                {
                    escaped = false;
                    continue;
                }
                if (value[index] == '\\')
                {
                    escaped = true;
                    continue;
                }
                if (char.IsWhiteSpace(value[index])) { return index; }
            }
            return -1;
        }

        private static int FindEmphasisClose(string text, string delimiter, int start)
        {
            int search = start;
            while (search < text.Length)
            {
                int found = FindUnescaped(text, delimiter, search);
                if (found < 0) { return -1; }
                int after = found + delimiter.Length;
                if (found > start && (after >= text.Length || !char.IsLetterOrDigit(text[after])))
                {
                    return found;
                }
                search = found + delimiter.Length;
            }
            return -1;
        }

        private static int FindUnescaped(string text, string needle, int start)
        {
            int index = start;
            while (index <= text.Length - needle.Length)
            {
                int found = text.IndexOf(needle, index, StringComparison.Ordinal);
                if (found < 0) { return -1; }
                int slashes = 0;
                for (int before = found - 1; before >= 0 && text[before] == '\\'; before--) { slashes++; }
                if (slashes % 2 == 0) { return found; }
                index = found + needle.Length;
            }
            return -1;
        }

        private static int CountRun(string text, int start, char character)
        {
            int length = 0;
            while (start + length < text.Length && text[start + length] == character) { length++; }
            return length;
        }

        private static bool IsPotentialEmphasisStart(string text, int index)
        {
            if (index + 1 >= text.Length || char.IsWhiteSpace(text[index + 1])) { return false; }
            if (text[index] == '_' && index > 0 && char.IsLetterOrDigit(text[index - 1])) { return false; }
            return true;
        }

        private static bool IsEscapable(char character)
        {
            return character is '\\' or '`' or '*' or '_' or '{' or '}' or '[' or ']' or
                '(' or ')' or '#' or '+' or '-' or '.' or '!' or '|' or '>';
        }

        private static string? ColorForStyle(InlineStyle style)
        {
            if (style.HasFlag(InlineStyle.Link)) { return "gui.blue"; }
            if (style.HasFlag(InlineStyle.Code)) { return "gui.yellow"; }
            if (style.HasFlag(InlineStyle.Bold)) { return "gui.orange"; }
            if (style.HasFlag(InlineStyle.Italic)) { return "gui.green"; }
            return null;
        }
    }

    private sealed class NativeRenderer
    {
        private readonly GUIListBox target;
        private readonly RectTransform contentParent;
        private int renderedChildren;

        public NativeRenderer(GUIListBox target)
        {
            this.target = target;
            contentParent = target.Content.RectTransform;
        }

        public void Render(IReadOnlyList<MarkdownBlock> blocks)
        {
            if (blocks.Count == 0)
            {
                AddRichTextBlock(
                    "This help topic is empty.",
                    GUIStyle.Font,
                    MutedColor,
                    52,
                    14);
                return;
            }

            foreach (MarkdownBlock block in blocks)
            {
                if (renderedChildren >= MaxBlocks) { break; }
                switch (block.Kind)
                {
                    case BlockKind.Heading:
                        RenderHeading(block.Level, block.Text);
                        break;
                    case BlockKind.Paragraph:
                        RenderParagraph(block.Text);
                        break;
                    case BlockKind.Quote:
                        RenderQuote(block.Text);
                        break;
                    case BlockKind.ListItem:
                        RenderListItem(block);
                        break;
                    case BlockKind.Code:
                        RenderCode(block.Info, block.Text);
                        break;
                    case BlockKind.Rule:
                        RenderRule();
                        break;
                    case BlockKind.Table:
                        RenderTable(block.Rows, block.OmittedCount);
                        break;
                }
            }
        }

        private void RenderHeading(int level, string text)
        {
            GUIFont font = level <= 2 ? GUIStyle.SubHeadingFont :
                level <= 4 ? GUIStyle.Font : GUIStyle.SmallFont;
            Color color = level == 1 ? HeadingColor :
                level == 3 ? LevelThreeHeadingColor : SubHeadingColor;
            float textScale = level == 3 ? 1.20f : 1f;
            int minimum = level switch
            {
                1 => 48,
                2 => 42,
                3 => 34,
                4 => 30,
                _ => 26
            };
            if (level <= 2) { AddSpacer(level == 1 ? 4 : 2); }
            foreach (string chunk in SplitTextChunks(text, ParagraphChunkCharacters))
            {
                AddRichTextBlock(
                    chunk,
                    font,
                    color,
                    minimum,
                    level <= 2 ? 10 : 7,
                    textScale: textScale);
            }
            AddSpacer(level == 1 ? 5 : 3);
        }

        private void RenderParagraph(string text)
        {
            foreach (string chunk in SplitTextChunks(text, ParagraphChunkCharacters))
            {
                AddRichTextBlock(chunk, GUIStyle.Font, BodyColor, 28, 9);
            }
            AddSpacer(4);
        }

        private void RenderQuote(string text)
        {
            foreach (string chunk in SplitTextChunks(text, ParagraphChunkCharacters))
            {
                RichInlineResult inline = InlineParser.Build(chunk);
                var frame = new GUIFrame(
                    new RectTransform(new Vector2(1f, 0f), contentParent),
                    style: null,
                    color: new Color(20, 32, 27, 210))
                {
                    CanBeFocused = false
                };
                var bar = new GUIFrame(
                    new RectTransform(new Vector2(0.008f, 0.88f), frame.RectTransform, Anchor.CenterLeft),
                    style: null,
                    color: QuoteColor)
                {
                    CanBeFocused = false
                };
                bar.RectTransform.MinSize = new Point(3, 0);

                var block = CreateRichTextBlock(
                    frame.RectTransform,
                    inline,
                    GUIStyle.SmallFont,
                    QuoteColor,
                    new Vector2(0.95f, 0f),
                    Anchor.TopRight,
                    30,
                    12,
                    new Vector4(8, 6, 8, 6));
                int height = Math.Max(34, block.Rect.Height + 6);
                SetFixedHeight(frame, height);
                renderedChildren++;
                AddSpacer(3);
            }
            AddSpacer(2);
        }

        private void RenderListItem(MarkdownBlock block)
        {
            string prefix = block.Ordered
                ? Math.Max(1, block.Number).ToString() + ". "
                : "• ";
            int indent = 10 + Math.Clamp(block.Depth, 0, 6) * 18;
            bool first = true;
            foreach (string chunk in SplitTextChunks(prefix + block.Text, ParagraphChunkCharacters))
            {
                AddRichTextBlock(
                    first ? chunk : "    " + chunk,
                    GUIStyle.Font,
                    BodyColor,
                    27,
                    7,
                    new Vector4(indent, 2, 8, 3));
                first = false;
            }
        }

        private void RenderCode(string language, string code)
        {
            string label = string.IsNullOrWhiteSpace(language)
                ? "CODE"
                : "CODE · " + language.Trim().ToUpperInvariant();
            AddCodeHeader(label, code);

            foreach (string chunk in SplitCodeChunks(code))
            {
                var frame = new GUIFrame(
                    new RectTransform(new Vector2(1f, 0f), contentParent),
                    style: null,
                    color: CodeBackground)
                {
                    CanBeFocused = false
                };
                var codeBlock = CreatePlainTextBlock(
                    frame.RectTransform,
                    chunk,
                    GUIStyle.MonospacedFont,
                    CodeColor,
                    new Vector2(0.97f, 0f),
                    Anchor.TopCenter,
                    30,
                    14,
                    new Vector4(8, 7, 8, 7),
                    CodeTextScale);
                int originalCodeHeight = codeBlock.Rect.Height;
                int scaledCodeHeight = Math.Max(
                    1,
                    (int)Math.Ceiling(originalCodeHeight * CodeHeightScale));
                SetFixedHeight(codeBlock, scaledCodeHeight);
                int frameHeight = Math.Max(
                    1,
                    (int)Math.Ceiling((originalCodeHeight + 6) * CodeHeightScale));
                SetFixedHeight(frame, frameHeight);
                renderedChildren++;
                AddSpacer(3);
            }
            AddSpacer(5);
        }

        private void AddCodeHeader(string label, string code)
        {
            const string copyToolTip = "Copy this complete code block to the clipboard.";
            var header = new GUILayoutGroup(
                new RectTransform(new Vector2(1f, 0f), contentParent),
                isHorizontal: true)
            {
                AbsoluteSpacing = 6,
                Stretch = true,
                CanBeFocused = false
            };
            SetFixedHeight(header, 24);

            var labelBlock = new GUITextBlock(
                new RectTransform(new Vector2(0.82f, 1f), header.RectTransform),
                label,
                font: GUIStyle.SmallFont,
                textAlignment: Alignment.CenterLeft,
                wrap: false)
            {
                CanBeFocused = false,
                TextColor = new Color(220, 210, 150),
                Padding = new Vector4(4, 0, 4, 0)
            };

            var copySlot = new GUIFrame(
                new RectTransform(new Vector2(0.18f, 1f), header.RectTransform),
                style: null)
            {
                CanBeFocused = false
            };

            var copyButton = new GUIButton(
                new RectTransform(new Vector2(0.6f, 0.6f), copySlot.RectTransform, Anchor.Center),
                string.Empty,
                textAlignment: Alignment.Center,
                style: null)
            {
                ToolTip = copyToolTip,
                Color = Color.Transparent,
                HoverColor = Color.Transparent,
                SelectedColor = Color.Transparent,
                PressedColor = Color.Transparent
            };

            var copyText = new GUITextBlock(
                new RectTransform(Vector2.One, copyButton.RectTransform),
                "[COPY]",
                font: GUIStyle.SmallFont,
                textAlignment: Alignment.Center,
                wrap: false)
            {
                CanBeFocused = false,
                TextColor = new Color(220, 210, 150),
                HoverTextColor = new Color(235, 230, 185)
            };

            int copyStateRevision = 0;
            copyButton.OnClicked = (button, _) =>
            {
                int revision = ++copyStateRevision;
                bool copied = CopyTextToClipboard(code);
                copyText.Text = copied ? "[COPIED]" : "[FAILED]";
                button.ToolTip = copied
                    ? "The complete code block was copied to the clipboard."
                    : "The operating-system clipboard was unavailable.";
                button.Flash(copied ? new Color(44, 208, 150) : new Color(230, 90, 75), 0.8f);
                CoroutineManager.StartCoroutine(
                    ResetCopyStateAfterFlash(
                        () =>
                        {
                            if (revision != copyStateRevision) { return; }
                            copyText.Text = "[COPY]";
                            button.ToolTip = copyToolTip;
                        }),
                    "AI_NPCs_MarkdownCopyReset_" + Guid.NewGuid().ToString("N"));
                return true;
            };

            renderedChildren++;
        }

        private static IEnumerable<CoroutineStatus> ResetCopyStateAfterFlash(Action reset)
        {
            double resetAt = Timing.TotalTime + 0.8;
            while (Timing.TotalTime < resetAt)
            {
                yield return CoroutineStatus.Running;
            }

            try { reset(); }
            catch { /* The article may have been replaced while the flash was running. */ }
        }

        private void RenderRule()
        {
            AddSpacer(5);
            var rule = new GUIFrame(
                new RectTransform(new Vector2(1f, 0f), contentParent),
                style: null,
                color: RuleColor)
            {
                CanBeFocused = false
            };
            SetFixedHeight(rule, 2);
            renderedChildren++;
            AddSpacer(6);
        }

        private void RenderTable(List<List<string>> rows, int omittedRows)
        {
            if (rows.Count == 0) { return; }
            int columns = Math.Min(
                MaxTableColumns,
                Math.Max(1, rows.Max(row => row.Count)));
            float width = GetContentWidth();
            float cellWidth = (width - Math.Max(0, columns - 1) * 2f) / columns;

            bool hasExtremeCell = rows
                .SelectMany(row => row)
                .Any(IsExtremeTableCell);
            if (columns > 5 || cellWidth < 112f || hasExtremeCell)
            {
                RenderStackedTable(rows, columns, omittedRows);
                return;
            }

            var tableFrame = new GUIFrame(
                new RectTransform(new Vector2(1f, 0f), contentParent),
                style: null,
                color: Color.Transparent)
            {
                CanBeFocused = false
            };

            int y = 0;
            int rowCount = Math.Min(rows.Count, MaxTableRows);
            for (int rowIndex = 0; rowIndex < rowCount; rowIndex++)
            {
                List<string> row = rows[rowIndex];
                bool isHeader = rowIndex == 0;
                GUIFont font = isHeader ? GUIStyle.SmallFont : GUIStyle.Font;
                int rowHeight = 30;
                for (int column = 0; column < columns; column++)
                {
                    RichInlineResult measured = InlineParser.Build(column < row.Count ? row[column] : string.Empty);
                    rowHeight = Math.Max(rowHeight, MeasureWrappedHeight(
                        font,
                        measured.PlainText,
                        Math.Max(60f, cellWidth - 14f),
                        isHeader ? 30 : 28,
                        12));
                }

                var rowFrame = new GUIFrame(
                    new RectTransform(new Vector2(1f, 0f), tableFrame.RectTransform),
                    style: null,
                    color: Color.Transparent)
                {
                    CanBeFocused = false
                };
                rowFrame.RectTransform.AbsoluteOffset = new Point(0, y);
                SetFixedHeight(rowFrame, rowHeight);

                for (int column = 0; column < columns; column++)
                {
                    Color background = isHeader
                        ? TableHeaderBackground
                        : rowIndex % 2 == 0 ? TableEvenBackground : TableOddBackground;
                    var cellFrame = new GUIFrame(
                        new RectTransform(
                            new Vector2(1f / columns, 1f),
                            rowFrame.RectTransform,
                            Anchor.TopLeft),
                        style: null,
                        color: background)
                    {
                        CanBeFocused = false
                    };
                    cellFrame.RectTransform.RelativeOffset = new Vector2(column / (float)columns, 0f);
                    cellFrame.RectTransform.MinSize = new Point(30, rowHeight);

                    RichInlineResult inline = InlineParser.Build(
                        column < row.Count ? row[column] : string.Empty);
                    var textBlock = new GUITextBlock(
                        new RectTransform(new Vector2(0.94f, 0.92f), cellFrame.RectTransform, Anchor.Center),
                        string.Empty,
                        font: font,
                        textAlignment: Alignment.TopLeft,
                        wrap: true)
                    {
                        CanBeFocused = false,
                        TextColor = isHeader ? Color.White : BodyColor,
                        AutoScaleHorizontal = false,
                        AutoScaleVertical = false,
                        Padding = new Vector4(4, 4, 4, 4)
                    };
                    textBlock.SetRichText(inline.RichText);
                    ConfigureLinks(textBlock, inline.Links);
                }
                y += rowHeight + 2;
            }

            if (omittedRows > 0)
            {
                y += 30;
                var omitted = new GUITextBlock(
                    new RectTransform(new Vector2(1f, 0f), tableFrame.RectTransform),
                    $"{omittedRows} table rows omitted for safety.",
                    textColor: MutedColor,
                    font: GUIStyle.SmallFont,
                    textAlignment: Alignment.CenterLeft,
                    wrap: true)
                {
                    CanBeFocused = false
                };
                omitted.RectTransform.AbsoluteOffset = new Point(0, y - 30);
                SetFixedHeight(omitted, 28);
            }

            SetFixedHeight(tableFrame, Math.Max(30, y));
            renderedChildren++;
            AddSpacer(7);
        }

        private void RenderStackedTable(List<List<string>> rows, int columns, int omittedRows)
        {
            AddPlainTextBlock("TABLE", GUIStyle.SmallFont, new Color(220, 210, 150), 22, 4);
            List<string> headers = rows[0];
            if (rows.Count == 1)
            {
                foreach (string chunk in SplitTextChunks(
                    string.Join(" | ", headers), ParagraphChunkCharacters))
                {
                    AddRichTextBlock(
                        chunk,
                        GUIStyle.MonospacedFont,
                        BodyColor,
                        30,
                        10);
                }
                return;
            }

            int rowCount = Math.Min(rows.Count, MaxTableRows);
            for (int rowIndex = 1; rowIndex < rowCount; rowIndex++)
            {
                var builder = new StringBuilder();
                for (int column = 0; column < columns; column++)
                {
                    if (builder.Length > 0) { builder.Append('\n'); }
                    string header = column < headers.Count && !string.IsNullOrWhiteSpace(headers[column])
                        ? headers[column]
                        : "Column " + (column + 1);
                    string value = column < rows[rowIndex].Count ? rows[rowIndex][column] : string.Empty;
                    builder.Append("**").Append(header).Append(":** ").Append(value);
                }
                foreach (string chunk in SplitTextChunks(
                    builder.ToString(), ParagraphChunkCharacters))
                {
                    AddRichTextBlock(
                        chunk,
                        GUIStyle.Font,
                        BodyColor,
                        38,
                        11,
                        new Vector4(10, 5, 10, 5),
                        rowIndex % 2 == 0 ? TableEvenBackground : TableOddBackground);
                }
                AddSpacer(2);
            }
            if (omittedRows > 0)
            {
                AddPlainTextBlock(
                    $"{omittedRows} additional table rows were omitted for safety.",
                    GUIStyle.SmallFont,
                    MutedColor,
                    28,
                    6);
            }
            AddSpacer(6);
        }

        private GUITextBlock AddRichTextBlock(
            string markdown,
            GUIFont font,
            Color color,
            int minimumHeight,
            int padding,
            Vector4? textPadding = null,
            Color? background = null,
            float textScale = 1f)
        {
            RichInlineResult inline = InlineParser.Build(markdown);
            if (background.HasValue)
            {
                var frame = new GUIFrame(
                    new RectTransform(new Vector2(1f, 0f), contentParent),
                    style: null,
                    color: background.Value)
                {
                    CanBeFocused = false
                };
                GUITextBlock block = CreateRichTextBlock(
                    frame.RectTransform,
                    inline,
                    font,
                    color,
                    new Vector2(0.98f, 0f),
                    Anchor.TopCenter,
                    minimumHeight,
                    padding,
                    textPadding ?? new Vector4(5, 4, 5, 4),
                    textScale);
                SetFixedHeight(frame, Math.Max(minimumHeight, block.Rect.Height + 4));
                renderedChildren++;
                return block;
            }

            GUITextBlock direct = CreateRichTextBlock(
                contentParent,
                inline,
                font,
                color,
                new Vector2(1f, 0f),
                Anchor.TopLeft,
                minimumHeight,
                padding,
                textPadding ?? new Vector4(4, 3, 8, 3),
                textScale);
            renderedChildren++;
            return direct;
        }

        private GUITextBlock CreateRichTextBlock(
            RectTransform parent,
            RichInlineResult inline,
            GUIFont font,
            Color color,
            Vector2 size,
            Anchor anchor,
            int minimumHeight,
            int padding,
            Vector4 textPadding,
            float textScale = 1f)
        {
            var block = new GUITextBlock(
                new RectTransform(size, parent, anchor),
                string.Empty,
                font: font,
                textAlignment: Alignment.TopLeft,
                wrap: true)
            {
                CanBeFocused = false,
                TextColor = color,
                AutoScaleHorizontal = false,
                AutoScaleVertical = false,
                Padding = textPadding,
                TextScale = textScale
            };
            block.SetRichText(inline.RichText);
            FitTextBlockHeight(block, inline.PlainText, minimumHeight, padding);
            if (Math.Abs(textScale - 1f) > 0.001f)
            {
                SetFixedHeight(
                    block,
                    Math.Max(1, (int)Math.Ceiling(block.Rect.Height * textScale)));
            }
            ConfigureLinks(block, inline.Links);
            return block;
        }

        private GUITextBlock AddPlainTextBlock(
            string text,
            GUIFont font,
            Color color,
            int minimumHeight,
            int padding)
        {
            GUITextBlock block = CreatePlainTextBlock(
                contentParent,
                text,
                font,
                color,
                new Vector2(1f, 0f),
                Anchor.TopLeft,
                minimumHeight,
                padding,
                new Vector4(4, 3, 8, 3));
            renderedChildren++;
            return block;
        }

        private GUITextBlock CreatePlainTextBlock(
            RectTransform parent,
            string text,
            GUIFont font,
            Color color,
            Vector2 size,
            Anchor anchor,
            int minimumHeight,
            int padding,
            Vector4 textPadding,
            float textScale = 1f)
        {
            text = (text ?? string.Empty).Replace('‖', '¦');
            var block = new GUITextBlock(
                new RectTransform(size, parent, anchor),
                text,
                font: font,
                textAlignment: Alignment.TopLeft,
                wrap: true)
            {
                CanBeFocused = false,
                TextColor = color,
                AutoScaleHorizontal = false,
                AutoScaleVertical = false,
                Padding = textPadding,
                TextScale = textScale
            };
            FitTextBlockHeight(block, text, minimumHeight, padding);
            return block;
        }

        private void AddSpacer(int height)
        {
            var spacer = new GUIFrame(
                new RectTransform(new Vector2(1f, 0f), contentParent),
                style: null,
                color: Color.Transparent)
            {
                CanBeFocused = false
            };
            SetFixedHeight(spacer, Math.Max(1, height));
            renderedChildren++;
        }

        private float GetContentWidth()
        {
            float width = target.Content.Rect.Width;
            if (width <= 40f) { width = target.Rect.Width - 30f; }
            return Math.Max(220f, width - 8f);
        }

        private static bool IsExtremeTableCell(string value)
        {
            value ??= string.Empty;
            if (value.Length > MaxNativeTableCellCharacters) { return true; }

            int breaks = value.Count(character => character == '\n');
            int search = 0;
            while (breaks <= MaxNativeTableCellBreaks && search < value.Length)
            {
                int found = value.IndexOf("<br", search, StringComparison.OrdinalIgnoreCase);
                if (found < 0) { break; }
                int close = value.IndexOf('>', found + 3);
                if (close < 0) { break; }
                breaks++;
                search = close + 1;
            }
            return breaks > MaxNativeTableCellBreaks;
        }

        private static void FitTextBlockHeight(
            GUITextBlock block,
            string plainText,
            int minimumHeight,
            int padding)
        {
            int height;
            try
            {
                block.CalculateHeightFromText(padding, removeExtraSpacing: false);
                height = block.Rect.Height;
            }
            catch
            {
                float width = Math.Max(100f, block.Rect.Width - block.Padding.X - block.Padding.Z);
                height = MeasureWrappedHeight(
                    block.Font,
                    plainText,
                    width,
                    minimumHeight,
                    padding,
                    block.TextScale);
            }
            SetFixedHeight(block, Math.Max(minimumHeight, height));
        }

        private static int MeasureWrappedHeight(
            GUIFont font,
            string text,
            float width,
            int minimum,
            int padding,
            float textScale = 1f)
        {
            textScale = Math.Max(0.1f, textScale);
            try
            {
                string wrapped = font.WrapText(
                    text ?? string.Empty,
                    Math.Max(40f, width / textScale));
                int measured = (int)Math.Ceiling(font.MeasureString(wrapped).Y * textScale) + padding;
                return Math.Max(minimum, measured);
            }
            catch
            {
                int lineCount = Math.Max(1, (text ?? string.Empty).Split('\n').Length);
                lineCount += Math.Max(0, (text ?? string.Empty).Length / 80);
                return Math.Max(minimum, padding + (int)Math.Ceiling(lineCount * 18 * textScale));
            }
        }

        private static void SetFixedHeight(GUIComponent component, int height)
        {
            height = Math.Max(1, height);
            component.RectTransform.MinSize = new Point(0, height);
            component.RectTransform.MaxSize = new Point(100000, height);
        }

        private static void ConfigureLinks(
            GUITextBlock block,
            IReadOnlyDictionary<string, string> links)
        {
            if (links.Count == 0 || !block.RichTextData.HasValue) { return; }
            foreach (RichTextData data in block.RichTextData.Value)
            {
                if (string.IsNullOrWhiteSpace(data.Metadata) ||
                    !links.TryGetValue(data.Metadata, out string? url))
                {
                    continue;
                }

                string capturedUrl = url;
                block.ClickableAreas.Add(new GUITextBlock.ClickableArea
                {
                    Data = data,
                    OnClick = (_, _) => PromptOpenLink(capturedUrl),
                    OnSecondaryClick = (_, _) => PromptOpenLink(capturedUrl)
                });
                block.CanBeFocused = true;
                if (links.Count == 1) { block.ToolTip = capturedUrl; }
            }
        }

        private static void PromptOpenLink(string url)
        {
            if (!TryGetSafeHttpUri(url, out Uri? uri)) { return; }
            try
            {
                var prompt = GameMain.ShowOpenUriPrompt(uri!.AbsoluteUri);
                if (prompt != null) { prompt.DrawOnTop = true; }
            }
            catch
            {
                // Link opening is optional UI behavior. Never let it close or break Help.
            }
        }

        private static IEnumerable<string> SplitTextChunks(string text, int maximumCharacters)
        {
            text ??= string.Empty;
            if (text.Length <= maximumCharacters)
            {
                yield return text;
                yield break;
            }

            int offset = 0;
            while (offset < text.Length)
            {
                int length = Math.Min(maximumCharacters, text.Length - offset);
                int split = offset + length;
                if (split < text.Length)
                {
                    int preferred = text.LastIndexOfAny(new[] { '\n', ' ', '\t' }, split - 1, length);
                    if (preferred > offset + maximumCharacters / 2) { split = preferred + 1; }
                }
                yield return text[offset..split];
                offset = split;
            }
        }

        private static IEnumerable<string> SplitCodeChunks(string code)
        {
            string[] lines = (code ?? string.Empty).Split('\n');
            var builder = new StringBuilder();
            int lineCount = 0;

            foreach (string line in lines)
            {
                int addedLength = line.Length + (builder.Length > 0 ? 1 : 0);
                if (builder.Length > 0 &&
                    (lineCount >= CodeChunkLines || builder.Length + addedLength > CodeChunkCharacters))
                {
                    yield return builder.ToString();
                    builder.Clear();
                    lineCount = 0;
                }
                if (builder.Length > 0) { builder.Append('\n'); }
                builder.Append(line);
                lineCount++;
            }
            if (builder.Length > 0 || lines.Length == 0) { yield return builder.ToString(); }
        }
    }

    private static bool TryGetSafeHttpUri(string value, out Uri? uri)
    {
        uri = null;
        if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out Uri? parsed)) { return false; }
        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        uri = parsed;
        return true;
    }
}
