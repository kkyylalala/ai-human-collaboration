using System.Text.Json;
using AI.HumanCollaboration.Abstractions.Common;

namespace AI.HumanCollaboration.Abstractions.Models;

public sealed record ChatMessage
{
    public MessageRole Role { get; init; }
    public string Content { get; init; } = string.Empty;
    /// <summary>Optional structured multimodal parts. When non-empty, adapters use these instead of Content.</summary>
    public IReadOnlyList<ModelContentPart> ContentParts { get; init; } = [];
    /// <summary>Tool call id for a MessageRole.Tool message.</summary>
    public string? ToolCallId { get; init; }
    public IReadOnlyList<ModelToolCall> ToolCalls { get; init; } = [];
}

public sealed record ModelContentPart
{
    public ModelInputType Type { get; init; } = ModelInputType.Text;
    public string Text { get; init; } = string.Empty;
    public string? Uri { get; init; }
    public string? MediaType { get; init; }
    public string? FileName { get; init; }
}

public sealed record ModelToolCall
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string ArgumentsJson { get; init; } = "{}";
}

public sealed record ModelToolDefinition
{
    public string Name { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string ParametersSchemaJson { get; init; } = "{}";
}

public sealed record ModelRequest
{
    public string ModelName { get; init; } = string.Empty;
    /// <summary>
    /// Stable session identifier for this task's model calls. Engine-driven tasks use the persisted
    /// task id; standalone connection tests use a short-lived generated identifier.
    /// </summary>
    public string? SessionId { get; init; }
    public IReadOnlyList<ChatMessage> Messages { get; init; } = [];
    public double? Temperature { get; init; }
    public double? TopP { get; init; }
    public int? MaxTokens { get; init; }
    public ModelOutputFormat OutputFormat { get; init; } = ModelOutputFormat.Text;
    public string? JsonSchema { get; init; }
    public ReasoningLevel? ReasoningLevel { get; init; }
    public IReadOnlyList<ModelToolDefinition> Tools { get; init; } = [];
}

public sealed record ModelUsage
{
    public int PromptTokens { get; init; }
    public int CompletionTokens { get; init; }
    public int TotalTokens { get; init; }
}

public sealed record ModelResponse
{
    public string Content { get; init; } = string.Empty;
    public JsonElement? StructuredContent { get; init; }
    public ModelUsage Usage { get; init; } = new();
    public string FinishReason { get; init; } = string.Empty;
    public string? ResponseId { get; init; }
    public IReadOnlyList<ModelToolCall> ToolCalls { get; init; } = [];
}

public sealed record ModelStreamChunk
{
    public string? ContentDelta { get; init; }
    public string? FinishReason { get; init; }
    public ModelUsage? Usage { get; init; }
    public bool IsCompleted { get; init; }
}

public sealed record ModelProviderSelection
{
    public string ProfileName { get; init; } = string.Empty;
    public string ProfileDisplayName { get; init; } = string.Empty;
    public string? ProfileVersion { get; init; }
    public string? ProfileSnapshotJson { get; init; }
    public IModelProvider Provider { get; init; } = default!;
    public string ModelName { get; init; } = string.Empty;
    public double? Temperature { get; init; }
    public int? MaxTokens { get; init; }
    public string? ModelId { get; init; }
    public string? ProviderId { get; init; }
    public string? ProviderDisplayName { get; init; }
    public ModelApiProtocol? Protocol { get; init; }
    public string? BaseUrl { get; init; }
    public ReasoningLevel? ReasoningLevel { get; init; }
    public ModelReasoningMapping? ReasoningMapping { get; init; }
    public ModelCapabilities? Capabilities { get; init; }
    public ModelParameters? ModelParameters { get; init; }
}

/// <summary>
/// Non-secret snapshot of a resolved model profile configuration. API keys are intentionally
/// absent; credentials remain resolved at call time by the profile resolver.
/// </summary>
public sealed record ModelProfileSnapshot
{
    public string ProfileId { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public string Provider { get; init; } = string.Empty;
    public string Model { get; init; } = string.Empty;
    public string Endpoint { get; init; } = string.Empty;
    public string ApiKeyEnvironmentVariable { get; init; } = string.Empty;
    public double? Temperature { get; init; }
    public int? MaxTokens { get; init; }
    public int TimeoutSeconds { get; init; } = 120;
    public bool UseResponseFormat { get; init; } = true;

    // Provider/Model two-level snapshot fields. Defaults keep legacy snapshots readable.
    public string? ModelId { get; init; }
    public string? ProviderId { get; init; }
    public string? ProviderName { get; init; }
    public string? Protocol { get; init; }
    public string? BaseUrl { get; init; }
    public string? ReasoningLevel { get; init; }
    public ModelReasoningMapping? ReasoningMapping { get; init; }
    public ModelReasoningConfiguration? ReasoningConfiguration { get; init; }
    public ModelCapabilities? Capabilities { get; init; }
    public ModelParameters? ModelParameters { get; init; }
    /// <summary>
    /// Provider-owned custom header configuration captured with the task. Dynamic SessionId
    /// headers contain no resolved session value; it is generated from the task at call time.
    /// </summary>
    public IReadOnlyList<ModelRequestHeader>? CustomHeaders { get; init; }
    public int ProviderVersion { get; init; }
    public int ConfigurationVersion { get; init; }
    public DateTime? SnapshotTime { get; init; }
}

public sealed record ModelParameters
{
    public double? Temperature { get; init; }
    public int? MaxTokens { get; init; }
    public double? TopP { get; init; }
}

public sealed record ModelReasoningMapping
{
    public ReasoningLevel Level { get; init; }
    public string ParameterName { get; init; } = string.Empty;
    public ReasoningParameterLocation Location { get; init; } = ReasoningParameterLocation.RequestBody;
    public ReasoningValueType ValueType { get; init; } = ReasoningValueType.String;
    public string ParameterValue { get; init; } = string.Empty;
    public bool IsConfirmed { get; init; }
}

public sealed record ModelReasoningConfiguration
{
    public ModelCapabilityStatus SupportStatus { get; init; } = ModelCapabilityStatus.Unknown;
    public bool MappingConfirmed { get; init; }
    public IReadOnlyList<ModelReasoningMapping> Levels { get; init; } = [];

    public ModelReasoningMapping? FindMapping(ReasoningLevel level) =>
        Levels.FirstOrDefault(mapping => mapping.Level == level);

    /// <summary>
    /// Returns the mapping that may be sent for the selected level. Off with no confirmed explicit
    /// mapping always returns null (omit the parameter). Non-Off invalid selections throw so that
    /// an unconfirmed or incomplete mapping can never silently become an API parameter.
    /// </summary>
    public ModelReasoningMapping? ResolveMapping(ReasoningLevel level)
    {
        if (level == ReasoningLevel.Off && SupportStatus != ModelCapabilityStatus.Supported)
        {
            return null;
        }

        var mapping = FindMapping(level);
        if (level == ReasoningLevel.Off)
        {
            return MappingConfirmed && mapping is { IsConfirmed: true, ParameterName.Length: > 0 }
                ? mapping
                : null;
        }

        if (SupportStatus == ModelCapabilityStatus.Unknown)
        {
            throw new ModelConfigurationException("当前模型的推理能力尚未确认，请先在 设置 → AI 模型 中确认推理能力与参数映射。");
        }

        if (SupportStatus != ModelCapabilityStatus.Supported)
        {
            throw new ModelConfigurationException("当前模型不支持推理等级，不能发送推理参数。");
        }

        if (!MappingConfirmed)
        {
            throw new ModelConfigurationException("当前模型的推理等级参数映射尚未确认，请先在 设置 → AI 模型 中确认映射。");
        }

        if (mapping is null)
        {
            throw new ModelConfigurationException($"当前模型未配置推理等级 {level} 的参数映射。");
        }

        if (!mapping.IsConfirmed)
        {
            throw new ModelConfigurationException($"推理等级 {level} 的参数映射尚未确认。");
        }

        if (string.IsNullOrWhiteSpace(mapping.ParameterName))
        {
            throw new ModelConfigurationException($"推理等级 {level} 缺少 API 参数名称。");
        }

        if (mapping.ValueType == ReasoningValueType.Json)
        {
            try
            {
                using var _ = JsonDocument.Parse(mapping.ParameterValue);
            }
            catch (JsonException)
            {
                throw new ModelConfigurationException($"推理等级 {level} 的 JSON 参数值无效。");
            }
        }

        return mapping;
    }
}

public sealed record ModelCapabilities
{
    public ModelCapabilityStatus TextInput { get; init; } = ModelCapabilityStatus.Unknown;
    public ModelCapabilityStatus ImageInput { get; init; } = ModelCapabilityStatus.Unknown;
    public ModelCapabilityStatus FileInput { get; init; } = ModelCapabilityStatus.Unknown;
    public ModelCapabilityStatus Streaming { get; init; } = ModelCapabilityStatus.Unknown;
    public ModelCapabilityStatus JsonOutput { get; init; } = ModelCapabilityStatus.Unknown;
    public ModelCapabilityStatus ToolCalling { get; init; } = ModelCapabilityStatus.Unknown;
    public ModelCapabilityStatus Reasoning { get; init; } = ModelCapabilityStatus.Unknown;
}

public interface IModelProvider
{
    string ProviderId { get; }

    Task<ModelResponse> GenerateAsync(ModelRequest request, CancellationToken cancellationToken);
}

/// <summary>Optional capability; callers should only use it when the provider implements this interface.</summary>
public interface IModelStreamingProvider : IModelProvider
{
    IAsyncEnumerable<ModelStreamChunk> GenerateStreamAsync(ModelRequest request, CancellationToken cancellationToken);
}

public interface IModelProviderResolver
{
    IReadOnlyCollection<string> ProfileNames { get; }

    /// <summary>Configured default profile used when callers omit a profile (including the UI initial selection).</summary>
    string DefaultProfileName { get; }

    ModelProviderSelection Resolve(string? profileName = null);
}

/// <summary>
/// Optional resolver extension for task-level reasoning selection. Implementations validate the
/// model capability and mapping and include the resolved mapping in the returned selection.
/// </summary>
public interface IModelProviderReasoningResolver : IModelProviderResolver
{
    ModelProviderSelection Resolve(string? profileName, ReasoningLevel? reasoningLevel);
}

/// <summary>Optional resolver capability: rebuild a provider from the task's frozen profile snapshot.</summary>
public interface IModelProviderSnapshotResolver
{
    ModelProviderSelection ResolveSnapshot(string profileName, string? profileVersion, string? snapshotJson);
}

public sealed record ModelCallRecord
{
    public Guid ModelCallId { get; init; }
    public Guid TaskId { get; init; }
    public string ProviderId { get; init; } = string.Empty;
    public string ModelName { get; init; } = string.Empty;
    public string? ProfileName { get; init; }
    public string? ProfileVersion { get; init; }
    public string? ProfileSnapshotJson { get; init; }
    public string RequestJson { get; init; } = "{}";
    public string? ResponseContent { get; init; }
    public ModelUsage Usage { get; init; } = new();
    public ModelCallStatus Status { get; init; } = ModelCallStatus.Running;
    public DateTime StartedTime { get; init; }
    public DateTime? CompletedTime { get; init; }
    public long DurationMs { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public string? ModelId { get; init; }
    public string? ProviderName { get; init; }
    public ModelApiProtocol? Protocol { get; init; }
    public ReasoningLevel? ReasoningLevel { get; init; }
}
