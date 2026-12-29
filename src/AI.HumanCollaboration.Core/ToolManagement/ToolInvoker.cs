using System.Text.Json;
using AI.HumanCollaboration.Abstractions.Common;
using AI.HumanCollaboration.Abstractions.Contracts;
using AI.HumanCollaboration.Abstractions.Models;
using AI.HumanCollaboration.Core.Common;
using Microsoft.Extensions.Logging;

namespace AI.HumanCollaboration.Core.ToolManagement;

public interface ITaskSuspensionCoordinator
{
    Task<InteractionRequest> SuspendForInteractionAsync(
        TaskRecord task,
        InteractionRequestDraft draft,
        string? explicitKey,
        CancellationToken cancellationToken);
}

/// <summary>
/// Owns tool authorization, argument validation, high-risk approval gating, idempotency by
/// (taskId, stepKey) and full invocation audit records.
/// </summary>
public sealed class ToolInvoker
{
    private readonly ITaskStore _store;
    private readonly IToolRegistry _registry;
    private readonly ITaskSuspensionCoordinator _coordinator;
    private readonly ITaskEventBus _events;
    private readonly ILogger<ToolInvoker>? _logger;

    public ToolInvoker(
        ITaskStore store,
        IToolRegistry registry,
        ITaskSuspensionCoordinator coordinator,
        ITaskEventBus events,
        ILogger<ToolInvoker>? logger = null)
    {
        _store = store;
        _registry = registry;
        _coordinator = coordinator;
        _events = events;
        _logger = logger;
    }

    public async Task<ToolInvocationResult> InvokeAsync(
        TaskRecord task,
        TaskDefinition definition,
        string toolId,
        JsonElement arguments,
        string? stepKey,
        string? runId,
        CancellationToken cancellationToken)
    {
        var key = string.IsNullOrWhiteSpace(stepKey) ? toolId : stepKey;
        var existing = await _store.FindToolCallAsync(task.TaskId, key, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            return await ContinueExistingAsync(task, definition, existing, cancellationToken).ConfigureAwait(false);
        }

        var tool = _registry.Find(toolId);
        if (tool is null)
        {
            var failed = new ToolCallRecord
            {
                ToolCallId = Guid.NewGuid(),
                TaskId = task.TaskId,
                StepKey = key,
                ToolId = toolId,
                ToolName = toolId,
                Permission = ToolPermission.HighRisk,
                ArgumentsJson = arguments.GetRawText(),
                Status = ToolCallStatus.Failed,
                StartedTime = DateTime.UtcNow,
                CompletedTime = DateTime.UtcNow,
                Error = "工具未注册。",
            };
            await _store.SaveToolCallAsync(failed, cancellationToken).ConfigureAwait(false);
            Publish(task.TaskId, $"未知工具 {toolId}");
            throw new ToolAuthorizationException($"工具未注册：{toolId}");
        }

        if (!IsAuthorized(definition, tool, out var reason))
        {
            var failed = new ToolCallRecord
            {
                ToolCallId = Guid.NewGuid(),
                TaskId = task.TaskId,
                StepKey = key,
                ToolId = tool.ToolId,
                ToolName = tool.Name,
                Permission = tool.Permission,
                ArgumentsJson = arguments.GetRawText(),
                Status = ToolCallStatus.Failed,
                StartedTime = DateTime.UtcNow,
                CompletedTime = DateTime.UtcNow,
                Error = reason,
            };
            await _store.SaveToolCallAsync(failed, cancellationToken).ConfigureAwait(false);
            Publish(task.TaskId, $"工具未授权 {tool.ToolId}");
            throw new ToolAuthorizationException(reason);
        }

        var validation = SimpleJsonSchemaValidator.Validate(arguments, tool.ParametersSchemaJson);
        if (!validation.IsValid)
        {
            var message = $"工具 {tool.ToolId} 参数校验失败：{string.Join("；", validation.Errors)}";
            var failed = new ToolCallRecord
            {
                ToolCallId = Guid.NewGuid(),
                TaskId = task.TaskId,
                StepKey = key,
                ToolId = tool.ToolId,
                ToolName = tool.Name,
                Permission = tool.Permission,
                ArgumentsJson = arguments.GetRawText(),
                Status = ToolCallStatus.Failed,
                StartedTime = DateTime.UtcNow,
                CompletedTime = DateTime.UtcNow,
                Error = message,
            };
            await _store.SaveToolCallAsync(failed, cancellationToken).ConfigureAwait(false);
            Publish(task.TaskId, $"工具参数校验失败 {tool.ToolId}");
            throw new ToolValidationException(message);
        }

        var record = new ToolCallRecord
        {
            ToolCallId = Guid.NewGuid(),
            TaskId = task.TaskId,
            StepKey = key,
            ToolId = tool.ToolId,
            ToolName = tool.Name,
            Permission = tool.Permission,
            ArgumentsJson = arguments.GetRawText(),
            Status = ToolCallStatus.Running,
            StartedTime = DateTime.UtcNow,
        };

        if (tool.Permission == ToolPermission.HighRisk)
        {
            record = record with { Status = ToolCallStatus.PendingApproval };
            await _store.SaveToolCallAsync(record, cancellationToken).ConfigureAwait(false);
            Publish(task.TaskId, $"等待审批 {tool.ToolId}");

            var draft = new InteractionRequestDraft
            {
                Key = $"tool-approval:{key}",
                Type = InteractionType.Approval,
                Title = $"批准执行高风险工具：{tool.Name}",
                Description = $"工具：{tool.Name}（{tool.ToolId}）\n参数：{Truncate(arguments.GetRawText(), 1200)}\n批准后将在当前任务中执行；拒绝则不会执行该工具。",
                Required = true,
                TimeoutMinutes = definition.InteractionPolicy.InteractionTimeoutMinutes,
            };
            var interaction = await _coordinator.SuspendForInteractionAsync(task, draft, draft.Key, cancellationToken).ConfigureAwait(false);
            record = record with { ApprovalInteractionId = interaction.InteractionId };
            await _store.SaveToolCallAsync(record, cancellationToken).ConfigureAwait(false);
            if (interaction.Status == InteractionStatus.Pending)
            {
                return new ToolInvocationResult
                {
                    ToolCallId = record.ToolCallId,
                    Status = ToolCallStatus.PendingApproval,
                    ApprovalInteractionId = interaction.InteractionId,
                };
            }

            return await ResolveApprovalAsync(task, tool, record, interaction, runId, cancellationToken).ConfigureAwait(false);
        }

        await _store.SaveToolCallAsync(record, cancellationToken).ConfigureAwait(false);
        return await ExecuteAsync(task, tool, record, runId, wasApproved: false, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ToolInvocationResult> ContinueExistingAsync(
        TaskRecord task,
        TaskDefinition definition,
        ToolCallRecord existing,
        CancellationToken cancellationToken)
    {
        switch (existing.Status)
        {
            case ToolCallStatus.Succeeded:
            case ToolCallStatus.Failed:
            case ToolCallStatus.Denied:
            case ToolCallStatus.Cancelled:
                return ToInvocationResult(existing);
            case ToolCallStatus.PendingApproval:
                if (existing.ApprovalInteractionId is not Guid interactionId)
                {
                    throw new ToolExecutionException($"工具调用 {existing.StepKey} 缺少审批记录，无法恢复。");
                }

                var interaction = await _store.GetInteractionAsync(interactionId, cancellationToken).ConfigureAwait(false)
                    ?? throw new ToolExecutionException($"工具调用 {existing.StepKey} 的审批记录丢失。");
                if (interaction.Status == InteractionStatus.Pending)
                {
                    return new ToolInvocationResult
                    {
                        ToolCallId = existing.ToolCallId,
                        Status = ToolCallStatus.PendingApproval,
                        ApprovalInteractionId = interactionId,
                    };
                }

                var tool = _registry.Find(existing.ToolId)
                    ?? throw new ToolExecutionException($"工具已注销：{existing.ToolId}");
                return await ResolveApprovalAsync(task, tool, existing, interaction, null, cancellationToken).ConfigureAwait(false);
            case ToolCallStatus.Running:
                throw new ToolExecutionException($"工具调用 {existing.StepKey} 上次处于执行中，无法安全判定是否已产生副作用，未自动重试。");
            default:
                throw new ToolExecutionException($"未知工具调用状态：{existing.Status}");
        }
    }

    private async Task<ToolInvocationResult> ResolveApprovalAsync(
        TaskRecord task,
        ITool tool,
        ToolCallRecord record,
        InteractionRequest interaction,
        string? runId,
        CancellationToken cancellationToken)
    {
        if (interaction.Status == InteractionStatus.Approved)
        {
            return await ExecuteAsync(task, tool, record with { WasApproved = true }, runId, wasApproved: true, cancellationToken).ConfigureAwait(false);
        }

        var status = interaction.Status is InteractionStatus.Rejected or InteractionStatus.Cancelled or InteractionStatus.Expired
            ? interaction.Status == InteractionStatus.Cancelled || interaction.Status == InteractionStatus.Expired
                ? ToolCallStatus.Cancelled
                : ToolCallStatus.Denied
            : ToolCallStatus.Denied;
        var updated = record with
        {
            Status = status,
            CompletedTime = DateTime.UtcNow,
            Error = status == ToolCallStatus.Cancelled ? "高风险工具执行被取消。" : "用户拒绝批准高风险工具执行。",
            Summary = "工具未执行。",
            ApprovalInteractionId = interaction.InteractionId,
        };
        await _store.SaveToolCallAsync(updated, cancellationToken).ConfigureAwait(false);
        Publish(task.TaskId, $"高风险工具未获批准 {tool.ToolId}");
        return ToInvocationResult(updated);
    }

    private async Task<ToolInvocationResult> ExecuteAsync(
        TaskRecord task,
        ITool tool,
        ToolCallRecord record,
        string? runId,
        bool wasApproved,
        CancellationToken cancellationToken)
    {
        var running = record with
        {
            Status = ToolCallStatus.Running,
            StartedTime = DateTime.UtcNow,
            WasApproved = wasApproved,
            ApprovalInteractionId = record.ApprovalInteractionId,
        };
        await _store.SaveToolCallAsync(running, cancellationToken).ConfigureAwait(false);
        Publish(task.TaskId, $"工具开始执行 {tool.ToolId}");

        ToolResult toolResult;
        try
        {
            toolResult = await tool.ExecuteAsync(
                new ToolArguments(JsonDefaults.ParseElement(record.ArgumentsJson)),
                new ToolExecutionContext { TaskId = task.TaskId, TaskType = task.TaskType, RunId = runId },
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            var cancelled = running with { Status = ToolCallStatus.Cancelled, CompletedTime = DateTime.UtcNow, Error = "工具调用已取消。" };
            await _store.SaveToolCallAsync(cancelled, CancellationToken.None).ConfigureAwait(false);
            Publish(task.TaskId, $"工具已取消 {tool.ToolId}");
            throw;
        }
        catch (Exception exception)
        {
            var failed = running with
            {
                Status = ToolCallStatus.Failed,
                CompletedTime = DateTime.UtcNow,
                Error = $"工具执行异常：{exception.Message}",
            };
            await _store.SaveToolCallAsync(failed, CancellationToken.None).ConfigureAwait(false);
            Publish(task.TaskId, $"工具执行异常 {tool.ToolId}");
            _logger?.LogError(exception, "Tool {ToolId} failed for task {TaskId}", tool.ToolId, task.TaskId);
            throw new ToolExecutionException($"工具 {tool.ToolId} 执行异常：{exception.Message}", exception);
        }

        var completed = running with
        {
            Status = toolResult.Success ? ToolCallStatus.Succeeded : ToolCallStatus.Failed,
            CompletedTime = DateTime.UtcNow,
            Summary = toolResult.Summary,
            ResultJson = JsonDefaults.Serialize(toolResult),
            Error = toolResult.Error,
        };
        await _store.SaveToolCallAsync(completed, cancellationToken).ConfigureAwait(false);

        await _store.AppendMessageAsync(new TaskMessage
        {
            MessageId = Guid.NewGuid(),
            TaskId = task.TaskId,
            Role = MessageRole.Assistant,
            Type = MessageType.ToolCall,
            Content = $"调用工具 {tool.Name}（{tool.ToolId}）\n参数：{Truncate(record.ArgumentsJson, 1600)}",
            CreatedTime = DateTime.UtcNow,
            MetadataJson = JsonDefaults.Serialize(new { toolCallId = record.ToolCallId, toolId = tool.ToolId }),
        }, cancellationToken).ConfigureAwait(false);
        await _store.AppendMessageAsync(new TaskMessage
        {
            MessageId = Guid.NewGuid(),
            TaskId = task.TaskId,
            Role = MessageRole.Tool,
            Type = MessageType.ToolResult,
            Content = $"{tool.Name}：{toolResult.Summary}\n{toolResult.Data?.GetRawText() ?? toolResult.Error ?? string.Empty}",
            CreatedTime = DateTime.UtcNow,
            MetadataJson = JsonDefaults.Serialize(new { toolCallId = record.ToolCallId, toolId = tool.ToolId, success = toolResult.Success }),
        }, cancellationToken).ConfigureAwait(false);
        Publish(task.TaskId, $"工具执行结束 {tool.ToolId}");
        return ToInvocationResult(completed);
    }

    private bool IsAuthorized(TaskDefinition definition, ITool tool, out string reason)
    {
        var grant = definition.Tools.FirstOrDefault(item => string.Equals(item.ToolId, tool.ToolId, StringComparison.OrdinalIgnoreCase));
        if (grant is null)
        {
            reason = $"任务定义未授权工具：{tool.ToolId}";
            return false;
        }

        if (Rank(tool.Permission) > Rank(grant.Permission))
        {
            reason = $"任务定义授权权限 {grant.Permission} 低于工具实际所需权限 {tool.Permission}：{tool.ToolId}";
            return false;
        }

        reason = string.Empty;
        return true;
    }

    private static int Rank(ToolPermission permission) => permission switch
    {
        ToolPermission.ReadOnly => 0,
        ToolPermission.Write => 1,
        ToolPermission.HighRisk => 2,
        _ => 99,
    };

    private static ToolInvocationResult ToInvocationResult(ToolCallRecord record)
    {
        JsonElement? data = null;
        string? summary = record.Summary;
        if (!string.IsNullOrWhiteSpace(record.ResultJson) && StructuredOutputParser.TryParse(record.ResultJson, out var parsed))
        {
            var toolResult = JsonDefaults.Deserialize<ToolResult>(record.ResultJson);
            data = toolResult?.Data;
            summary ??= toolResult?.Summary;
        }

        return new ToolInvocationResult
        {
            ToolCallId = record.ToolCallId,
            Status = record.Status,
            Summary = summary,
            Data = data,
            Error = record.Error,
            WasApproved = record.WasApproved,
            ApprovalInteractionId = record.ApprovalInteractionId,
        };
    }

    private void Publish(Guid taskId, string message) => _events.Publish(new TaskEvent
    {
        Type = TaskEventType.ToolCallChanged,
        TaskId = taskId,
        Message = message,
        Timestamp = DateTime.UtcNow,
    });

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max] + "…";
}
