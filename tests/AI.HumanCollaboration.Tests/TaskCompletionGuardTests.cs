using System.Text.Json;
using AI.HumanCollaboration.Abstractions.Common;
using AI.HumanCollaboration.Abstractions.Contracts;
using AI.HumanCollaboration.Abstractions.Models;
using AI.HumanCollaboration.Core.TaskExecution;
using Xunit;

namespace AI.HumanCollaboration.Tests;

public sealed class TaskCompletionGuardTests
{
    [Fact]
    public async Task ExecutorCannotCompleteWhilePendingInteractionExists()
    {
        await using var host = await TestEngineHost.CreateAsync();
        var tasks = host.Get<ITaskManager>();
        var engine = Assert.IsType<TaskEngine>(tasks);
        var store = host.Get<ITaskStore>();
        var interactions = host.Get<IInteractionService>();
        const string taskType = "tests.pending-interaction-guard";

        host.Get<ITaskDefinitionCatalog>().Register(new TaskDefinition
        {
            DefinitionId = "tests.pending-interaction-guard.v1",
            TaskType = taskType,
            TaskName = "待处理交互完成判定测试",
            Version = "1.0.0",
            InteractionPolicy = new InteractionPolicy
            {
                AllowModelQuestions = true,
                MaxQuestionsPerRun = 5,
            },
        });
        host.Get<ITaskExecutorRegistry>().Register(new PendingInteractionBeforeCompletedExecutor(engine, store));

        var created = await tasks.CreateTaskAsync(new CreateTaskRequest
        {
            TaskType = taskType,
            TaskName = "guard test",
            Input = JsonSerializer.SerializeToElement(new { goal = "test" }, JsonDefaults.Options),
        });
        var finished = await tasks.StartAsync(created.TaskId);

        Assert.Equal(TaskStatus.Failed, finished.Status);
        Assert.Null(finished.PendingInteractionId);
        Assert.NotNull(finished.Error);
        Assert.Equal("TaskExecutionError", finished.Error!.Code);
        Assert.Contains("待处理", finished.Error.Message, StringComparison.Ordinal);
        Assert.Empty(await interactions.GetPendingAsync(created.TaskId));
        Assert.Empty(await tasks.GetArtifactsAsync(created.TaskId));
        var history = await interactions.GetHistoryAsync(created.TaskId);
        var interaction = Assert.Single(history);
        Assert.Equal(InteractionStatus.Cancelled, interaction.Status);
    }

    private sealed class PendingInteractionBeforeCompletedExecutor(TaskEngine engine, ITaskStore store) : ITaskExecutor
    {
        private const string TestTaskType = "tests.pending-interaction-guard";

        public string TaskType => TestTaskType;

        public async Task<TaskResult> ExecuteAsync(ITaskExecutionContext context, CancellationToken cancellationToken)
        {
            var interaction = await engine.SuspendForInteractionAsync(
                context.Task,
                new InteractionRequestDraft
                {
                    Key = "guard:interaction",
                    Title = "仍待回答的问题",
                    Description = "该交互未回答前任务不能被标记为完成。",
                    Type = InteractionType.TextInput,
                    Required = true,
                },
                "guard:interaction",
                cancellationToken).ConfigureAwait(false);
            var current = await store.GetTaskAsync(context.TaskId, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("task missing");
            await store.SaveTaskAsync(
                current with { Status = TaskStatus.Running, PendingInteractionId = interaction.InteractionId },
                isNew: false,
                cancellationToken).ConfigureAwait(false);
            return new TaskResult
            {
                TaskId = context.TaskId,
                TaskType = TestTaskType,
                Status = TaskStatus.Completed,
                Summary = "executor 错误地返回了 Completed",
            };
        }
    }
}
