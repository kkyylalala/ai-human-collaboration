using AI.HumanCollaboration.Abstractions.Common;

namespace AI.HumanCollaboration.Core.TaskManagement;

/// <summary>Explicit task lifecycle transitions. No other component changes status without passing here.</summary>
public static class TaskStateMachine
{
    private static readonly IReadOnlyDictionary<TaskStatus, TaskStatus[]> Allowed = new Dictionary<TaskStatus, TaskStatus[]>
    {
        [TaskStatus.Created] = [TaskStatus.Pending, TaskStatus.Cancelled],
        [TaskStatus.Pending] = [TaskStatus.Running, TaskStatus.Paused, TaskStatus.Cancelled],
        [TaskStatus.Running] =
        [
            TaskStatus.WaitingForUser,
            TaskStatus.WaitingForApproval,
            TaskStatus.Paused,
            TaskStatus.Completed,
            TaskStatus.Failed,
            TaskStatus.Cancelled,
        ],
        [TaskStatus.WaitingForUser] = [TaskStatus.Running, TaskStatus.Cancelled],
        [TaskStatus.WaitingForApproval] = [TaskStatus.Running, TaskStatus.Cancelled],
        [TaskStatus.Paused] = [TaskStatus.Running, TaskStatus.Cancelled],
        [TaskStatus.Completed] = [],
        [TaskStatus.Failed] = [],
        [TaskStatus.Cancelled] = [],
    };

    public static bool CanTransition(TaskStatus from, TaskStatus to) =>
        from == to || (Allowed.TryGetValue(from, out var next) && next.Contains(to));

    public static void EnsureTransition(TaskStatus from, TaskStatus to)
    {
        if (!CanTransition(from, to))
        {
            throw new TaskStateException($"非法的任务状态流转：{from} -> {to}。");
        }
    }

    public static IReadOnlyList<TaskStatus> GetAllowedNext(TaskStatus from) =>
        Allowed.TryGetValue(from, out var next) ? next : [];

    public static bool IsTerminal(TaskStatus status) =>
        status is TaskStatus.Completed or TaskStatus.Failed or TaskStatus.Cancelled;
}
