using System.Text.Json;
using AI.HumanCollaboration.Abstractions.Common;
using AI.HumanCollaboration.Abstractions.Contracts;
using AI.HumanCollaboration.Abstractions.Models;
using AI.HumanCollaboration.Core.Common;

namespace AI.HumanCollaboration.Core.ContextManagement;

/// <summary>Rebuilds model messages from persisted task inputs, definition version and history.</summary>
public sealed class TaskContextManager
{
    private readonly ITaskStore _store;

    public TaskContextManager(ITaskStore store) => _store = store;

    public async Task<IReadOnlyList<ChatMessage>> BuildModelMessagesAsync(
        TaskRecord task,
        TaskDefinition definition,
        string? extraPrompt,
        CancellationToken cancellationToken)
    {
        var rendered = PromptRenderer.Render(definition, task);
        var messages = new List<ChatMessage>
        {
            new() { Role = MessageRole.System, Content = rendered.SystemPrompt },
            new() { Role = MessageRole.User, Content = rendered.UserPrompt },
        };

        var history = await _store.GetMessagesAsync(task.TaskId, cancellationToken).ConfigureAwait(false);
        foreach (var message in history)
        {
            if (message.Type is MessageType.Status or MessageType.Error or MessageType.InteractionRequest or MessageType.ToolCall)
            {
                continue;
            }

            if (message.Type == MessageType.ToolResult)
            {
                messages.Add(new ChatMessage
                {
                    Role = MessageRole.User,
                    Content = $"[工具执行结果]\n{message.Content}",
                });
                continue;
            }

            if (message.Type == MessageType.InteractionResponse)
            {
                messages.Add(new ChatMessage { Role = MessageRole.User, Content = $"[用户回答]\n{message.Content}" });
                continue;
            }

            if (string.IsNullOrWhiteSpace(message.Content))
            {
                continue;
            }

            messages.Add(new ChatMessage
            {
                Role = message.Role switch
                {
                    MessageRole.Assistant => MessageRole.Assistant,
                    MessageRole.Tool => MessageRole.User,
                    _ => MessageRole.User,
                },
                Content = message.Content,
            });
        }

        if (!string.IsNullOrWhiteSpace(extraPrompt))
        {
            messages.Add(new ChatMessage { Role = MessageRole.User, Content = extraPrompt });
        }

        return messages;
    }

    public async Task<string> AppendInteractionRequestAsync(TaskRecord task, InteractionRequest request, CancellationToken cancellationToken)
    {
        var lines = new List<string>
        {
            $"[请求用户交互：{request.Title}]",
            request.Description,
        };
        if (request.Fields.Count > 0)
        {
            lines.Add("表单字段：");
            foreach (var field in request.Fields)
            {
                var fieldOptions = field.Options.Count == 0
                    ? string.Empty
                    : "；选项：" + string.Join("、", field.Options.Select(option => option.Title));
                lines.Add($"- {field.Label}（{(field.Required ? "必填" : "可选")}，{field.Type}）{fieldOptions}");
            }
        }
        else if (request.Options.Count > 0)
        {
            lines.Add("选项：" + string.Join("；", request.Options.Select(option => $"{option.Id}={option.Title}")));
        }

        if (request.Constraints is { } constraints)
        {
            var rules = new List<string>();
            if (constraints.MinLength is int minLength) rules.Add($"最少 {minLength} 个字符");
            if (constraints.MaxLength is int maxLength) rules.Add($"最多 {maxLength} 个字符");
            if (constraints.MinValue is double minValue) rules.Add($"最小值 {minValue.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
            if (constraints.MaxValue is double maxValue) rules.Add($"最大值 {maxValue.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
            if (!string.IsNullOrWhiteSpace(constraints.Pattern)) rules.Add($"格式正则 {constraints.Pattern}");
            if (rules.Count > 0) lines.Add("输入要求：" + string.Join("；", rules));
        }

        var content = string.Join("\n", lines.Where(line => !string.IsNullOrWhiteSpace(line)));
        await _store.AppendMessageAsync(new TaskMessage
        {
            MessageId = Guid.NewGuid(),
            TaskId = task.TaskId,
            Role = MessageRole.Assistant,
            Type = MessageType.InteractionRequest,
            Content = content,
            CreatedTime = DateTime.UtcNow,
            InteractionId = request.InteractionId.ToString("D"),
            MetadataJson = JsonDefaults.Serialize(new { interactionId = request.InteractionId, type = request.Type, key = request.Key }),
        }, cancellationToken).ConfigureAwait(false);
        return content;
    }
}
