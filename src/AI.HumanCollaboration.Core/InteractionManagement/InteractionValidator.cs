using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AI.HumanCollaboration.Abstractions.Common;
using AI.HumanCollaboration.Abstractions.Models;

namespace AI.HumanCollaboration.Core.InteractionManagement;

/// <summary>Programmatic validation of interaction definitions and user responses; prompts never bypass this.</summary>
public static class InteractionValidator
{
    public static void ValidateDraft(InteractionRequestDraft draft)
    {
        if (string.IsNullOrWhiteSpace(draft.Title))
        {
            throw new InteractionValidationException("交互请求标题不能为空。");
        }

        if (draft.Type is InteractionType.SingleChoice or InteractionType.MultipleChoice)
        {
            if (draft.Options.Count == 0)
            {
                throw new InteractionValidationException("选择类交互请求至少需要一个选项。");
            }

            EnsureUniqueOptionIds(draft.Options, "交互选项");
        }

        if (draft.Type == InteractionType.Form)
        {
            if (draft.Fields.Count == 0)
            {
                throw new InteractionValidationException("表单交互至少需要一个字段。");
            }

            var fieldIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in draft.Fields)
            {
                if (string.IsNullOrWhiteSpace(field.Id) || string.IsNullOrWhiteSpace(field.Label))
                {
                    throw new InteractionValidationException("表单字段 Id 与 Label 不能为空。");
                }

                if (!fieldIds.Add(field.Id))
                {
                    throw new InteractionValidationException($"表单字段 Id 重复：{field.Id}");
                }

                if (field.Type is FormFieldType.Select or FormFieldType.SingleChoice or FormFieldType.MultipleChoice)
                {
                    if (field.Options.Count == 0)
                    {
                        throw new InteractionValidationException($"表单选择字段 {field.Label} 至少需要一个选项。");
                    }

                    EnsureUniqueOptionIds(field.Options, $"字段 {field.Label}");
                }
            }
        }
    }

    public static void ValidateResponse(InteractionRequest interaction, InteractionResponse response)
    {
        switch (interaction.Type)
        {
            case InteractionType.TextInput:
                ValidateText(interaction, response.Text, interaction.Title);
                break;

            case InteractionType.SingleChoice:
                EnsureValidSelection(interaction.Options, response.SelectedOptionIds, multiple: false, interaction.Required, interaction.Title);
                break;

            case InteractionType.MultipleChoice:
                EnsureValidSelection(interaction.Options, response.SelectedOptionIds, multiple: true, interaction.Required, interaction.Title);
                break;

            case InteractionType.Confirmation:
            case InteractionType.Approval:
                if (response.Confirmed is null)
                {
                    throw new InteractionValidationException("确认/审批交互必须明确选择确认或拒绝。");
                }

                break;

            case InteractionType.Form:
                ValidateForm(interaction, response.FormValues);
                break;

            default:
                throw new InteractionValidationException($"未知交互类型：{interaction.Type}");
        }
    }

    public static InteractionStatus GetFinalStatus(InteractionType type, InteractionResponse response)
    {
        if (type is InteractionType.Confirmation or InteractionType.Approval && response.Confirmed is bool confirmed)
        {
            return confirmed ? InteractionStatus.Approved : InteractionStatus.Rejected;
        }

        return InteractionStatus.Answered;
    }

    private static void ValidateText(InteractionRequest interaction, string? text, string label)
    {
        var value = text ?? string.Empty;
        if (interaction.Required && string.IsNullOrWhiteSpace(value))
        {
            throw new InteractionValidationException($"“{label}”为必填回答。");
        }

        var constraints = interaction.Constraints;
        if (constraints is null)
        {
            return;
        }

        if (constraints.MinLength is int minLength && value.Length < minLength)
        {
            throw new InteractionValidationException($"“{label}”至少需要 {minLength} 个字符。");
        }

        if (constraints.MaxLength is int maxLength && value.Length > maxLength)
        {
            throw new InteractionValidationException($"“{label}”不能超过 {maxLength} 个字符。");
        }

        if (constraints.Pattern is { Length: > 0 } pattern && !Regex.IsMatch(value, pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
        {
            throw new InteractionValidationException($"“{label}”不符合格式要求。");
        }
    }

    private static void EnsureValidSelection(IReadOnlyList<InteractionOption> options, IReadOnlyList<string>? selected, bool multiple, bool required, string label)
    {
        var values = selected ?? [];
        if (values.Count == 0)
        {
            if (required)
            {
                throw new InteractionValidationException($"“{label}”至少需要选择一项。");
            }

            return;
        }

        if (!multiple && values.Count != 1)
        {
            throw new InteractionValidationException($"“{label}”只能选择一项。");
        }

        var allowed = options.Select(option => option.Id).ToHashSet(StringComparer.Ordinal);
        if (values.Any(value => !allowed.Contains(value)))
        {
            throw new InteractionValidationException($"“{label}”包含无效选项。");
        }

        if (values.Distinct(StringComparer.Ordinal).Count() != values.Count)
        {
            throw new InteractionValidationException($"“{label}”包含重复选项。");
        }
    }

    private static void ValidateForm(InteractionRequest interaction, IReadOnlyDictionary<string, JsonElement>? values)
    {
        var form = values ?? new Dictionary<string, JsonElement>();
        var fieldIds = interaction.Fields.Select(field => field.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var key in form.Keys)
        {
            if (!fieldIds.Contains(key))
            {
                throw new InteractionValidationException($"表单包含未定义字段：{key}");
            }
        }

        foreach (var field in interaction.Fields)
        {
            var hasValue = form.TryGetValue(field.Id, out var value) && value.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);
            if (!hasValue)
            {
                if (field.Required)
                {
                    throw new InteractionValidationException($"“{field.Label}”为必填字段。");
                }

                continue;
            }

            switch (field.Type)
            {
                case FormFieldType.Text:
                    ValidateFormText(field, value);
                    break;
                case FormFieldType.Number:
                    if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var number) || double.IsNaN(number) || double.IsInfinity(number))
                    {
                        throw new InteractionValidationException($"“{field.Label}”必须是有效数字。");
                    }

                    if (field.MinValue is double min && number < min)
                    {
                        throw new InteractionValidationException($"“{field.Label}”不能小于 {min.ToString(CultureInfo.InvariantCulture)}。");
                    }

                    if (field.MaxValue is double max && number > max)
                    {
                        throw new InteractionValidationException($"“{field.Label}”不能大于 {max.ToString(CultureInfo.InvariantCulture)}。");
                    }

                    break;
                case FormFieldType.Select:
                case FormFieldType.SingleChoice:
                    EnsureValidSelection(field.Options, ReadStringOrStrings(value), multiple: false, field.Required, field.Label);
                    break;
                case FormFieldType.MultipleChoice:
                    EnsureValidSelection(field.Options, ReadStringOrStrings(value), multiple: true, field.Required, field.Label);
                    break;
                case FormFieldType.Date:
                    if (value.ValueKind != JsonValueKind.String || !DateOnly.TryParseExact(value.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                    {
                        throw new InteractionValidationException($"“{field.Label}”必须是 YYYY-MM-DD 格式日期。");
                    }

                    break;
                case FormFieldType.DateTime:
                    if (value.ValueKind != JsonValueKind.String || !DateTime.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _))
                    {
                        throw new InteractionValidationException($"“{field.Label}”必须是有效日期时间。");
                    }

                    break;
            }
        }
    }

    private static void ValidateFormText(FormFieldDefinition field, JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            throw new InteractionValidationException($"“{field.Label}”必须是文本。");
        }

        var text = value.GetString() ?? string.Empty;
        if (field.Required && string.IsNullOrWhiteSpace(text))
        {
            throw new InteractionValidationException($"“{field.Label}”为必填字段。");
        }

        if (field.MinLength is int minLength && text.Length < minLength)
        {
            throw new InteractionValidationException($"“{field.Label}”至少需要 {minLength} 个字符。");
        }

        if (field.MaxLength is int maxLength && text.Length > maxLength)
        {
            throw new InteractionValidationException($"“{field.Label}”不能超过 {maxLength} 个字符。");
        }

        if (field.Pattern is { Length: > 0 } pattern && !Regex.IsMatch(text, pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
        {
            throw new InteractionValidationException($"“{field.Label}”不符合格式要求。");
        }
    }

    private static IReadOnlyList<string> ReadStringOrStrings(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String)
        {
            return [value.GetString() ?? string.Empty];
        }

        if (value.ValueKind == JsonValueKind.Array)
        {
            return value.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString() ?? string.Empty)
                .ToArray();
        }

        return [];
    }

    private static void EnsureUniqueOptionIds(IReadOnlyList<InteractionOption> options, string label)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var option in options)
        {
            if (string.IsNullOrWhiteSpace(option.Id) || string.IsNullOrWhiteSpace(option.Title))
            {
                throw new InteractionValidationException($"{label}的 Id 与 Title 不能为空。");
            }

            if (!ids.Add(option.Id))
            {
                throw new InteractionValidationException($"{label}的 Id 重复：{option.Id}");
            }
        }
    }
}
