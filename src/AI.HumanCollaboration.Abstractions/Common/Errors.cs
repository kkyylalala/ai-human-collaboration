namespace AI.HumanCollaboration.Abstractions.Common;

/// <summary>Base exception for expected engine/framework failures. Code is stable for UI/tests.</summary>
public class AiCollaborationException : Exception
{
    public string Code { get; }

    public AiCollaborationException(string code, string message, Exception? inner = null)
        : base(message, inner)
    {
        Code = code;
    }
}

public sealed class TaskStateException : AiCollaborationException
{
    public TaskStateException(string message) : base("TaskStateError", message) { }
}

public sealed class TaskCreationDeniedException : AiCollaborationException
{
    public TaskCreationDeniedException(string message) : base("TaskCreationDenied", message) { }
}

public sealed class TaskDefinitionException : AiCollaborationException
{
    public TaskDefinitionException(string message, Exception? inner = null) : base("TaskDefinitionError", message, inner) { }
}

public sealed class ModelConfigurationException : AiCollaborationException
{
    public ModelConfigurationException(string message, Exception? inner = null) : base("ModelConfigurationError", message, inner) { }
}

public sealed class ModelProviderException : AiCollaborationException
{
    public int? StatusCode { get; }
    public bool IsNetworkError { get; }
    public ModelProviderErrorCategory Category { get; }

    public ModelProviderException(
        string message,
        int? statusCode = null,
        bool isNetworkError = false,
        Exception? inner = null,
        ModelProviderErrorCategory category = ModelProviderErrorCategory.Unknown)
        : base("ModelProviderError", message, inner)
    {
        StatusCode = statusCode;
        IsNetworkError = isNetworkError;
        Category = category;
    }
}

public sealed class ModelTimeoutException : AiCollaborationException
{
    public ModelTimeoutException(string message, Exception? inner = null) : base("ModelTimeout", message, inner) { }
}

public sealed class ModelOutputFormatException : AiCollaborationException
{
    public ModelOutputFormatException(string message, Exception? inner = null) : base("ModelOutputFormatError", message, inner) { }
}

public sealed class ToolValidationException : AiCollaborationException
{
    public ToolValidationException(string message) : base("ToolArgumentValidationError", message) { }
}

public sealed class ToolAuthorizationException : AiCollaborationException
{
    public ToolAuthorizationException(string message) : base("ToolAuthorizationError", message) { }
}

public sealed class ToolExecutionException : AiCollaborationException
{
    public ToolExecutionException(string message, Exception? inner = null) : base("ToolExecutionError", message, inner) { }
}

public sealed class InteractionValidationException : AiCollaborationException
{
    public InteractionValidationException(string message) : base("InteractionValidationError", message) { }
}

public sealed class InteractionExpiredException : AiCollaborationException
{
    public InteractionExpiredException(string message) : base("InteractionExpired", message) { }
}

public sealed class PersistenceException : AiCollaborationException
{
    public PersistenceException(string message, Exception? inner = null) : base("PersistenceError", message, inner) { }
}

public sealed class TaskRecoveryException : AiCollaborationException
{
    public TaskRecoveryException(string message) : base("TaskRecoveryError", message) { }
}

public sealed class TaskSuspendedException : Exception
{
    public Guid TaskId { get; }
    public InteractionStatus WaitingStatus { get; }

    public TaskSuspendedException(Guid taskId, InteractionStatus waitingStatus)
        : base($"Task {taskId} is waiting for user interaction ({waitingStatus}).")
    {
        TaskId = taskId;
        WaitingStatus = waitingStatus;
    }
}

/// <summary>Execution should stop without being treated as an engine failure (e.g. output validation after a retry).</summary>
public sealed class TaskExecutionException : AiCollaborationException
{
    public TaskExecutionException(string message, Exception? inner = null) : base("TaskExecutionError", message, inner) { }
}
