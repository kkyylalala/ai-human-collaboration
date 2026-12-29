using System.Text.Json;
using AI.HumanCollaboration.Abstractions.Common;
using AI.HumanCollaboration.Abstractions.Models;

namespace AI.HumanCollaboration.Core.TaskExecution;

/// <summary>Per-run executor context. It is deliberately a thin proxy: the engine owns every state change.</summary>
internal sealed class TaskExecutionContext : ITaskExecutionContext
{
    private readonly TaskEngine _engine;
    private readonly Dictionary<string, JsonElement> _checkpoints;
    private TaskRecord _task;

    public TaskExecutionContext(TaskEngine engine, TaskRecord task, TaskDefinition definition, string? runId)
    {
        _engine = engine;
        _task = task;
        Definition = definition;
        RunId = runId;
        TaskId = task.TaskId;
        Input = JsonDefaults.ParseElement(task.InputSnapshotJson);
        BusinessContext = string.IsNullOrWhiteSpace(task.BusinessContextJson)
            ? null
            : JsonDefaults.ParseElement(task.BusinessContextJson!);
        _checkpoints = JsonDefaults.Deserialize<Dictionary<string, JsonElement>>(task.CheckpointJson)
            ?? new Dictionary<string, JsonElement>();
    }

    internal string? RunId { get; }
    public Guid TaskId { get; }
    public TaskRecord Task => _task;
    public TaskDefinition Definition { get; }
    public JsonElement Input { get; }
    public JsonElement? BusinessContext { get; }

    public Task<ModelTurnResult> CallModelAsync(string? prompt = null, string? responseSchema = null, CancellationToken cancellationToken = default) =>
        _engine.ExecuteModelTurnAsync(this, prompt, responseSchema, cancellationToken);

    public async Task<InteractionAnswer> AskAsync(InteractionRequestDraft draft, CancellationToken cancellationToken = default)
    {
        var request = await _engine.SuspendForInteractionAsync(_task, draft, draft.Key, cancellationToken).ConfigureAwait(false);
        if (request.Status == InteractionStatus.Pending)
        {
            throw new TaskSuspendedException(TaskId, InteractionStatus.Pending);
        }

        if (request.Status is InteractionStatus.Answered or InteractionStatus.Approved or InteractionStatus.Rejected
            && request.Response is not null)
        {
            return new InteractionAnswer { Interaction = request, Response = request.Response };
        }

        throw new InteractionExpiredException($"交互请求 {request.InteractionId} 当前状态为 {request.Status}，不能继续任务。");
    }

    public async Task<ToolInvocationResult> InvokeToolAsync(
        string toolId,
        JsonElement arguments,
        string? stepKey = null,
        CancellationToken cancellationToken = default)
    {
        var result = await _engine.InvokeToolAsync(_task, Definition, toolId, arguments, stepKey, RunId, cancellationToken).ConfigureAwait(false);
        if (result.Status == ToolCallStatus.PendingApproval)
        {
            throw new TaskSuspendedException(TaskId, InteractionStatus.Pending);
        }

        return result;
    }

    public async Task SaveCheckpointAsync<T>(string name, T value, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Checkpoint 名称不能为空。", nameof(name));
        }

        var element = JsonDefaults.SerializeToElement(value);
        _checkpoints[name] = element;
        await _engine.SaveCheckpointAsync(TaskId, RunId, name, element, cancellationToken).ConfigureAwait(false);
    }

    public T? GetCheckpoint<T>(string name)
    {
        if (!_checkpoints.TryGetValue(name, out var element))
        {
            return default;
        }

        return element.Deserialize<T>(JsonDefaults.Options);
    }

    public async Task ReportProgressAsync(string stage, double progress, CancellationToken cancellationToken = default)
    {
        _task = await _engine.ReportProgressAsync(TaskId, RunId, stage, progress, cancellationToken).ConfigureAwait(false);
    }

    public Task<Artifact> SaveArtifactAsync(ArtifactDraft draft, CancellationToken cancellationToken = default) =>
        _engine.SaveArtifactAsync(TaskId, RunId, draft, cancellationToken);

    public Task AppendMessageAsync(MessageRole role, MessageType type, string content, CancellationToken cancellationToken = default) =>
        _engine.AppendMessageCoreAsync(TaskId, role, type, content, null, null, cancellationToken);
}
