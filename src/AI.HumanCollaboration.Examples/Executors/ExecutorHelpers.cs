using System.Text.Json;
using AI.HumanCollaboration.Abstractions.Common;
using AI.HumanCollaboration.Abstractions.Models;
using AI.HumanCollaboration.Examples.Models;

namespace AI.HumanCollaboration.Examples.Executors;

internal static class ExecutorHelpers
{
    public static string GetStructuredJson(ModelTurnResult turn)
    {
        if (turn.StructuredContent is { } structured)
        {
            return structured.GetRawText();
        }

        return StructuredOutputParser.Parse(turn.Text).GetRawText();
    }

    public static ModelEnvelope ParseEnvelope(string json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException exception)
        {
            throw new TaskExecutionException($"模型输出不是有效 JSON：{exception.Message}");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new TaskExecutionException("模型输出必须是 JSON 对象。");
            }

            var status = ReadString(root, "status");

            var envelope = new ModelEnvelope
            {
                // Final-stage envelopes omit status; the original DTO defaulted to "ready".
                Status = string.IsNullOrWhiteSpace(status) ? "ready" : status,
                Summary = ReadString(root, "summary") ?? string.Empty,
                ModelName = ReadString(root, "modelName"),
            };
            if (TryGetProperty(root, "planSteps", out var planSteps) && planSteps.ValueKind == JsonValueKind.Array)
            {
                foreach (var step in planSteps.EnumerateArray())
                {
                    if (step.ValueKind == JsonValueKind.String)
                    {
                        envelope.PlanSteps.Add(step.GetString() ?? string.Empty);
                    }
                }
            }

            if (TryGetProperty(root, "questions", out var questions) && questions.ValueKind == JsonValueKind.Array)
            {
                foreach (var questionElement in questions.EnumerateArray())
                {
                    if (questionElement.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var question = new ModelQuestion
                    {
                        Key = ReadString(questionElement, "key") ?? ReadString(questionElement, "id"),
                        Title = ReadString(questionElement, "title")
                            ?? ReadString(questionElement, "label")
                            ?? ReadString(questionElement, "id")
                            ?? "需要补充信息",
                        Question = ReadString(questionElement, "question")
                            ?? ReadString(questionElement, "description")
                            ?? ReadString(questionElement, "text")
                            ?? string.Empty,
                        Kind = ReadString(questionElement, "kind")
                            ?? ReadString(questionElement, "type")
                            ?? nameof(InteractionType.TextInput),
                    };
                    if (TryGetProperty(questionElement, "options", out var options) && options.ValueKind == JsonValueKind.Array)
                    {
                        var index = 0;
                        foreach (var optionElement in options.EnumerateArray())
                        {
                            index++;
                            if (optionElement.ValueKind == JsonValueKind.String)
                            {
                                var text = optionElement.GetString();
                                if (!string.IsNullOrWhiteSpace(text))
                                {
                                    question.Options.Add(new InteractionOption
                                    {
                                        Id = $"opt-{index}",
                                        Title = text,
                                    });
                                }
                            }
                            else if (optionElement.ValueKind == JsonValueKind.Object)
                            {
                                var title = ReadString(optionElement, "title")
                                    ?? ReadString(optionElement, "label")
                                    ?? ReadString(optionElement, "value")
                                    ?? ReadString(optionElement, "id")
                                    ?? $"选项 {index}";
                                question.Options.Add(new InteractionOption
                                {
                                    Id = ReadString(optionElement, "id")
                                        ?? ReadString(optionElement, "key")
                                        ?? ReadString(optionElement, "value")
                                        ?? $"opt-{index}",
                                    Title = title,
                                    Description = ReadString(optionElement, "description"),
                                });
                            }
                        }
                    }

                    if (TryGetProperty(questionElement, "fields", out var fields) && fields.ValueKind == JsonValueKind.Array)
                    {
                        try
                        {
                            question.Fields = fields.Deserialize<List<FormFieldDefinition>>(JsonDefaults.Options) ?? [];
                        }
                        catch (JsonException)
                        {
                            question.Fields = [];
                        }
                    }

                    envelope.Questions.Add(question);
                }
            }

            if (TryGetProperty(root, "candidates", out var candidates) && candidates.ValueKind == JsonValueKind.Array)
            {
                envelope.Candidates = candidates.Deserialize<List<ModelCandidate>>(JsonDefaults.Options) ?? [];
            }

            return envelope;
        }
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string? ReadString(JsonElement element, string name) =>
        TryGetProperty(element, name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    public static async Task AskQuestionsAsync(
        ITaskExecutionContext context,
        IReadOnlyList<ModelQuestion> questions,
        string keyPrefix,
        CancellationToken cancellationToken)
    {
        var policy = context.Definition.InteractionPolicy;
        if (!policy.AllowModelQuestions || questions.Count == 0)
        {
            return;
        }

        var limit = Math.Max(0, policy.MaxQuestionsPerRun);
        for (var index = 0; index < questions.Count && index < limit; index++)
        {
            var question = questions[index];
            var kind = ParseQuestionKind(question.Kind, question);
            var keyPart = string.IsNullOrWhiteSpace(question.Key) ? index.ToString(System.Globalization.CultureInfo.InvariantCulture) : question.Key.Trim();
            var draft = new InteractionRequestDraft
            {
                Key = $"{keyPrefix}:{keyPart}",
                Title = string.IsNullOrWhiteSpace(question.Title) ? "需要补充信息" : question.Title,
                Description = string.IsNullOrWhiteSpace(question.Question) ? question.Title : question.Question,
                Type = kind,
                Options = kind is InteractionType.SingleChoice or InteractionType.MultipleChoice ? question.Options : [],
                Fields = kind == InteractionType.Form ? question.Fields : [],
                Required = true,
                TimeoutMinutes = policy.InteractionTimeoutMinutes,
            };
            // First call persists the interaction and throws TaskSuspendedException. On a later
            // resume the same key returns the saved answer and the loop advances to the next question.
            await context.AskAsync(draft, cancellationToken).ConfigureAwait(false);
        }
    }

    private static InteractionType ParseQuestionKind(string? kind, ModelQuestion question)
    {
        var normalized = new string((kind ?? string.Empty)
            .Where(char.IsLetterOrDigit)
            .ToArray());
        var parsed = Enum.TryParse<InteractionType>(normalized, ignoreCase: true, out var exact)
            ? exact
            : InteractionType.TextInput;
        if (!Enum.TryParse<InteractionType>(normalized, ignoreCase: true, out _))
        {
            if (normalized.Contains("multiple", StringComparison.OrdinalIgnoreCase)
                || normalized.Contains("multi", StringComparison.OrdinalIgnoreCase))
            {
                parsed = InteractionType.MultipleChoice;
            }
            else if (normalized.Contains("single", StringComparison.OrdinalIgnoreCase)
                || normalized.Contains("choice", StringComparison.OrdinalIgnoreCase)
                || normalized.Contains("radio", StringComparison.OrdinalIgnoreCase))
            {
                parsed = InteractionType.SingleChoice;
            }
            else if (normalized.Contains("form", StringComparison.OrdinalIgnoreCase))
            {
                parsed = InteractionType.Form;
            }
        }

        if (parsed is InteractionType.Approval or InteractionType.Confirmation)
        {
            return InteractionType.TextInput;
        }

        if (parsed is InteractionType.SingleChoice or InteractionType.MultipleChoice && question.Options.Count == 0)
        {
            return InteractionType.TextInput;
        }

        if (parsed == InteractionType.Form && question.Fields.Count == 0)
        {
            return InteractionType.TextInput;
        }

        return parsed;
    }

    public static string JsonString(JsonElement element, string name, string fallback = "")
    {
        return element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? fallback
            : fallback;
    }
}
