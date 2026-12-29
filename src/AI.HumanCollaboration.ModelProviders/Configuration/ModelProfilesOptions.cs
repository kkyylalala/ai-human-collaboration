namespace AI.HumanCollaboration.ModelProviders.Configuration;

public sealed class ModelProfilesOptions
{
    public string DefaultProfileName { get; set; } = "default";
    public Dictionary<string, ModelProfileOptions> Profiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ModelProfileOptions
{
    /// <summary>"openai-compatible" is the real provider; the Demo can register additional explicit profile types.</summary>
    public string Provider { get; set; } = "openai-compatible";
    public string Model { get; set; } = string.Empty;
    public string Endpoint { get; set; } = string.Empty;
    /// <summary>Optional direct runtime value. Prefer ApiKeyEnvironmentVariable in shared config files.</summary>
    public string? ApiKey { get; set; }
    public string ApiKeyEnvironmentVariable { get; set; } = "AI_HUMAN_COLLAB_API_KEY";
    public double? Temperature { get; set; } = 0.1;
    public int? MaxTokens { get; set; } = 2048;
    public int TimeoutSeconds { get; set; } = 120;
    public bool UseResponseFormat { get; set; } = true;
}
