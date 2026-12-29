using System.Text.Json;
using AI.HumanCollaboration.Abstractions.Common;

namespace AI.HumanCollaboration.Abstractions.Models;

public sealed record JsonSchema
{
    public string SchemaVersion { get; init; } = "2020-12";
    /// <summary>JSON Schema document serialized as JSON. A restricted, documented subset is validated.</summary>
    public string Schema { get; init; } = "{}";

    public static JsonSchema Any { get; } = new();
}

public sealed record PromptDefinition
{
    public string Role { get; init; } = "You are a helpful professional engineering assistant.";
    public string Objective { get; init; } = string.Empty;
    public string Background { get; init; } = string.Empty;
    public string Principles { get; init; } = string.Empty;
    public string Steps { get; init; } = string.Empty;
    public string Constraints { get; init; } = string.Empty;
    public string OutputRequirements { get; init; } = string.Empty;
    public string SupplementaryPrompt { get; init; } = string.Empty;
    /// <summary>Optional explicit system template. Supports ${TaskName}, ${TaskDescription}, etc.</summary>
    public string SystemTemplate { get; init; } = string.Empty;
    /// <summary>User template. Supports ${TaskDescription}, ${ProjectContext}, ${InputContent}, ${Input.field}.</summary>
    public string UserTemplate { get; init; } = "当前任务：${TaskDescription}\n项目背景：${ProjectContext}\n待处理输入：${InputContent}";
}

public sealed record InteractionPolicy
{
    public bool AllowModelQuestions { get; init; } = true;
    public bool RequireConfirmationForHighRiskTools { get; init; } = true;
    public int? InteractionTimeoutMinutes { get; init; }
    public int MaxQuestionsPerRun { get; init; } = 5;
    public string? Instructions { get; init; }
}

public sealed record ToolGrant
{
    public string ToolId { get; init; } = string.Empty;
    /// <summary>The maximum permission this task definition allows for the tool.</summary>
    public ToolPermission Permission { get; init; } = ToolPermission.ReadOnly;
}

public sealed record TaskDefinition
{
    public string DefinitionId { get; init; } = string.Empty;
    public string TaskType { get; init; } = string.Empty;
    public string TaskName { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string Version { get; init; } = "1.0.0";
    public bool Enabled { get; init; } = true;
    public JsonSchema InputSchema { get; init; } = JsonSchema.Any;
    public PromptDefinition Prompt { get; init; } = new();
    public InteractionPolicy InteractionPolicy { get; init; } = new();
    public JsonSchema OutputSchema { get; init; } = JsonSchema.Any;
    public IReadOnlyList<ToolGrant> Tools { get; init; } = [];
    /// <summary>Demo/UI helper; never used by the execution engine for decisions.</summary>
    public string? SampleInputJson { get; init; }
}

/// <summary>A task definition and runtime executor pair is intentionally independent: definitions are data.</summary>
public interface ITaskDefinitionCatalog
{
    void Register(TaskDefinition definition);
    TaskDefinition? Get(string definitionId, string? version = null);
    TaskDefinition? FindLatestForType(string taskType);
    IReadOnlyList<TaskDefinition> List();
}

public interface ITaskExecutorRegistry
{
    void Register(ITaskExecutor executor);
    bool Unregister(string taskType);
    ITaskExecutor? Find(string taskType);
    IReadOnlyList<ITaskExecutor> List();
}

public interface ITaskExecutor
{
    string TaskType { get; }
    Task<TaskResult> ExecuteAsync(ITaskExecutionContext context, CancellationToken cancellationToken);
}

/// <summary>
/// The only surface exposed to专业执行器. Executors orchestrate a single task; persistence, state
/// transitions, permissions and approvals remain owned by the engine.
/// </summary>
public interface ITaskExecutionContext
{
    Guid TaskId { get; }
    TaskRecord Task { get; }
    TaskDefinition Definition { get; }
    JsonElement Input { get; }
    JsonElement? BusinessContext { get; }

    Task<ModelTurnResult> CallModelAsync(
        string? prompt = null,
        string? responseSchema = null,
        CancellationToken cancellationToken = default);

    Task<InteractionAnswer> AskAsync(InteractionRequestDraft draft, CancellationToken cancellationToken = default);

    Task<ToolInvocationResult> InvokeToolAsync(
        string toolId,
        JsonElement arguments,
        string? stepKey = null,
        CancellationToken cancellationToken = default);

    Task SaveCheckpointAsync<T>(string name, T value, CancellationToken cancellationToken = default);
    T? GetCheckpoint<T>(string name);
    Task ReportProgressAsync(string stage, double progress, CancellationToken cancellationToken = default);
    Task<Artifact> SaveArtifactAsync(ArtifactDraft draft, CancellationToken cancellationToken = default);
    Task AppendMessageAsync(MessageRole role, MessageType type, string content, CancellationToken cancellationToken = default);
}
