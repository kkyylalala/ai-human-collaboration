using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using AI.HumanCollaboration.Abstractions.Common;
using AI.HumanCollaboration.Abstractions.Models;
using Microsoft.Extensions.Logging;

namespace AI.HumanCollaboration.ModelProviders.Protocols;

public sealed record ModelListingContext
{
    public ModelApiProtocol Protocol { get; init; }
    public string BaseUrl { get; init; } = string.Empty;
    public string ApiKey { get; init; } = string.Empty;
    public int TimeoutSeconds { get; init; } = 120;
    public IReadOnlyList<ModelRequestHeader> CustomHeaders { get; init; } = [];
    public string? SessionId { get; init; }
}

public sealed record ModelListingItem
{
    public string ModelId { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string? Description { get; init; }
    public string? OwnedBy { get; init; }
}

public enum ModelListingStatus
{
    Success,
    Unsupported,
    Failed,
}

public sealed record ModelListingResult
{
    public ModelListingStatus Status { get; init; } = ModelListingStatus.Failed;
    public string Message { get; init; } = string.Empty;
    public IReadOnlyList<ModelListingItem> Models { get; init; } = [];
    public int? StatusCode { get; init; }
    public ModelProviderErrorCategory? Category { get; init; }
}

/// <summary>
/// Model-list discovery is deliberately separate from chat execution: supporting model calls
/// does not imply the provider exposes a models endpoint. A 404/405/501 from the list endpoint
/// is reported as Unsupported so the UI can keep manual Model entry.
/// </summary>
public sealed class ProtocolModelListingService
{
    private static readonly IModelListingAdapter[] Adapters =
    [
        new OpenAiModelListingAdapter(ModelApiProtocol.OpenAiChatCompletions),
        new OpenAiModelListingAdapter(ModelApiProtocol.OpenAiResponses),
        new AnthropicModelListingAdapter(),
        new GeminiModelListingAdapter(),
    ];

    private readonly HttpClient _httpClient;
    private readonly ILogger? _logger;

    public ProtocolModelListingService(HttpClient httpClient, ILogger? logger = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _logger = logger;
    }

    public async Task<ModelListingResult> ListAsync(ModelListingContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (string.IsNullOrWhiteSpace(context.BaseUrl)
            || !Uri.TryCreate(context.BaseUrl.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return Failure("BaseUrl 必须是有效的 http:// 或 https:// 绝对地址。");
        }

        if (string.IsNullOrWhiteSpace(context.ApiKey))
        {
            return Failure("Provider 未配置 API Key；无法请求模型列表。请先录入本机安全密钥或设置 API Key 环境变量。");
        }

        var adapter = Adapters.FirstOrDefault(item => item.Protocol == context.Protocol);
        if (adapter is null)
        {
            return new ModelListingResult
            {
                Status = ModelListingStatus.Unsupported,
                Message = $"当前协议 {context.Protocol} 不支持自动获取模型列表，请手动新增 Model。",
            };
        }

        IReadOnlyList<ModelResolvedRequestHeader> resolvedHeaders;
        try
        {
            resolvedHeaders = ModelRequestHeaderRules.Resolve(context.CustomHeaders, context.SessionId);
        }
        catch (ModelConfigurationException exception)
        {
            return Failure(exception.Message);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, context.TimeoutSeconds)));
        try
        {
            return await adapter.ListAsync(context, resolvedHeaders, _httpClient, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Failure($"获取模型列表超时（{Math.Max(1, context.TimeoutSeconds)} 秒）。", ModelProviderErrorCategory.Timeout);
        }
        catch (HttpRequestException exception)
        {
            var category = ModelProviderErrorClassifier.FromException(exception);
            return Failure(
                category == ModelProviderErrorCategory.Dns
                    ? $"DNS 解析失败，无法获取模型列表：{RedactAndShorten(exception.Message, context.ApiKey, resolvedHeaders)}"
                    : $"网络连接失败，无法获取模型列表：{RedactAndShorten(exception.Message, context.ApiKey, resolvedHeaders)}",
                category);
        }
        catch (Exception exception)
        {
            _logger?.LogWarning(
                "Model list discovery failed protocol={Protocol} errorType={ErrorType}.",
                context.Protocol,
                exception.GetType().Name);
            return Failure($"获取模型列表失败：{RedactAndShorten(exception.Message, context.ApiKey, resolvedHeaders)}");
        }
    }

    private static ModelListingResult Failure(string message, ModelProviderErrorCategory? category = null) => new()
    {
        Status = ModelListingStatus.Failed,
        Message = message,
        Category = category,
    };

    private interface IModelListingAdapter
    {
        ModelApiProtocol Protocol { get; }
        Task<ModelListingResult> ListAsync(
            ModelListingContext context,
            IReadOnlyList<ModelResolvedRequestHeader> customHeaders,
            HttpClient httpClient,
            CancellationToken cancellationToken);
    }

    private sealed class OpenAiModelListingAdapter(ModelApiProtocol protocol) : IModelListingAdapter
    {
        public ModelApiProtocol Protocol => protocol;

        public async Task<ModelListingResult> ListAsync(
            ModelListingContext context,
            IReadOnlyList<ModelResolvedRequestHeader> customHeaders,
            HttpClient httpClient,
            CancellationToken cancellationToken)
        {
            var baseUrl = context.BaseUrl.Trim().TrimEnd('/');
            var uri = new Uri(baseUrl.EndsWith("/models", StringComparison.OrdinalIgnoreCase) ? baseUrl : baseUrl + "/models");
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", context.ApiKey);
            ProtocolRequestHelpers.ApplyCustomHeaders(request, customHeaders);
            using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return MapHttpFailure(response.StatusCode, body, context.ApiKey, customHeaders, "OpenAI 兼容服务");
            }

            try
            {
                using var document = JsonDocument.Parse(body);
                var root = document.RootElement;
                if (!TryGetArray(root, "data", out var data))
                {
                    return FormatError("模型列表响应缺少 data 数组。");
                }

                var result = new List<ModelListingItem>();
                foreach (var item in data.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("id", out var idElement) || idElement.ValueKind != JsonValueKind.String)
                    {
                        continue;
                    }

                    var id = idElement.GetString()?.Trim() ?? string.Empty;
                    if (id.Length == 0)
                    {
                        continue;
                    }

                    var displayName = ReadString(item, "display_name") ?? ReadString(item, "displayName") ?? ReadString(item, "name") ?? id;
                    var description = ReadString(item, "description");
                    var ownedBy = ReadString(item, "owned_by") ?? ReadString(item, "ownedBy");
                    result.Add(new ModelListingItem
                    {
                        ModelId = id,
                        DisplayName = displayName,
                        Description = description,
                        OwnedBy = ownedBy,
                    });
                }

                return Success(result);
            }
            catch (JsonException)
            {
                return FormatError("模型列表响应不是有效 JSON。");
            }
        }
    }

    private sealed class AnthropicModelListingAdapter : IModelListingAdapter
    {
        public ModelApiProtocol Protocol => ModelApiProtocol.AnthropicMessages;

        public async Task<ModelListingResult> ListAsync(
            ModelListingContext context,
            IReadOnlyList<ModelResolvedRequestHeader> customHeaders,
            HttpClient httpClient,
            CancellationToken cancellationToken)
        {
            var baseUrl = context.BaseUrl.Trim().TrimEnd('/');
            var endpoint = baseUrl.EndsWith("/models", StringComparison.OrdinalIgnoreCase) ? baseUrl : baseUrl + "/models";
            var result = new List<ModelListingItem>();
            string? afterId = null;
            for (var page = 0; page < 10; page++)
            {
                var query = "limit=1000" + (afterId is null ? string.Empty : "&after_id=" + Uri.EscapeDataString(afterId));
                using var request = new HttpRequestMessage(HttpMethod.Get, endpoint + "?" + query);
                request.Headers.TryAddWithoutValidation("x-api-key", context.ApiKey);
                request.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
                ProtocolRequestHelpers.ApplyCustomHeaders(request, customHeaders);
                using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    return MapHttpFailure(response.StatusCode, body, context.ApiKey, customHeaders, "Anthropic Messages 服务");
                }

                try
                {
                    using var document = JsonDocument.Parse(body);
                    var root = document.RootElement;
                    if (!TryGetArray(root, "data", out var data))
                    {
                        return FormatError("Anthropic 模型列表响应缺少 data 数组。");
                    }

                    foreach (var item in data.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("id", out var idElement) || idElement.ValueKind != JsonValueKind.String)
                        {
                            continue;
                        }

                        var id = idElement.GetString()?.Trim() ?? string.Empty;
                        if (id.Length == 0)
                        {
                            continue;
                        }

                        result.Add(new ModelListingItem
                        {
                            ModelId = id,
                            DisplayName = ReadString(item, "display_name") ?? ReadString(item, "displayName") ?? id,
                            Description = ReadString(item, "description"),
                        });
                    }

                    var hasMore = root.TryGetProperty("has_more", out var more) && more.ValueKind == JsonValueKind.True;
                    var lastId = ReadString(root, "last_id");
                    if (!hasMore || string.IsNullOrWhiteSpace(lastId) || string.Equals(lastId, afterId, StringComparison.Ordinal))
                    {
                        break;
                    }

                    afterId = lastId;
                }
                catch (JsonException)
                {
                    return FormatError("Anthropic 模型列表响应不是有效 JSON。");
                }
            }

            return Success(result);
        }
    }

    private sealed class GeminiModelListingAdapter : IModelListingAdapter
    {
        public ModelApiProtocol Protocol => ModelApiProtocol.GoogleGemini;

        public async Task<ModelListingResult> ListAsync(
            ModelListingContext context,
            IReadOnlyList<ModelResolvedRequestHeader> customHeaders,
            HttpClient httpClient,
            CancellationToken cancellationToken)
        {
            var baseUrl = context.BaseUrl.Trim().TrimEnd('/');
            var endpoint = baseUrl.EndsWith("/models", StringComparison.OrdinalIgnoreCase) ? baseUrl : baseUrl + "/models";
            var result = new List<ModelListingItem>();
            string? pageToken = null;
            for (var page = 0; page < 10; page++)
            {
                var query = "pageSize=1000" + (pageToken is null ? string.Empty : "&pageToken=" + Uri.EscapeDataString(pageToken));
                using var request = new HttpRequestMessage(HttpMethod.Get, endpoint + "?" + query);
                request.Headers.TryAddWithoutValidation("x-goog-api-key", context.ApiKey);
                ProtocolRequestHelpers.ApplyCustomHeaders(request, customHeaders);
                using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    return MapHttpFailure(response.StatusCode, body, context.ApiKey, customHeaders, "Google Gemini 服务");
                }

                try
                {
                    using var document = JsonDocument.Parse(body);
                    var root = document.RootElement;
                    if (!TryGetArray(root, "models", out var models))
                    {
                        return FormatError("Gemini 模型列表响应缺少 models 数组。");
                    }

                    foreach (var item in models.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        if (item.TryGetProperty("supportedGenerationMethods", out var methods)
                            && methods.ValueKind == JsonValueKind.Array
                            && methods.GetArrayLength() > 0
                            && !methods.EnumerateArray().Any(method =>
                                method.ValueKind == JsonValueKind.String
                                && string.Equals(method.GetString(), "generateContent", StringComparison.OrdinalIgnoreCase)))
                        {
                            continue;
                        }

                        var name = ReadString(item, "name");
                        if (string.IsNullOrWhiteSpace(name))
                        {
                            continue;
                        }

                        var id = name.StartsWith("models/", StringComparison.OrdinalIgnoreCase) ? name[7..] : name;
                        if (string.IsNullOrWhiteSpace(id))
                        {
                            continue;
                        }

                        result.Add(new ModelListingItem
                        {
                            ModelId = id,
                            DisplayName = ReadString(item, "displayName") ?? id,
                            Description = ReadString(item, "description"),
                        });
                    }

                    var next = ReadString(root, "nextPageToken");
                    if (string.IsNullOrWhiteSpace(next) || string.Equals(next, pageToken, StringComparison.Ordinal))
                    {
                        break;
                    }

                    pageToken = next;
                }
                catch (JsonException)
                {
                    return FormatError("Gemini 模型列表响应不是有效 JSON。");
                }
            }

            return Success(result);
        }
    }

    private static bool TryGetArray(JsonElement root, string property, out JsonElement array)
    {
        array = default;
        return root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty(property, out array)
            && array.ValueKind == JsonValueKind.Array;
    }

    private static string? ReadString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static ModelListingResult Success(IReadOnlyList<ModelListingItem> models) => new()
    {
        Status = ModelListingStatus.Success,
        Models = models,
        Message = models.Count == 0 ? "接口调用成功，但返回的模型列表为空；可手动新增 Model。" : $"获取到 {models.Count} 个模型。",
    };

    private static ModelListingResult MapHttpFailure(
        HttpStatusCode statusCode,
        string body,
        string apiKey,
        IReadOnlyList<ModelResolvedRequestHeader> customHeaders,
        string serviceName)
    {
        var status = (int)statusCode;
        if (statusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
        {
            return new ModelListingResult
            {
                Status = ModelListingStatus.Unsupported,
                Message = $"{serviceName}未提供模型列表查询接口（HTTP {status}）。请手动新增 Model，或确认 BaseUrl 是否正确。",
                StatusCode = status,
                Category = ModelProviderErrorClassifier.FromHttp(statusCode, body),
            };
        }

        var category = ModelProviderErrorClassifier.FromHttp(statusCode, body);
        return new ModelListingResult
        {
            Status = ModelListingStatus.Failed,
            Message = $"模型列表请求返回 HTTP {status}（{ModelProviderErrorClassifier.CategoryDisplayName(category)}）：{RedactAndShorten(body, apiKey, customHeaders)}",
            StatusCode = status,
            Category = category,
        };
    }

    private static ModelListingResult FormatError(string message) => new()
    {
        Status = ModelListingStatus.Failed,
        Message = message,
        Category = ModelProviderErrorCategory.ProtocolMismatch,
    };

    private static string RedactAndShorten(
        string body,
        string key,
        IReadOnlyList<ModelResolvedRequestHeader>? customHeaders = null)
    {
        var redacted = string.IsNullOrEmpty(key) ? body : body.Replace(key, "[REDACTED]", StringComparison.Ordinal);
        if (customHeaders is not null)
        {
            foreach (var header in customHeaders.OrderByDescending(item => item.Value.Length))
            {
                if (header.Value.Length > 0)
                {
                    redacted = redacted.Replace(header.Value, "[REDACTED]", StringComparison.Ordinal);
                }
            }
        }

        return redacted.Length <= 1000 ? redacted : redacted[..1000] + "…";
    }
}
