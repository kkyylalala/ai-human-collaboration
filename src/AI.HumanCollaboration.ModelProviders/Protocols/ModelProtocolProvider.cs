using AI.HumanCollaboration.Abstractions.Common;
using AI.HumanCollaboration.Abstractions.Models;
using Microsoft.Extensions.Logging;

namespace AI.HumanCollaboration.ModelProviders.Protocols;

/// <summary>
/// Model provider that owns HTTP execution and delegates protocol-specific request/response
/// conversion to an <see cref="IModelProtocolAdapter"/>. API keys are only used in authorization
/// headers and are redacted from errors.
/// </summary>
public sealed class ModelProtocolProvider : IModelStreamingProvider
{
    private readonly ModelProtocolModelOptions _options;
    private readonly Func<string?> _keyResolver;
    private readonly HttpClient _httpClient;
    private readonly IModelProtocolAdapter _adapter;
    private readonly ILogger? _logger;
    private readonly int _timeoutSeconds;

    public ModelProtocolProvider(
        ModelProtocolModelOptions options,
        Func<string?> keyResolver,
        HttpClient httpClient,
        IModelProtocolAdapter? adapter = null,
        ILogger? logger = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _keyResolver = keyResolver ?? throw new ArgumentNullException(nameof(keyResolver));
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _adapter = adapter ?? ProtocolModelAdapters.Resolve(options.Protocol);
        _logger = logger;
        _timeoutSeconds = Math.Max(1, options.TimeoutSeconds);
        var headerError = ModelRequestHeaderRules.GetValidationError(options.CustomHeaders);
        if (headerError is not null)
        {
            throw new ModelConfigurationException(headerError);
        }
    }

    public string ProviderId => string.IsNullOrWhiteSpace(_options.ProviderId) ? _adapter.ProtocolId : _options.ProviderId;

    public async Task<ModelResponse> GenerateAsync(ModelRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var apiKey = GetApiKey();
        var context = BuildContext(request, apiKey, streaming: false);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(_timeoutSeconds));
        try
        {
            using var httpRequest = _adapter.CreateRequest(request, context);
            ProtocolRequestHelpers.ApplyCustomHeaders(httpRequest, context.CustomHeaders);
            using var response = await _httpClient.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var errorBody = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
                throw CreateHttpError(response, errorBody, apiKey, context.CustomHeaders);
            }

            _logger?.LogInformation("Model call completed providerId={ProviderId} protocol={Protocol} model={Model}.", ProviderId, _options.Protocol, context.ModelName);
            return await _adapter.ParseResponseAsync(response, context, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ModelTimeoutException($"模型调用超时（{_timeoutSeconds} 秒）。");
        }
        catch (HttpRequestException exception)
        {
            var category = ModelProviderErrorClassifier.FromException(exception);
            var message = category == ModelProviderErrorCategory.Dns
                ? $"DNS 解析失败，无法连接模型服务：{Redact(Shorten(exception.Message), apiKey, context.CustomHeaders)}"
                : $"网络连接失败，无法连接模型服务：{Redact(Shorten(exception.Message), apiKey, context.CustomHeaders)}";
            throw new ModelProviderException(message, isNetworkError: true, inner: exception, category: category);
        }
    }

    public async IAsyncEnumerable<ModelStreamChunk> GenerateStreamAsync(
        ModelRequest request,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var apiKey = GetApiKey();
        var context = BuildContext(request, apiKey, streaming: true);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(_timeoutSeconds));
        HttpResponseMessage response;
        try
        {
            using var httpRequest = _adapter.CreateRequest(request, context);
            ProtocolRequestHelpers.ApplyCustomHeaders(httpRequest, context.CustomHeaders);
            response = await _httpClient.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var errorBody = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
                var error = CreateHttpError(response, errorBody, apiKey, context.CustomHeaders);
                response.Dispose();
                throw error;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ModelTimeoutException($"模型流式调用超时（{_timeoutSeconds} 秒）。");
        }
        catch (HttpRequestException exception)
        {
            var category = ModelProviderErrorClassifier.FromException(exception);
            throw new ModelProviderException(
                category == ModelProviderErrorCategory.Dns
                    ? $"DNS 解析失败，无法连接模型服务：{Redact(Shorten(exception.Message), apiKey, context.CustomHeaders)}"
                    : $"网络连接失败，无法连接模型服务：{Redact(Shorten(exception.Message), apiKey, context.CustomHeaders)}",
                isNetworkError: true,
                inner: exception,
                category: category);
        }

        using (response)
        {
            await foreach (var chunk in ReadStreamMappedAsync(response, context, timeoutCts.Token, cancellationToken, apiKey).ConfigureAwait(false))
            {
                yield return chunk;
            }
        }
    }

    private async IAsyncEnumerable<ModelStreamChunk> ReadStreamMappedAsync(
        HttpResponseMessage response,
        ModelProtocolCallContext context,
        CancellationToken timeoutToken,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken callerToken,
        string apiKey)
    {
        var enumerator = _adapter.ParseStreamAsync(response, context, timeoutToken).GetAsyncEnumerator(timeoutToken);
        try
        {
            while (true)
            {
                ModelStreamChunk current;
                try
                {
                    if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
                    {
                        yield break;
                    }

                    current = enumerator.Current;
                }
                catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
                {
                    throw new ModelTimeoutException($"模型流式调用超时（{_timeoutSeconds} 秒）。");
                }
                catch (HttpRequestException exception)
                {
                    var category = ModelProviderErrorClassifier.FromException(exception);
                    throw new ModelProviderException(
                        $"流式读取失败：{Redact(Shorten(exception.Message), apiKey, context.CustomHeaders)}",
                        isNetworkError: true,
                        inner: exception,
                        category: category);
                }

                yield return current;
            }
        }
        finally
        {
            await enumerator.DisposeAsync().ConfigureAwait(false);
        }
    }

    private ModelProtocolCallContext BuildContext(ModelRequest request, string apiKey, bool streaming)
    {
        ModelReasoningMapping? mapping = null;
        if (request.ReasoningLevel is { } level)
        {
            if (_options.ReasoningMapping is { } configured)
            {
                if (configured.Level != level)
                {
                    throw new ModelConfigurationException($"请求的推理等级 {level} 与模型配置的映射等级 {configured.Level} 不一致。");
                }

                mapping = configured;
            }
            else if (level != ReasoningLevel.Off)
            {
                throw new ModelConfigurationException($"推理等级 {level} 没有已确认的 API 参数映射，不能发送未经确认的参数。");
            }
        }

        var resolvedHeaders = ModelRequestHeaderRules.Resolve(_options.CustomHeaders, request.SessionId);
        return new ModelProtocolCallContext
        {
            Protocol = _options.Protocol,
            ModelName = string.IsNullOrWhiteSpace(request.ModelName) ? _options.ModelName : request.ModelName,
            BaseUrl = _options.BaseUrl,
            ApiKey = apiKey,
            TimeoutSeconds = _timeoutSeconds,
            UseResponseFormat = _options.UseResponseFormat,
            ReasoningMapping = mapping,
            IsStreaming = streaming,
            OutputFormat = request.OutputFormat,
            CustomHeaders = resolvedHeaders,
        };
    }

    private ModelProviderException CreateHttpError(
        HttpResponseMessage response,
        string body,
        string apiKey,
        IReadOnlyList<ModelResolvedRequestHeader> customHeaders)
    {
        var category = ModelProviderErrorClassifier.FromHttp(response.StatusCode, body);
        var status = (int)response.StatusCode;
        var label = ModelProviderErrorClassifier.CategoryDisplayName(category);
        return new ModelProviderException(
            $"模型服务返回 HTTP {status}（{label}）：{Redact(Shorten(body, 2000), apiKey, customHeaders)}",
            status,
            category: category);
    }

    private string GetApiKey()
    {
        var key = _keyResolver();
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ModelConfigurationException("模型 Provider 未配置 API Key。请在 设置 → AI 模型 的 Provider 认证信息中录入，或设置指定的环境变量；密钥不会写入日志。");
        }

        return key;
    }

    private static string Redact(
        string text,
        string secret,
        IReadOnlyList<ModelResolvedRequestHeader>? customHeaders = null)
    {
        var redacted = string.IsNullOrEmpty(secret)
            ? text
            : text.Replace(secret, "[REDACTED]", StringComparison.Ordinal);
        if (customHeaders is null)
        {
            return redacted;
        }

        foreach (var header in customHeaders.OrderByDescending(item => item.Value.Length))
        {
            if (header.Value.Length > 0)
            {
                redacted = redacted.Replace(header.Value, "[REDACTED]", StringComparison.Ordinal);
            }
        }

        return redacted;
    }

    private static string Shorten(string value, int max = 500) =>
        value.Length <= max ? value : value[..max] + "…";
}
