using AI.HumanCollaboration.Abstractions.Common;
using AI.HumanCollaboration.Abstractions.Models;
using AI.HumanCollaboration.ModelProviders.Configuration;
using Microsoft.Extensions.Logging;

namespace AI.HumanCollaboration.ModelProviders.OpenAI;

public sealed class ModelProviderRegistry : IModelProviderResolver
{
    private readonly ModelProfilesOptions _options;
    private readonly HttpClient _httpClient;
    private readonly ILoggerFactory? _loggerFactory;
    private readonly object _sync = new();

    public ModelProviderRegistry(ModelProfilesOptions options, HttpClient? httpClient = null, ILoggerFactory? loggerFactory = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _httpClient = httpClient ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        _loggerFactory = loggerFactory;
    }

    public IReadOnlyCollection<string> ProfileNames => _options.Profiles.Keys.ToArray();
    public string DefaultProfileName => _options.DefaultProfileName;

    public ModelProviderSelection Resolve(string? profileName = null)
    {
        var name = string.IsNullOrWhiteSpace(profileName) ? _options.DefaultProfileName : profileName!;
        if (!_options.Profiles.TryGetValue(name, out var profile))
        {
            throw new ModelConfigurationException($"找不到模型配置档案：{name}。");
        }

        if (!string.Equals(profile.Provider, "openai-compatible", StringComparison.OrdinalIgnoreCase))
        {
            throw new ModelConfigurationException($"模型档案 {name} 的 Provider “{profile.Provider}” 不由 OpenAI 兼容注册表处理。");
        }

        if (string.IsNullOrWhiteSpace(profile.Model))
        {
            throw new ModelConfigurationException($"模型档案 {name} 缺少 Model。");
        }

        var key = !string.IsNullOrWhiteSpace(profile.ApiKey)
            ? profile.ApiKey
            : Environment.GetEnvironmentVariable(string.IsNullOrWhiteSpace(profile.ApiKeyEnvironmentVariable) ? "AI_HUMAN_COLLAB_API_KEY" : profile.ApiKeyEnvironmentVariable);
        var provider = new OpenAiCompatibleModelProvider(
            "openai-compatible",
            profile.Model,
            profile.Endpoint,
            () => key,
            _httpClient,
            profile.TimeoutSeconds,
            profile.UseResponseFormat,
            _loggerFactory?.CreateLogger<OpenAiCompatibleModelProvider>());
        return new ModelProviderSelection
        {
            ProfileName = name,
            Provider = provider,
            ModelName = profile.Model,
            Temperature = profile.Temperature,
            MaxTokens = profile.MaxTokens,
        };
    }
}
