using System.Text.Json;
using System.Text.RegularExpressions;
using AI.HumanCollaboration.Abstractions.Common;
using AI.HumanCollaboration.Abstractions.Models;

namespace AI.HumanCollaboration.Core.Common;

public sealed record RenderedPrompt(string SystemPrompt, string UserPrompt, IReadOnlyDictionary<string, string> Variables);

/// <summary>Builds a role/system prompt and a user prompt from a task definition plus task input.</summary>
public sealed class PromptRenderer
{
    private static readonly Regex Placeholder = new(@"\$\{([A-Za-z0-9_.\-]+)\}", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static RenderedPrompt Render(TaskDefinition definition, TaskRecord task)
    {
        var variables = BuildVariables(definition, task);
        var prompt = definition.Prompt;
        var systemTemplate = string.IsNullOrWhiteSpace(prompt.SystemTemplate)
            ? BuildDefaultSystemTemplate(prompt)
            : prompt.SystemTemplate;

        var system = Replace(systemTemplate, variables);
        var user = Replace(string.IsNullOrWhiteSpace(prompt.UserTemplate)
            ? "当前任务：${TaskDescription}\n项目背景：${ProjectContext}\n待处理输入：${InputContent}"
            : prompt.UserTemplate, variables);
        return new RenderedPrompt(system, user, variables);
    }

    public string RenderTemplate(string template, IReadOnlyDictionary<string, string> variables) => Replace(template, variables);

    public static IReadOnlyDictionary<string, string> BuildVariables(TaskDefinition definition, TaskRecord task)
    {
        var variables = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["TaskId"] = task.TaskId.ToString("D"),
            ["TaskName"] = task.TaskName,
            ["TaskDescription"] = string.IsNullOrWhiteSpace(definition.Description) ? task.TaskName : $"{task.TaskName}\n{definition.Description}",
            ["TaskType"] = task.TaskType,
            ["ProjectContext"] = Beautify(task.BusinessContextJson) ?? "（未提供）",
            ["InputContent"] = Beautify(task.InputSnapshotJson) ?? "{}",
            ["Role"] = definition.Prompt.Role,
            ["Objective"] = definition.Prompt.Objective,
            ["Background"] = definition.Prompt.Background,
            ["Principles"] = definition.Prompt.Principles,
            ["Steps"] = definition.Prompt.Steps,
            ["Constraints"] = definition.Prompt.Constraints,
            ["OutputRequirements"] = definition.Prompt.OutputRequirements,
            ["SupplementaryPrompt"] = definition.Prompt.SupplementaryPrompt,
        };

        if (TryParse(task.InputSnapshotJson, out var input) && input.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in input.EnumerateObject())
            {
                variables[$"Input.{property.Name}"] = property.Value.ValueKind == JsonValueKind.String
                    ? property.Value.GetString() ?? string.Empty
                    : property.Value.GetRawText();
            }
        }

        if (TryParse(task.BusinessContextJson, out var context) && context.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in context.EnumerateObject())
            {
                variables[$"Context.{property.Name}"] = property.Value.ValueKind == JsonValueKind.String
                    ? property.Value.GetString() ?? string.Empty
                    : property.Value.GetRawText();
            }
        }

        // Prompt sections are themselves templates (e.g. Objective="分析 ${TaskName}").
        // Expand those references before they are used by SystemTemplate/UserTemplate.
        foreach (var key in new[] { "Role", "Objective", "Background", "Principles", "Steps", "Constraints", "OutputRequirements", "SupplementaryPrompt" })
        {
            variables[key] = Replace(variables[key], variables);
        }

        return variables;
    }

    private static string BuildDefaultSystemTemplate(PromptDefinition prompt) => $$"""
        {{prompt.Role}}

        【任务目标】
        {{prompt.Objective}}
        【背景信息】
        {{prompt.Background}}
        【分析原则】
        {{prompt.Principles}}
        【执行步骤】
        {{prompt.Steps}}
        【约束条件】
        {{prompt.Constraints}}
        【输出要求】
        {{prompt.OutputRequirements}}
        【任务专属补充】
        {{prompt.SupplementaryPrompt}}
        """;

    private static string Replace(string template, IReadOnlyDictionary<string, string> variables) =>
        Placeholder.Replace(template, match => variables.TryGetValue(match.Groups[1].Value, out var value) ? value : match.Value);

    private static string? Beautify(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            return JsonSerializer.Serialize(document.RootElement, new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            });
        }
        catch (JsonException)
        {
            return json;
        }
    }

    private static bool TryParse(string? json, out JsonElement element)
    {
        element = default;
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            element = document.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
