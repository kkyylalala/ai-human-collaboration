using AI.HumanCollaboration.Abstractions.Common;

namespace AI.HumanCollaboration.Abstractions.Models;

/// <summary>
/// Persistent task aggregate. JSON snapshot strings are intentionally kept as strings so that
/// persistence stores never need to understand business schemas or model-provider payload types.
/// </summary>
public sealed record TaskRecord
{
    public Guid TaskId { get; init; }
    public string TaskType { get; init; } = string.Empty;
    public string TaskName { get; init; } = string.Empty;
    public string TaskDefinitionId { get; init; } = string.Empty;
    public string TaskDefinitionVersion { get; init; } = string.Empty;
    public string DefinitionSnapshotJson { get; init; } = "{}";
    public TaskStatus Status { get; init; } = TaskStatus.Created;
    public DateTime CreatedTime { get; init; }
    public DateTime? StartedTime { get; init; }
    public DateTime? CompletedTime { get; init; }
    public DateTime UpdatedTime { get; init; }
    public string InputSnapshotJson { get; init; } = "{}";
    public string? BusinessContextJson { get; init; }
    public string? ModelProfile { get; init; }
    public TaskSourceType? SourceType { get; init; }
    public string? BusinessModuleId { get; init; }
    public string? BusinessObjectId { get; init; }
    public string? ModelProfileVersion { get; init; }
    public string? ModelProfileSnapshotJson { get; init; }
    public ModelSelectionPolicyMode? ModelSelectionMode { get; init; }
    public string? AllowedModelProfileIdsJson { get; init; }
    /// <summary>Normalized task-level reasoning level frozen at task creation / pre-start switch.</summary>
    public string? ReasoningLevel { get; init; }
    /// <summary>Optional business-module allow-list of normalized reasoning levels (JSON string array). Null means no pre-start reasoning switch for business tasks.</summary>
    public string? AllowedReasoningLevelsJson { get; init; }
    public string? CurrentStage { get; init; }
    public double Progress { get; init; }
    public string CheckpointJson { get; init; } = "{}";
    public Guid? PendingInteractionId { get; init; }
    public TaskResult? Result { get; init; }
    public TaskError? Error { get; init; }
}

public sealed record TaskError
{
    public string Code { get; init; } = "TaskExecutionError";
    public string Message { get; init; } = string.Empty;
    public string? Detail { get; init; }
    public DateTime OccurredTime { get; init; }
    public bool IsRecoverable { get; init; }
}

public sealed record TaskMessage
{
    public Guid MessageId { get; init; }
    public Guid TaskId { get; init; }
    public long Sequence { get; init; }
    public MessageRole Role { get; init; }
    public MessageType Type { get; init; }
    public string Content { get; init; } = string.Empty;
    public DateTime CreatedTime { get; init; }
    public string? InteractionId { get; init; }
    public string? MetadataJson { get; init; }
}

public sealed record TaskResult
{
    public Guid TaskId { get; init; }
    public string TaskType { get; init; } = string.Empty;
    public TaskStatus Status { get; init; } = TaskStatus.Completed;
    public string Summary { get; init; } = string.Empty;
    public string? StructuredResultJson { get; init; }
    public DateTime? StartedTime { get; init; }
    public DateTime? CompletedTime { get; init; }
    public IReadOnlyList<Artifact> Artifacts { get; init; } = [];
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public IReadOnlyList<string> Errors { get; init; } = [];
}

public sealed record Artifact
{
    public Guid ArtifactId { get; init; }
    public Guid TaskId { get; init; }
    public ArtifactType Type { get; init; }
    public string Name { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string? Content { get; init; }
    public string? StorageReference { get; init; }
    public DateTime CreatedTime { get; init; }
    public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>();
}

public sealed record ArtifactDraft
{
    public ArtifactType Type { get; init; }
    public string Name { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string? Content { get; init; }
    public string? FileName { get; init; }
    public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>();
}

public sealed record CreateTaskRequest
{
    public string TaskType { get; init; } = string.Empty;
    public string? TaskName { get; init; }
    public string? TaskDefinitionId { get; init; }
    public string? TaskDefinitionVersion { get; init; }
    public System.Text.Json.JsonElement Input { get; init; }
    public System.Text.Json.JsonElement? BusinessContext { get; init; }
    public string? ModelProfile { get; init; }
    public TaskSourceType? SourceType { get; init; }
    public string? BusinessModuleId { get; init; }
    public string? BusinessObjectId { get; init; }
    public ModelSelectionPolicyMode? ModelSelectionMode { get; init; }
    public string? AllowedModelProfileIdsJson { get; init; }
    public string? ReasoningLevel { get; init; }
    public string? AllowedReasoningLevelsJson { get; init; }
}

public sealed record TaskQuery
{
    public string? SearchText { get; init; }
    public TaskStatus? Status { get; init; }
    public TaskSourceType? SourceType { get; init; }
    public string? BusinessModuleId { get; init; }
    public string? BusinessObjectId { get; init; }
}

public sealed record RecoveryReport
{
    public DateTime CheckedTime { get; init; }
    public IReadOnlyList<TaskRecord> WaitingTasks { get; init; } = [];
    public IReadOnlyList<TaskRecord> InterruptedTasks { get; init; } = [];
    public IReadOnlyList<TaskRecord> PausedTasks { get; init; } = [];
    public IReadOnlyList<TaskRecord> PendingTasks { get; init; } = [];
}

public sealed record TaskCreationResponse
{
    public Guid TaskId { get; init; }
    public TaskRecord Task { get; init; } = new();
}
