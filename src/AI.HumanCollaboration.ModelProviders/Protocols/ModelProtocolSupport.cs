using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AI.HumanCollaboration.Abstractions.Common;
using AI.HumanCollaboration.Abstractions.Models;

namespace AI.HumanCollaboration.ModelProviders.Protocols;

public sealed record ModelProtocolModelOptions
{
    public string ProviderId { get; init; } = string.Empty;
    public ModelApiProtocol Protocol { get; init; } = ModelApiProtocol.OpenAiChatCompletions;
    public string ModelName { get; init; } = string.Empty;
    public string BaseUrl { get; init; } = string.Empty;
    public int TimeoutSeconds { get; init; } = 120;
    public ModelReasoningMapping? ReasoningMapping { get; init; }
    public bool UseResponseFormat { get; init; } = true;
    /// <summary>Provider-owned request headers. Dynamic session headers contain no resolved value.</summary>
    public IReadOnlyList<ModelRequestHeader> CustomHeaders { get; init; } = [];
}

public sealed record ModelProtocolCallContext
{
    public ModelApiProtocol Protocol { get; init; }
    public string ModelName { get; init; } = string.Empty;
    public string BaseUrl { get; init; } = string.Empty;
    public string ApiKey { get; init; } = string.Empty;
    public int TimeoutSeconds { get; init; } = 120;
    public bool UseResponseFormat { get; init; } = true;
    public ModelReasoningMapping? ReasoningMapping { get; init; }
    public bool IsStreaming { get; init; }
    public ModelOutputFormat OutputFormat { get; init; } = ModelOutputFormat.Text;
    /// <summary>Headers resolved for this request only. Never persist or log these values.</summary>
    public IReadOnlyList<ModelResolvedRequestHeader> CustomHeaders { get; init; } = [];
}

public interface IModelProtocolAdapter
{
    ModelApiProtocol Protocol { get; }
    string ProtocolId { get; }
    HttpRequestMessage CreateRequest(ModelRequest request, ModelProtocolCallContext context);
    Task<ModelResponse> ParseResponseAsync(HttpResponseMessage response, ModelProtocolCallContext context, CancellationToken cancellationToken);
    IAsyncEnumerable<ModelStreamChunk> ParseStreamAsync(HttpResponseMessage response, ModelProtocolCallContext context, CancellationToken cancellationToken);
}

public static class ProtocolModelAdapters
{
    private static readonly IReadOnlyDictionary<ModelApiProtocol, IModelProtocolAdapter> Adapters =
        new IModelProtocolAdapter[]
        {
            new OpenAiChatCompletionsAdapter(),
            new OpenAiResponsesAdapter(),
            new AnthropicMessagesAdapter(),
            new GoogleGeminiAdapter(),
        }.ToDictionary(adapter => adapter.Protocol);

    public static IModelProtocolAdapter Resolve(ModelApiProtocol protocol) =>
        Adapters.TryGetValue(protocol, out var adapter)
            ? adapter
            : throw new ModelConfigurationException($"不支持的模型 API 协议：{protocol}。");
}

internal static class ProtocolJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Serialize(JsonNode node) => node.ToJsonString(Options);

    public static JsonNode? TryParse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

internal static class ProtocolReasoning
{
    public static Uri ApplyQuery(Uri uri, ModelReasoningMapping? mapping)
    {
        if (mapping is null || mapping.Location != ReasoningParameterLocation.QueryString)
        {
            return uri;
        }

        var builder = new UriBuilder(uri);
        var prefix = string.IsNullOrEmpty(builder.Query) ? string.Empty : builder.Query.TrimStart('?') + "&";
        builder.Query = prefix + Uri.EscapeDataString(mapping.ParameterName) + "=" + Uri.EscapeDataString(ParameterScalar(mapping));
        return builder.Uri;
    }

    public static void ApplyBody(JsonObject body, ModelReasoningMapping? mapping)
    {
        if (mapping is null || mapping.Location != ReasoningParameterLocation.RequestBody)
        {
            return;
        }

        var value = ConvertValue(mapping);
        var path = mapping.ParameterName.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (path.Length == 0)
        {
            throw new ModelConfigurationException("推理等级映射缺少 API 参数名称。");
        }

        JsonNode current = body;
        for (var index = 0; index < path.Length - 1; index++)
        {
            if (current is not JsonObject obj)
            {
                throw new ModelConfigurationException($"推理参数路径无效：{mapping.ParameterName}。");
            }

            if (obj[path[index]] is not JsonObject child)
            {
                if (obj[path[index]] is not null)
                {
                    throw new ModelConfigurationException($"推理参数路径与已有字段冲突：{mapping.ParameterName}。");
                }

                child = new JsonObject();
                obj[path[index]] = child;
            }

            current = child;
        }

        if (current is not JsonObject leaf)
        {
            throw new ModelConfigurationException($"推理参数路径无效：{mapping.ParameterName}。");
        }

        leaf[path[^1]] = value;
    }

    public static string ParameterScalar(ModelReasoningMapping mapping) =>
        mapping.ValueType == ReasoningValueType.Json ? mapping.ParameterValue : ConvertValue(mapping)?.ToJsonString()?.Trim('"') ?? string.Empty;

    public static JsonNode? ConvertValue(ModelReasoningMapping mapping)
    {
        var raw = mapping.ParameterValue ?? string.Empty;
        try
        {
            return mapping.ValueType switch
            {
                ReasoningValueType.String => JsonValue.Create(raw),
                ReasoningValueType.Boolean => JsonValue.Create(bool.TryParse(raw, out var boolean)
                    ? boolean
                    : throw new ModelConfigurationException($"推理等级 {mapping.Level} 的布尔参数值无效。")),
                ReasoningValueType.Number => decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                    ? JsonValue.Create(number)
                    : throw new ModelConfigurationException($"推理等级 {mapping.Level} 的数字参数值无效。"),
                ReasoningValueType.Json => JsonNode.Parse(raw) ?? throw new ModelConfigurationException($"推理等级 {mapping.Level} 的 JSON 参数值为空。"),
                _ => throw new ModelConfigurationException("未知的推理参数值类型。"),
            };
        }
        catch (JsonException exception)
        {
            throw new ModelConfigurationException($"推理等级 {mapping.Level} 的 JSON 参数值无效。", exception);
        }
    }
}

internal static class ProtocolRequestHelpers
{
    public static HttpRequestMessage JsonPost(Uri uri, JsonObject body, string? bearerToken = null, string? headerName = null, string? headerValue = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Content = new StringContent(ProtocolJson.Serialize(body), Encoding.UTF8, "application/json"),
        };
        if (!string.IsNullOrWhiteSpace(bearerToken))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        }

        if (!string.IsNullOrWhiteSpace(headerName) && headerValue is not null)
        {
            request.Headers.TryAddWithoutValidation(headerName, headerValue);
        }

        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    public static void ApplyCustomHeaders(
        HttpRequestMessage request,
        IReadOnlyList<ModelResolvedRequestHeader> customHeaders)
    {
        foreach (var header in customHeaders)
        {
            if (!request.Headers.TryAddWithoutValidation(header.Name, header.Value)
                || !request.Headers.Contains(header.Name))
            {
                throw new ModelConfigurationException($"无法应用模型 Provider 的自定义请求头“{header.Name}”。");
            }
        }
    }

    public static Uri BuildUri(string baseUrl, string suffix, bool stream, string? streamQuery = null)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new ModelConfigurationException("模型 Provider 缺少 BaseUrl。");
        }

        var normalized = baseUrl.Trim().TrimEnd('/');
        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var baseUri)
            || (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ModelConfigurationException("模型 Provider 的 BaseUrl 必须是有效的 http(s) 地址。");
        }

        var combined = normalized + "/" + suffix.TrimStart('/');
        if (stream && !string.IsNullOrWhiteSpace(streamQuery))
        {
            combined += (combined.Contains('?', StringComparison.Ordinal) ? "&" : "?") + streamQuery;
        }

        return new Uri(combined);
    }

    public static JsonArray BuildOpenAiStyleContent(ChatMessage message)
    {
        if (message.ContentParts.Count == 0)
        {
            return [];
        }

        var parts = new JsonArray();
        foreach (var part in message.ContentParts)
        {
            switch (part.Type)
            {
                case ModelInputType.Text:
                    parts.Add(new JsonObject { ["type"] = "text", ["text"] = part.Text ?? string.Empty });
                    break;
                case ModelInputType.Image:
                    var imageUrl = part.Uri ?? throw new ModelConfigurationException("图片输入缺少 URL 或 data URI。");
                    parts.Add(new JsonObject
                    {
                        ["type"] = "image_url",
                        ["image_url"] = new JsonObject { ["url"] = imageUrl },
                    });
                    break;
                default:
                    throw new ModelConfigurationException("OpenAI Chat Completions 适配器不直接上传 File 输入；请先按任务要求提取文本或使用支持文件的专用流程。");
            }
        }

        return parts;
    }

    public static string? BuildDataUriPayload(ModelContentPart part)
    {
        if (string.IsNullOrWhiteSpace(part.Uri) || !part.Uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var comma = part.Uri.IndexOf(',');
        return comma < 0 ? null : part.Uri[(comma + 1)..];
    }

    public static (string? MediaType, string? Data) ParseDataUri(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri) || !uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return (null, null);
        }

        var comma = uri.IndexOf(',');
        if (comma < 0)
        {
            return (null, null);
        }

        var metadata = uri[5..comma];
        var data = uri[(comma + 1)..];
        var mediaType = metadata.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(part => part.Contains('/', StringComparison.Ordinal));
        return (mediaType, data);
    }

    public static ModelUsage Usage(int prompt, int completion, int total) => new()
    {
        PromptTokens = prompt,
        CompletionTokens = completion,
        TotalTokens = total > 0 ? total : prompt + completion,
    };
}

internal static class ProtocolStreaming
{
    public static async IAsyncEnumerable<(string Event, string Data)> ReadSseAsync(
        HttpContent content,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        string? eventName = null;
        while (!reader.EndOfStream)
        {
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(line))
            {
                eventName = null;
                continue;
            }

            if (line.StartsWith("event:", StringComparison.Ordinal))
            {
                eventName = line[6..].Trim();
                continue;
            }

            if (!line.StartsWith("data:", StringComparison.Ordinal))
            {
                continue;
            }

            var data = line[5..].Trim();
            if (data == "[DONE]")
            {
                yield return ("done", data);
                yield break;
            }

            yield return (eventName ?? string.Empty, data);
        }
    }
}

public static class ModelProviderErrorClassifier
{
    public static ModelProviderErrorCategory FromHttp(HttpStatusCode statusCode, string? body)
    {
        var text = body ?? string.Empty;
        return statusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => ModelProviderErrorCategory.Authentication,
            HttpStatusCode.NotFound => ModelProviderErrorCategory.ModelNotFound,
            HttpStatusCode.TooManyRequests => ModelProviderErrorCategory.RateLimit,
            HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout => ModelProviderErrorCategory.Timeout,
            >= HttpStatusCode.InternalServerError => ModelProviderErrorCategory.ServerError,
            HttpStatusCode.BadRequest => ClassifyBadRequest(text),
            _ => ModelProviderErrorCategory.Unknown,
        };
    }

    public static ModelProviderErrorCategory FromException(Exception exception)
    {
        if (exception is ModelTimeoutException)
        {
            return ModelProviderErrorCategory.Timeout;
        }

        if (exception is HttpRequestException httpException)
        {
            if (httpException.InnerException is SocketException socketException
                && socketException.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain)
            {
                return ModelProviderErrorCategory.Dns;
            }

            if ((httpException.Message.Contains("name or service not known", StringComparison.OrdinalIgnoreCase)
                    || httpException.Message.Contains("No such host", StringComparison.OrdinalIgnoreCase))
                && httpException.InnerException is not SocketException sameSocket)
            {
                return ModelProviderErrorCategory.Dns;
            }

            return ModelProviderErrorCategory.Network;
        }

        return ModelProviderErrorCategory.Unknown;
    }

    public static string CategoryDisplayName(ModelProviderErrorCategory category) => category switch
    {
        ModelProviderErrorCategory.Authentication => "认证失败",
        ModelProviderErrorCategory.Endpoint => "API 地址错误",
        ModelProviderErrorCategory.ModelNotFound => "模型 ID 不存在",
        ModelProviderErrorCategory.ProtocolMismatch => "API 协议不匹配",
        ModelProviderErrorCategory.ParameterUnsupported => "参数不支持",
        ModelProviderErrorCategory.ParameterFormat => "参数格式错误",
        ModelProviderErrorCategory.Timeout => "请求超时",
        ModelProviderErrorCategory.TokenLimit => "Token 超限",
        ModelProviderErrorCategory.RateLimit => "服务端限流",
        ModelProviderErrorCategory.ServerError => "服务端内部错误",
        ModelProviderErrorCategory.Network => "网络连接失败",
        ModelProviderErrorCategory.Dns => "DNS 解析失败",
        _ => "模型服务错误",
    };

    private static ModelProviderErrorCategory ClassifyBadRequest(string text)
    {
        if (text.Contains("parameter", StringComparison.OrdinalIgnoreCase)
            || text.Contains("unsupported", StringComparison.OrdinalIgnoreCase)
            || text.Contains("temperature", StringComparison.OrdinalIgnoreCase)
            || text.Contains("reasoning", StringComparison.OrdinalIgnoreCase)
            || text.Contains("max_tokens", StringComparison.OrdinalIgnoreCase)
            || text.Contains("max_output_tokens", StringComparison.OrdinalIgnoreCase))
        {
            return ModelProviderErrorCategory.ParameterUnsupported;
        }

        if (text.Contains("protocol", StringComparison.OrdinalIgnoreCase)
            || text.Contains("endpoint", StringComparison.OrdinalIgnoreCase)
            || text.Contains("path", StringComparison.OrdinalIgnoreCase)
            || text.Contains("invalid url", StringComparison.OrdinalIgnoreCase))
        {
            return ModelProviderErrorCategory.ProtocolMismatch;
        }

        return ModelProviderErrorCategory.ParameterFormat;
    }
}
