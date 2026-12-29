using System.Net;
using System.Net.Sockets;
using System.Text;
using AI.HumanCollaboration.Abstractions.Common;
using AI.HumanCollaboration.Abstractions.Models;
using AI.HumanCollaboration.ModelProviders.Protocols;
using Xunit;

namespace AI.HumanCollaboration.Tests;

public sealed class ModelListingDiscoveryTests
{
    [Theory]
    [InlineData(ModelApiProtocol.OpenAiChatCompletions)]
    [InlineData(ModelApiProtocol.OpenAiResponses)]
    public async Task OpenAiStyleProtocols_ListModelsFromCurrentBaseUrlAndBearerKey(ModelApiProtocol protocol)
    {
        var handler = new ListingHandler(_ => Json(HttpStatusCode.OK, """
            {"object":"list","data":[{"id":"model-a","owned_by":"vendor"},{"id":"model-b","display_name":"Model B"}]}
            """));
        var service = new ProtocolModelListingService(new HttpClient(handler));
        var result = await service.ListAsync(new ModelListingContext
        {
            Protocol = protocol,
            BaseUrl = "http://gateway.test/v1",
            ApiKey = "listing-secret",
            TimeoutSeconds = 10,
        }, CancellationToken.None);

        Assert.Equal(ModelListingStatus.Success, result.Status);
        Assert.Equal(2, result.Models.Count);
        Assert.Equal("model-a", result.Models[0].ModelId);
        Assert.Equal("model-a", result.Models[0].DisplayName);
        Assert.Equal("Model B", result.Models[1].DisplayName);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("http://gateway.test/v1/models", request.Uri.ToString());
        Assert.Equal("Bearer listing-secret", request.Authorization);
        Assert.Null(request.Headers.GetValueOrDefault("x-api-key"));
    }

    [Fact]
    public async Task Anthropic_ListsModelsUsingApiKeyAndVersionHeaders()
    {
        var handler = new ListingHandler(request =>
        {
            Assert.Equal("https://anthropic.test/v1/models", request.Request.RequestUri!.GetLeftPart(UriPartial.Path));
            Assert.Contains("limit=1000", request.Request.RequestUri.Query);
            return Json(HttpStatusCode.OK, """
                {"data":[{"id":"claude-a","display_name":"Claude A"},{"id":"claude-b"}],"has_more":false}
                """);
        });
        var service = new ProtocolModelListingService(new HttpClient(handler));
        var result = await service.ListAsync(new ModelListingContext
        {
            Protocol = ModelApiProtocol.AnthropicMessages,
            BaseUrl = "https://anthropic.test/v1",
            ApiKey = "anthropic-secret",
            TimeoutSeconds = 10,
        }, CancellationToken.None);

        Assert.Equal(ModelListingStatus.Success, result.Status);
        Assert.Equal(["claude-a", "claude-b"], result.Models.Select(item => item.ModelId).ToArray());
        Assert.Equal("Claude A", result.Models[0].DisplayName);
        Assert.Equal("claude-b", result.Models[1].DisplayName);
        var captured = Assert.Single(handler.Requests);
        Assert.Equal("anthropic-secret", captured.Headers.GetValueOrDefault("x-api-key"));
        Assert.Equal("2023-06-01", captured.Headers.GetValueOrDefault("anthropic-version"));
    }

    [Fact]
    public async Task Gemini_ListsGenerateContentModelsAndStripsModelsPrefix()
    {
        var handler = new ListingHandler(_ => Json(HttpStatusCode.OK, """
            {"models":[{"name":"models/gemini-chat","displayName":"Gemini Chat","supportedGenerationMethods":["generateContent"]},{"name":"models/text-embed","displayName":"Embed","supportedGenerationMethods":["embedContent"]}]}
            """));
        var service = new ProtocolModelListingService(new HttpClient(handler));
        var result = await service.ListAsync(new ModelListingContext
        {
            Protocol = ModelApiProtocol.GoogleGemini,
            BaseUrl = "https://gemini.test/v1beta",
            ApiKey = "gemini-secret",
            TimeoutSeconds = 10,
        }, CancellationToken.None);

        Assert.Equal(ModelListingStatus.Success, result.Status);
        var model = Assert.Single(result.Models);
        Assert.Equal("gemini-chat", model.ModelId);
        Assert.Equal("Gemini Chat", model.DisplayName);
        var captured = Assert.Single(handler.Requests);
        Assert.Equal("https://gemini.test/v1beta/models", captured.Uri.GetLeftPart(UriPartial.Path));
        Assert.Equal("gemini-secret", captured.Headers.GetValueOrDefault("x-goog-api-key"));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.MethodNotAllowed)]
    [InlineData(HttpStatusCode.NotImplemented)]
    public async Task UnsupportedModelListEndpoint_IsNotReportedAsEmptyModelList(HttpStatusCode status)
    {
        var handler = new ListingHandler(_ => new HttpResponseMessage(status) { Content = new StringContent("not supported") });
        var service = new ProtocolModelListingService(new HttpClient(handler));
        var result = await service.ListAsync(new ModelListingContext
        {
            Protocol = ModelApiProtocol.AnthropicMessages,
            BaseUrl = "https://anthropic.test/v1",
            ApiKey = "secret",
        }, CancellationToken.None);
        Assert.Equal(ModelListingStatus.Unsupported, result.Status);
        Assert.Contains("手动新增", result.Message, StringComparison.Ordinal);
        Assert.Empty(result.Models);
    }

    [Fact]
    public async Task AuthenticationFailure_IsRedactedAndCategorized()
    {
        var handler = new ListingHandler(_ => Json(HttpStatusCode.Unauthorized, "invalid key listing-secret"));
        var service = new ProtocolModelListingService(new HttpClient(handler));
        var result = await service.ListAsync(new ModelListingContext
        {
            Protocol = ModelApiProtocol.OpenAiChatCompletions,
            BaseUrl = "https://openai.test/v1",
            ApiKey = "listing-secret",
        }, CancellationToken.None);
        Assert.Equal(ModelListingStatus.Failed, result.Status);
        Assert.Equal(401, result.StatusCode);
        Assert.Equal(ModelProviderErrorCategory.Authentication, result.Category);
        Assert.DoesNotContain("listing-secret", result.Message, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvalidJsonResponse_ReportsFormatFailureNotUnsupported()
    {
        var handler = new ListingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<html>not json</html>", Encoding.UTF8, "text/html"),
        });
        var service = new ProtocolModelListingService(new HttpClient(handler));
        var result = await service.ListAsync(new ModelListingContext
        {
            Protocol = ModelApiProtocol.GoogleGemini,
            BaseUrl = "https://gemini.test/v1beta",
            ApiKey = "secret",
        }, CancellationToken.None);
        Assert.Equal(ModelListingStatus.Failed, result.Status);
        Assert.Contains("有效 JSON", result.Message, StringComparison.Ordinal);
        Assert.NotEqual(ModelProviderErrorCategory.Authentication, result.Category);
    }

    [Fact]
    public async Task DnsFailure_IsCategorized()
    {
        var handler = new ListingHandler(_ => throw new HttpRequestException("dns", new SocketException((int)SocketError.HostNotFound)));
        var service = new ProtocolModelListingService(new HttpClient(handler));
        var result = await service.ListAsync(new ModelListingContext
        {
            Protocol = ModelApiProtocol.OpenAiChatCompletions,
            BaseUrl = "https://missing.test/v1",
            ApiKey = "secret",
        }, CancellationToken.None);
        Assert.Equal(ModelListingStatus.Failed, result.Status);
        Assert.Equal(ModelProviderErrorCategory.Dns, result.Category);
        Assert.Contains("DNS", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ListingRequest_AppliesProviderCustomHeadersWithCurrentSession()
    {
        var sessionId = Guid.NewGuid().ToString("D");
        var handler = new ListingHandler(_ => Json(HttpStatusCode.OK, """{"data":[{"id":"model-a"}]}"""));
        var service = new ProtocolModelListingService(new HttpClient(handler));
        var result = await service.ListAsync(new ModelListingContext
        {
            Protocol = ModelApiProtocol.OpenAiResponses,
            BaseUrl = "https://opencodego.test/v1",
            ApiKey = "listing-secret",
            SessionId = sessionId,
            CustomHeaders =
            [
                new ModelRequestHeader
                {
                    Name = "x-opencode-session",
                    ValueSource = ModelRequestHeaderValueSource.SessionId,
                },
                new ModelRequestHeader { Name = "X-Tenant", Value = "listing-tenant" },
            ],
        }, CancellationToken.None);

        Assert.Equal(ModelListingStatus.Success, result.Status);
        var captured = Assert.Single(handler.Requests);
        Assert.Equal(sessionId, captured.Headers.GetValueOrDefault("x-opencode-session"));
        Assert.Equal("listing-tenant", captured.Headers.GetValueOrDefault("X-Tenant"));
        Assert.Equal("Bearer listing-secret", captured.Authorization);
        Assert.Equal("https://opencodego.test/v1/models", captured.Uri.ToString());
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    private sealed record Captured(HttpRequestMessage Request, Uri Uri, IReadOnlyDictionary<string, string> Headers, string? Authorization);

    private sealed class ListingHandler(Func<Captured, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<Captured> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in request.Headers)
            {
                headers[header.Key] = string.Join(",", header.Value);
            }

            var captured = new Captured(request, request.RequestUri!, headers, request.Headers.Authorization?.ToString());
            Requests.Add(captured);
            return Task.FromResult(responder(captured));
        }
    }
}
