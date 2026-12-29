using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AI.HumanCollaboration.Abstractions.Common;
using AI.HumanCollaboration.Abstractions.Models;
using AI.HumanCollaboration.ModelProviders.Protocols;
using Xunit;

namespace AI.HumanCollaboration.Tests;

public sealed class ProtocolAdapterTests
{
    [Fact]
    public async Task OpenAiChatCompletions_BuildsRequestParsesToolsUsageAndReasoning()
    {
        const string responseJson = """
            {"id":"cmpl-1","choices":[{"message":{"role":"assistant","content":"{\"ok\":true}","tool_calls":[{"id":"call_1","type":"function","function":{"name":"get_weather","arguments":"{\"city\":\"Hefei\"}"}}]},"finish_reason":"stop"}],"usage":{"prompt_tokens":12,"completion_tokens":7,"total_tokens":19}}
            """;
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, responseJson));
        var options = Options(ModelApiProtocol.OpenAiChatCompletions, Mapping("reasoning.effort", "high"));
        var provider = CreateProvider(handler, options);
        var response = await provider.GenerateAsync(Request(includeTools: true, jsonOutput: true, reasoning: ReasoningLevel.High), CancellationToken.None);

        var captured = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, captured.Method);
        Assert.EndsWith("/chat/completions", captured.Uri.AbsolutePath, StringComparison.Ordinal);
        Assert.Equal("Bearer", captured.AuthorizationScheme);
        using (var document = JsonDocument.Parse(captured.Body))
        {
            var root = document.RootElement;
            Assert.Equal("test-model", root.GetProperty("model").GetString());
            Assert.Equal("high", GetPath(root, "reasoning", "effort").GetString());
            Assert.Equal("json_object", root.GetProperty("response_format").GetProperty("type").GetString());
            Assert.Equal("lookup", root.GetProperty("tools")[0].GetProperty("function").GetProperty("name").GetString());
            Assert.Equal("system", root.GetProperty("messages")[0].GetProperty("role").GetString());
        }

        Assert.Equal("{\"ok\":true}", response.Content);
        Assert.NotNull(response.StructuredContent);
        Assert.Equal(12, response.Usage.PromptTokens);
        Assert.Equal(7, response.Usage.CompletionTokens);
        Assert.Equal("stop", response.FinishReason);
        Assert.Equal("get_weather", Assert.Single(response.ToolCalls).Name);
    }

    [Fact]
    public async Task OpenAiResponses_BuildsRequestAndParsesTextFunctionCallAndUsage()
    {
        const string responseJson = """
            {"id":"resp_1","status":"incomplete","incomplete_details":{"reason":"max_output_tokens"},"output":[{"type":"message","content":[{"type":"output_text","text":"{\"ok\":true}"}]},{"type":"function_call","call_id":"call_9","name":"lookup","arguments":"{\"q\":\"x\"}"}],"usage":{"input_tokens":20,"output_tokens":5,"total_tokens":25}}
            """;
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, responseJson));
        var provider = CreateProvider(handler, Options(ModelApiProtocol.OpenAiResponses, Mapping("reasoning.effort", "high")));
        var response = await provider.GenerateAsync(Request(includeTools: true, jsonOutput: true, reasoning: ReasoningLevel.High), CancellationToken.None);

        var captured = Assert.Single(handler.Requests);
        Assert.EndsWith("/responses", captured.Uri.AbsolutePath, StringComparison.Ordinal);
        using (var document = JsonDocument.Parse(captured.Body))
        {
            var root = document.RootElement;
            Assert.Equal("test-model", root.GetProperty("model").GetString());
            Assert.Equal("high", GetPath(root, "reasoning", "effort").GetString());
            Assert.Equal("json_schema", GetPath(root, "text", "format").GetProperty("type").GetString());
            Assert.Equal("lookup", root.GetProperty("tools")[0].GetProperty("name").GetString());
            Assert.True(root.TryGetProperty("instructions", out _));
            Assert.True(root.TryGetProperty("input", out _));
        }

        Assert.Equal("{\"ok\":true}", response.Content);
        Assert.NotNull(response.StructuredContent);
        Assert.Equal("length", response.FinishReason);
        Assert.Equal(25, response.Usage.TotalTokens);
        Assert.Equal("lookup", Assert.Single(response.ToolCalls).Name);
        Assert.Equal("{\"q\":\"x\"}", response.ToolCalls[0].ArgumentsJson);
    }

    [Fact]
    public async Task Anthropic_BuildsRequestHeadersPromptJsonAndParsesToolUse()
    {
        const string responseJson = """
            {"id":"msg_1","type":"message","content":[{"type":"text","text":"{\"ok\":true}"},{"type":"tool_use","id":"toolu_1","name":"lookup","input":{"q":"x"}}],"stop_reason":"max_tokens","usage":{"input_tokens":18,"output_tokens":9}}
            """;
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, responseJson));
        var reasoning = new ModelReasoningMapping
        {
            Level = ReasoningLevel.High,
            ParameterName = "thinking",
            ParameterValue = "{\"type\":\"enabled\",\"budget_tokens\":2048}",
            ValueType = ReasoningValueType.Json,
            IsConfirmed = true,
        };
        var provider = CreateProvider(handler, Options(ModelApiProtocol.AnthropicMessages, reasoning));
        var response = await provider.GenerateAsync(Request(includeTools: true, jsonOutput: true, reasoning: ReasoningLevel.High), CancellationToken.None);

        var captured = Assert.Single(handler.Requests);
        Assert.EndsWith("/messages", captured.Uri.AbsolutePath, StringComparison.Ordinal);
        Assert.Equal("test-secret", captured.Headers["x-api-key"]);
        Assert.Equal("2023-06-01", captured.Headers["anthropic-version"]);
        Assert.Null(captured.AuthorizationScheme);
        using (var document = JsonDocument.Parse(captured.Body))
        {
            var root = document.RootElement;
            Assert.Equal("test-model", root.GetProperty("model").GetString());
            Assert.True(root.GetProperty("max_tokens").GetInt32() > 0);
            Assert.Contains("valid JSON", root.GetProperty("system").GetString(), StringComparison.Ordinal);
            Assert.Equal("enabled", GetPath(root, "thinking").GetProperty("type").GetString());
            Assert.Equal("lookup", root.GetProperty("tools")[0].GetProperty("name").GetString());
        }

        Assert.Equal("{\"ok\":true}", response.Content);
        Assert.NotNull(response.StructuredContent);
        Assert.Equal("length", response.FinishReason);
        Assert.Equal(18, response.Usage.PromptTokens);
        Assert.Equal(9, response.Usage.CompletionTokens);
        Assert.Equal("toolu_1", Assert.Single(response.ToolCalls).Id);
    }

    [Fact]
    public async Task GoogleGemini_BuildsRequestAndParsesTextFunctionCallAndUsage()
    {
        const string responseJson = """
            {"responseId":"gem-1","candidates":[{"content":{"parts":[{"text":"{\"ok\":true}"},{"functionCall":{"name":"lookup","args":{"q":"x"}}}]},"finishReason":"MAX_TOKENS"}],"usageMetadata":{"promptTokenCount":15,"candidatesTokenCount":4,"totalTokenCount":19}}
            """;
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, responseJson));
        var provider = CreateProvider(handler, Options(ModelApiProtocol.GoogleGemini, Mapping("generationConfig.thinkingConfig.thinkingBudget", "2048", ReasoningValueType.Number)));
        var response = await provider.GenerateAsync(Request(includeTools: true, jsonOutput: true, reasoning: ReasoningLevel.High), CancellationToken.None);

        var captured = Assert.Single(handler.Requests);
        Assert.EndsWith("/models/test-model:generateContent", captured.Uri.AbsolutePath, StringComparison.Ordinal);
        Assert.Equal("test-secret", captured.Headers["x-goog-api-key"]);
        using (var document = JsonDocument.Parse(captured.Body))
        {
            var root = document.RootElement;
            Assert.Equal(2048, GetPath(root, "generationConfig", "thinkingConfig", "thinkingBudget").GetInt32());
            Assert.Equal("application/json", root.GetProperty("generationConfig").GetProperty("responseMimeType").GetString());
            Assert.True(root.TryGetProperty("systemInstruction", out _));
            Assert.Equal("lookup", root.GetProperty("tools")[0].GetProperty("functionDeclarations")[0].GetProperty("name").GetString());
        }

        Assert.Equal("{\"ok\":true}", response.Content);
        Assert.NotNull(response.StructuredContent);
        Assert.Equal("length", response.FinishReason);
        Assert.Equal(19, response.Usage.TotalTokens);
        Assert.Equal("lookup", Assert.Single(response.ToolCalls).Name);
    }

    [Theory]
    [InlineData(ModelApiProtocol.OpenAiChatCompletions)]
    [InlineData(ModelApiProtocol.OpenAiResponses)]
    [InlineData(ModelApiProtocol.AnthropicMessages)]
    [InlineData(ModelApiProtocol.GoogleGemini)]
    public async Task AllProtocols_StreamTextFinishAndUsage(ModelApiProtocol protocol)
    {
        var sse = protocol switch
        {
            ModelApiProtocol.OpenAiChatCompletions => "data: {\"choices\":[{\"delta\":{\"content\":\"Hel\"}}]}\n\ndata: {\"choices\":[{\"delta\":{\"content\":\"lo\"}}]}\n\ndata: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":5,\"completion_tokens\":2,\"total_tokens\":7}}\n\ndata: [DONE]\n\n",
            ModelApiProtocol.OpenAiResponses => "event: response.output_text.delta\ndata: {\"type\":\"response.output_text.delta\",\"delta\":\"Hel\"}\n\nevent: response.output_text.delta\ndata: {\"type\":\"response.output_text.delta\",\"delta\":\"lo\"}\n\nevent: response.completed\ndata: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"usage\":{\"input_tokens\":5,\"output_tokens\":2,\"total_tokens\":7}}}\n\n",
            ModelApiProtocol.AnthropicMessages => "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":5}}}\n\nevent: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\"Hel\"}}\n\nevent: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\"lo\"}}\n\nevent: message_delta\ndata: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"output_tokens\":2}}\n\nevent: message_stop\ndata: {\"type\":\"message_stop\"}\n\n",
            _ => "data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"Hel\"}]}}]}\n\ndata: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"lo\"}]},\"finishReason\":\"STOP\"}],\"usageMetadata\":{\"promptTokenCount\":5,\"candidatesTokenCount\":2,\"totalTokenCount\":7}}\n\n",
        };
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
        });
        var provider = CreateProvider(handler, Options(protocol));
        var request = new ModelRequest
        {
            ModelName = "test-model",
            Messages = [new ChatMessage { Role = MessageRole.User, Content = "hello" }],
            ReasoningLevel = ReasoningLevel.Off,
        };
        var chunks = new List<ModelStreamChunk>();
        await foreach (var chunk in provider.GenerateStreamAsync(request, CancellationToken.None))
        {
            chunks.Add(chunk);
        }

        Assert.Equal("Hello", string.Concat(chunks.Select(chunk => chunk.ContentDelta)));
        Assert.Contains(chunks, chunk => chunk.IsCompleted);
        if (protocol == ModelApiProtocol.AnthropicMessages)
        {
            Assert.Contains(chunks, chunk => chunk.Usage?.PromptTokens == 5);
            Assert.Contains(chunks, chunk => chunk.Usage?.CompletionTokens == 2);
        }
        else
        {
            Assert.Contains(chunks, chunk => chunk.Usage is not null && chunk.Usage.TotalTokens == 7);
        }

        Assert.Contains(chunks, chunk => chunk.FinishReason == "stop");
    }

    [Theory]
    [InlineData(ModelApiProtocol.OpenAiChatCompletions)]
    [InlineData(ModelApiProtocol.OpenAiResponses)]
    [InlineData(ModelApiProtocol.AnthropicMessages)]
    [InlineData(ModelApiProtocol.GoogleGemini)]
    public async Task Off_DoesNotSendReasoningParameter(ModelApiProtocol protocol)
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, SuccessResponse(protocol)));
        var provider = CreateProvider(handler, Options(protocol, mapping: null));
        var request = Request(includeTools: false, jsonOutput: false, reasoning: ReasoningLevel.Off);
        _ = await provider.GenerateAsync(request, CancellationToken.None);

        var captured = Assert.Single(handler.Requests);
        Assert.DoesNotContain("reasoning_effort", captured.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("thinking", captured.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("none", captured.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(string.Empty, captured.Uri.Query);
    }

    [Fact]
    public async Task MissingNonOffReasoningMapping_ThrowsBeforeHttpCall()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, SuccessResponse(ModelApiProtocol.OpenAiChatCompletions)));
        var provider = CreateProvider(handler, Options(ModelApiProtocol.OpenAiChatCompletions));
        var request = Request(includeTools: false, jsonOutput: false, reasoning: ReasoningLevel.High);
        await Assert.ThrowsAsync<ModelConfigurationException>(() => provider.GenerateAsync(request, CancellationToken.None));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task AuthenticationError_IsCategorizedAndRedactsKey()
    {
        const string body = "{\"error\":{\"message\":\"bad key test-secret\"}}";
        var handler = new StubHandler(_ => Json(HttpStatusCode.Unauthorized, body));
        var provider = CreateProvider(handler, Options(ModelApiProtocol.AnthropicMessages));
        var exception = await Assert.ThrowsAsync<ModelProviderException>(() =>
            provider.GenerateAsync(Request(includeTools: false, jsonOutput: false, reasoning: null), CancellationToken.None));
        Assert.Equal(401, exception.StatusCode);
        Assert.Equal(ModelProviderErrorCategory.Authentication, exception.Category);
        Assert.DoesNotContain("test-secret", exception.Message, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, null, ModelProviderErrorCategory.ModelNotFound)]
    [InlineData(HttpStatusCode.TooManyRequests, null, ModelProviderErrorCategory.RateLimit)]
    [InlineData(HttpStatusCode.InternalServerError, null, ModelProviderErrorCategory.ServerError)]
    [InlineData(HttpStatusCode.BadRequest, "unsupported parameter temperature", ModelProviderErrorCategory.ParameterUnsupported)]
    [InlineData(HttpStatusCode.BadRequest, "invalid parameter format", ModelProviderErrorCategory.ParameterUnsupported)]
    [InlineData(HttpStatusCode.BadRequest, "wrong protocol for endpoint", ModelProviderErrorCategory.ProtocolMismatch)]
    public void HttpErrorClassification_DistinguishesCommonFailures(HttpStatusCode status, string? body, ModelProviderErrorCategory expected)
    {
        Assert.Equal(expected, ModelProviderErrorClassifier.FromHttp(status, body));
    }

    [Fact]
    public void NetworkAndDnsErrors_AreDistinguished()
    {
        Assert.Equal(ModelProviderErrorCategory.Dns, ModelProviderErrorClassifier.FromException(new HttpRequestException("dns", new SocketException((int)SocketError.HostNotFound))));
        Assert.Equal(ModelProviderErrorCategory.Network, ModelProviderErrorClassifier.FromException(new HttpRequestException("connection refused")));
    }

    private static ModelProtocolModelOptions Options(ModelApiProtocol protocol, ModelReasoningMapping? mapping = null) => new()
    {
        ProviderId = "test-provider",
        Protocol = protocol,
        ModelName = "test-model",
        BaseUrl = protocol switch
        {
            ModelApiProtocol.AnthropicMessages => "https://anthropic.test/v1",
            ModelApiProtocol.GoogleGemini => "https://gemini.test/v1beta",
            _ => "https://openai.test/v1",
        },
        TimeoutSeconds = 5,
        ReasoningMapping = mapping,
    };

    private static ModelProtocolProvider CreateProvider(StubHandler handler, ModelProtocolModelOptions options) =>
        new(options, () => "test-secret", new HttpClient(handler));

    private static ModelRequest Request(bool includeTools, bool jsonOutput, ReasoningLevel? reasoning) => new()
    {
        ModelName = "test-model",
        Messages =
        [
            new ChatMessage { Role = MessageRole.System, Content = "System prompt" },
            new ChatMessage { Role = MessageRole.User, Content = "Hello" },
            new ChatMessage { Role = MessageRole.Assistant, Content = "Previous answer" },
            new ChatMessage { Role = MessageRole.User, Content = "Continue" },
        ],
        Temperature = 0.2,
        TopP = 0.9,
        MaxTokens = 256,
        OutputFormat = jsonOutput ? ModelOutputFormat.JsonObject : ModelOutputFormat.Text,
        JsonSchema = jsonOutput ? "{\"type\":\"object\",\"properties\":{\"ok\":{\"type\":\"boolean\"}}}" : null,
        ReasoningLevel = reasoning,
        Tools = includeTools
            ? [new ModelToolDefinition { Name = "lookup", Description = "Lookup data", ParametersSchemaJson = "{\"type\":\"object\",\"properties\":{\"q\":{\"type\":\"string\"}}}" }]
            : [],
    };

    private static ModelReasoningMapping Mapping(string name, string value, ReasoningValueType valueType = ReasoningValueType.String) => new()
    {
        Level = ReasoningLevel.High,
        ParameterName = name,
        ParameterValue = value,
        ValueType = valueType,
        IsConfirmed = true,
    };

    private static string SuccessResponse(ModelApiProtocol protocol) => protocol switch
    {
        ModelApiProtocol.OpenAiChatCompletions => "{\"choices\":[{\"message\":{\"content\":\"OK\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":1,\"completion_tokens\":1,\"total_tokens\":2}}",
        ModelApiProtocol.OpenAiResponses => "{\"id\":\"resp\",\"status\":\"completed\",\"output\":[{\"type\":\"message\",\"content\":[{\"type\":\"output_text\",\"text\":\"OK\"}]}],\"usage\":{\"input_tokens\":1,\"output_tokens\":1,\"total_tokens\":2}}",
        ModelApiProtocol.AnthropicMessages => "{\"id\":\"msg\",\"content\":[{\"type\":\"text\",\"text\":\"OK\"}],\"stop_reason\":\"end_turn\",\"usage\":{\"input_tokens\":1,\"output_tokens\":1}}",
        _ => "{\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"OK\"}]},\"finishReason\":\"STOP\"}],\"usageMetadata\":{\"promptTokenCount\":1,\"candidatesTokenCount\":1,\"totalTokenCount\":2}}",
    };

    private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    private static JsonElement GetPath(JsonElement root, params string[] path)
    {
        var current = root;
        foreach (var segment in path)
        {
            current = current.GetProperty(segment);
        }

        return current;
    }

    private sealed record CapturedRequest(
        HttpMethod Method,
        Uri Uri,
        string Body,
        string? AuthorizationScheme,
        IReadOnlyDictionary<string, string> Headers);

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<CapturedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in request.Headers)
            {
                headers[header.Key] = string.Join(",", header.Value);
            }

            Requests.Add(new CapturedRequest(request.Method, request.RequestUri!, body, request.Headers.Authorization?.Scheme, headers));
            return responder(request);
        }
    }
}
