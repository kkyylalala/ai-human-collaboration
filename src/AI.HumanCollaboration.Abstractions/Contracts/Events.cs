using AI.HumanCollaboration.Abstractions.Common;

namespace AI.HumanCollaboration.Abstractions.Contracts;

public enum TaskEventType
{
    TaskCreated,
    TaskUpdated,
    TaskStatusChanged,
    MessageAdded,
    InteractionCreated,
    InteractionUpdated,
    ToolCallChanged,
    ModelCallChanged,
    ArtifactAdded,
    TaskCompleted,
    TaskFailed,
}

public sealed record TaskEvent
{
    public TaskEventType Type { get; init; }
    public Guid TaskId { get; init; }
    public string? Message { get; init; }
    public DateTime Timestamp { get; init; }
}

public interface ITaskEventBus
{
    /// <summary>Subscribe for in-process notifications. Handlers must not block; UI dispatch is the subscriber's job.</summary>
    IDisposable Subscribe(Action<TaskEvent> handler);
    void Publish(TaskEvent taskEvent);
}
