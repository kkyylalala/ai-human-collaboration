using System.Text.Json;
using AI.HumanCollaboration.Abstractions.Common;

namespace AI.HumanCollaboration.Abstractions.Models;

public sealed class ToolArguments
{
    public JsonElement Json { get; }

    public ToolArguments(JsonElement json) => Json = json.Clone();

    public static ToolArguments FromJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        return new ToolArguments(document.RootElement);
    }
}

public sealed record ToolExecutionContext
{
    public Guid TaskId { get; init; }
    public string TaskType { get; init; } = string.Empty;
    public string? RunId { get; init; }
}

public sealed record ToolResult
{
    public bool Success { get; init; }
    public string Summary { get; init; } = string.Empty;
    public JsonElement? Data { get; init; }
    public string? Error { get; init; }

    public static ToolResult Succeeded(string summary, JsonElement data) =>
        new() { Success = true, Summary = summary, Data = data };

    public static ToolResult Failed(string error, string summary = "") =>
        new() { Success = false, Error = error, Summary = summary };
}

public interface ITool
{
    string ToolId { get; }
    string Name { get; }
    string Description { get; }
    ToolPermission Permission { get; }
    /// <summary>JSON Schema object for arguments, used for validation and exposed to planners.</summary>
    string ParametersSchemaJson { get; }

    Task<ToolResult> ExecuteAsync(
        ToolArguments arguments,
        ToolExecutionContext context,
        CancellationToken cancellationToken);
}

public sealed record ToolCallRecord
{
    public Guid ToolCallId { get; init; }
    public Guid TaskId { get; init; }
    public string StepKey { get; init; } = string.Empty;
    public string ToolId { get; init; } = string.Empty;
    public string ToolName { get; init; } = string.Empty;
    public ToolPermission Permission { get; init; }
    public string ArgumentsJson { get; init; } = "{}";
    public ToolCallStatus Status { get; init; } = ToolCallStatus.Running;
    public DateTime StartedTime { get; init; }
    public DateTime? CompletedTime { get; init; }
    public string? ResultJson { get; init; }
    public string? Summary { get; init; }
    public string? Error { get; init; }
    public Guid? ApprovalInteractionId { get; init; }
    public bool WasApproved { get; init; }
}

public sealed record ToolInvocationResult
{
    public Guid ToolCallId { get; init; }
    public ToolCallStatus Status { get; init; }
    public bool Success => Status == ToolCallStatus.Succeeded;
    public string? Summary { get; init; }
    public JsonElement? Data { get; init; }
    public string? Error { get; init; }
    public bool WasApproved { get; init; }
    public Guid? ApprovalInteractionId { get; init; }
}
