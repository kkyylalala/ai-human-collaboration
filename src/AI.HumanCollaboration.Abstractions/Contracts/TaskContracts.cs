using AI.HumanCollaboration.Abstractions.Models;

namespace AI.HumanCollaboration.Abstractions.Contracts;

public interface IAiEngineRuntime
{
    /// <summary>Creates/upgrades the persistence schema. Does not execute or re-run tasks.</summary>
    Task InitializeAsync(CancellationToken cancellationToken = default);
}

public interface ITaskManager
{
    Task<TaskCreationResponse> CreateTaskAsync(CreateTaskRequest request, CancellationToken cancellationToken = default);

    /// <summary>Starts a Created/Pending task and awaits until it reaches a stable state (waiting, paused, terminal).</summary>
    Task<TaskRecord> StartAsync(Guid taskId, CancellationToken cancellationToken = default);
    Task<TaskRecord> PauseAsync(Guid taskId, CancellationToken cancellationToken = default);
    Task<TaskRecord> ResumeAsync(Guid taskId, CancellationToken cancellationToken = default);
    Task<TaskRecord> CancelAsync(Guid taskId, CancellationToken cancellationToken = default);

    Task<TaskRecord?> GetTaskAsync(Guid taskId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<TaskRecord>> QueryTasksAsync(TaskQuery? query = null, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<TaskMessage>> GetMessagesAsync(Guid taskId, CancellationToken cancellationToken = default);
    Task<TaskResult?> GetResultAsync(Guid taskId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Artifact>> GetArtifactsAsync(Guid taskId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ToolCallRecord>> GetToolCallsAsync(Guid taskId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ModelCallRecord>> GetModelCallsAsync(Guid taskId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Explicit startup recovery. Waiting tasks remain waiting; Paused tasks remain resumable; tasks captured
    /// mid-execution are marked Failed with a reason rather than silently re-executed.
    /// </summary>
    Task<RecoveryReport> RecoverAsync(CancellationToken cancellationToken = default);
}

public interface IInteractionService
{
    Task<IReadOnlyList<InteractionRequest>> GetPendingAsync(Guid? taskId = null, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<InteractionRequest>> GetHistoryAsync(Guid taskId, CancellationToken cancellationToken = default);
    Task<InteractionRequest?> GetAsync(Guid interactionId, CancellationToken cancellationToken = default);

    /// <summary>Validates and persists the answer, then resumes the original task and awaits its next stable state.</summary>
    Task<InteractionRequest> SubmitAsync(InteractionSubmission submission, CancellationToken cancellationToken = default);
}

/// <summary>
/// Optional creation guard invoked by the engine before any task is persisted. The default
/// registration allows every request; hosts can replace it to enforce source/definition rules.
/// </summary>
public interface ITaskCreationPolicy
{
    ValueTask AuthorizeAsync(CreateTaskRequest request, CancellationToken cancellationToken = default);
}

/// <summary>
/// Explicit pre-start model switch. Implementations must only allow a task that has not
/// started; runtime/waiting/terminal tasks keep their recorded model.
/// </summary>
public interface ITaskModelSwitchService
{
    Task<TaskRecord> UpdateModelBeforeStartAsync(Guid taskId, string? modelProfile, CancellationToken cancellationToken = default);

    /// <summary>
    /// Explicit pre-start switch of both model and task-level reasoning level. Only Created tasks
    /// may be updated; task creation policy and business allow-lists are enforced by the engine.
    /// </summary>
    async Task<TaskRecord> UpdateExecutionConfigurationBeforeStartAsync(
        Guid taskId,
        string? modelProfile,
        string? reasoningLevel,
        CancellationToken cancellationToken = default) =>
        await UpdateModelBeforeStartAsync(taskId, modelProfile, cancellationToken).ConfigureAwait(false);
}
