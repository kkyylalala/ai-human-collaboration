using System.Text;
using System.Text.RegularExpressions;

namespace AI.HumanCollaboration.Abstractions.Common.Markdown;

/// <summary>
/// Small Markdown support for model replies: headings, paragraphs, fenced code (including
/// unclosed fences), block quotes, unordered/ordered lists, pipe tables, horizontal rules and
/// common inline emphasis/code/link spans. It is intentionally not a full CommonMark engine.
/// </summary>
public static partial class MarkdownDocumentParser
{
    private static readonly Regex ListRegex = new(
        @"^(?<indent>[ \t]*)(?<marker>[-*+]|\d+[.)])[ \t]+(?<text>.*)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex TableSeparatorCellRegex = new(
        @"^:?-{3,}:?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static IReadOnlyList<MarkdownBlock> Parse(string? markdown)
    {
        if (string.IsNullOrEmpty(markdown))
        {
            return [];
        }

        var normalized = markdown.Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = normalized.Split('\n');
        var blocks = new List<MarkdownBlock>();
        var index = 0;
        while (index < lines.Length)
        {
            var line = lines[index];
            if (IsBlank(line))
            {
                index++;
                continue;
            }

            if (TryFenceStart(line, out var fence, out var fenceLength, out var language))
            {
                index++;
                var codeLines = new List<string>();
                while (index < lines.Length && !IsFenceEnd(lines[index], fence, fenceLength))
                {
                    codeLines.Add(lines[index]);
                    index++;
                }

                if (index < lines.Length && IsFenceEnd(lines[index], fence, fenceLength))
                {
                    index++;
                }

                blocks.Add(new MarkdownBlock
                {
                    Kind = MarkdownBlockKind.CodeBlock,
                    Language = string.IsNullOrWhiteSpace(language) ? null : language,
                    Text = string.Join("\n", codeLines),
                });
                continue;
            }

            if (TryHeading(line, out var headingLevel, out var headingText))
            {
                blocks.Add(new MarkdownBlock
                {
                    Kind = MarkdownBlockKind.Heading,
                    Level = headingLevel,
                    Text = headingText,
                    Inlines = MarkdownInlineParser.Parse(headingText),
                });
                index++;
                continue;
            }

            if (IsHorizontalRule(line))
            {
                blocks.Add(new MarkdownBlock { Kind = MarkdownBlockKind.HorizontalRule });
                index++;
                continue;
            }

            if (IsQuote(line))
            {
                var quoteLines = new List<string>();
                while (index < lines.Length && IsQuote(lines[index]))
                {
                    quoteLines.Add(StripQuoteMarker(lines[index]));
                    index++;
                }

                var quoteText = string.Join("\n", quoteLines);
                blocks.Add(new MarkdownBlock
                {
                    Kind = MarkdownBlockKind.Quote,
                    Text = quoteText,
                    Inlines = MarkdownInlineParser.Parse(quoteText),
                });
                continue;
            }

            if (ListRegex.IsMatch(line))
            {
                var items = new List<MarkdownListItem>();
                while (index < lines.Length)
                {
                    var match = ListRegex.Match(lines[index]);
                    if (!match.Success)
                    {
                        break;
                    }

                    var indent = match.Groups["indent"].Value;
                    var marker = match.Groups["marker"].Value;
                    var text = match.Groups["text"].Value;
                    index++;
                    // Keep indented continuation lines inside the item instead of dropping or
                    // flattening them. A new list marker starts a new item (possibly nested).
                    var continuations = new List<string>();
                    while (index < lines.Length
                        && !IsBlank(lines[index])
                        && !ListRegex.IsMatch(lines[index])
                        && (lines[index].StartsWith(' ') || lines[index].StartsWith('\t')))
                    {
                        continuations.Add(lines[index].Trim());
                        index++;
                    }

                    if (continuations.Count > 0)
                    {
                        text += "\n" + string.Join("\n", continuations);
                    }

                    items.Add(new MarkdownListItem
                    {
                        Level = indent.Replace("\t", "    ").Length / 2,
                        Marker = marker,
                        Ordered = char.IsDigit(marker[0]),
                        Text = text,
                        Inlines = MarkdownInlineParser.Parse(text),
                    });
                }

                blocks.Add(new MarkdownBlock { Kind = MarkdownBlockKind.List, Items = items });
                continue;
            }

            if (IsTableStart(lines, index))
            {
                var headerCells = SplitTableRow(lines[index]);
                var rows = new List<MarkdownTableRow>
                {
                    new() { IsHeader = true, Cells = headerCells },
                };
                index += 2;
                while (index < lines.Length)
                {
                    if (IsBlank(lines[index]) || !lines[index].Contains('|'))
                    {
                        break;
                    }

                    rows.Add(new MarkdownTableRow { Cells = SplitTableRow(lines[index]) });
                    index++;
                }

                blocks.Add(new MarkdownBlock { Kind = MarkdownBlockKind.Table, Rows = rows });
                continue;
            }

            var paragraphLines = new List<string>();
            while (index < lines.Length && !IsBlank(lines[index]) && !IsBlockStart(lines, index))
            {
                paragraphLines.Add(lines[index].TrimEnd());
                index++;
            }

            if (paragraphLines.Count == 0)
            {
                // Defensive fallback: never drop a line even if a block-start predicate changes.
                paragraphLines.Add(line);
                index++;
            }

            var paragraphText = string.Join("\n", paragraphLines);
            blocks.Add(new MarkdownBlock
            {
                Kind = MarkdownBlockKind.Paragraph,
                Text = paragraphText,
                Inlines = MarkdownInlineParser.Parse(paragraphText),
            });
        }

        return blocks;
    }

    private static bool IsBlockStart(string[] lines, int index)
    {
        var line = lines[index];
        return TryFenceStart(line, out _, out _, out _)
            || TryHeading(line, out _, out _)
            || IsHorizontalRule(line)
            || IsQuote(line)
            || ListRegex.IsMatch(line)
            || IsTableStart(lines, index);
    }

    private static bool IsBlank(string line) => string.IsNullOrWhiteSpace(line);

    private static bool TryFenceStart(string line, out char fence, out int fenceLength, out string language)
    {
        var trimmed = line.TrimStart(' ', '\t');
        fence = '\0';
        fenceLength = 0;
        language = string.Empty;
        if (trimmed.Length < 3 || (trimmed[0] != '`' && trimmed[0] != '~'))
        {
            return false;
        }

        fence = trimmed[0];
        var count = 0;
        while (count < trimmed.Length && trimmed[count] == fence)
        {
            count++;
        }

        if (count < 3)
        {
            return false;
        }

        fenceLength = count;
        language = trimmed[count..].Trim();
        return true;
    }

    private static bool IsFenceEnd(string line, char fence, int minimumLength)
    {
        var trimmed = line.Trim();
        if (trimmed.Length < minimumLength)
        {
            return false;
        }

        var count = 0;
        while (count < trimmed.Length && trimmed[count] == fence)
        {
            count++;
        }

        return count >= minimumLength && trimmed[count..].Trim().Length == 0;
    }

    private static bool TryHeading(string line, out int level, out string text)
    {
        var trimmed = line.TrimStart(' ', '\t');
        level = 0;
        text = string.Empty;
        while (level < trimmed.Length && trimmed[level] == '#')
        {
            level++;
        }

        if (level is < 1 or > 6 || level >= trimmed.Length || (trimmed[level] != ' ' && trimmed[level] != '\t'))
        {
            level = 0;
            return false;
        }

        text = trimmed[(level + 1)..].Trim().TrimEnd('#').TrimEnd();
        return true;
    }

    private static bool IsHorizontalRule(string line)
    {
        var compact = new string(line.Where(character => !char.IsWhiteSpace(character)).ToArray());
        return compact.Length >= 3
            && compact.All(character => character == compact[0])
            && compact[0] is '-' or '*' or '_';
    }

    private static bool IsQuote(string line) => line.TrimStart(' ', '\t').StartsWith('>');

    private static string StripQuoteMarker(string line)
    {
        var trimmed = line.TrimStart(' ', '\t');
        var content = trimmed.Length > 0 && trimmed[0] == '>' ? trimmed[1..] : trimmed;
        return content.StartsWith(' ') ? content[1..] : content;
    }

    private static bool IsTableStart(string[] lines, int index)
    {
        if (!lines[index].Contains('|') || index + 1 >= lines.Length || !lines[index + 1].Contains('|'))
        {
            return false;
        }

        var separatorCells = SplitTableRow(lines[index + 1]);
        return separatorCells.Count > 0 && separatorCells.All(cell => TableSeparatorCellRegex.IsMatch(cell));
    }

    private static IReadOnlyList<string> SplitTableRow(string line)
    {
        var value = line.Trim();
        if (value.StartsWith('|'))
        {
            value = value[1..];
        }

        if (value.EndsWith('|'))
        {
            value = value[..^1];
        }

        var cells = new List<string>();
        var current = new StringBuilder();
        for (var i = 0; i < value.Length; i++)
        {
            var character = value[i];
            if (character == '\\' && i + 1 < value.Length && value[i + 1] == '|')
            {
                current.Append('|');
                i++;
            }
            else if (character == '|')
            {
                cells.Add(current.ToString().Trim());
                current.Clear();
            }
            else
            {
                current.Append(character);
            }
        }

        cells.Add(current.ToString().Trim());
        return cells;
    }
}
