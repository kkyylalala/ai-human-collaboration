using AI.HumanCollaboration.Abstractions.Contracts;
using AI.HumanCollaboration.Abstractions.Models;

namespace AI.HumanCollaboration.Core.TaskManagement;

/// <summary>Compatibility default: standalone consumers are not restricted unless they replace this policy.</summary>
public sealed class AllowAllTaskCreationPolicy : ITaskCreationPolicy
{
    public ValueTask AuthorizeAsync(CreateTaskRequest request, CancellationToken cancellationToken = default) =>
        ValueTask.CompletedTask;
}
