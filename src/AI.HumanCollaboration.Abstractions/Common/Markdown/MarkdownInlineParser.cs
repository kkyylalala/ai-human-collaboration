using System.Text;
using System.Text.RegularExpressions;

namespace AI.HumanCollaboration.Abstractions.Common.Markdown;

/// <summary>Inline emphasis, inline code and Markdown links for the message view.</summary>
public static class MarkdownInlineParser
{
    private static readonly Regex InlineRegex = new(
        @"(?<code>`[^`\n]+`)"
        + @"|(?<bold>\*\*(?!\s)[^*\n]+?(?<!\s)\*\*)"
        + @"|(?<italic>\*(?![\s*])[^*\n]+?(?<![\s*])\*)"
        + @"|(?<link>\[[^\]\n]+\]\([^)\n]+\))",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex LinkRegex = new(
        @"^\[(?<text>[^\]\n]+)\]\((?<url>[^)\s]+)(?:[ \t]+""[^""\n]*"")?\)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static IReadOnlyList<MarkdownInline> Parse(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        var result = new List<MarkdownInline>();
        var position = 0;
        foreach (Match match in InlineRegex.Matches(text))
        {
            if (match.Index > position)
            {
                AddText(result, text[position..match.Index]);
            }

            if (match.Groups["code"].Success)
            {
                AddWithNewlines(result, MarkdownInlineKind.InlineCode, match.Value[1..^1]);
            }
            else if (match.Groups["bold"].Success)
            {
                AddWithNewlines(result, MarkdownInlineKind.Bold, match.Value[2..^2]);
            }
            else if (match.Groups["italic"].Success)
            {
                AddWithNewlines(result, MarkdownInlineKind.Italic, match.Value[1..^1]);
            }
            else if (match.Groups["link"].Success)
            {
                var link = LinkRegex.Match(match.Value);
                if (link.Success)
                {
                    result.Add(new MarkdownInline
                    {
                        Kind = MarkdownInlineKind.Link,
                        Text = link.Groups["text"].Value,
                        Url = link.Groups["url"].Value,
                    });
                }
                else
                {
                    AddText(result, match.Value);
                }
            }

            position = match.Index + match.Length;
        }

        if (position < text.Length)
        {
            AddText(result, text[position..]);
        }

        return result;
    }

    private static void AddWithNewlines(List<MarkdownInline> result, MarkdownInlineKind kind, string text)
    {
        var parts = text.Split('\n');
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i].Length > 0)
            {
                result.Add(new MarkdownInline { Kind = kind, Text = parts[i] });
            }

            if (i < parts.Length - 1)
            {
                result.Add(new MarkdownInline { Kind = MarkdownInlineKind.Text, Text = "\n" });
            }
        }
    }

    private static void AddText(List<MarkdownInline> result, string text)
    {
        if (text.Length > 0)
        {
            result.Add(new MarkdownInline { Kind = MarkdownInlineKind.Text, Text = text });
        }
    }
}
