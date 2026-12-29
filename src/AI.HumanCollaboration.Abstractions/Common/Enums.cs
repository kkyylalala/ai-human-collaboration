namespace AI.HumanCollaboration.Abstractions.Common;

public enum TaskStatus
{
    Created,
    Pending,
    Running,
    WaitingForUser,
    WaitingForApproval,
    Paused,
    Completed,
    Failed,
    Cancelled,
}

public enum TaskSourceType
{
    User,
    BusinessModule,
}

public enum ModelSelectionPolicyMode
{
    UseGlobalDefault,
    Fixed,
    Selectable,
}

public enum MessageRole
{
    System,
    User,
    Assistant,
    Tool,
}

public enum MessageType
{
    Text,
    ToolCall,
    ToolResult,
    InteractionRequest,
    InteractionResponse,
    Status,
    Error,
}

public enum InteractionType
{
    TextInput,
    SingleChoice,
    MultipleChoice,
    Confirmation,
    Approval,
    Form,
}

public enum InteractionStatus
{
    Pending,
    Answered,
    Approved,
    Rejected,
    Cancelled,
    Expired,
}

public enum FormFieldType
{
    Text,
    Number,
    Select,
    SingleChoice,
    MultipleChoice,
    Date,
    DateTime,
}

public enum ToolPermission
{
    ReadOnly,
    Write,
    HighRisk,
}

public enum ToolCallStatus
{
    PendingApproval,
    Running,
    Succeeded,
    Failed,
    Denied,
    Cancelled,
}

public enum ArtifactType
{
    Text,
    Json,
    File,
    Report,
    StructuredData,
    ExternalReference,
}

public enum ModelCallStatus
{
    Pending,
    Running,
    Succeeded,
    Failed,
    Cancelled,
}

public enum ModelOutputFormat
{
    Text,
    JsonObject,
}

/// <summary>API protocol family of a model provider. Protocol details are owned by adapters.</summary>
public enum ModelApiProtocol
{
    OpenAiChatCompletions,
    OpenAiResponses,
    AnthropicMessages,
    GoogleGemini,
}

/// <summary>Application-wide normalized reasoning levels. Off means "do not send a reasoning parameter" unless an explicit Off mapping is configured.</summary>
public enum ReasoningLevel
{
    Off,
    Low,
    High,
    Max,
}

public enum ModelCapabilityStatus
{
    Unknown,
    Supported,
    Unsupported,
}

public enum ModelInputType
{
    Text,
    Image,
    File,
}

public enum ReasoningParameterLocation
{
    RequestBody,
    QueryString,
}

public enum ReasoningValueType
{
    String,
    Number,
    Boolean,
    Json,
}

public enum ModelProviderErrorCategory
{
    Unknown,
    Network,
    Dns,
    Authentication,
    Endpoint,
    ModelNotFound,
    ProtocolMismatch,
    ParameterUnsupported,
    ParameterFormat,
    Timeout,
    TokenLimit,
    RateLimit,
    ServerError,
}
