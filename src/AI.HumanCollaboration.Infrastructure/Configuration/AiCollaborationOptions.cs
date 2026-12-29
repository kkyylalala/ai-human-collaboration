using AI.HumanCollaboration.ModelProviders.Configuration;

namespace AI.HumanCollaboration.Infrastructure.Configuration;

public sealed class AiCollaborationOptions
{
    public string DatabasePath { get; set; } = "data/ai-human-collaboration.db";
    public string ArtifactRoot { get; set; } = "data/artifacts";
    public ModelProfilesOptions ModelProfiles { get; set; } = new();
}
