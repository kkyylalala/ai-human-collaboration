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
        var optionsText = request.Options.Count == 0
            ? string.Empty
            : "\n选项：" + string.Join("；", request.Options.Select(option => $"{option.Id}={option.Title}"));
        var content = $"[请求用户交互：{request.Title}]\n{request.Description}{optionsText}";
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
