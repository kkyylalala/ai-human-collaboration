using System.Text.Json;

namespace AI.HumanCollaboration.Abstractions.Common;

/// <summary>Parses model JSON while tolerating a single markdown code fence or surrounding prose.</summary>
public static class StructuredOutputParser
{
    public static JsonElement Parse(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            throw new ModelOutputFormatException("模型返回内容为空，无法解析结构化输出。");
        }

        var text = content.Trim();
        if (text.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNewLine = text.IndexOf('\n');
            if (firstNewLine >= 0)
            {
                text = text[(firstNewLine + 1)..];
            }

            var lastFence = text.LastIndexOf("```", StringComparison.Ordinal);
            if (lastFence >= 0)
            {
                text = text[..lastFence];
            }

            text = text.Trim();
        }

        var candidate = ExtractBalancedJson(text);
        try
        {
            using var document = JsonDocument.Parse(candidate);
            if (document.RootElement.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
            {
                throw new ModelOutputFormatException("结构化输出必须是 JSON 对象或数组。");
            }

            return document.RootElement.Clone();
        }
        catch (JsonException exception)
        {
            throw new ModelOutputFormatException($"模型返回的结构化输出不是有效 JSON：{exception.Message}", exception);
        }
    }

    public static bool TryParse(string? content, out JsonElement element)
    {
        try
        {
            element = Parse(content);
            return true;
        }
        catch (ModelOutputFormatException)
        {
            element = default;
            return false;
        }
    }

    private static string ExtractBalancedJson(string text)
    {
        if (text.Length > 0 && (text[0] == '{' || text[0] == '['))
        {
            var rootCandidate = TrySliceBalanced(text, 0);
            if (rootCandidate is not null)
            {
                return rootCandidate;
            }
        }

        for (var start = 0; start < text.Length; start++)
        {
            if (text[start] is not ('{' or '['))
            {
                continue;
            }

            var slice = TrySliceBalanced(text, start);
            if (slice is not null)
            {
                return slice;
            }
        }

        throw new ModelOutputFormatException("未在模型返回内容中找到 JSON 对象或数组。");
    }

    private static string? TrySliceBalanced(string text, int start)
    {
        var open = text[start];
        var close = open == '{' ? '}' : ']';
        var depth = 0;
        var inString = false;
        var escaped = false;
        for (var index = start; index < text.Length; index++)
        {
            var c = text[index];
            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (c == '\\')
                {
                    escaped = true;
                }
                else if (c == '"')
                {
                    inString = false;
                }

                continue;
            }

            if (c == '"')
            {
                inString = true;
                continue;
            }

            if (c == open)
            {
                depth++;
            }
            else if (c == close)
            {
                depth--;
                if (depth == 0)
                {
                    return text[start..(index + 1)];
                }
            }
        }

        return null;
    }
}
