using System.Net;
using System.Text;
using System.Text.Json;
using AI.HumanCollaboration.Abstractions.Common;
using AI.HumanCollaboration.Abstractions.Models;
using AI.HumanCollaboration.ModelProviders.Configuration;
using AI.HumanCollaboration.ModelProviders.OpenAI;
using Xunit;

namespace AI.HumanCollaboration.Tests;

public sealed class OpenAiProviderTests
{
    private const string SecretKey = "unit-test-secret-key-never-log-me";

    private static ModelRequest JsonRequest() => new()
    {
        ModelName = "DeepSeek-V4-Flash",
        Temperature = 0.1,
        MaxTokens = 256,
        OutputFormat = ModelOutputFormat.JsonObject,
        Messages =
        [
            new ChatMessage { Role = MessageRole.System, Content = "system prompt" },
            new ChatMessage { Role = MessageRole.User, Content = "return json" },
        ],
    };

    [Fact]
    public async Task GenerateAsync_SendsOpenAiChatCompletionsRequest_AndParsesStructuredOutputAndUsage()
    {
        var handler = new RecordingHandler(_ => JsonResponse("""{"ok":true,"answer":"你好"}""", fence: true));
        var client = new HttpClient(handler);
        var provider = new OpenAiCompatibleModelProvider("openai-compatible", "DeepSeek-V4-Flash", "http://example.invalid/v1/", () => SecretKey, client);

        var response = await provider.GenerateAsync(JsonRequest(), CancellationToken.None);

        Assert.True(response.StructuredContent.HasValue);
        Assert.True(response.StructuredContent!.Value.GetProperty("ok").GetBoolean());
        Assert.Equal("你好", response.StructuredContent.Value.GetProperty("answer").GetString());
        Assert.Equal(10, response.Usage.PromptTokens);
        Assert.Equal(5, response.Usage.CompletionTokens);
        Assert.Equal(15, response.Usage.TotalTokens);
        Assert.Equal("stop", response.FinishReason);
        Assert.Single(handler.Requests);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("http://example.invalid/v1/chat/completions", request.Uri.ToString());
        Assert.Equal("Bearer " + SecretKey, request.Authorization);
        Assert.Contains("\"model\":\"DeepSeek-V4-Flash\"", request.Body);
        Assert.Contains("\"response_format\":{\"type\":\"json_object\"}", request.Body);
        Assert.Contains("\"role\":\"system\"", request.Body);
        Assert.Contains("\"role\":\"user\"", request.Body);
        Assert.Contains("\"max_tokens\":256", request.Body);
    }

    [Fact]
    public async Task GenerateAsync_RetriesWithoutResponseFormat_WhenGatewayRejectsIt()
    {
        var handler = new RecordingHandler((request, index) =>
        {
            if (index == 0)
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{\"error\":{\"message\":\"response_format is not supported\"}}", Encoding.UTF8, "application/json"),
                };
            }

            return JsonResponse("""{"ok":true}""");
        });
        var provider = new OpenAiCompatibleModelProvider("openai-compatible", "DeepSeek-V4-Flash", "http://example.invalid/v1", () => SecretKey, new HttpClient(handler));

        var response = await provider.GenerateAsync(JsonRequest(), CancellationToken.None);

        Assert.True(response.StructuredContent!.Value.GetProperty("ok").GetBoolean());
        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("\"response_format\"", handler.Requests[0].Body);
        Assert.DoesNotContain("\"response_format\"", handler.Requests[1].Body);
    }

    [Fact]
    public async Task GenerateAsync_MapsHttpErrorNetworkErrorTimeoutAndInvalidJson_WithoutLeakingKey()
    {
        var httpProvider = new OpenAiCompatibleModelProvider("openai-compatible", "m", "http://example.invalid/v1", () => SecretKey,
            new HttpClient(new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("invalid credentials for " + SecretKey, Encoding.UTF8, "application/json"),
            })));
        var httpException = await Assert.ThrowsAsync<ModelProviderException>(() => httpProvider.GenerateAsync(JsonRequest(), CancellationToken.None));
        Assert.Equal(401, httpException.StatusCode);
        Assert.DoesNotContain(SecretKey, httpException.Message);
        Assert.Contains("[REDACTED]", httpException.Message);

        var networkProvider = new OpenAiCompatibleModelProvider("openai-compatible", "m", "http://example.invalid/v1", () => SecretKey,
            new HttpClient(new ThrowingHandler(new HttpRequestException("connection refused"))));
        var networkException = await Assert.ThrowsAsync<ModelProviderException>(() => networkProvider.GenerateAsync(JsonRequest(), CancellationToken.None));
        Assert.True(networkException.IsNetworkError);
        Assert.DoesNotContain(SecretKey, networkException.Message);

        var timeoutProvider = new OpenAiCompatibleModelProvider("openai-compatible", "m", "http://example.invalid/v1", () => SecretKey,
            new HttpClient(new DelayingHandler(TimeSpan.FromSeconds(10))), timeoutSeconds: 1);
        await Assert.ThrowsAsync<ModelTimeoutException>(() => timeoutProvider.GenerateAsync(JsonRequest(), CancellationToken.None));

        var invalidJsonProvider = new OpenAiCompatibleModelProvider("openai-compatible", "m", "http://example.invalid/v1", () => SecretKey,
            new HttpClient(new RecordingHandler(_ => JsonResponse("this is not json for structured output"))));
        await Assert.ThrowsAsync<ModelOutputFormatException>(() => invalidJsonProvider.GenerateAsync(JsonRequest(), CancellationToken.None));

        var missingKeyProvider = new OpenAiCompatibleModelProvider("openai-compatible", "m", "http://example.invalid/v1", () => null,
            new HttpClient(handler: new RecordingHandler(_ => JsonResponse("{}"))));
        var configurationException = await Assert.ThrowsAsync<ModelConfigurationException>(() => missingKeyProvider.GenerateAsync(JsonRequest(), CancellationToken.None));
        Assert.Contains("API Key", configurationException.Message);
    }

    [Fact]
    public async Task GenerateAsync_PropagatesCallerCancellation()
    {
        var provider = new OpenAiCompatibleModelProvider("openai-compatible", "m", "http://example.invalid/v1", () => SecretKey,
            new HttpClient(new DelayingHandler(TimeSpan.FromSeconds(10))), timeoutSeconds: 30);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.GenerateAsync(JsonRequest(), cancellation.Token));
    }

    [Fact]
    public void Registry_ResolvesProfilesAndRejectsUnknownOrMissingProviderTypes()
    {
        var options = new ModelProfilesOptions
        {
            DefaultProfileName = "main",
            Profiles = new Dictionary<string, ModelProfileOptions>(StringComparer.OrdinalIgnoreCase)
            {
                ["main"] = new() { Provider = "openai-compatible", Model = "DeepSeek-V4-Flash", Endpoint = "http://example.invalid/v1", ApiKey = SecretKey, Temperature = 0.2, MaxTokens = 512 },
                ["other"] = new() { Provider = "unsupported", Model = "x", Endpoint = "http://example.invalid" },
            },
        };
        var registry = new ModelProviderRegistry(options);
        Assert.Contains("main", registry.ProfileNames);
        Assert.Equal("main", registry.DefaultProfileName);
        var selection = registry.Resolve();
        Assert.Equal("main", selection.ProfileName);
        Assert.Equal("DeepSeek-V4-Flash", selection.ModelName);
        Assert.Equal(0.2, selection.Temperature);
        Assert.Equal(512, selection.MaxTokens);
        Assert.Equal("openai-compatible", selection.Provider.ProviderId);
        Assert.Throws<ModelConfigurationException>(() => registry.Resolve("OTHER"));
        var missing = new ModelProfileRegistryWithMissingProfile(options);
        Assert.NotNull(missing);
    }

    private static HttpResponseMessage JsonResponse(string content, bool fence = false)
    {
        var finalContent = fence ? "```json\n" + content + "\n```" : content;
        var body = JsonSerializer.Serialize(new
        {
            id = "resp-test",
            choices = new[]
            {
                new { message = new { role = "assistant", content = finalContent }, finish_reason = "stop" },
            },
            usage = new { prompt_tokens = 10, completion_tokens = 5, total_tokens = 15 },
        });
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private sealed class ModelProfileRegistryWithMissingProfile
    {
        public ModelProfileRegistryWithMissingProfile(ModelProfilesOptions options)
        {
            var registry = new ModelProviderRegistry(options);
            Assert.Throws<ModelConfigurationException>(() => registry.Resolve("missing"));
        }
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, int, HttpResponseMessage> _responder;

        public RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
            : this((request, index) => responder(request))
        {
        }

        public RecordingHandler(Func<HttpRequestMessage, int, HttpResponseMessage> responder) => _responder = responder;

        public List<RecordedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var index = Requests.Count;
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            Requests.Add(new RecordedRequest
            {
                Uri = request.RequestUri!,
                Authorization = request.Headers.Authorization?.ToString() ?? string.Empty,
                Body = body,
            });
            return _responder(request, index);
        }
    }

    private sealed record RecordedRequest
    {
        public Uri Uri { get; init; } = default!;
        public string Authorization { get; init; } = string.Empty;
        public string Body { get; init; } = string.Empty;
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        private readonly Exception _exception;
        public ThrowingHandler(Exception exception) => _exception = exception;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromException<HttpResponseMessage>(_exception);
    }

    private sealed class DelayingHandler : HttpMessageHandler
    {
        private readonly TimeSpan _delay;
        public DelayingHandler(TimeSpan delay) => _delay = delay;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(_delay, cancellationToken).ConfigureAwait(false);
            return JsonResponse("{}");
        }
    }
}
