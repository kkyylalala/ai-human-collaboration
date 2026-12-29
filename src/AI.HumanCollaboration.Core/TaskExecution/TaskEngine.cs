using System.Collections.Concurrent;
using System.Text.Json;
using AI.HumanCollaboration.Abstractions.Common;
using AI.HumanCollaboration.Abstractions.Contracts;
using AI.HumanCollaboration.Abstractions.Models;
using AI.HumanCollaboration.Core.Common;
using AI.HumanCollaboration.Core.ContextManagement;
using AI.HumanCollaboration.Core.InteractionManagement;
using AI.HumanCollaboration.Core.TaskManagement;
using AI.HumanCollaboration.Core.ToolManagement;
using Microsoft.Extensions.Logging;

namespace AI.HumanCollaboration.Core.TaskExecution;

/// <summary>
/// Orchestrates task lifecycle, model turns, human interactions, tool gating and artifacts.
/// State transitions and side-effect permissions live here, never in prompts or UI.
/// </summary>
public sealed class TaskEngine : ITaskManager, IInteractionService, IAiEngineRuntime, ITaskSuspensionCoordinator, ITaskModelSwitchService
{
    private readonly ITaskStore _store;
    private readonly ITaskDefinitionCatalog _definitions;
    private readonly ITaskExecutorRegistry _executors;
    private readonly IToolRegistry _tools;
    private readonly IModelProviderResolver _modelProviders;
    private readonly IArtifactStorage _artifactStorage;
    private readonly ITaskEventBus _events;
    private readonly ITaskCreationPolicy? _creationPolicy;
    private readonly ILogger<TaskEngine>? _logger;
    private readonly TaskContextManager _contextManager;
    private readonly ToolInvoker _toolInvoker;
    private readonly SemaphoreSlim _controlGate = new(1, 1);
    private readonly ConcurrentDictionary<Guid, RunHandle> _runs = new();
    private readonly string _processId = Guid.NewGuid().ToString("N");

    public TaskEngine(
        ITaskStore store,
        ITaskDefinitionCatalog definitions,
        ITaskExecutorRegistry executors,
        IToolRegistry tools,
        IModelProviderResolver modelProviders,
        IArtifactStorage artifactStorage,
        ITaskEventBus events,
        ILogger<TaskEngine>? logger = null,
        ITaskCreationPolicy? creationPolicy = null)
    {
        _store = store;
        _definitions = definitions;
        _executors = executors;
        _tools = tools;
        _modelProviders = modelProviders;
        _artifactStorage = artifactStorage;
        _events = events;
        _logger = logger;
        _creationPolicy = creationPolicy;
        _contextManager = new TaskContextManager(store);
        _toolInvoker = new ToolInvoker(store, tools, this, events, logger as ILogger<ToolInvoker>);
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _store.InitializeAsync(cancellationToken).ConfigureAwait(false);
        foreach (var definition in _definitions.List())
        {
            await _store.SaveDefinitionAsync(definition, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<TaskCreationResponse> CreateTaskAsync(CreateTaskRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.TaskType))
        {
            throw new TaskDefinitionException("TaskType 不能为空。");
        }

        if (request.Input.ValueKind == JsonValueKind.Undefined)
        {
            throw new TaskDefinitionException("任务输入 Input 不能为空，必须是 JSON 值。");
        }

        if (_creationPolicy is not null)
        {
            await _creationPolicy.AuthorizeAsync(request, cancellationToken).ConfigureAwait(false);
        }

        TaskDefinition? definition;
        if (!string.IsNullOrWhiteSpace(request.TaskDefinitionId))
        {
            definition = _definitions.Get(request.TaskDefinitionId!, request.TaskDefinitionVersion);
        }
        else if (!string.IsNullOrWhiteSpace(request.TaskDefinitionVersion))
        {
            definition = _definitions.List().FirstOrDefault(item =>
                item.TaskType.Equals(request.TaskType, StringComparison.OrdinalIgnoreCase)
                && item.Enabled
                && item.Version == request.TaskDefinitionVersion);
        }
        else
        {
            definition = _definitions.FindLatestForType(request.TaskType);
        }

        if (definition is null)
        {
            throw new TaskDefinitionException($"找不到可用的任务定义：Type={request.TaskType}, Id={request.TaskDefinitionId ?? "(latest)"}, Version={request.TaskDefinitionVersion ?? "(latest)"}。");
        }

        if (!definition.Enabled)
        {
            throw new TaskDefinitionException($"任务定义 {definition.DefinitionId}@{definition.Version} 已禁用。");
        }

        if (!definition.TaskType.Equals(request.TaskType, StringComparison.OrdinalIgnoreCase))
        {
            throw new TaskDefinitionException($"任务定义类型 {definition.TaskType} 与请求的 TaskType {request.TaskType} 不一致。");
        }

        var inputValidation = SimpleJsonSchemaValidator.Validate(request.Input, definition.InputSchema.Schema);
        if (!inputValidation.IsValid)
        {
            throw new TaskDefinitionException($"任务输入校验失败：{string.Join("；", inputValidation.Errors)}");
        }

        var profile = string.IsNullOrWhiteSpace(request.ModelProfile) ? null : request.ModelProfile;
        ModelProviderSelection? profileSelection = null;
        var requestedReasoning = ParseRequestedReasoningLevel(request.ReasoningLevel);
        var allowedReasoning = ParseAllowedReasoningLevels(request.AllowedReasoningLevelsJson);
        if (profile is not null && !_modelProviders.ProfileNames.Any(name => string.Equals(name, profile, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ModelConfigurationException($"模型配置档案不存在：{profile}。");
        }

        if (profile is not null)
        {
            if (_modelProviders is IModelProviderReasoningResolver reasoningResolver)
            {
                profileSelection = reasoningResolver.Resolve(profile, requestedReasoning);
            }
            else
            {
                if (requestedReasoning is { } unsupportedLevel && unsupportedLevel != ReasoningLevel.Off)
                {
                    throw new ModelConfigurationException("当前模型解析器不支持任务级推理等级，不能为任务指定非 Off 推理等级。");
                }

                profileSelection = _modelProviders.Resolve(profile);
            }

            profile = profileSelection.ProfileName;
        }

        var selectedReasoning = profileSelection?.ReasoningLevel ?? requestedReasoning;
        if (allowedReasoning is not null)
        {
            if (selectedReasoning is null)
            {
                throw new TaskCreationDeniedException("任务声明了推理等级允许范围，但未指定当前任务初始推理等级。");
            }

            if (!allowedReasoning.Contains(selectedReasoning.Value))
            {
                throw new TaskCreationDeniedException($"任务初始推理等级 {selectedReasoning} 不在业务模块允许的范围内。");
            }
        }

        var now = DateTime.UtcNow;
        var task = new TaskRecord
        {
            TaskId = Guid.NewGuid(),
            TaskType = definition.TaskType,
            TaskName = string.IsNullOrWhiteSpace(request.TaskName) ? definition.TaskName : request.TaskName!.Trim(),
            TaskDefinitionId = definition.DefinitionId,
            TaskDefinitionVersion = definition.Version,
            DefinitionSnapshotJson = JsonDefaults.Serialize(definition),
            Status = TaskStatus.Created,
            CreatedTime = now,
            UpdatedTime = now,
            InputSnapshotJson = Canonical(request.Input),
            BusinessContextJson = request.BusinessContext is { } context ? Canonical(context) : null,
            ModelProfile = profile,
            SourceType = request.SourceType,
            BusinessModuleId = string.IsNullOrWhiteSpace(request.BusinessModuleId) ? null : request.BusinessModuleId!.Trim(),
            BusinessObjectId = string.IsNullOrWhiteSpace(request.BusinessObjectId) ? null : request.BusinessObjectId!.Trim(),
            ModelProfileVersion = profileSelection?.ProfileVersion,
            ModelProfileSnapshotJson = profileSelection?.ProfileSnapshotJson,
            ModelSelectionMode = request.ModelSelectionMode,
            AllowedModelProfileIdsJson = string.IsNullOrWhiteSpace(request.AllowedModelProfileIdsJson) ? null : request.AllowedModelProfileIdsJson,
            ReasoningLevel = selectedReasoning?.ToString(),
            AllowedReasoningLevelsJson = string.IsNullOrWhiteSpace(request.AllowedReasoningLevelsJson) ? null : request.AllowedReasoningLevelsJson,
            CheckpointJson = "{}",
        };

        await _store.SaveTaskAsync(task, isNew: true, cancellationToken).ConfigureAwait(false);
        Publish(TaskEventType.TaskCreated, task.TaskId, $"任务已创建：{task.TaskName}");
        await AppendMessageCoreAsync(task.TaskId, MessageRole.Assistant, MessageType.Status, $"任务已创建，使用定义 {definition.DefinitionId}@{definition.Version}。", null, null, cancellationToken).ConfigureAwait(false);
        _logger?.LogInformation("Task created {TaskId} type={TaskType} definition={DefinitionId}@{Version}", task.TaskId, task.TaskType, definition.DefinitionId, definition.Version);
        return new TaskCreationResponse { TaskId = task.TaskId, Task = task };
    }

    public async Task<TaskRecord> UpdateModelBeforeStartAsync(Guid taskId, string? modelProfile, CancellationToken cancellationToken = default)
    {
        return await UpdateExecutionConfigurationCoreAsync(
            taskId,
            modelProfile,
            reasoningLevel: null,
            preserveReasoningWhenNull: true,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<TaskRecord> UpdateExecutionConfigurationBeforeStartAsync(
        Guid taskId,
        string? modelProfile,
        string? reasoningLevel,
        CancellationToken cancellationToken = default)
    {
        return await UpdateExecutionConfigurationCoreAsync(
            taskId,
            modelProfile,
            reasoningLevel,
            preserveReasoningWhenNull: false,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<TaskRecord> UpdateExecutionConfigurationCoreAsync(
        Guid taskId,
        string? modelProfile,
        string? reasoningLevel,
        bool preserveReasoningWhenNull,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(modelProfile))
        {
            throw new ModelConfigurationException("请选择要使用的模型。");
        }

        await _controlGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var task = await RequireTaskAsync(taskId, cancellationToken).ConfigureAwait(false);
            if (task.Status != TaskStatus.Created)
            {
                throw new TaskStateException("仅尚未启动的任务可以在开始前切换模型；运行中、等待中或已完成的任务使用其历史模型记录。");
            }

            var requested = modelProfile.Trim();
            var taskReasoning = ParseTaskReasoningLevel(task.ReasoningLevel);
            var allowedReasoning = ParseAllowedReasoningLevels(task.AllowedReasoningLevelsJson);
            var requestedReasoning = ParseRequestedReasoningLevel(reasoningLevel);

            if (task.SourceType == TaskSourceType.BusinessModule
                && allowedReasoning is null
                && taskReasoning is { } fixedReasoning
                && requestedReasoning is { } explicitReasoning
                && explicitReasoning != fixedReasoning)
            {
                throw new TaskCreationDeniedException("该业务任务未授权切换推理等级，任务推理等级固定为创建时的设置。");
            }

            var useReasoningResolver = _modelProviders is IModelProviderReasoningResolver
                && (!preserveReasoningWhenNull
                    || task.ReasoningLevel is not null
                    || allowedReasoning is not null);
            var desiredReasoning = preserveReasoningWhenNull
                ? taskReasoning ?? requestedReasoning
                : requestedReasoning;
            ModelProviderSelection selection;
            if (useReasoningResolver && _modelProviders is IModelProviderReasoningResolver reasoningResolver)
            {
                selection = reasoningResolver.Resolve(requested, desiredReasoning);
            }
            else
            {
                if (requestedReasoning is { } level && level != ReasoningLevel.Off)
                {
                    throw new ModelConfigurationException("当前模型解析器不支持任务级推理等级，不能切换为非 Off 推理等级。");
                }

                selection = _modelProviders.Resolve(requested);
            }

            if (task.ModelSelectionMode is ModelSelectionPolicyMode.Fixed or ModelSelectionPolicyMode.UseGlobalDefault
                && (!string.Equals(selection.ProfileName, task.ModelProfile, StringComparison.OrdinalIgnoreCase)
                    || preserveReasoningWhenNull))
            {
                throw new TaskCreationDeniedException("该任务按业务模块策略固定使用创建时的模型，不能切换。");
            }

            var selectedReasoning = useReasoningResolver
                ? selection.ReasoningLevel ?? desiredReasoning
                : taskReasoning;
            if (task.ModelSelectionMode == ModelSelectionPolicyMode.Selectable)
            {
                var allowed = JsonDefaults.Deserialize<List<string>>(task.AllowedModelProfileIdsJson) ?? [];
                if (!allowed.Any(id => string.Equals(id, selection.ProfileName, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new TaskCreationDeniedException("所选模型档案不在该业务任务允许的模型列表内。");
                }
            }

            if (allowedReasoning is not null)
            {
                if (selectedReasoning is null || !allowedReasoning.Contains(selectedReasoning.Value))
                {
                    throw new TaskCreationDeniedException($"所选推理等级 {selectedReasoning?.ToString() ?? "(未指定)"} 不在该任务允许的推理等级范围内。");
                }
            }
            else if (task.SourceType == TaskSourceType.BusinessModule
                     && taskReasoning is { } fixedTaskReasoning
                     && selectedReasoning is { } newReasoning
                     && newReasoning != fixedTaskReasoning)
            {
                throw new TaskCreationDeniedException("该业务任务未授权切换推理等级，任务推理等级固定为创建时的设置。");
            }

            var updated = task with
            {
                ModelProfile = selection.ProfileName,
                ModelProfileVersion = selection.ProfileVersion,
                ModelProfileSnapshotJson = selection.ProfileSnapshotJson,
                ReasoningLevel = useReasoningResolver
                    ? selectedReasoning?.ToString() ?? task.ReasoningLevel
                    : task.ReasoningLevel,
                UpdatedTime = DateTime.UtcNow,
            };
            await _store.SaveTaskAsync(updated, isNew: false, cancellationToken).ConfigureAwait(false);
            var display = string.IsNullOrWhiteSpace(selection.ProfileDisplayName) ? selection.ProfileName : selection.ProfileDisplayName;
            var reasoningDisplay = selectedReasoning is { } shown
                ? $"；推理等级：{shown}"
                : string.Empty;
            await AppendMessageCoreAsync(
                task.TaskId,
                MessageRole.Assistant,
                MessageType.Status,
                $"任务模型已更新为 {display}{reasoningDisplay}（开始执行前）。",
                null,
                null,
                cancellationToken).ConfigureAwait(false);
            Publish(TaskEventType.TaskUpdated, task.TaskId, "任务模型档案已更新。");
            _logger?.LogInformation(
                "Task {TaskId} execution configuration updated before start: model={Profile}, reasoning={Reasoning}",
                task.TaskId,
                selection.ProfileName,
                updated.ReasoningLevel ?? "(legacy)");
            return updated;
        }
        finally
        {
            _controlGate.Release();
        }
    }

    public async Task<TaskRecord> StartAsync(Guid taskId, CancellationToken cancellationToken = default)
    {
        RunHandle handle;
        await _controlGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var task = await RequireTaskAsync(taskId, cancellationToken).ConfigureAwait(false);
            if (task.Status == TaskStatus.Created)
            {
                TaskStateMachine.EnsureTransition(task.Status, TaskStatus.Pending);
                task = task with { Status = TaskStatus.Pending, UpdatedTime = DateTime.UtcNow };
                await _store.SaveTaskAsync(task, isNew: false, cancellationToken).ConfigureAwait(false);
                Publish(TaskEventType.TaskStatusChanged, taskId, "任务已进入等待执行队列。");
            }

            if (task.Status != TaskStatus.Pending)
            {
                throw new TaskStateException($"只有 Created 或 Pending 状态的任务可以启动，当前状态为 {task.Status}。");
            }

            handle = await PrepareRunUnderGateAsync(task, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _controlGate.Release();
        }

        await RunPreparedAsync(handle).ConfigureAwait(false);
        return await RequireTaskAsync(taskId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<TaskRecord> PauseAsync(Guid taskId, CancellationToken cancellationToken = default)
    {
        RunHandle? handle = null;
        await _controlGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var task = await RequireTaskAsync(taskId, cancellationToken).ConfigureAwait(false);
            TaskStateMachine.EnsureTransition(task.Status, TaskStatus.Paused);
            task = task with { Status = TaskStatus.Paused, UpdatedTime = DateTime.UtcNow };
            await _store.SaveTaskAsync(task, isNew: false, cancellationToken).ConfigureAwait(false);
            _runs.TryGetValue(taskId, out handle);
            if (handle is not null)
            {
                handle.Cancellation.Cancel();
            }

            await AppendMessageCoreAsync(taskId, MessageRole.Assistant, MessageType.Status, "任务已暂停；当前等待中的模型调用/工具会被取消。", null, null, cancellationToken).ConfigureAwait(false);
            Publish(TaskEventType.TaskStatusChanged, taskId, "任务已暂停。");
        }
        finally
        {
            _controlGate.Release();
        }

        if (handle is not null)
        {
            await AwaitRunToStopAsync(handle, cancellationToken).ConfigureAwait(false);
        }

        return await RequireTaskAsync(taskId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<TaskRecord> ResumeAsync(Guid taskId, CancellationToken cancellationToken = default)
    {
        RunHandle handle;
        await _controlGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var task = await RequireTaskAsync(taskId, cancellationToken).ConfigureAwait(false);
            if (task.Status != TaskStatus.Paused)
            {
                throw new TaskStateException($"只有 Paused 状态的任务可以直接 Resume，当前状态为 {task.Status}。Waiting 任务必须通过交互回答恢复。");
            }

            handle = await PrepareRunUnderGateAsync(task, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _controlGate.Release();
        }

        await RunPreparedAsync(handle).ConfigureAwait(false);
        return await RequireTaskAsync(taskId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<TaskRecord> CancelAsync(Guid taskId, CancellationToken cancellationToken = default)
    {
        RunHandle? handle = null;
        await _controlGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var task = await RequireTaskAsync(taskId, cancellationToken).ConfigureAwait(false);
            if (TaskStateMachine.IsTerminal(task.Status))
            {
                throw new TaskStateException($"已完成/失败/取消的任务不能再取消，当前状态为 {task.Status}。");
            }

            TaskStateMachine.EnsureTransition(task.Status, TaskStatus.Cancelled);
            var now = DateTime.UtcNow;
            var cancelResult = new TaskResult
            {
                TaskId = taskId,
                TaskType = task.TaskType,
                Status = TaskStatus.Cancelled,
                Summary = "任务已取消。",
                StartedTime = task.StartedTime,
                CompletedTime = now,
                Artifacts = await _store.GetArtifactsAsync(taskId, cancellationToken).ConfigureAwait(false),
            };
            task = task with { Status = TaskStatus.Cancelled, CompletedTime = now, UpdatedTime = now, PendingInteractionId = null, Result = cancelResult };
            await _store.SaveTaskAsync(task, isNew: false, cancellationToken).ConfigureAwait(false);

            foreach (var interaction in await _store.QueryInteractionsAsync(taskId, InteractionStatus.Pending, cancellationToken).ConfigureAwait(false))
            {
                var cancelled = interaction with { Status = InteractionStatus.Cancelled, AnsweredTime = now };
                await _store.SaveInteractionAsync(cancelled, cancellationToken).ConfigureAwait(false);
                Publish(TaskEventType.InteractionUpdated, taskId, $"交互已随任务取消：{interaction.Title}");
            }

            foreach (var call in await _store.GetToolCallsAsync(taskId, cancellationToken).ConfigureAwait(false))
            {
                if (call.Status == ToolCallStatus.PendingApproval)
                {
                    await _store.SaveToolCallAsync(call with { Status = ToolCallStatus.Cancelled, CompletedTime = now, Error = "任务已取消。" }, cancellationToken).ConfigureAwait(false);
                    Publish(TaskEventType.ToolCallChanged, taskId, $"待审批工具随任务取消：{call.ToolName}");
                }
            }

            await AppendMessageCoreAsync(taskId, MessageRole.Assistant, MessageType.Status, "任务已取消，不再执行后续模型或工具操作。", null, null, cancellationToken).ConfigureAwait(false);
            _runs.TryGetValue(taskId, out handle);
            handle?.Cancellation.Cancel();
            Publish(TaskEventType.TaskStatusChanged, taskId, "任务已取消。");
            _logger?.LogInformation("Task cancelled {TaskId}", taskId);
        }
        finally
        {
            _controlGate.Release();
        }

        if (handle is not null)
        {
            await AwaitRunToStopAsync(handle, cancellationToken).ConfigureAwait(false);
        }

        return await RequireTaskAsync(taskId, CancellationToken.None).ConfigureAwait(false);
    }

    public async Task<TaskRecord?> GetTaskAsync(Guid taskId, CancellationToken cancellationToken = default) =>
        await _store.GetTaskAsync(taskId, cancellationToken).ConfigureAwait(false);

    public Task<IReadOnlyList<TaskRecord>> QueryTasksAsync(TaskQuery? query = null, CancellationToken cancellationToken = default) =>
        _store.QueryTasksAsync(query, cancellationToken);

    public async Task<IReadOnlyList<TaskMessage>> GetMessagesAsync(Guid taskId, CancellationToken cancellationToken = default) =>
        await _store.GetMessagesAsync(taskId, cancellationToken).ConfigureAwait(false);

    public async Task<TaskResult?> GetResultAsync(Guid taskId, CancellationToken cancellationToken = default) =>
        (await _store.GetTaskAsync(taskId, cancellationToken).ConfigureAwait(false))?.Result;

    public Task<IReadOnlyList<Artifact>> GetArtifactsAsync(Guid taskId, CancellationToken cancellationToken = default) =>
        _store.GetArtifactsAsync(taskId, cancellationToken);

    public Task<IReadOnlyList<ToolCallRecord>> GetToolCallsAsync(Guid taskId, CancellationToken cancellationToken = default) =>
        _store.GetToolCallsAsync(taskId, cancellationToken);

    public Task<IReadOnlyList<ModelCallRecord>> GetModelCallsAsync(Guid taskId, CancellationToken cancellationToken = default) =>
        _store.GetModelCallsAsync(taskId, cancellationToken);

    public async Task<IReadOnlyList<InteractionRequest>> GetPendingAsync(Guid? taskId = null, CancellationToken cancellationToken = default) =>
        await _store.QueryInteractionsAsync(taskId, InteractionStatus.Pending, cancellationToken).ConfigureAwait(false);

    public Task<IReadOnlyList<InteractionRequest>> GetHistoryAsync(Guid taskId, CancellationToken cancellationToken = default) =>
        _store.QueryInteractionsAsync(taskId, null, cancellationToken);

    public Task<InteractionRequest?> GetAsync(Guid interactionId, CancellationToken cancellationToken = default) =>
        _store.GetInteractionAsync(interactionId, cancellationToken);

    public async Task<RecoveryReport> RecoverAsync(CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        var waiting = new List<TaskRecord>();
        var interrupted = new List<TaskRecord>();
        var paused = new List<TaskRecord>();
        var pending = new List<TaskRecord>();
        foreach (var task in await _store.QueryTasksAsync(null, cancellationToken).ConfigureAwait(false))
        {
            if (_runs.ContainsKey(task.TaskId))
            {
                continue;
            }

            switch (task.Status)
            {
                case TaskStatus.WaitingForUser:
                case TaskStatus.WaitingForApproval:
                    waiting.Add(task);
                    break;
                case TaskStatus.Paused:
                    paused.Add(task);
                    break;
                case TaskStatus.Pending:
                    pending.Add(task);
                    break;
                case TaskStatus.Running:
                    var error = new TaskError
                    {
                        Code = "ExecutionInterrupted",
                        Message = "应用启动恢复时任务仍标记为执行中；无法确认进行中的模型/工具调用是否已经产生副作用，因此未自动重新执行整个任务。请查看历史记录后人工决定后续操作。",
                        OccurredTime = now,
                        IsRecoverable = false,
                    };
                    var failed = task with { Status = TaskStatus.Failed, Error = error, CompletedTime = now, UpdatedTime = now };
                    var interruptedArtifacts = await _store.GetArtifactsAsync(task.TaskId, cancellationToken).ConfigureAwait(false);
                    failed = failed with
                    {
                        Result = new TaskResult
                        {
                            TaskId = task.TaskId,
                            TaskType = task.TaskType,
                            Status = TaskStatus.Failed,
                            Summary = "任务在启动恢复时被标记为执行中断。",
                            StartedTime = task.StartedTime,
                            CompletedTime = now,
                            Artifacts = interruptedArtifacts,
                            Errors = [error.Message],
                        },
                    };
                    await _store.SaveTaskAsync(failed, isNew: false, cancellationToken).ConfigureAwait(false);
                    await AppendMessageCoreAsync(task.TaskId, MessageRole.Assistant, MessageType.Error, $"恢复检查：{error.Message}", null, null, cancellationToken).ConfigureAwait(false);
                    await AppendMessageCoreAsync(task.TaskId, MessageRole.Assistant, MessageType.Status, "任务已标记为失败（ExecutionInterrupted）。", null, null, cancellationToken).ConfigureAwait(false);
                    Publish(TaskEventType.TaskFailed, task.TaskId, error.Message);
                    Publish(TaskEventType.TaskStatusChanged, task.TaskId, "恢复检查：执行中断任务标记为 Failed。");
                    interrupted.Add(failed);
                    break;
            }
        }

        return new RecoveryReport
        {
            CheckedTime = now,
            WaitingTasks = waiting,
            InterruptedTasks = interrupted,
            PausedTasks = paused,
            PendingTasks = pending,
        };
    }

    public async Task<InteractionRequest> SubmitAsync(InteractionSubmission submission, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(submission);
        InteractionRequest updatedInteraction;
        RunHandle? handle = null;
        await _controlGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var interaction = await _store.GetInteractionAsync(submission.InteractionId, cancellationToken).ConfigureAwait(false)
                ?? throw new InteractionValidationException($"交互请求不存在：{submission.InteractionId}");
            if (interaction.Status != InteractionStatus.Pending)
            {
                throw new InteractionValidationException($"交互请求当前状态为 {interaction.Status}，不能重复提交。");
            }

            var now = DateTime.UtcNow;
            if (interaction.ExpiresAt is { } expiresAt && now > expiresAt)
            {
                var expired = interaction with { Status = InteractionStatus.Expired, AnsweredTime = now };
                await _store.SaveInteractionAsync(expired, cancellationToken).ConfigureAwait(false);
                var expiredTask = await RequireTaskAsync(interaction.TaskId, cancellationToken).ConfigureAwait(false);
                if (expiredTask.Status is TaskStatus.WaitingForUser or TaskStatus.WaitingForApproval)
                {
                    var error = new TaskError { Code = "InteractionExpired", Message = $"交互请求“{interaction.Title}”已过期，任务未继续执行。", OccurredTime = now };
                    var failedTask = expiredTask with { Status = TaskStatus.Failed, Error = error, CompletedTime = now, UpdatedTime = now, PendingInteractionId = null };
                    await _store.SaveTaskAsync(failedTask, isNew: false, cancellationToken).ConfigureAwait(false);
                    await AppendMessageCoreAsync(interaction.TaskId, MessageRole.Assistant, MessageType.Error, $"交互请求“{interaction.Title}”已过期，任务标记为 Failed。", null, null, cancellationToken).ConfigureAwait(false);
                    Publish(TaskEventType.TaskFailed, interaction.TaskId, error.Message);
                }

                Publish(TaskEventType.InteractionUpdated, interaction.TaskId, "交互请求已过期。");
                throw new InteractionExpiredException($"交互请求“{interaction.Title}”已过期，无法提交。");
            }

            InteractionValidator.ValidateResponse(interaction, submission.Response);
            var finalStatus = InteractionValidator.GetFinalStatus(interaction.Type, submission.Response);
            var response = submission.Response with { SubmittedTime = now };
            updatedInteraction = interaction with { Status = finalStatus, Response = response, AnsweredTime = now };
            await _store.SaveInteractionAsync(updatedInteraction, cancellationToken).ConfigureAwait(false);

            var task = await RequireTaskAsync(interaction.TaskId, cancellationToken).ConfigureAwait(false);
            var expectedWaiting = interaction.Type == InteractionType.Approval ? TaskStatus.WaitingForApproval : TaskStatus.WaitingForUser;
            if (task.Status != expectedWaiting)
            {
                throw new TaskStateException($"任务当前状态为 {task.Status}，与待处理交互要求的 {expectedWaiting} 不一致。");
            }

            TaskStateMachine.EnsureTransition(task.Status, TaskStatus.Running);
            var answer = new InteractionAnswer { Interaction = interaction, Response = response };
            await AppendMessageCoreAsync(interaction.TaskId, MessageRole.User, MessageType.InteractionResponse, $"[{interaction.Title}] {answer.AsDisplayText()}", interaction.InteractionId.ToString("D"), null, cancellationToken).ConfigureAwait(false);
            Publish(TaskEventType.InteractionUpdated, interaction.TaskId, $"交互已提交：{interaction.Title}");
            handle = await PrepareRunUnderGateAsync(task, cancellationToken, answer: answer).ConfigureAwait(false);
        }
        finally
        {
            _controlGate.Release();
        }

        if (handle is not null)
        {
            await RunPreparedAsync(handle).ConfigureAwait(false);
        }

        return updatedInteraction;
    }

    public async Task<InteractionRequest> SuspendForInteractionAsync(
        TaskRecord task,
        InteractionRequestDraft draft,
        string? explicitKey,
        CancellationToken cancellationToken)
    {
        await _controlGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var key = !string.IsNullOrWhiteSpace(explicitKey) ? explicitKey! : (!string.IsNullOrWhiteSpace(draft.Key) ? draft.Key! : $"auto:{Guid.NewGuid():N}");
            var existing = await _store.FindInteractionByKeyAsync(task.TaskId, key, cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                return existing;
            }

            InteractionValidator.ValidateDraft(draft);
            var current = await RequireTaskAsync(task.TaskId, cancellationToken).ConfigureAwait(false);
            if (current.Status != TaskStatus.Running)
            {
                throw new TaskStateException($"只有 Running 任务可以发起交互，当前状态为 {current.Status}。");
            }

            var now = DateTime.UtcNow;
            var definition = JsonDefaults.Deserialize<TaskDefinition>(current.DefinitionSnapshotJson)
                ?? throw new TaskDefinitionException("任务定义快照无法解析。");
            var timeoutMinutes = draft.TimeoutMinutes ?? definition.InteractionPolicy.InteractionTimeoutMinutes;
            var interaction = new InteractionRequest
            {
                InteractionId = Guid.NewGuid(),
                TaskId = current.TaskId,
                Key = key,
                Title = draft.Title,
                Description = draft.Description,
                Type = draft.Type,
                Options = draft.Options,
                Fields = draft.Fields,
                Constraints = draft.Constraints,
                Required = draft.Required,
                CreatedTime = now,
                ExpiresAt = timeoutMinutes is int minutes ? now.AddMinutes(minutes) : null,
                Status = InteractionStatus.Pending,
            };
            await _store.SaveInteractionAsync(interaction, cancellationToken).ConfigureAwait(false);
            await _contextManager.AppendInteractionRequestAsync(current, interaction, cancellationToken).ConfigureAwait(false);

            var waitingStatus = draft.Type == InteractionType.Approval ? TaskStatus.WaitingForApproval : TaskStatus.WaitingForUser;
            TaskStateMachine.EnsureTransition(current.Status, waitingStatus);
            var waiting = current with { Status = waitingStatus, UpdatedTime = now, PendingInteractionId = interaction.InteractionId };
            await _store.SaveTaskAsync(waiting, isNew: false, cancellationToken).ConfigureAwait(false);
            await AppendMessageCoreAsync(current.TaskId, MessageRole.Assistant, MessageType.Status, $"任务进入 {waitingStatus}，等待“{interaction.Title}”的用户响应。", null, null, cancellationToken).ConfigureAwait(false);
            Publish(TaskEventType.InteractionCreated, current.TaskId, $"等待交互：{interaction.Title}");
            Publish(TaskEventType.TaskStatusChanged, current.TaskId, $"任务状态：{current.Status} -> {waitingStatus}");
            _logger?.LogInformation("Task {TaskId} waiting for interaction {InteractionId} type={Type}", current.TaskId, interaction.InteractionId, interaction.Type);
            return interaction;
        }
        finally
        {
            _controlGate.Release();
        }
    }

    public async Task<ToolInvocationResult> InvokeToolAsync(
        TaskRecord task,
        TaskDefinition definition,
        string toolId,
        JsonElement arguments,
        string? stepKey,
        string? runId,
        CancellationToken cancellationToken)
    {
        var current = await RequireTaskAsync(task.TaskId, cancellationToken).ConfigureAwait(false);
        if (current.Status != TaskStatus.Running)
        {
            throw new TaskStateException($"只有 Running 任务可以调用工具，当前状态为 {current.Status}。");
        }

        return await _toolInvoker.InvokeAsync(current, definition, toolId, arguments, stepKey, runId, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<ModelTurnResult> ExecuteModelTurnAsync(
        TaskExecutionContext context,
        string? prompt,
        string? responseSchema,
        CancellationToken cancellationToken)
    {
        var task = await RequireTaskAsync(context.TaskId, cancellationToken).ConfigureAwait(false);
        if (task.Status != TaskStatus.Running)
        {
            throw new TaskStateException($"只有 Running 任务可以调用模型，当前状态为 {task.Status}。");
        }

        ModelProviderSelection selection;
        if (!string.IsNullOrWhiteSpace(task.ModelProfileSnapshotJson) && _modelProviders is IModelProviderSnapshotResolver snapshotResolver)
        {
            selection = snapshotResolver.ResolveSnapshot(task.ModelProfile ?? string.Empty, task.ModelProfileVersion, task.ModelProfileSnapshotJson);
        }
        else if (_modelProviders is IModelProviderReasoningResolver reasoningResolver && task.ReasoningLevel is not null)
        {
            selection = reasoningResolver.Resolve(task.ModelProfile, ParseTaskReasoningLevel(task.ReasoningLevel));
        }
        else
        {
            selection = _modelProviders.Resolve(task.ModelProfile);
        }

        var messages = await _contextManager.BuildModelMessagesAsync(task, context.Definition, prompt, cancellationToken).ConfigureAwait(false);
        var schema = responseSchema
            ?? (context.Definition.OutputSchema.Schema.Trim() is "{}" or "" ? null : context.Definition.OutputSchema.Schema);
        var request = new ModelRequest
        {
            ModelName = selection.ModelName,
            // TaskId is the task's persisted session id. Reusing it guarantees every model turn,
            // interaction resume, pause/resume and process restart keeps the same id.
            SessionId = ModelSessionIds.ForTask(task.TaskId),
            Messages = messages,
            Temperature = selection.Temperature ?? selection.ModelParameters?.Temperature,
            TopP = selection.ModelParameters?.TopP,
            MaxTokens = selection.MaxTokens ?? selection.ModelParameters?.MaxTokens,
            OutputFormat = schema is null ? ModelOutputFormat.Text : ModelOutputFormat.JsonObject,
            JsonSchema = schema,
            ReasoningLevel = selection.ReasoningLevel ?? ParseTaskReasoningLevel(task.ReasoningLevel),
        };
        ValidateRequestCapabilities(selection, request);
        var requestJson = JsonDefaults.Serialize(new
        {
            profile = selection.ProfileName,
            modelId = selection.ModelId ?? selection.ProfileName,
            providerId = selection.ProviderId ?? selection.Provider.ProviderId,
            provider = selection.Provider.ProviderId,
            protocol = selection.Protocol?.ToString(),
            model = request.ModelName,
            reasoningLevel = request.ReasoningLevel?.ToString(),
            temperature = request.Temperature,
            topP = request.TopP,
            maxTokens = request.MaxTokens,
            outputFormat = request.OutputFormat,
            messages = request.Messages,
        });
        var started = DateTime.UtcNow;
        var record = new ModelCallRecord
        {
            ModelCallId = Guid.NewGuid(),
            TaskId = task.TaskId,
            ProviderId = selection.ProviderId ?? selection.Provider.ProviderId,
            ModelName = selection.ModelName,
            ModelId = selection.ModelId ?? selection.ProfileName,
            ProviderName = selection.ProviderDisplayName,
            Protocol = selection.Protocol,
            ReasoningLevel = request.ReasoningLevel,
            ProfileName = selection.ProfileName,
            ProfileVersion = selection.ProfileVersion ?? task.ModelProfileVersion,
            ProfileSnapshotJson = selection.ProfileSnapshotJson ?? task.ModelProfileSnapshotJson,
            RequestJson = requestJson,
            Status = ModelCallStatus.Running,
            StartedTime = started,
        };
        await _store.SaveModelCallAsync(record, cancellationToken).ConfigureAwait(false);
        Publish(
            TaskEventType.ModelCallChanged,
            task.TaskId,
            request.ReasoningLevel is { } selectedLevel
                ? $"调用模型 {request.ModelName}（{selection.ProfileDisplayName}，推理等级 {selectedLevel}）"
                : $"调用模型 {request.ModelName}（{selection.ProfileDisplayName}）");
        try
        {
            var response = await selection.Provider.GenerateAsync(request, cancellationToken).ConfigureAwait(false);
            var structured = response.StructuredContent;
            if (schema is not null && structured is null)
            {
                structured = StructuredOutputParser.Parse(response.Content);
            }

            var completedAt = DateTime.UtcNow;
            var completed = record with
            {
                Status = ModelCallStatus.Succeeded,
                CompletedTime = completedAt,
                DurationMs = (long)(completedAt - started).TotalMilliseconds,
                ResponseContent = response.Content,
                Usage = response.Usage,
            };
            await _store.SaveModelCallAsync(completed, CancellationToken.None).ConfigureAwait(false);
            var content = string.IsNullOrWhiteSpace(response.Content) ? structured?.GetRawText() ?? string.Empty : response.Content;
            var finishReason = response.FinishReason?.Trim() ?? string.Empty;
            var truncatedByLength = IsLengthLimited(finishReason);
            await AppendMessageCoreAsync(task.TaskId, MessageRole.Assistant, MessageType.Text, content, null, JsonDefaults.Serialize(new { modelCallId = record.ModelCallId, model = request.ModelName, finishReason, truncated = truncatedByLength }), cancellationToken).ConfigureAwait(false);
            if (truncatedByLength)
            {
                // The model call succeeded and its actual content is kept untouched; additionally
                // surface a clear, non-destructive warning so a partial reply is never presented
                // as a complete one. No automatic continuation or concatenation is attempted.
                await AppendMessageCoreAsync(task.TaskId, MessageRole.Assistant, MessageType.Status, BuildLengthTruncationNotice(finishReason), null, null, cancellationToken).ConfigureAwait(false);
            }

            Publish(TaskEventType.ModelCallChanged, task.TaskId, $"模型调用完成：{request.ModelName}");
            return new ModelTurnResult
            {
                ModelCallId = record.ModelCallId,
                Text = content,
                StructuredContent = structured,
                Usage = response.Usage,
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await _store.SaveModelCallAsync(record with { Status = ModelCallStatus.Cancelled, CompletedTime = DateTime.UtcNow, ErrorCode = "Cancelled", ErrorMessage = "模型调用已取消。" }, CancellationToken.None).ConfigureAwait(false);
            Publish(TaskEventType.ModelCallChanged, task.TaskId, "模型调用已取消。");
            throw;
        }
        catch (Exception exception)
        {
            var mapped = MapModelException(exception);
            await _store.SaveModelCallAsync(record with
            {
                Status = ModelCallStatus.Failed,
                CompletedTime = DateTime.UtcNow,
                DurationMs = (long)(DateTime.UtcNow - started).TotalMilliseconds,
                ErrorCode = mapped.Code,
                ErrorMessage = mapped.Message,
            }, CancellationToken.None).ConfigureAwait(false);
            Publish(TaskEventType.ModelCallChanged, task.TaskId, $"模型调用失败：{mapped.Message}");
            _logger?.LogWarning("Model call failed for task {TaskId} code={Code}", task.TaskId, mapped.Code);
            throw mapped;
        }
    }

    internal async Task SaveCheckpointAsync(Guid taskId, string? runId, string name, JsonElement value, CancellationToken cancellationToken)
    {
        await _controlGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var task = await RequireTaskAsync(taskId, cancellationToken).ConfigureAwait(false);
            if (task.Status != TaskStatus.Running)
            {
                throw new TaskStateException("只有 Running 任务可以更新检查点。");
            }

            var checkpoints = JsonDefaults.Deserialize<Dictionary<string, JsonElement>>(task.CheckpointJson)
                ?? new Dictionary<string, JsonElement>();
            checkpoints[name] = value;
            var updated = task with { CheckpointJson = JsonDefaults.Serialize(checkpoints), UpdatedTime = DateTime.UtcNow };
            await _store.SaveTaskAsync(updated, isNew: false, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _controlGate.Release();
        }
    }

    internal async Task<TaskRecord> ReportProgressAsync(Guid taskId, string? runId, string stage, double progress, CancellationToken cancellationToken)
    {
        await _controlGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var task = await RequireTaskAsync(taskId, cancellationToken).ConfigureAwait(false);
            if (task.Status != TaskStatus.Running)
            {
                return task;
            }

            var updated = task with { CurrentStage = stage, Progress = Math.Clamp(progress, 0, 100), UpdatedTime = DateTime.UtcNow };
            await _store.SaveTaskAsync(updated, isNew: false, cancellationToken).ConfigureAwait(false);
            Publish(TaskEventType.TaskStatusChanged, taskId, $"执行阶段：{stage}（{progress:0}%）");
            return updated;
        }
        finally
        {
            _controlGate.Release();
        }
    }

    internal async Task<Artifact> SaveArtifactAsync(Guid taskId, string? runId, ArtifactDraft draft, CancellationToken cancellationToken)
    {
        var task = await RequireTaskAsync(taskId, cancellationToken).ConfigureAwait(false);
        var artifactId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var metadata = new Dictionary<string, string>(draft.Metadata, StringComparer.Ordinal);
        string? content = draft.Content;
        string? storageReference = null;
        if (!string.IsNullOrWhiteSpace(draft.FileName) || draft.Type == ArtifactType.File)
        {
            var fileName = string.IsNullOrWhiteSpace(draft.FileName) ? draft.Name : draft.FileName;
            if (draft.Content is null)
            {
                throw new TaskExecutionException($"文件成果“{draft.Name}”缺少内容。");
            }

            storageReference = await _artifactStorage.SaveTextAsync(taskId, artifactId, fileName!, draft.Content, cancellationToken).ConfigureAwait(false);
            content = null;
            metadata["fileName"] = fileName!;
            metadata["size"] = System.Text.Encoding.UTF8.GetByteCount(draft.Content).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        var artifact = new Artifact
        {
            ArtifactId = artifactId,
            TaskId = taskId,
            Type = draft.Type,
            Name = draft.Name,
            Description = draft.Description,
            Content = content,
            StorageReference = storageReference,
            CreatedTime = now,
            Metadata = metadata,
        };
        await _store.SaveArtifactAsync(artifact, cancellationToken).ConfigureAwait(false);
        Publish(TaskEventType.ArtifactAdded, taskId, $"成果已保存：{artifact.Name}");
        return artifact;
    }

    internal async Task AppendMessageCoreAsync(
        Guid taskId,
        MessageRole role,
        MessageType type,
        string content,
        string? interactionId,
        string? metadataJson,
        CancellationToken cancellationToken)
    {
        var sequence = await _store.AppendMessageAsync(new TaskMessage
        {
            MessageId = Guid.NewGuid(),
            TaskId = taskId,
            Role = role,
            Type = type,
            Content = content,
            CreatedTime = DateTime.UtcNow,
            InteractionId = interactionId,
            MetadataJson = metadataJson,
        }, cancellationToken).ConfigureAwait(false);
        Publish(TaskEventType.MessageAdded, taskId, $"消息 #{sequence} ({type})");
    }

    private async Task<RunHandle> PrepareRunUnderGateAsync(TaskRecord task, CancellationToken cancellationToken, InteractionAnswer? answer = null)
    {
        if (_runs.ContainsKey(task.TaskId))
        {
            throw new TaskStateException("任务已有运行中的执行实例，不能重复启动。");
        }

        TaskStateMachine.EnsureTransition(task.Status, TaskStatus.Running);
        var now = DateTime.UtcNow;
        var running = task with
        {
            Status = TaskStatus.Running,
            StartedTime = task.StartedTime ?? now,
            UpdatedTime = now,
            PendingInteractionId = null,
        };
        await _store.SaveTaskAsync(running, isNew: false, cancellationToken).ConfigureAwait(false);
        await AppendMessageCoreAsync(task.TaskId, MessageRole.Assistant, MessageType.Status, answer is null ? "任务开始执行。" : $"收到用户回答，恢复原任务继续执行。", null, null, cancellationToken).ConfigureAwait(false);
        Publish(TaskEventType.TaskStatusChanged, task.TaskId, $"任务状态：{task.Status} -> Running");

        var handle = new RunHandle { TaskId = task.TaskId, RunId = Guid.NewGuid().ToString("N"), Cancellation = new CancellationTokenSource() };
        _runs[task.TaskId] = handle;
        return handle;
    }

    /// <summary>
    /// Starts the actual executor loop after the lifecycle gate has been released. This avoids a
    /// same-thread re-entrancy deadlock when a store/provider completes synchronously and the
    /// executor immediately saves a checkpoint or requests a user interaction.
    /// </summary>
    private async Task RunPreparedAsync(RunHandle handle)
    {
        var runTask = RunTaskAsync(handle);
        handle.Completion = runTask;
        await runTask.ConfigureAwait(false);
    }

    private async Task<RunHandle> RunTaskAsync(RunHandle handle)
    {
        var taskId = handle.TaskId;
        var token = handle.Cancellation.Token;
        try
        {
            var task = await RequireTaskAsync(taskId, CancellationToken.None).ConfigureAwait(false);
            if (task.Status != TaskStatus.Running)
            {
                return handle;
            }

            var definition = JsonDefaults.Deserialize<TaskDefinition>(task.DefinitionSnapshotJson)
                ?? throw new TaskDefinitionException("任务定义快照无法解析。");
            var executor = _executors.Find(task.TaskType)
                ?? throw new TaskDefinitionException($"未注册任务类型 {task.TaskType} 的执行器。");
            var context = new TaskExecutionContext(this, task, definition, handle.RunId);
            var result = await executor.ExecuteAsync(context, token).ConfigureAwait(false)
                ?? throw new TaskExecutionException("任务执行器返回了空结果。");
            if (result.Status is not (TaskStatus.Completed or TaskStatus.Cancelled))
            {
                throw new TaskExecutionException($"任务执行器只能返回 Completed 或 Cancelled 结果，实际为 {result.Status}。");
            }

            if (result.Status == TaskStatus.Completed)
            {
                var pendingInteractions = await _store.QueryInteractionsAsync(
                    taskId,
                    InteractionStatus.Pending,
                    CancellationToken.None).ConfigureAwait(false);
                if (pendingInteractions.Count > 0)
                {
                    var cancelledAt = DateTime.UtcNow;
                    foreach (var pendingInteraction in pendingInteractions)
                    {
                        await _store.SaveInteractionAsync(
                            pendingInteraction with { Status = InteractionStatus.Cancelled, AnsweredTime = cancelledAt },
                            CancellationToken.None).ConfigureAwait(false);
                    }

                    throw new TaskExecutionException(
                        $"任务仍有 {pendingInteractions.Count} 个未经用户回答的交互请求，不能标记为 Completed；待处理交互已取消。");
                }
            }

            var now = DateTime.UtcNow;
            var artifacts = await _store.GetArtifactsAsync(taskId, CancellationToken.None).ConfigureAwait(false);
            var transcript = await _store.GetMessagesAsync(taskId, CancellationToken.None).ConfigureAwait(false);
            var truncatedCallCount = transcript.Count(message =>
                message.Type == MessageType.Text && MetadataIndicatesLengthTruncation(message.MetadataJson));
            var warnings = (result.Warnings ?? []).ToList();
            if (truncatedCallCount > 0)
            {
                var warning = $"有 {truncatedCallCount} 次模型回复因输出 Token 上限被截断（finish_reason=length 等），可能未完成；已保留模型实际返回的内容，系统未自动续写、拼接或补全。";
                if (!warnings.Contains(warning))
                {
                    warnings.Add(warning);
                }
            }

            result = result with
            {
                TaskId = taskId,
                TaskType = task.TaskType,
                StartedTime = task.StartedTime,
                CompletedTime = now,
                Artifacts = artifacts,
                Warnings = warnings,
            };

            await _controlGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                var current = await RequireTaskAsync(taskId, CancellationToken.None).ConfigureAwait(false);
                if (current.Status != TaskStatus.Running)
                {
                    return handle;
                }

                TaskStateMachine.EnsureTransition(current.Status, result.Status);
                var completed = current with
                {
                    Status = result.Status,
                    CompletedTime = now,
                    UpdatedTime = now,
                    Result = result,
                    Error = null,
                    Progress = result.Status == TaskStatus.Completed ? 100 : current.Progress,
                };
                await _store.SaveTaskAsync(completed, isNew: false, CancellationToken.None).ConfigureAwait(false);
                await AppendMessageCoreAsync(taskId, MessageRole.Assistant, MessageType.Status, result.Status == TaskStatus.Completed ? $"任务已完成：{result.Summary}" : $"任务终止（Cancelled）：{result.Summary}", null, null, CancellationToken.None).ConfigureAwait(false);
                Publish(result.Status == TaskStatus.Completed ? TaskEventType.TaskCompleted : TaskEventType.TaskStatusChanged, taskId, result.Status == TaskStatus.Completed ? $"任务完成：{result.Summary}" : $"任务已取消：{result.Summary}");
                Publish(TaskEventType.TaskStatusChanged, taskId, $"任务状态：Running -> {result.Status}");
                _logger?.LogInformation("Task finished {TaskId} status={Status}", taskId, result.Status);
            }
            finally
            {
                _controlGate.Release();
            }
        }
        catch (TaskSuspendedException)
        {
            _logger?.LogInformation("Task paused for interaction {TaskId}", taskId);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _logger?.LogInformation("Task run cancelled {TaskId}", taskId);
        }
        catch (Exception exception)
        {
            await FailRunAsync(taskId, exception).ConfigureAwait(false);
        }
        finally
        {
            _runs.TryRemove(new KeyValuePair<Guid, RunHandle>(taskId, handle));
            handle.Cancellation.Dispose();
        }

        return handle;
    }

    private async Task FailRunAsync(Guid taskId, Exception exception)
    {
        var error = MapTaskException(exception);
        await _controlGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            var task = await _store.GetTaskAsync(taskId, CancellationToken.None).ConfigureAwait(false);
            if (task is null || task.Status != TaskStatus.Running)
            {
                return;
            }

            var now = DateTime.UtcNow;
            var artifacts = await _store.GetArtifactsAsync(taskId, CancellationToken.None).ConfigureAwait(false);
            var failedResult = new TaskResult
            {
                TaskId = taskId,
                TaskType = task.TaskType,
                Status = TaskStatus.Failed,
                Summary = $"任务执行失败：{error.Message}",
                StartedTime = task.StartedTime,
                CompletedTime = now,
                Artifacts = artifacts,
                Errors = [error.Message],
            };
            var failed = task with
            {
                Status = TaskStatus.Failed,
                Error = error,
                CompletedTime = now,
                UpdatedTime = now,
                PendingInteractionId = null,
                Result = failedResult,
            };
            await _store.SaveTaskAsync(failed, isNew: false, CancellationToken.None).ConfigureAwait(false);
            await AppendMessageCoreAsync(taskId, MessageRole.Assistant, MessageType.Error, $"任务执行失败（{error.Code}）：{error.Message}", null, null, CancellationToken.None).ConfigureAwait(false);
            await AppendMessageCoreAsync(taskId, MessageRole.Assistant, MessageType.Status, "任务状态：Running -> Failed", null, null, CancellationToken.None).ConfigureAwait(false);
            Publish(TaskEventType.TaskFailed, taskId, error.Message);
            Publish(TaskEventType.TaskStatusChanged, taskId, "任务执行失败。");
            _logger?.LogError(exception, "Task failed {TaskId} code={Code}", taskId, error.Code);
        }
        finally
        {
            _controlGate.Release();
        }
    }

    private static TaskError MapTaskException(Exception exception)
    {
        var (code, message) = exception switch
        {
            ModelOutputFormatException ex => (ex.Code, ex.Message),
            ModelTimeoutException ex => (ex.Code, ex.Message),
            ModelProviderException ex => (ex.Code, ex.Message),
            ModelConfigurationException ex => (ex.Code, ex.Message),
            ToolValidationException ex => (ex.Code, ex.Message),
            ToolAuthorizationException ex => (ex.Code, ex.Message),
            ToolExecutionException ex => (ex.Code, ex.Message),
            TaskDefinitionException ex => (ex.Code, ex.Message),
            PersistenceException ex => (ex.Code, ex.Message),
            TaskStateException ex => (ex.Code, ex.Message),
            AiCollaborationException ex => (ex.Code, ex.Message),
            _ => ("TaskExecutionError", exception.Message),
        };
        return new TaskError { Code = code, Message = message, OccurredTime = DateTime.UtcNow, IsRecoverable = false };
    }

    private static AiCollaborationException MapModelException(Exception exception) => exception switch
    {
        AiCollaborationException existing => existing,
        OperationCanceledException => new ModelTimeoutException("模型调用被取消或超时。", exception),
        _ => new ModelProviderException($"模型调用失败：{exception.Message}", inner: exception),
    };

    private static ReasoningLevel? ParseRequestedReasoningLevel(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (!Enum.TryParse<ReasoningLevel>(value.Trim(), ignoreCase: true, out var level) || !Enum.IsDefined(level))
        {
            throw new ModelConfigurationException($"无效的推理等级：{value}。可用值为 Off、Low、High、Max。");
        }

        return level;
    }

    private static ReasoningLevel? ParseTaskReasoningLevel(string? value) =>
        ParseRequestedReasoningLevel(value);

    private static IReadOnlyList<ReasoningLevel>? ParseAllowedReasoningLevels(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        List<string>? names;
        try
        {
            names = JsonSerializer.Deserialize<List<string>>(json, JsonDefaults.Options);
        }
        catch (JsonException exception)
        {
            throw new TaskCreationDeniedException($"任务允许的推理等级 JSON 无效：{exception.Message}");
        }

        if (names is null || names.Count == 0)
        {
            throw new TaskCreationDeniedException("任务允许的推理等级范围不能为空；未授权切换推理等级时请不要提供该范围。");
        }

        var result = new List<ReasoningLevel>();
        foreach (var name in names)
        {
            if (!Enum.TryParse<ReasoningLevel>(name, ignoreCase: true, out var level) || !Enum.IsDefined(level))
            {
                throw new TaskCreationDeniedException($"任务允许的推理等级包含无效值：{name}。");
            }

            if (!result.Contains(level))
            {
                result.Add(level);
            }
        }

        return result;
    }

    private static void ValidateRequestCapabilities(ModelProviderSelection selection, ModelRequest request)
    {
        if (selection.Capabilities is not { } capabilities)
        {
            // Snapshots produced before capability declarations existed remain executable.
            return;
        }

        RequireCapability(capabilities.TextInput, "文本输入", selection);
        if (request.Messages.Any(message => message.ContentParts.Any(part => part.Type == ModelInputType.Image)))
        {
            RequireCapability(capabilities.ImageInput, "图片输入", selection);
        }

        if (request.Messages.Any(message => message.ContentParts.Any(part => part.Type == ModelInputType.File)))
        {
            RequireCapability(capabilities.FileInput, "文件输入", selection);
        }

        if (request.OutputFormat == ModelOutputFormat.JsonObject)
        {
            RequireCapability(capabilities.JsonOutput, "JSON 输出", selection);
        }

        if (request.Tools.Count > 0)
        {
            RequireCapability(capabilities.ToolCalling, "工具调用", selection);
        }

        if (request.ReasoningLevel is { } reasoningLevel && reasoningLevel != ReasoningLevel.Off)
        {
            RequireCapability(capabilities.Reasoning, "推理能力", selection);
        }
    }

    private static void RequireCapability(ModelCapabilityStatus status, string capabilityName, ModelProviderSelection selection)
    {
        if (status == ModelCapabilityStatus.Supported)
        {
            return;
        }

        var modelName = string.IsNullOrWhiteSpace(selection.ProfileDisplayName)
            ? selection.ProfileName
            : selection.ProfileDisplayName;
        var state = status == ModelCapabilityStatus.Unknown ? "尚未确认" : "不支持";
        throw new ModelConfigurationException(
            $"模型“{modelName}”{state}能力“{capabilityName}”，无法执行当前模型请求。请先在 设置 → AI 模型 中确认模型能力，或改用满足要求的模型。");
    }

    private static bool IsLengthLimited(string? finishReason)
    {
        if (string.IsNullOrWhiteSpace(finishReason))
        {
            return false;
        }

        return finishReason.Trim().ToLowerInvariant() is "length" or "max_tokens" or "max_output_tokens" or "model_length" or "token_limit";
    }

    private static string BuildLengthTruncationNotice(string finishReason) =>
        $"[回复可能未完成] 模型返回结束原因 finish_reason={finishReason.Trim()}，表示因输出 Token 上限被截断。模型实际返回的内容已完整保留；可提高模型档案的 Max Tokens 或缩小任务范围后重试。系统不会自动续写、拼接或补全。";

    private static bool MetadataIndicatesLengthTruncation(string? metadataJson)
    {
        if (string.IsNullOrWhiteSpace(metadataJson))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(metadataJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (string.Equals(property.Name, "truncated", StringComparison.OrdinalIgnoreCase)
                    && property.Value.ValueKind == JsonValueKind.True)
                {
                    return true;
                }
            }
        }
        catch (JsonException)
        {
        }

        return false;
    }

    private async Task AwaitRunToStopAsync(RunHandle handle, CancellationToken cancellationToken)
    {
        try
        {
            await handle.Completion.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The caller stopped waiting; the background run still observes its own cancellation token.
        }
    }

    private async Task<TaskRecord> RequireTaskAsync(Guid taskId, CancellationToken cancellationToken) =>
        await _store.GetTaskAsync(taskId, cancellationToken).ConfigureAwait(false)
        ?? throw new TaskStateException($"任务不存在：{taskId}");

    private static string Canonical(JsonElement element) => element.GetRawText();

    private void Publish(TaskEventType type, Guid taskId, string? message) => _events.Publish(new TaskEvent
    {
        Type = type,
        TaskId = taskId,
        Message = message,
        Timestamp = DateTime.UtcNow,
    });

    private sealed class RunHandle
    {
        public Guid TaskId { get; init; }
        public string RunId { get; init; } = string.Empty;
        public CancellationTokenSource Cancellation { get; init; } = new();
        public Task<RunHandle> Completion { get; set; } = Task.FromResult<RunHandle>(null!);
    }
}
