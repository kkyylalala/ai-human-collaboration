using System.Text.Json;
using AI.HumanCollaboration.Abstractions.Common;
using AI.HumanCollaboration.Abstractions.Models;
using AI.HumanCollaboration.ModelProviders.Configuration;
using AI.HumanCollaboration.ModelProviders.OpenAI;
using Xunit;

namespace AI.HumanCollaboration.Tests;

/// <summary>
/// Opt-in live check against the user-specified OpenAI-compatible endpoint and model. It never
/// embeds a key; the caller exports DFRD_API_API_KEY for the process only. Without
/// AI_HUMAN_COLLAB_RUN_LIVE=1 this test makes no network request and returns.
/// </summary>
public sealed class LiveModelProviderTests
{
    [Fact]
    public async Task Live_DeepSeekV4Flash_OpenAiCompatibleProfile_ReturnsStructuredJsonWithUsage()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("AI_HUMAN_COLLAB_RUN_LIVE"), "1", StringComparison.Ordinal))
        {
            return;
        }

        var key = Environment.GetEnvironmentVariable("DFRD_API_API_KEY");
        Assert.False(string.IsNullOrWhiteSpace(key), "DFRD_API_API_KEY is required for the opt-in live test.");
        var endpoint = Environment.GetEnvironmentVariable("AI_HUMAN_COLLAB_LIVE_ENDPOINT") ?? "http://tokenhub.dfmc.com.cn/red/v1";
        var model = Environment.GetEnvironmentVariable("AI_HUMAN_COLLAB_LIVE_MODEL") ?? "DeepSeek-V4.1-Flash-1017";
        var options = new ModelProfilesOptions
        {
            DefaultProfileName = "live",
            Profiles = new Dictionary<string, ModelProfileOptions>(StringComparer.OrdinalIgnoreCase)
            {
                ["live"] = new()
                {
                    Provider = "openai-compatible",
                    Model = model,
                    Endpoint = endpoint,
                    ApiKeyEnvironmentVariable = "DFRD_API_API_KEY",
                    Temperature = 0,
                    MaxTokens = 400,
                    TimeoutSeconds = 120,
                    UseResponseFormat = true,
                },
            },
        };
        var registry = new ModelProviderRegistry(options);
        var selection = registry.Resolve("live");
        var request = new ModelRequest
        {
            ModelName = selection.ModelName,
            Temperature = 0,
            MaxTokens = 400,
            OutputFormat = ModelOutputFormat.JsonObject,
            Messages =
            [
                new ChatMessage { Role = MessageRole.System, Content = "You are a connectivity test. Answer only with JSON." },
                new ChatMessage { Role = MessageRole.User, Content = "Return exactly a JSON object: {\"ok\":true,\"provider\":\"live\",\"answer\":\"中文测试\"}." },
            ],
        };

        var response = await selection.Provider.GenerateAsync(request, CancellationToken.None);

        Assert.NotNull(response.StructuredContent);
        Assert.True(response.StructuredContent!.Value.GetProperty("ok").GetBoolean());
        Assert.Equal("live", response.StructuredContent.Value.GetProperty("provider").GetString());
        Assert.Equal("中文测试", response.StructuredContent.Value.GetProperty("answer").GetString());
        Assert.True(response.Usage.TotalTokens > 0);
        Assert.False(string.IsNullOrWhiteSpace(response.Content));
        Assert.DoesNotContain(key!, response.Content ?? string.Empty, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(selection.ModelName));
    }
}
