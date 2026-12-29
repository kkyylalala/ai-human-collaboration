using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AI.HumanCollaboration.Abstractions.Common;
using AI.HumanCollaboration.Abstractions.Models;
using Microsoft.Extensions.Logging;

namespace AI.HumanCollaboration.ModelProviders.OpenAI;

/// <summary>
/// Real OpenAI-compatible /chat/completions client. It sends the API key only in the Authorization
/// header, never logs it, and is independent of any vendor SDK.
/// </summary>
public sealed class OpenAiCompatibleModelProvider : IModelStreamingProvider
{
    private readonly string _endpoint;
    private readonly string _modelName;
    private readonly Func<string?> _keyResolver;
    private readonly HttpClient _httpClient;
    private readonly ILogger? _logger;
    private readonly int _timeoutSeconds;
    private readonly bool _useResponseFormat;

    public OpenAiCompatibleModelProvider(
        string providerId,
        string modelName,
        string endpoint,
        Func<string?> keyResolver,
        HttpClient httpClient,
        int timeoutSeconds = 120,
        bool useResponseFormat = true,
        ILogger? logger = null)
    {
        ProviderId = providerId;
        _modelName = modelName;
        _endpoint = BuildChatCompletionsUri(endpoint);
        _keyResolver = keyResolver;
        _httpClient = httpClient;
        _timeoutSeconds = Math.Max(1, timeoutSeconds);
        _useResponseFormat = useResponseFormat;
        _logger = logger;
    }

    public string ProviderId { get; }

    public async Task<ModelResponse> GenerateAsync(ModelRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var apiKey = GetApiKey();
        var canUseResponseFormat = _useResponseFormat && request.OutputFormat == ModelOutputFormat.JsonObject;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(_timeoutSeconds));
        try
        {
            var send = await SendAsync(request, apiKey, canUseResponseFormat, stream: false, timeoutCts.Token).ConfigureAwait(false);
            HttpResponseMessage response = send.Response;
            if (response.StatusCode == System.Net.HttpStatusCode.BadRequest && canUseResponseFormat)
            {
                // Some compatible gateways reject response_format. Retry once without it; prompt
                // constraints still require JSON and the client always validates parsed content.
                var errorBody = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
                response.Dispose();
                if (!errorBody.Contains("response_format", StringComparison.OrdinalIgnoreCase))
                {
                    throw new ModelProviderException($"模型服务返回 HTTP 400：{Redact(errorBody, apiKey)}", 400);
                }

                send = await SendAsync(request, apiKey, false, stream: false, timeoutCts.Token).ConfigureAwait(false);
                response = send.Response;
            }

            using (response)
            {
                var body = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    throw new ModelProviderException($"模型服务返回 HTTP {(int)response.StatusCode}：{Redact(Shorten(body, 2000), apiKey)}", (int)response.StatusCode);
                }

                return ParseResponse(body, request.OutputFormat, canUseResponseFormat);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ModelTimeoutException($"模型调用超时（{_timeoutSeconds} 秒）。");
        }
        catch (HttpRequestException exception) when (!(exception.InnerException is OperationCanceledException))
        {
            throw new ModelProviderException($"无法连接模型服务：{Redact(exception.Message, apiKey)}", isNetworkError: true, inner: exception);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
    }

    public async IAsyncEnumerable<ModelStreamChunk> GenerateStreamAsync(
        ModelRequest request,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var apiKey = GetApiKey();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(_timeoutSeconds));
        using var requestMessage = BuildRequest(request, apiKey, _useResponseFormat && request.OutputFormat == ModelOutputFormat.JsonObject, stream: true);
        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(requestMessage, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ModelTimeoutException($"模型流式调用超时（{_timeoutSeconds} 秒）。");
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
                throw new ModelProviderException($"模型服务返回 HTTP {(int)response.StatusCode}：{Redact(Shorten(body, 2000), apiKey)}", (int)response.StatusCode);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (!reader.EndOfStream)
            {
                var line = await reader.ReadLineAsync(timeoutCts.Token).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(line) || !line.StartsWith("data:", StringComparison.Ordinal))
                {
                    continue;
                }

                var data = line[5..].Trim();
                if (data == "[DONE]")
                {
                    yield return new ModelStreamChunk { IsCompleted = true };
                    yield break;
                }

                JsonDocument document;
                try
                {
                    document = JsonDocument.Parse(data);
                }
                catch (JsonException)
                {
                    continue;
                }

                using (document)
                {
                    var root = document.RootElement;
                    string? delta = null;
                    string? finish = null;
                    if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0)
                    {
                        var choice = choices[0];
                        if (choice.TryGetProperty("delta", out var deltaElement) && deltaElement.TryGetProperty("content", out var contentElement))
                        {
                            delta = contentElement.GetString();
                        }

                        if (choice.TryGetProperty("finish_reason", out var finishElement))
                        {
                            finish = finishElement.GetString();
                        }
                    }

                    ModelUsage? usage = null;
                    if (root.TryGetProperty("usage", out var usageElement) && usageElement.ValueKind == JsonValueKind.Object)
                    {
                        usage = ParseUsage(usageElement);
                    }

                    if (delta is not null || finish is not null || usage is not null)
                    {
                        yield return new ModelStreamChunk { ContentDelta = delta, FinishReason = finish, Usage = usage };
                    }
                }
            }
        }
    }

    private async Task<(HttpResponseMessage Response, bool IncludeResponseFormat)> SendAsync(
        ModelRequest request,
        string apiKey,
        bool includeResponseFormat,
        bool stream,
        CancellationToken cancellationToken)
    {
        using var requestMessage = BuildRequest(request, apiKey, includeResponseFormat, stream);
        var response = await _httpClient.SendAsync(requestMessage, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        return (response, includeResponseFormat);
    }

    private HttpRequestMessage BuildRequest(ModelRequest request, string apiKey, bool includeResponseFormat, bool stream)
    {
        var body = new Dictionary<string, object?>
        {
            ["model"] = string.IsNullOrWhiteSpace(request.ModelName) ? _modelName : request.ModelName,
            ["messages"] = request.Messages.Select(message => new Dictionary<string, object?>
            {
                ["role"] = message.Role switch
                {
                    MessageRole.System => "system",
                    MessageRole.Assistant => "assistant",
                    _ => "user",
                },
                ["content"] = message.Content,
            }).ToArray(),
        };
        if (request.Temperature is { } temperature)
        {
            body["temperature"] = temperature;
        }

        if (request.MaxTokens is { } maxTokens)
        {
            body["max_tokens"] = maxTokens;
        }

        if (includeResponseFormat)
        {
            body["response_format"] = new Dictionary<string, object?> { ["type"] = "json_object" };
        }

        if (stream)
        {
            body["stream"] = true;
        }

        var requestMessage = new HttpRequestMessage(HttpMethod.Post, _endpoint)
        {
            Content = new StringContent(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8, "application/json"),
        };
        requestMessage.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        requestMessage.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(stream ? "text/event-stream" : "application/json"));
        return requestMessage;
    }

    private ModelResponse ParseResponse(string body, ModelOutputFormat outputFormat, bool usedResponseFormat)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException exception)
        {
            throw new ModelProviderException($"模型服务响应不是有效 JSON：{exception.Message}", inner: exception);
        }

        using (document)
        {
            var root = document.RootElement;
            if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
            {
                throw new ModelProviderException("模型响应缺少 choices[0]。");
            }

            var choice = choices[0];
            if (!choice.TryGetProperty("message", out var messageElement) || !messageElement.TryGetProperty("content", out var contentElement) || contentElement.ValueKind != JsonValueKind.String)
            {
                throw new ModelProviderException("模型响应缺少 choices[0].message.content。");
            }

            var content = contentElement.GetString() ?? string.Empty;
            JsonElement? structured = null;
            if (outputFormat == ModelOutputFormat.JsonObject)
            {
                structured = StructuredOutputParser.Parse(content);
            }

            var usage = root.TryGetProperty("usage", out var usageElement) && usageElement.ValueKind == JsonValueKind.Object
                ? ParseUsage(usageElement)
                : new ModelUsage();
            return new ModelResponse
            {
                Content = content,
                StructuredContent = structured,
                Usage = usage,
                FinishReason = choice.TryGetProperty("finish_reason", out var finish) ? finish.GetString() ?? string.Empty : string.Empty,
                ResponseId = root.TryGetProperty("id", out var idElement) ? idElement.GetString() : null,
            };
        }
    }

    private static ModelUsage ParseUsage(JsonElement usage)
    {
        var prompt = usage.TryGetProperty("prompt_tokens", out var promptElement) && promptElement.TryGetInt32(out var promptTokens) ? promptTokens : 0;
        var completion = usage.TryGetProperty("completion_tokens", out var completionElement) && completionElement.TryGetInt32(out var completionTokens) ? completionTokens : 0;
        var total = usage.TryGetProperty("total_tokens", out var totalElement) && totalElement.TryGetInt32(out var totalTokens) ? totalTokens : prompt + completion;
        return new ModelUsage { PromptTokens = prompt, CompletionTokens = completion, TotalTokens = total };
    }

    private string GetApiKey()
    {
        var key = _keyResolver();
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ModelConfigurationException($"模型 Provider“{ProviderId}”未配置 API Key。请设置环境变量（配置项 ApiKeyEnvironmentVariable）或本机运行配置；密钥不会写入日志。");
        }

        return key;
    }

    private string Redact(string text, string secret) =>
        string.IsNullOrEmpty(secret) ? text : text.Replace(secret, "[REDACTED]", StringComparison.Ordinal);

    private static string Shorten(string value, int max) => value.Length <= max ? value : value[..max] + "…";

    private static string BuildChatCompletionsUri(string endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            throw new ModelConfigurationException("模型配置缺少 Endpoint。");
        }

        var normalized = endpoint.TrimEnd('/');
        return normalized.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? normalized
            : normalized + "/chat/completions";
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}
