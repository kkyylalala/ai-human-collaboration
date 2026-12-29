using System.Text.Json;
using AI.HumanCollaboration.Abstractions.Common;

namespace AI.HumanCollaboration.Abstractions.Models;

public sealed record InteractionOption
{
    public string Id { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string? Description { get; init; }
}

public sealed record InputConstraints
{
    public int? MinLength { get; init; }
    public int? MaxLength { get; init; }
    public double? MinValue { get; init; }
    public double? MaxValue { get; init; }
    public string? Pattern { get; init; }
}

public sealed record FormFieldDefinition
{
    public string Id { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
    public FormFieldType Type { get; init; } = FormFieldType.Text;
    public bool Required { get; init; }
    public string? Placeholder { get; init; }
    public string? Description { get; init; }
    public IReadOnlyList<InteractionOption> Options { get; init; } = [];
    public double? MinValue { get; init; }
    public double? MaxValue { get; init; }
    public int? MinLength { get; init; }
    public int? MaxLength { get; init; }
    public string? Pattern { get; init; }
}

public sealed record InteractionRequestDraft
{
    /// <summary>Idempotency key scoped to the task. Reusing it returns the persisted interaction/answer.</summary>
    public string? Key { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public InteractionType Type { get; init; } = InteractionType.TextInput;
    public IReadOnlyList<InteractionOption> Options { get; init; } = [];
    public IReadOnlyList<FormFieldDefinition> Fields { get; init; } = [];
    public InputConstraints? Constraints { get; init; }
    public bool Required { get; init; } = true;
    public int? TimeoutMinutes { get; init; }
}

public sealed record InteractionRequest
{
    public Guid InteractionId { get; init; }
    public Guid TaskId { get; init; }
    public string Key { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public InteractionType Type { get; init; }
    public IReadOnlyList<InteractionOption> Options { get; init; } = [];
    public IReadOnlyList<FormFieldDefinition> Fields { get; init; } = [];
    public InputConstraints? Constraints { get; init; }
    public bool Required { get; init; } = true;
    public DateTime CreatedTime { get; init; }
    public DateTime? ExpiresAt { get; init; }
    public InteractionStatus Status { get; init; } = InteractionStatus.Pending;
    public InteractionResponse? Response { get; init; }
    public DateTime? AnsweredTime { get; init; }
}

public sealed record InteractionResponse
{
    public bool? Confirmed { get; init; }
    public string? Text { get; init; }
    public IReadOnlyList<string>? SelectedOptionIds { get; init; }
    public IReadOnlyDictionary<string, JsonElement>? FormValues { get; init; }
    public string? Comment { get; init; }
    public DateTime? SubmittedTime { get; init; }

    public static InteractionResponse ForText(string text) => new() { Text = text };

    public static InteractionResponse ForChoice(string optionId) => new() { SelectedOptionIds = [optionId] };

    public static InteractionResponse ForChoices(params string[] optionIds) => new() { SelectedOptionIds = optionIds };

    public static InteractionResponse ForConfirmation(bool confirmed, string? comment = null) =>
        new() { Confirmed = confirmed, Comment = comment };

    public static InteractionResponse ForForm(IReadOnlyDictionary<string, JsonElement> values) =>
        new() { FormValues = values };
}

public sealed record InteractionSubmission
{
    public Guid InteractionId { get; init; }
    public InteractionResponse Response { get; init; } = new();
}

public sealed record ModelTurnResult
{
    public Guid ModelCallId { get; init; }
    public string Text { get; init; } = string.Empty;
    public JsonElement? StructuredContent { get; init; }
    public ModelUsage Usage { get; init; } = new();
}

public sealed record InteractionAnswer
{
    public InteractionRequest Interaction { get; init; } = new();
    public InteractionResponse Response { get; init; } = new();

    public string AsDisplayText()
    {
        if (Response.Confirmed is bool confirmed)
        {
            return confirmed ? "已确认/批准" : "已拒绝";
        }

        if (Response.FormValues is { Count: > 0 } values)
        {
            var parts = new List<string>();
            foreach (var field in Interaction.Fields)
            {
                if (values.TryGetValue(field.Id, out var value))
                {
                    parts.Add($"{field.Label}: {FormatFormValue(field, value)}");
                }
            }

            return parts.Count > 0 ? string.Join("; ", parts) : "（空表单）";
        }

        if (Response.SelectedOptionIds is { Count: > 0 } selected)
        {
            var titles = selected.Select(id =>
            {
                var option = Interaction.Options.FirstOrDefault(o => o.Id == id);
                return option?.Title ?? id;
            });
            var text = string.Join("、", titles);
            return string.IsNullOrWhiteSpace(Response.Text) ? text : $"{text}; 补充说明: {Response.Text}";
        }

        return string.IsNullOrWhiteSpace(Response.Text) ? "（空回答）" : Response.Text!;
    }

    private static string FormatJsonValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() ?? string.Empty,
        JsonValueKind.Array => string.Join("、", value.EnumerateArray().Select(FormatJsonValue)),
        JsonValueKind.True => "是",
        JsonValueKind.False => "否",
        JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
        _ => value.GetRawText(),
    };

    private static string FormatFormValue(FormFieldDefinition field, JsonElement value)
    {
        if (field.Type is not (FormFieldType.Select or FormFieldType.SingleChoice or FormFieldType.MultipleChoice))
        {
            return FormatJsonValue(value);
        }

        var ids = value.ValueKind switch
        {
            JsonValueKind.String => [value.GetString() ?? string.Empty],
            JsonValueKind.Array => value.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString() ?? string.Empty)
                .ToArray(),
            _ => [],
        };
        if (ids.Length == 0)
        {
            return FormatJsonValue(value);
        }

        return string.Join("、", ids.Select(id => field.Options.FirstOrDefault(option => option.Id == id)?.Title ?? id));
    }
}
