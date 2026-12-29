using AI.HumanCollaboration.Abstractions.Models;

namespace AI.HumanCollaboration.Examples.Models;

/// <summary>Structured envelope the example executors request from either the real model or scripted demo provider.</summary>
public sealed class ModelEnvelope
{
    public string Status { get; set; } = "ready";
    public string Summary { get; set; } = string.Empty;
    public string? ModelName { get; set; }
    public List<string> PlanSteps { get; set; } = [];
    public List<ModelQuestion> Questions { get; set; } = [];
    public List<ModelCandidate> Candidates { get; set; } = [];
}

public sealed class ModelQuestion
{
    public string? Key { get; set; }
    public string Title { get; set; } = "需要补充信息";
    public string Question { get; set; } = string.Empty;
    public string Kind { get; set; } = "TextInput";
    public List<InteractionOption> Options { get; set; } = [];
    public List<FormFieldDefinition> Fields { get; set; } = [];
}

public sealed class ModelCandidate
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public string Priority { get; set; } = "Medium";
    public double Confidence { get; set; }
}
