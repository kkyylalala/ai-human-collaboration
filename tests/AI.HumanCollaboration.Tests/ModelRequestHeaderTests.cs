using System.Net;
using System.Text;
using System.Text.Json;
using AI.HumanCollaboration.Abstractions.Common;
using AI.HumanCollaboration.Abstractions.Models;
using AI.HumanCollaboration.ModelProviders.Protocols;
using Xunit;

namespace AI.HumanCollaboration.Tests;

public sealed class ModelRequestHeaderTests
{
    [Theory]
    [InlineData(ModelApiProtocol.OpenAiResponses)]
    [InlineData(ModelApiProtocol.OpenAiChatCompletions)]
    public async Task ProviderCustomHeaders_AreSentAsHttpHeaders_NotBody_AndDoNotOverrideAuthorization(
        ModelApiProtocol protocol)
    {
        var sessionId = Guid.NewGuid().ToString("D");
        var handler = new CaptureHandler(_ => Json(HttpStatusCode.OK, SuccessResponse(protocol)));
        var provider = CreateProvider(
            handler,
            Options(protocol,
            [
                SessionHeader(),
                new ModelRequestHeader { Name = "X-Tenant", Value = "tenant-static-value" },
            ]));

        var response = await provider.GenerateAsync(Request(protocol, sessionId), CancellationToken.None);

        Assert.Equal("OK", response.Content);
        var captured = Assert.Single(handler.Requests);
        Assert.EndsWith(protocol == ModelApiProtocol.OpenAiResponses ? "/responses" : "/chat/completions", captured.Uri.AbsolutePath, StringComparison.Ordinal);
        Assert.Equal(sessionId, captured.Headers["x-opencode-session"]);
        Assert.Equal("tenant-static-value", captured.Headers["X-Tenant"]);
        Assert.Equal("Bearer test-secret", captured.Authorization);
        Assert.DoesNotContain("x-opencode-session", captured.ContentHeaders.Keys, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("x-opencode-session", captured.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(sessionId, captured.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("tenant-static-value", captured.Body, StringComparison.Ordinal);
        using var body = JsonDocument.Parse(captured.Body);
        Assert.Equal("test-model", body.RootElement.GetProperty("model").GetString());
    }

    [Theory]
    [InlineData(ModelApiProtocol.OpenAiResponses)]
    [InlineData(ModelApiProtocol.OpenAiChatCompletions)]
    public async Task ProtocolWithoutConfiguredCustomHeaders_DoesNotReceiveSessionHeader(ModelApiProtocol protocol)
    {
        var handler = new CaptureHandler(_ => Json(HttpStatusCode.OK, SuccessResponse(protocol)));
        var provider = CreateProvider(handler, Options(protocol));
        _ = await provider.GenerateAsync(Request(protocol, Guid.NewGuid().ToString("D")), CancellationToken.None);

        var captured = Assert.Single(handler.Requests);
        Assert.False(captured.Headers.ContainsKey("x-opencode-session"));
        Assert.Equal("Bearer test-secret", captured.Authorization);
    }

    [Fact]
    public async Task SessionBoundHeader_WithoutSession_FailsBeforeHttpRequest()
    {
        var handler = new CaptureHandler(_ => Json(HttpStatusCode.OK, SuccessResponse(ModelApiProtocol.OpenAiResponses)));
        var provider = CreateProvider(handler, Options(ModelApiProtocol.OpenAiResponses, [SessionHeader()]));

        var exception = await Assert.ThrowsAsync<ModelConfigurationException>(() =>
            provider.GenerateAsync(Request(ModelApiProtocol.OpenAiResponses, sessionId: null), CancellationToken.None));

        Assert.Contains("x-opencode-session", exception.Message, StringComparison.Ordinal);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void ReservedHeaders_AndHardCodedSessionValues_AreRejected()
    {
        var handler = new CaptureHandler(_ => Json(HttpStatusCode.OK, SuccessResponse(ModelApiProtocol.OpenAiResponses)));

        var authorization = Assert.Throws<ModelConfigurationException>(() => CreateProvider(
            handler,
            Options(ModelApiProtocol.OpenAiResponses,
            [
                new ModelRequestHeader { Name = "Authorization", Value = "Bearer override" },
            ])));
        Assert.Contains("Authorization", authorization.Message, StringComparison.Ordinal);

        var hardCoded = Assert.Throws<ModelConfigurationException>(() => CreateProvider(
            handler,
            Options(ModelApiProtocol.OpenAiResponses,
            [
                new ModelRequestHeader
                {
                    Name = "x-opencode-session",
                    Value = "must-not-be-stored-session-value",
                    ValueSource = ModelRequestHeaderValueSource.SessionId,
                },
            ])));
        Assert.Contains("不能配置固定值", hardCoded.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("must-not-be-stored-session-value", hardCoded.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HttpError_RedactsApiKeyStaticHeaderValueAndSessionHeaderValue()
    {
        const string apiKey = "api-key-secret-123456";
        const string staticValue = "static-header-secret-654321";
        var sessionId = Guid.NewGuid().ToString("D");
        var handler = new CaptureHandler(_ => Json(
            HttpStatusCode.InternalServerError,
            $"{{\"error\":\"echo {apiKey} {staticValue} {sessionId}\"}}"));
        var provider = new ModelProtocolProvider(
            Options(ModelApiProtocol.OpenAiResponses,
            [
                SessionHeader(),
                new ModelRequestHeader { Name = "X-Secret-Value", Value = staticValue },
            ]),
            () => apiKey,
            new HttpClient(handler));

        var exception = await Assert.ThrowsAsync<ModelProviderException>(() =>
            provider.GenerateAsync(Request(ModelApiProtocol.OpenAiResponses, sessionId), CancellationToken.None));

        Assert.Equal(500, exception.StatusCode);
        Assert.DoesNotContain(apiKey, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(staticValue, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(sessionId, exception.Message, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", exception.Message, StringComparison.Ordinal);
        var captured = Assert.Single(handler.Requests);
        Assert.Equal(sessionId, captured.Headers["x-opencode-session"]);
        Assert.Equal(staticValue, captured.Headers["X-Secret-Value"]);
    }

    [Fact]
    public async Task StreamingRequest_AlsoCarriesCustomSessionHeader()
    {
        var sessionId = Guid.NewGuid().ToString("D");
        var handler = new CaptureHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "data: {\"choices\":[{\"delta\":{\"content\":\"OK\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n",
                Encoding.UTF8,
                "text/event-stream"),
        });
        var provider = CreateProvider(handler, Options(ModelApiProtocol.OpenAiChatCompletions, [SessionHeader()]));
        var chunks = new List<ModelStreamChunk>();
        await foreach (var chunk in provider.GenerateStreamAsync(
            Request(ModelApiProtocol.OpenAiChatCompletions, sessionId),
            CancellationToken.None))
        {
            chunks.Add(chunk);
        }

        Assert.Equal("OK", string.Concat(chunks.Select(chunk => chunk.ContentDelta)));
        var captured = Assert.Single(handler.Requests);
        Assert.Equal(sessionId, captured.Headers["x-opencode-session"]);
        Assert.Equal("Bearer test-secret", captured.Authorization);
        Assert.DoesNotContain(sessionId, captured.Body, StringComparison.Ordinal);
    }

    private static ModelRequestHeader SessionHeader() => new()
    {
        Name = "x-opencode-session",
        ValueSource = ModelRequestHeaderValueSource.SessionId,
    };

    private static ModelProtocolModelOptions Options(
        ModelApiProtocol protocol,
        IReadOnlyList<ModelRequestHeader>? headers = null) => new()
    {
        ProviderId = "header-test-provider",
        Protocol = protocol,
        ModelName = "test-model",
        BaseUrl = protocol == ModelApiProtocol.OpenAiResponses
            ? "https://responses.test/v1"
            : "https://chat.test/v1",
        TimeoutSeconds = 5,
        CustomHeaders = headers ?? [],
    };

    private static ModelRequest Request(ModelApiProtocol protocol, string? sessionId) => new()
    {
        ModelName = "test-model",
        SessionId = sessionId,
        Messages =
        [
            new ChatMessage { Role = MessageRole.System, Content = "System prompt" },
            new ChatMessage { Role = MessageRole.User, Content = "Hello" },
        ],
        Temperature = 0.2,
        MaxTokens = 64,
        OutputFormat = ModelOutputFormat.Text,
    };

    private static ModelProtocolProvider CreateProvider(CaptureHandler handler, ModelProtocolModelOptions options) =>
        new(options, () => "test-secret", new HttpClient(handler));

    private static string SuccessResponse(ModelApiProtocol protocol) => protocol == ModelApiProtocol.OpenAiResponses
        ? "{\"id\":\"resp-1\",\"status\":\"completed\",\"output\":[{\"type\":\"message\",\"content\":[{\"type\":\"output_text\",\"text\":\"OK\"}]}],\"usage\":{\"input_tokens\":1,\"output_tokens\":1,\"total_tokens\":2}}"
        : "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"OK\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":1,\"completion_tokens\":1,\"total_tokens\":2}}";

    private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    private sealed record CapturedRequest(
        HttpMethod Method,
        Uri Uri,
        string Body,
        string? Authorization,
        IReadOnlyDictionary<string, string> Headers,
        IReadOnlyDictionary<string, string> ContentHeaders);

    private sealed class CaptureHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<CapturedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            var headers = request.Headers.ToDictionary(
                header => header.Key,
                header => string.Join(",", header.Value),
                StringComparer.OrdinalIgnoreCase);
            var contentHeaders = request.Content?.Headers.ToDictionary(
                header => header.Key,
                header => string.Join(",", header.Value),
                StringComparer.OrdinalIgnoreCase) ?? new Dictionary<string, string>();
            Requests.Add(new CapturedRequest(
                request.Method,
                request.RequestUri!,
                body,
                request.Headers.Authorization?.ToString(),
                headers,
                contentHeaders));
            return responder(request);
        }
    }
}
