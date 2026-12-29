using System.Text.RegularExpressions;
using AI.HumanCollaboration.Abstractions.Common;

namespace AI.HumanCollaboration.Abstractions.Models;

/// <summary>Selects how a configured model-provider HTTP header obtains its value at send time.</summary>
public enum ModelRequestHeaderValueSource
{
    Static,
    SessionId,
}

/// <summary>
/// Provider-owned custom HTTP header configuration. A SessionId header deliberately stores no
/// value: the runtime resolves it from the current task (or a connection-test session) per request.
/// </summary>
public sealed record ModelRequestHeader
{
    public string Name { get; init; } = string.Empty;
    public string Value { get; init; } = string.Empty;
    public ModelRequestHeaderValueSource ValueSource { get; init; } = ModelRequestHeaderValueSource.Static;
}

/// <summary>Resolved header for one outbound request. Never log or persist this value.</summary>
public sealed record ModelResolvedRequestHeader
{
    public string Name { get; init; } = string.Empty;
    public string Value { get; init; } = string.Empty;
}

/// <summary>
/// Reuses the persisted task id as the task's session identifier. This keeps the id stable across
/// model turns, interactions, pause/resume and process restarts without introducing another store.
/// </summary>
public static class ModelSessionIds
{
    public static string ForTask(Guid taskId) => taskId.ToString("D");

    /// <summary>Creates a non-persisted session for a standalone provider connection test.</summary>
    public static string CreateEphemeral() => Guid.NewGuid().ToString("D");
}

/// <summary>Validation and resolution shared by every protocol adapter.</summary>
public static class ModelRequestHeaderRules
{
    public const string SessionIdPlaceholder = "{sessionId}";
    public const int MaxHeaderCount = 64;
    public const int MaxNameLength = 128;
    public const int MaxValueLength = 8192;
    private const int MaxSessionIdLength = 512;

    private static readonly Regex HeaderNamePattern = new(
        @"^[!#$%&'*+\-.^_`|~0-9A-Za-z]+$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // Authentication, content metadata and transport framing are owned by the protocol adapter or
    // HttpClient. Rejecting them prevents a custom header from replacing Authorization or changing
    // how the request body is framed.
    private static readonly HashSet<string> ReservedHeaderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Authorization",
        "Proxy-Authorization",
        "Host",
        "Content-Type",
        "Content-Length",
        "Content-Encoding",
        "Content-Language",
        "Content-Location",
        "Content-MD5",
        "Content-Range",
        "Transfer-Encoding",
        "Connection",
        "Keep-Alive",
        "Upgrade",
        "TE",
        "Trailer",
        "Accept",
        "Expect",
        "x-api-key",
        "api-key",
        "x-goog-api-key",
    };

    public static string? GetValidationError(IReadOnlyList<ModelRequestHeader>? headers)
    {
        if (headers is null || headers.Count == 0)
        {
            return null;
        }

        if (headers.Count > MaxHeaderCount)
        {
            return $"自定义请求头最多支持 {MaxHeaderCount} 个。";
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < headers.Count; index++)
        {
            var header = headers[index];
            if (header is null)
            {
                return $"第 {index + 1} 个自定义请求头为空。";
            }

            var name = (header.Name ?? string.Empty).Trim();
            if (name.Length == 0)
            {
                return $"第 {index + 1} 个自定义请求头缺少名称。";
            }

            if (name.Length > MaxNameLength || !HeaderNamePattern.IsMatch(name))
            {
                return $"自定义请求头名称“{name}”无效；名称必须符合 HTTP Header 名称规则且不超过 {MaxNameLength} 个字符。";
            }

            if (ReservedHeaderNames.Contains(name))
            {
                return $"请求头“{name}”由系统、鉴权或传输层管理，不能作为自定义请求头覆盖。";
            }

            if (!names.Add(name))
            {
                return $"自定义请求头名称重复：“{name}”。";
            }

            if (!Enum.IsDefined(header.ValueSource))
            {
                return $"自定义请求头“{name}”的值来源无效。";
            }

            var value = header.Value ?? string.Empty;
            if (header.ValueSource == ModelRequestHeaderValueSource.SessionId)
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    return $"请求头“{name}”绑定会话 ID 时不能配置固定值；动态 Session ID 不会写入 Provider 配置。";
                }

                continue;
            }

            if (value.Length > MaxValueLength)
            {
                return $"自定义请求头“{name}”的值不能超过 {MaxValueLength} 个字符。";
            }

            if (ContainsInvalidHeaderValueCharacter(value))
            {
                return $"自定义请求头“{name}”的值包含换行或非法控制字符。";
            }
        }

        return null;
    }

    public static IReadOnlyList<ModelRequestHeader> Normalize(IReadOnlyList<ModelRequestHeader>? headers)
    {
        var validationError = GetValidationError(headers);
        if (validationError is not null)
        {
            throw new ModelConfigurationException(validationError);
        }

        return headers is null || headers.Count == 0
            ? []
            : headers.Select(header => new ModelRequestHeader
            {
                Name = header.Name.Trim(),
                Value = header.ValueSource == ModelRequestHeaderValueSource.Static ? header.Value?.Trim() ?? string.Empty : string.Empty,
                ValueSource = header.ValueSource,
            }).ToArray();
    }

    public static IReadOnlyList<ModelResolvedRequestHeader> Resolve(
        IReadOnlyList<ModelRequestHeader>? headers,
        string? sessionId)
    {
        var normalized = Normalize(headers);
        if (normalized.Count == 0)
        {
            return [];
        }

        var resolved = new List<ModelResolvedRequestHeader>(normalized.Count);
        foreach (var header in normalized)
        {
            string value;
            if (header.ValueSource == ModelRequestHeaderValueSource.SessionId)
            {
                if (string.IsNullOrWhiteSpace(sessionId))
                {
                    throw new ModelConfigurationException(
                        $"模型 Provider 的请求头“{header.Name}”需要会话 ID，但当前请求没有可用会话。请从正式任务或连接测试发起请求。");
                }

                if (sessionId.Length > MaxSessionIdLength || ContainsInvalidHeaderValueCharacter(sessionId))
                {
                    throw new ModelConfigurationException($"模型 Provider 的请求头“{header.Name}”无法使用无效的会话 ID。");
                }

                value = sessionId;
            }
            else
            {
                value = header.Value;
            }

            resolved.Add(new ModelResolvedRequestHeader { Name = header.Name, Value = value });
        }

        return resolved;
    }

    private static bool ContainsInvalidHeaderValueCharacter(string value) =>
        value.Any(character => (character < 0x20 && character != '\t') || character == 0x7F);
}
