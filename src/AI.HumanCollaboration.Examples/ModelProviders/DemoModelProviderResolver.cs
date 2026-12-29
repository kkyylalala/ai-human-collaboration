using AI.HumanCollaboration.Abstractions.Common;
using AI.HumanCollaboration.Abstractions.Models;
using AI.HumanCollaboration.Infrastructure.Configuration;
using AI.HumanCollaboration.ModelProviders.OpenAI;

namespace AI.HumanCollaboration.Examples.ModelProviders;

/// <summary>
/// Demo profile selector: profiles with Provider="scripted-demo" use deterministic reference
/// behavior; profiles with Provider="openai-compatible" go to the real OpenAI-protocol provider.
/// </summary>
public sealed class DemoModelProviderResolver : IModelProviderResolver
{
    private readonly AiCollaborationOptions _options;
    private readonly ScriptedModelProvider _scripted = new();
    private readonly ModelProviderRegistry _openAi;

    public DemoModelProviderResolver(AiCollaborationOptions options, Microsoft.Extensions.Logging.ILoggerFactory? loggerFactory = null)
    {
        _options = options;
        _openAi = new ModelProviderRegistry(options.ModelProfiles, loggerFactory: loggerFactory);
    }

    public IReadOnlyCollection<string> ProfileNames => _options.ModelProfiles.Profiles.Keys.ToArray();
    public string DefaultProfileName => _options.ModelProfiles.DefaultProfileName;

    public ModelProviderSelection Resolve(string? profileName = null)
    {
        var name = string.IsNullOrWhiteSpace(profileName) ? _options.ModelProfiles.DefaultProfileName : profileName!;
        if (!_options.ModelProfiles.Profiles.TryGetValue(name, out var profile))
        {
            throw new ModelConfigurationException($"找不到模型配置档案：{name}。");
        }

        if (string.Equals(profile.Provider, "openai-compatible", StringComparison.OrdinalIgnoreCase))
        {
            return _openAi.Resolve(name);
        }

        if (string.Equals(profile.Provider, "scripted-demo", StringComparison.OrdinalIgnoreCase))
        {
            return new ModelProviderSelection
            {
                ProfileName = name,
                Provider = _scripted,
                ModelName = string.IsNullOrWhiteSpace(profile.Model) ? "scripted-demo" : profile.Model,
                Temperature = profile.Temperature,
                MaxTokens = profile.MaxTokens,
            };
        }

        throw new ModelConfigurationException($"Demo 模型档案 {name} 的 Provider “{profile.Provider}” 不受支持。");
    }
}
