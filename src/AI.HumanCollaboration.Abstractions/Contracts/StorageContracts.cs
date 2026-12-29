using AI.HumanCollaboration.Abstractions.Common;
using AI.HumanCollaboration.Abstractions.Models;

namespace AI.HumanCollaboration.Abstractions.Contracts;

/// <summary>Replaceable data store. SQLite is the first implementation; Core never depends on it.</summary>
public interface ITaskStore
{
    Task InitializeAsync(CancellationToken cancellationToken = default);

    Task SaveTaskAsync(TaskRecord task, bool isNew, CancellationToken cancellationToken = default);
    Task<TaskRecord?> GetTaskAsync(Guid taskId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<TaskRecord>> QueryTasksAsync(TaskQuery? query = null, CancellationToken cancellationToken = default);

    Task<long> AppendMessageAsync(TaskMessage message, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<TaskMessage>> GetMessagesAsync(Guid taskId, CancellationToken cancellationToken = default);

    Task SaveInteractionAsync(InteractionRequest interaction, CancellationToken cancellationToken = default);
    Task<InteractionRequest?> GetInteractionAsync(Guid interactionId, CancellationToken cancellationToken = default);
    Task<InteractionRequest?> FindInteractionByKeyAsync(Guid taskId, string key, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<InteractionRequest>> QueryInteractionsAsync(Guid? taskId = null, InteractionStatus? status = null, CancellationToken cancellationToken = default);

    Task SaveToolCallAsync(ToolCallRecord call, CancellationToken cancellationToken = default);
    Task<ToolCallRecord?> GetToolCallAsync(Guid toolCallId, CancellationToken cancellationToken = default);
    Task<ToolCallRecord?> FindToolCallAsync(Guid taskId, string stepKey, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ToolCallRecord>> GetToolCallsAsync(Guid taskId, CancellationToken cancellationToken = default);

    Task SaveModelCallAsync(ModelCallRecord call, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ModelCallRecord>> GetModelCallsAsync(Guid taskId, CancellationToken cancellationToken = default);

    Task SaveArtifactAsync(Artifact artifact, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Artifact>> GetArtifactsAsync(Guid taskId, CancellationToken cancellationToken = default);

    Task SaveDefinitionAsync(TaskDefinition definition, CancellationToken cancellationToken = default);
    Task<TaskDefinition?> GetDefinitionAsync(string definitionId, string? version = null, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<TaskDefinition>> GetDefinitionsAsync(CancellationToken cancellationToken = default);
}

public interface IArtifactStorage
{
    Task<string> SaveTextAsync(Guid taskId, Guid artifactId, string fileName, string content, CancellationToken cancellationToken = default);
    Task<string?> ReadTextAsync(string storageReference, CancellationToken cancellationToken = default);
    string? ResolvePath(string storageReference);
}

/// <summary>Optional artifact helper used by tools/executors to report a local file location.</summary>
public sealed record StoredArtifactFile(string StorageReference, string FileName, long Size);
