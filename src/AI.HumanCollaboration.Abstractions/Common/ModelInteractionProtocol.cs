using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AI.HumanCollaboration.Abstractions.Models;

namespace AI.HumanCollaboration.Abstractions.Common;

public enum ModelInteractionStatus
{
    Completed,
    NeedsInfo,
    NeedsConfirmation,
    NeedsChoice,
    Failed,
}

/// <summary>
/// Parsed model interaction envelope. The executable representation is the existing
/// <see cref="InteractionRequestDraft"/> list; this record only carries protocol-level outcome.
/// </summary>
public sealed record ModelInteractionIntent
{
    public ModelInteractionStatus Status { get; init; }
    public string RawStatus { get; init; } = string.Empty;
    public string Summary { get; init; } = string.Empty;
    public string? Answer { get; init; }
    public string? Context { get; init; }
    public IReadOnlyList<InteractionRequestDraft> Interactions { get; init; } = [];
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public int QuestionCount { get; init; }

    public bool RequiresInteraction => Status is
        ModelInteractionStatus.NeedsInfo
        or ModelInteractionStatus.NeedsConfirmation
        or ModelInteractionStatus.NeedsChoice;
}

/// <summary>
/// Single parser/converter for structured model interaction envelopes used by executors.
/// It reuses <see cref="InteractionRequestDraft"/> and never creates a second interaction model.
/// </summary>
public static class ModelInteractionProtocol
{
    /// <summary>JSON Schema sent to the model for both planning and final-answer turns.</summary>
    public const string ResponseSchema = """
        {
          "type": "object",
          "required": ["status", "summary"],
          "properties": {
            "status": {
              "type": "string",
              "enum": ["completed", "needs_info", "needs_confirmation", "needs_choice", "failed"]
            },
            "summary": { "type": "string" },
            "answer": { "type": "string" },
            "questions": {
              "type": "array",
              "items": {
                "type": "object",
                "required": ["id", "type", "label"],
                "properties": {
                  "id": { "type": "string" },
                  "type": {
                    "type": "string",
                    "enum": ["text", "number", "date", "datetime", "single_choice", "multiple_choice", "confirmation", "form"]
                  },
                  "label": { "type": "string" },
                  "description": { "type": "string" },
                  "required": { "type": "boolean" },
                  "options": {
                    "type": "array",
                    "items": {
                      "type": "object",
                      "required": ["id", "title"],
                      "properties": {
                        "id": { "type": "string" },
                        "title": { "type": "string" },
                        "description": { "type": "string" }
                      }
                    }
                  },
                  "validation": {
                    "type": "object",
                    "properties": {
                      "minLength": { "type": "integer" },
                      "maxLength": { "type": "integer" },
                      "min": { "type": "number" },
                      "max": { "type": "number" },
                      "pattern": { "type": "string" }
                    }
                  },
                  "context": { "type": "string" },
                  "fields": {
                    "type": "array",
                    "items": {
                      "type": "object",
                      "required": ["id", "type", "label"],
                      "properties": {
                        "id": { "type": "string" },
                        "type": {
                          "type": "string",
                          "enum": ["text", "number", "select", "single_choice", "multiple_choice", "date", "datetime", "confirmation"]
                        },
                        "label": { "type": "string" },
                        "description": { "type": "string" },
                        "required": { "type": "boolean" },
                        "placeholder": { "type": "string" },
                        "options": {
                          "type": "array",
                          "items": {
                            "type": "object",
                            "required": ["id", "title"],
                            "properties": {
                              "id": { "type": "string" },
                              "title": { "type": "string" },
                              "description": { "type": "string" }
                            }
                          }
                        },
                        "validation": {
                          "type": "object",
                          "properties": {
                            "minLength": { "type": "integer" },
                            "maxLength": { "type": "integer" },
                            "min": { "type": "number" },
                            "max": { "type": "number" },
                            "pattern": { "type": "string" }
                          }
                        }
                      }
                    }
                  }
                }
              }
            },
            "context": { "type": "string" }
          }
        }
        """;

    private const string RootPath = "interaction";

    public static ModelInteractionIntent Parse(string? content)
    {
        var root = StructuredOutputParser.Parse(content);
        return Parse(root);
    }

    public static ModelInteractionIntent Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw FormatError("模型交互响应必须是 JSON 对象。");
        }

        var rawStatus = ReadRequiredString(root, RootPath, "status");
        var status = ParseStatus(rawStatus);
        var summary = ReadOptionalString(root, RootPath, "summary", "message")
            ?? ReadOptionalString(root, RootPath, "error")
            ?? string.Empty;
        if (string.IsNullOrWhiteSpace(summary))
        {
            throw FormatError($"{RootPath}.summary 不能为空。");
        }

        var answer = ReadOptionalString(root, RootPath, "answer", "finalAnswer", "text");
        var rootContext = ReadContext(root, RootPath);

        if (status is ModelInteractionStatus.Completed or ModelInteractionStatus.Failed)
        {
            EnsureNoPendingQuestions(root, rawStatus);
            return new ModelInteractionIntent
            {
                Status = status,
                RawStatus = rawStatus,
                Summary = summary,
                Answer = answer,
                Context = rootContext,
            };
        }

        var defaultRequired = ReadOptionalBoolean(root, RootPath, fallback: true, "required", "isRequired");
        var specs = new List<QuestionSpec>();
        var warnings = new List<string>();
        var hasQuestionsArray = TryGetProperty(root, out var questionsElement, out var questionsPropertyName, "questions");
        if (hasQuestionsArray && questionsElement.ValueKind == JsonValueKind.Null)
        {
            hasQuestionsArray = false;
        }

        if (hasQuestionsArray)
        {
            if (questionsElement.ValueKind != JsonValueKind.Array)
            {
                throw FormatError($"{RootPath}.{questionsPropertyName} 必须是数组。");
            }

            var index = 0;
            foreach (var item in questionsElement.EnumerateArray())
            {
                specs.Add(ParseQuestion(item, $"questions[{index}]", status, defaultRequired, isFromRoot: false, isOnlyQuestion: false));
                index++;
            }
        }

        if (specs.Count == 0 && HasQuestionShorthand(root))
        {
            specs.Add(ParseQuestion(root, RootPath, status, defaultRequired, isFromRoot: true, isOnlyQuestion: true));
        }

        if (specs.Count == 0)
        {
            if (string.IsNullOrWhiteSpace(summary))
            {
                throw FormatError($"状态 {rawStatus} 需要 questions，但没有可转换的交互需求。");
            }

            if (status == ModelInteractionStatus.NeedsChoice)
            {
                throw FormatError("needs_choice 必须提供至少一个包含有效 options 的问题。");
            }

            var fallbackKind = status == ModelInteractionStatus.NeedsConfirmation
                ? QuestionKind.Confirmation
                : QuestionKind.Text;
            specs.Add(new QuestionSpec
            {
                Id = status == ModelInteractionStatus.NeedsConfirmation ? "confirmation" : "response",
                Kind = fallbackKind,
                Label = DefaultTitle(status),
                Description = summary,
                Required = defaultRequired,
                Context = rootContext,
                Options = [],
                Fields = [],
                Constraints = new ParsedConstraints(null, null, null, null, null),
            });
            warnings.Add(
                $"模型返回 {rawStatus} 但未提供 questions，已根据 summary 生成{DefaultTitle(status)}交互，请检查原始响应。");
        }

        ValidateUniqueQuestionIds(specs);
        var rootTitle = ReadOptionalString(root, RootPath, "title", "label");
        var rootDescription = ReadOptionalString(root, RootPath, "description");

        var draft = BuildDraft(specs, status, summary, rootTitle, rootDescription, rootContext);
        var questionCount = specs.Sum(spec => spec.Kind == QuestionKind.Form
            ? Math.Max(1, spec.Fields.Count)
            : 1);
        return new ModelInteractionIntent
        {
            Status = status,
            RawStatus = rawStatus,
            Summary = summary,
            Answer = answer,
            Context = rootContext,
            Interactions = [draft],
            Warnings = warnings,
            QuestionCount = questionCount,
        };
    }

    private static ModelInteractionStatus ParseStatus(string rawStatus)
    {
        var normalized = NormalizeKey(rawStatus);
        return normalized switch
        {
            "completed" or "complete" or "ready" => ModelInteractionStatus.Completed,
            "needsinfo" or "needinfo" or "needsmoreinfo" or "needsmoreinformation" => ModelInteractionStatus.NeedsInfo,
            "needsconfirmation" or "needconfirmation" or "needsconfirm" => ModelInteractionStatus.NeedsConfirmation,
            "needschoice" or "needchoice" or "needsselection" => ModelInteractionStatus.NeedsChoice,
            "failed" or "fail" or "error" => ModelInteractionStatus.Failed,
            _ => throw FormatError(
                $"模型交互状态“{rawStatus}”不受支持；支持 completed、needs_info、needs_confirmation、needs_choice、failed。"),
        };
    }

    private static void EnsureNoPendingQuestions(JsonElement root, string rawStatus)
    {
        if (!TryGetProperty(root, out var questions, out var propertyName, "questions"))
        {
            return;
        }

        if (questions.ValueKind is JsonValueKind.Null)
        {
            return;
        }

        if (questions.ValueKind != JsonValueKind.Array)
        {
            throw FormatError($"{RootPath}.{propertyName} 必须是数组。");
        }

        if (questions.GetArrayLength() > 0)
        {
            throw FormatError($"状态“{rawStatus}”不应同时包含待回答的问题；请将需要用户回应的内容改为 needs_info / needs_choice / needs_confirmation。");
        }
    }

    private static bool HasQuestionShorthand(JsonElement root)
    {
        if (TryGetProperty(root, out var interactionType, out _, "interactionType", "interaction_type")
            && interactionType.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
            && (interactionType.ValueKind != JsonValueKind.String || !string.IsNullOrWhiteSpace(interactionType.GetString())))
        {
            return true;
        }

        foreach (var name in new[] { "question", "options", "fields" })
        {
            if (!TryGetProperty(root, out var element, out _, name) || element.ValueKind == JsonValueKind.Null)
            {
                continue;
            }

            if (element.ValueKind == JsonValueKind.Array ? element.GetArrayLength() > 0 : true)
            {
                return true;
            }
        }

        return false;
    }

    private static QuestionSpec ParseQuestion(
        JsonElement element,
        string path,
        ModelInteractionStatus status,
        bool defaultRequired,
        bool isFromRoot,
        bool isOnlyQuestion)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw FormatError($"{path} 必须是对象。");
        }

        var id = ReadOptionalString(element, path, "id", "key");
        if (string.IsNullOrWhiteSpace(id))
        {
            if (!isFromRoot)
            {
                throw FormatError($"{path} 缺少有效的问题 id。");
            }

            id = status switch
            {
                ModelInteractionStatus.NeedsConfirmation => "confirmation",
                ModelInteractionStatus.NeedsChoice => "choice",
                _ => "response",
            };
        }

        ValidateIdentifier(id, $"{path}.id");

        var kindRaw = ReadOptionalString(element, path, "type", "kind", "interactionType", "interaction_type");
        var hasOptions = TryGetProperty(element, out var optionsElement, out _, "options")
            && optionsElement.ValueKind == JsonValueKind.Array
            && optionsElement.GetArrayLength() > 0;
        var hasFields = TryGetProperty(element, out var fieldsElement, out _, "fields")
            && fieldsElement.ValueKind == JsonValueKind.Array
            && fieldsElement.GetArrayLength() > 0;
        var kind = string.IsNullOrWhiteSpace(kindRaw)
            ? InferQuestionKind(status, isFromRoot || isOnlyQuestion, hasOptions, hasFields)
            : ParseQuestionKind(kindRaw, $"{path}.type");

        var label = ReadOptionalString(element, path, "label", "title");
        var questionText = ReadOptionalString(element, path, "question", "prompt");
        var descriptionText = ReadOptionalString(element, path, "description", "detail");
        if (string.IsNullOrWhiteSpace(label))
        {
            label = FirstNonEmpty(questionText, descriptionText, isFromRoot ? null : id, DefaultQuestionLabel(kind));
        }
        else
        {
            label = label.Trim();
        }

        var description = questionText == label
            ? descriptionText
            : FirstNonEmpty(questionText, descriptionText);
        var context = ReadContext(element, path);
        var required = ReadOptionalBoolean(element, path, defaultRequired, "required", "isRequired");
        var constraints = ReadConstraints(element, path);
        var options = ParseOptions(element, path);
        if (kind is QuestionKind.Text or QuestionKind.Number or QuestionKind.Date or QuestionKind.DateTime or QuestionKind.Form
            && options.Count > 0)
        {
            throw FormatError($"{path}.options 仅适用于 single_choice / multiple_choice 问题。");
        }

        if (kind is QuestionKind.SingleChoice or QuestionKind.MultipleChoice && options.Count == 0)
        {
            throw FormatError($"{path} 的类型为 {kindRaw ?? kind.ToString()}，但缺少有效 options。");
        }

        if (kind == QuestionKind.Confirmation && options.Count > 0)
        {
            throw FormatError($"{path}.options 不适用于 confirmation；确认交互固定使用明确的确认/拒绝语义。");
        }

        IReadOnlyList<FormFieldDefinition> fields = [];
        if (TryGetProperty(element, out var rawFields, out var fieldsName, "fields"))
        {
            if (rawFields.ValueKind is JsonValueKind.Null)
            {
                rawFields = default;
            }
            else if (rawFields.ValueKind != JsonValueKind.Array)
            {
                throw FormatError($"{path}.{fieldsName} 必须是数组。");
            }
            else if (kind != QuestionKind.Form && rawFields.GetArrayLength() > 0)
            {
                throw FormatError($"{path}.{fieldsName} 仅适用于 type=form 的问题。");
            }
            else if (kind == QuestionKind.Form)
            {
                fields = ParseFormFields(rawFields, $"{path}.{fieldsName}");
            }
        }

        if (kind == QuestionKind.Form && fields.Count == 0)
        {
            throw FormatError($"{path} 的类型为 form，但缺少有效的 fields。");
        }

        ValidateQuestionConstraints(kind, constraints, path);
        return new QuestionSpec
        {
            Id = id,
            Kind = kind,
            Label = label,
            Description = description,
            Required = required,
            Placeholder = ReadOptionalString(element, path, "placeholder", "hint"),
            Context = context,
            Options = kind is QuestionKind.SingleChoice or QuestionKind.MultipleChoice ? options : [],
            Fields = fields,
            Constraints = constraints,
        };
    }

    private static IReadOnlyList<FormFieldDefinition> ParseFormFields(JsonElement fieldsElement, string path)
    {
        if (fieldsElement.ValueKind != JsonValueKind.Array)
        {
            throw FormatError($"{path} 必须是数组。");
        }

        var result = new List<FormFieldDefinition>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var fieldElement in fieldsElement.EnumerateArray())
        {
            var fieldPath = $"{path}[{index}]";
            if (fieldElement.ValueKind != JsonValueKind.Object)
            {
                throw FormatError($"{fieldPath} 必须是对象。");
            }

            var id = ReadOptionalString(fieldElement, fieldPath, "id", "key");
            if (string.IsNullOrWhiteSpace(id))
            {
                throw FormatError($"{fieldPath} 缺少有效的字段 id。");
            }

            ValidateIdentifier(id, $"{fieldPath}.id");
            if (!ids.Add(id))
            {
                throw FormatError($"{fieldPath}.id 重复：“{id}”。");
            }

            var typeRaw = ReadOptionalString(fieldElement, fieldPath, "type", "kind", "fieldType", "field_type");
            var fieldKind = string.IsNullOrWhiteSpace(typeRaw)
                ? (HasNonEmptyArray(fieldElement, "options") ? QuestionKind.SingleChoice : QuestionKind.Text)
                : ParseQuestionKind(typeRaw, $"{fieldPath}.type");
            if (fieldKind == QuestionKind.Form)
            {
                throw FormatError($"{fieldPath}.type 不支持嵌套 form。");
            }

            var label = ReadOptionalString(fieldElement, fieldPath, "label", "title");
            var questionText = ReadOptionalString(fieldElement, fieldPath, "question", "prompt");
            var descriptionText = ReadOptionalString(fieldElement, fieldPath, "description", "detail");
            label = FirstNonEmpty(label, questionText, descriptionText, id);
            var description = questionText == label
                ? descriptionText
                : FirstNonEmpty(questionText, descriptionText);
            var options = ParseOptions(fieldElement, fieldPath);
            if (fieldKind is QuestionKind.Text or QuestionKind.Number or QuestionKind.Date or QuestionKind.DateTime
                && options.Count > 0)
            {
                throw FormatError($"{fieldPath}.options 仅适用于选择类字段。");
            }

            if (fieldKind is QuestionKind.SingleChoice or QuestionKind.MultipleChoice && options.Count == 0)
            {
                throw FormatError($"{fieldPath} 是选择字段，但缺少有效 options。");
            }

            if (fieldKind == QuestionKind.Confirmation)
            {
                options = options.Count > 0
                    ? options
                    : [
                        new InteractionOption { Id = "yes", Title = "是" },
                        new InteractionOption { Id = "no", Title = "否" },
                    ];
            }

            var constraints = ReadConstraints(fieldElement, fieldPath);
            ValidateQuestionConstraints(fieldKind, constraints, fieldPath);
            var required = ReadOptionalBoolean(fieldElement, fieldPath, fallback: true, "required", "isRequired");
            result.Add(new FormFieldDefinition
            {
                Id = id,
                Label = label,
                Type = ToFormFieldType(fieldKind),
                Required = required,
                Placeholder = ReadOptionalString(fieldElement, fieldPath, "placeholder", "hint"),
                Description = description,
                Options = fieldKind is QuestionKind.SingleChoice or QuestionKind.MultipleChoice or QuestionKind.Confirmation
                    ? options
                    : [],
                MinValue = constraints.MinValue,
                MaxValue = constraints.MaxValue,
                MinLength = constraints.MinLength,
                MaxLength = constraints.MaxLength,
                Pattern = constraints.Pattern,
            });
            index++;
        }

        return result;
    }

    private static IReadOnlyList<InteractionOption> ParseOptions(JsonElement element, string path)
    {
        if (!TryGetProperty(element, out var optionsElement, out var propertyName, "options")
            || optionsElement.ValueKind == JsonValueKind.Null)
        {
            return [];
        }

        if (optionsElement.ValueKind != JsonValueKind.Array)
        {
            throw FormatError($"{path}.{propertyName} 必须是数组。");
        }

        var result = new List<InteractionOption>();
        var usedIds = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var optionElement in optionsElement.EnumerateArray())
        {
            var indexLabel = index + 1;
            string title;
            string? id = null;
            string? description = null;
            if (optionElement.ValueKind == JsonValueKind.String)
            {
                title = optionElement.GetString()?.Trim() ?? string.Empty;
            }
            else if (optionElement.ValueKind == JsonValueKind.Object)
            {
                title = ReadOptionalString(optionElement, $"{path}.{propertyName}[{index}]", "title", "label", "text", "name", "value")
                    ?? string.Empty;
                id = ReadOptionalString(optionElement, $"{path}.{propertyName}[{index}]", "id", "key", "value");
                description = ReadOptionalString(optionElement, $"{path}.{propertyName}[{index}]", "description", "detail");
            }
            else
            {
                throw FormatError($"{path}.{propertyName}[{index}] 必须是字符串或对象。");
            }

            if (string.IsNullOrWhiteSpace(title))
            {
                throw FormatError($"{path}.{propertyName}[{index}] 缺少有效的选项标题。");
            }

            if (string.IsNullOrWhiteSpace(id))
            {
                var baseId = $"opt-{indexLabel.ToString(CultureInfo.InvariantCulture)}";
                id = baseId;
                var suffix = 1;
                while (!usedIds.Add(id))
                {
                    id = $"{baseId}-{suffix.ToString(CultureInfo.InvariantCulture)}";
                    suffix++;
                }
            }
            else
            {
                id = id.Trim();
                ValidateIdentifier(id, $"{path}.{propertyName}[{index}].id");
                if (!usedIds.Add(id))
                {
                    throw FormatError($"{path}.{propertyName} 中存在重复选项 id：“{id}”。");
                }
            }

            result.Add(new InteractionOption { Id = id, Title = title, Description = description });
            index++;
        }

        return result;
    }

    private static ParsedConstraints ReadConstraints(JsonElement element, string path)
    {
        JsonElement? validation = null;
        if (TryGetProperty(element, out var validationElement, out var validationName, "validation", "constraints"))
        {
            if (validationElement.ValueKind is JsonValueKind.Object)
            {
                validation = validationElement;
            }
            else if (validationElement.ValueKind != JsonValueKind.Null)
            {
                throw FormatError($"{path}.{validationName} 必须是对象。");
            }
        }

        int? ReadInt(params string[] names)
        {
            if (validation is { } nested && TryGetProperty(nested, out var nestedValue, out var nestedName, names))
            {
                return ReadIntegerElement(nestedValue, $"{path}.validation.{nestedName}");
            }

            return TryGetProperty(element, out var direct, out var directName, names)
                ? ReadIntegerElement(direct, $"{path}.{directName}")
                : null;
        }

        double? ReadNumber(params string[] names)
        {
            if (validation is { } nested && TryGetProperty(nested, out var nestedValue, out var nestedName, names))
            {
                return ReadNumberElement(nestedValue, $"{path}.validation.{nestedName}");
            }

            return TryGetProperty(element, out var direct, out var directName, names)
                ? ReadNumberElement(direct, $"{path}.{directName}")
                : null;
        }

        string? ReadText(params string[] names)
        {
            if (validation is { } nested && TryGetProperty(nested, out var nestedValue, out var nestedName, names))
            {
                return ReadStringElement(nestedValue, $"{path}.validation.{nestedName}");
            }

            return TryGetProperty(element, out var direct, out var directName, names)
                ? ReadStringElement(direct, $"{path}.{directName}")
                : null;
        }

        var minLength = ReadInt("minLength", "min_length");
        var maxLength = ReadInt("maxLength", "max_length");
        var minValue = ReadNumber("minValue", "min_value", "min");
        var maxValue = ReadNumber("maxValue", "max_value", "max");
        var pattern = ReadText("pattern", "regex");
        if (minLength is < 0)
        {
            throw FormatError($"{path}.validation.minLength 不能为负数。");
        }

        if (maxLength is < 0)
        {
            throw FormatError($"{path}.validation.maxLength 不能为负数。");
        }

        if (minLength is not null && maxLength is not null && minLength > maxLength)
        {
            throw FormatError($"{path}.validation.minLength 不能大于 maxLength。");
        }

        if (minValue is not null && maxValue is not null && minValue > maxValue)
        {
            throw FormatError($"{path}.validation.min 不能大于 max。");
        }

        if (pattern is not null)
        {
            if (pattern.Length > 1000)
            {
                throw FormatError($"{path}.validation.pattern 长度不能超过 1000。");
            }

            try
            {
                _ = new Regex(pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            }
            catch (ArgumentException exception)
            {
                throw FormatError($"{path}.validation.pattern 不是合法正则表达式：{exception.Message}");
            }
        }

        return new ParsedConstraints(minLength, maxLength, minValue, maxValue, pattern);
    }

    private static void ValidateQuestionConstraints(QuestionKind kind, ParsedConstraints constraints, string path)
    {
        if (constraints.IsEmpty)
        {
            return;
        }

        var valid = kind switch
        {
            QuestionKind.Text => constraints.MinValue is null && constraints.MaxValue is null,
            QuestionKind.Number => constraints.MinLength is null && constraints.MaxLength is null && constraints.Pattern is null,
            QuestionKind.Date or QuestionKind.DateTime or QuestionKind.SingleChoice or QuestionKind.MultipleChoice or QuestionKind.Confirmation
                => constraints.IsEmpty,
            _ => false,
        };
        if (!valid)
        {
            throw FormatError($"{path}.validation 包含不适用于 {kind} 类型的校验规则。");
        }
    }

    private static InteractionRequestDraft BuildDraft(
        IReadOnlyList<QuestionSpec> specs,
        ModelInteractionStatus status,
        string summary,
        string? rootTitle,
        string? rootDescription,
        string? rootContext)
    {
        if (specs.Count == 1)
        {
            var spec = specs[0];
            var title = FirstNonEmpty(spec.Label, rootTitle, DefaultTitle(status));
            var isDirectForm = spec.Kind == QuestionKind.Form;
            if (isDirectForm)
            {
                var description = ComposeDescription(
                    spec.Description,
                    rootDescription,
                    summary,
                    spec.Context,
                    rootContext);
                return new InteractionRequestDraft
                {
                    Title = title,
                    Description = description,
                    Type = InteractionType.Form,
                    Fields = spec.Fields,
                    Required = spec.Required,
                };
            }

            var field = ToFormField(spec);
            var directType = spec.Kind switch
            {
                QuestionKind.Text => InteractionType.TextInput,
                QuestionKind.SingleChoice => InteractionType.SingleChoice,
                QuestionKind.MultipleChoice => InteractionType.MultipleChoice,
                QuestionKind.Confirmation => InteractionType.Confirmation,
                _ => InteractionType.Form,
            };
            return new InteractionRequestDraft
            {
                Title = title,
                Description = ComposeDescription(spec.Description, rootDescription, summary, spec.Context, rootContext),
                Type = directType,
                Options = directType is InteractionType.SingleChoice or InteractionType.MultipleChoice ? spec.Options : [],
                Fields = directType == InteractionType.Form ? [field] : [],
                Constraints = directType == InteractionType.TextInput && !spec.Constraints.IsEmpty
                    ? new InputConstraints
                    {
                        MinLength = spec.Constraints.MinLength,
                        MaxLength = spec.Constraints.MaxLength,
                        MinValue = spec.Constraints.MinValue,
                        MaxValue = spec.Constraints.MaxValue,
                        Pattern = spec.Constraints.Pattern,
                    }
                    : null,
                Required = spec.Required,
            };
        }

        var fields = new List<FormFieldDefinition>();
        var extraDescriptions = new List<string>();
        foreach (var spec in specs)
        {
            if (spec.Kind == QuestionKind.Form)
            {
                if (!string.IsNullOrWhiteSpace(spec.Description))
                {
                    extraDescriptions.Add(spec.Description);
                }

                foreach (var field in spec.Fields)
                {
                    fields.Add(string.IsNullOrWhiteSpace(spec.Label)
                        ? field
                        : field with { Label = $"{spec.Label} · {field.Label}" });
                }
            }
            else
            {
                fields.Add(ToFormField(spec));
            }
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            if (!ids.Add(field.Id))
            {
                throw FormatError($"多个问题合并为同一表单时出现重复字段 id：“{field.Id}”。");
            }
        }

        var descriptionParts = new List<string?>
        {
            rootDescription,
            summary,
            rootContext is null ? null : $"补充上下文：{rootContext}",
        };
        descriptionParts.AddRange(extraDescriptions);
        var formDescription = JoinDistinct(descriptionParts.ToArray());
        return new InteractionRequestDraft
        {
            Title = FirstNonEmpty(rootTitle, DefaultTitle(status)),
            Description = string.IsNullOrWhiteSpace(formDescription) ? "请回答以下信息。" : formDescription,
            Type = InteractionType.Form,
            Fields = fields,
            Required = fields.Any(field => field.Required),
        };
    }

    private static FormFieldDefinition ToFormField(QuestionSpec spec)
    {
        var options = spec.Kind == QuestionKind.Confirmation
            ? [
                new InteractionOption { Id = "yes", Title = "是" },
                new InteractionOption { Id = "no", Title = "否" },
            ]
            : spec.Kind is QuestionKind.SingleChoice or QuestionKind.MultipleChoice ? spec.Options : [];
        return new FormFieldDefinition
        {
            Id = spec.Id,
            Label = spec.Label,
            Type = ToFormFieldType(spec.Kind),
            Required = spec.Required,
            Placeholder = spec.Placeholder,
            Description = CombineDescription(spec.Description, spec.Context),
            Options = options,
            MinValue = spec.Constraints.MinValue,
            MaxValue = spec.Constraints.MaxValue,
            MinLength = spec.Constraints.MinLength,
            MaxLength = spec.Constraints.MaxLength,
            Pattern = spec.Constraints.Pattern,
        };
    }

    private static FormFieldType ToFormFieldType(QuestionKind kind) => kind switch
    {
        QuestionKind.Number => FormFieldType.Number,
        QuestionKind.Date => FormFieldType.Date,
        QuestionKind.DateTime => FormFieldType.DateTime,
        QuestionKind.SingleChoice => FormFieldType.SingleChoice,
        QuestionKind.MultipleChoice => FormFieldType.MultipleChoice,
        QuestionKind.Confirmation => FormFieldType.SingleChoice,
        _ => FormFieldType.Text,
    };

    private static QuestionKind ParseQuestionKind(string raw, string path)
    {
        var normalized = NormalizeKey(raw);
        return normalized switch
        {
            "text" or "textinput" or "string" => QuestionKind.Text,
            "number" or "numeric" or "integer" or "decimal" or "float" => QuestionKind.Number,
            "date" => QuestionKind.Date,
            "datetime" => QuestionKind.DateTime,
            "singlechoice" or "single" or "choice" or "radio" or "select" or "dropdown" => QuestionKind.SingleChoice,
            "multiplechoice" or "multiple" or "multi" or "checkbox" or "multiselect" => QuestionKind.MultipleChoice,
            "confirmation" or "confirm" or "boolean" or "bool" or "yesno" => QuestionKind.Confirmation,
            "form" => QuestionKind.Form,
            "approval" => throw FormatError($"{path} 不能使用 approval：高风险操作审批只能由工具权限机制发起，不能由模型创建。"),
            _ => throw FormatError($"{path} 的类型“{raw}”不受支持。"),
        };
    }

    private static QuestionKind InferQuestionKind(
        ModelInteractionStatus status,
        bool inferFromStatus,
        bool hasOptions,
        bool hasFields)
    {
        if (hasFields)
        {
            return QuestionKind.Form;
        }

        if (hasOptions)
        {
            return QuestionKind.SingleChoice;
        }

        if (inferFromStatus && status == ModelInteractionStatus.NeedsConfirmation)
        {
            return QuestionKind.Confirmation;
        }

        if (inferFromStatus && status == ModelInteractionStatus.NeedsChoice)
        {
            return QuestionKind.SingleChoice;
        }

        return QuestionKind.Text;
    }

    private static bool HasNonEmptyArray(JsonElement element, string name)
    {
        return TryGetProperty(element, out var value, out _, name)
            && value.ValueKind == JsonValueKind.Array
            && value.GetArrayLength() > 0;
    }

    private static void ValidateUniqueQuestionIds(IReadOnlyList<QuestionSpec> specs)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var spec in specs)
        {
            if (!ids.Add(spec.Id))
            {
                throw FormatError($"questions 中存在重复的问题 id：“{spec.Id}”。");
            }
        }
    }

    private static void ValidateIdentifier(string id, string path)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw FormatError($"{path} 不能为空。");
        }

        if (id.Length > 100 || id.Any(char.IsControl))
        {
            throw FormatError($"{path} 长度不能超过 100 且不能包含控制字符。");
        }
    }

    private static string ComposeDescription(
        string? questionDescription,
        string? rootDescription,
        string? summary,
        string? questionContext,
        string? rootContext)
    {
        var parts = new List<string?>
        {
            questionDescription,
            rootDescription,
            summary,
            questionContext is null ? null : $"补充上下文：{questionContext}",
            rootContext is not null && rootContext != questionContext ? $"补充上下文：{rootContext}" : null,
        };
        return JoinDistinct(parts.ToArray());
    }

    private static string CombineDescription(string? description, string? context) =>
        JoinDistinct([description, context is null ? null : $"补充上下文：{context}"]);

    private static string JoinDistinct(params string?[] parts)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        foreach (var part in parts)
        {
            var value = part?.Trim();
            if (string.IsNullOrWhiteSpace(value) || !seen.Add(value))
            {
                continue;
            }

            result.Add(value);
        }

        return string.Join("\n\n", result);
    }

    private static string? ReadContext(JsonElement element, string path)
    {
        if (!TryGetProperty(element, out var value, out var propertyName, "context", "interactionContext"))
        {
            return null;
        }

        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString()?.Trim();
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }

        if (value.ValueKind == JsonValueKind.Object && !value.EnumerateObject().Any())
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 0)
        {
            return null;
        }

        return value.GetRawText();
    }

    private static bool TryGetProperty(
        JsonElement element,
        out JsonElement value,
        out string actualName,
        params string[] aliases)
    {
        foreach (var alias in aliases)
        {
            var normalized = NormalizeKey(alias);
            foreach (var property in element.EnumerateObject())
            {
                if (string.Equals(NormalizeKey(property.Name), normalized, StringComparison.Ordinal))
                {
                    value = property.Value;
                    actualName = property.Name;
                    return true;
                }
            }
        }

        value = default;
        actualName = string.Empty;
        return false;
    }

    private static string NormalizeKey(string key) =>
        new(key.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private static string ReadRequiredString(JsonElement element, string path, params string[] names)
    {
        var value = ReadOptionalString(element, path, names);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw FormatError($"{path}.{names[0]} 不能为空。");
        }

        return value;
    }

    private static string? ReadOptionalString(JsonElement element, string path, params string[] names)
    {
        if (!TryGetProperty(element, out var value, out var actualName, names))
        {
            return null;
        }

        return ReadStringElement(value, $"{path}.{actualName}");
    }

    private static string? ReadStringElement(JsonElement value, string path)
    {
        if (value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            throw FormatError($"{path} 必须是字符串。");
        }

        var text = value.GetString()?.Trim();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static bool ReadOptionalBoolean(
        JsonElement element,
        string path,
        bool fallback,
        params string[] names)
    {
        if (!TryGetProperty(element, out var value, out var actualName, names)
            || value.ValueKind == JsonValueKind.Null)
        {
            return fallback;
        }

        if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return value.GetBoolean();
        }

        throw FormatError($"{path}.{actualName} 必须是布尔值。");
    }

    private static int? ReadIntegerElement(JsonElement value, string path)
    {
        if (value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Number
            || !value.TryGetDouble(out var number)
            || !double.IsFinite(number)
            || number != Math.Truncate(number)
            || number < int.MinValue
            || number > int.MaxValue)
        {
            throw FormatError($"{path} 必须是整数。");
        }

        return (int)number;
    }

    private static double? ReadNumberElement(JsonElement value, string path)
    {
        if (value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Number
            || !value.TryGetDouble(out var number)
            || !double.IsFinite(number))
        {
            throw FormatError($"{path} 必须是有限数字。");
        }

        return number;
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return string.Empty;
    }

    private static string DefaultTitle(ModelInteractionStatus status) => status switch
    {
        ModelInteractionStatus.NeedsConfirmation => "请确认",
        ModelInteractionStatus.NeedsChoice => "请选择",
        _ => "需要补充信息",
    };

    private static string DefaultQuestionLabel(QuestionKind kind) => kind switch
    {
        QuestionKind.Confirmation => "请确认",
        QuestionKind.SingleChoice or QuestionKind.MultipleChoice => "请选择",
        QuestionKind.Number => "请输入数字",
        QuestionKind.Date => "请输入日期",
        QuestionKind.DateTime => "请输入日期时间",
        QuestionKind.Form => "请填写以下信息",
        _ => "请填写",
    };

    private static ModelOutputFormatException FormatError(string message) => new(message);

    private enum QuestionKind
    {
        Text,
        Number,
        Date,
        DateTime,
        SingleChoice,
        MultipleChoice,
        Confirmation,
        Form,
    }

    private sealed record ParsedConstraints(
        int? MinLength,
        int? MaxLength,
        double? MinValue,
        double? MaxValue,
        string? Pattern)
    {
        public bool IsEmpty =>
            MinLength is null
            && MaxLength is null
            && MinValue is null
            && MaxValue is null
            && Pattern is null;
    }

    private sealed record QuestionSpec
    {
        public string Id { get; init; } = string.Empty;
        public QuestionKind Kind { get; init; }
        public string Label { get; init; } = string.Empty;
        public string? Description { get; init; }
        public bool Required { get; init; }
        public string? Placeholder { get; init; }
        public string? Context { get; init; }
        public IReadOnlyList<InteractionOption> Options { get; init; } = [];
        public IReadOnlyList<FormFieldDefinition> Fields { get; init; } = [];
        public ParsedConstraints Constraints { get; init; } = new(null, null, null, null, null);
    }
}
