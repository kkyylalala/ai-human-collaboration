using System.Text.Json;
using AI.HumanCollaboration.Abstractions.Common;
using AI.HumanCollaboration.Abstractions.Contracts;
using AI.HumanCollaboration.Abstractions.Models;
using AI.HumanCollaboration.Examples;
using AI.HumanCollaboration.Examples.ModelProviders;
using AI.HumanCollaboration.Examples.TaskDefinitions;
using AI.HumanCollaboration.Examples.Tools;
using AI.HumanCollaboration.Infrastructure.Storage;
using Xunit;

namespace AI.HumanCollaboration.Tests;

public sealed class TaskFlowTests
{
    [Fact]
    public async Task RequirementImport_MultipleTurnsStayOnSameTask_AndPersistResultAcrossRestart()
    {
        await using var host = await TestEngineHost.CreateAsync();
        var tasks = host.Get<ITaskManager>();
        var interactions = host.Get<IInteractionService>();
        var businessContext = JsonSerializer.SerializeToElement(new { project = "VCU", owner = "需求测试组" }, JsonDefaults.Options);
        var created = await tasks.CreateTaskAsync(new CreateTaskRequest
        {
            TaskType = ExampleTaskTypes.RequirementImport,
            TaskName = "需求导入多轮验证",
            Input = TestEngineHost.RequirementInput(),
            BusinessContext = businessContext,
        });
        var taskId = created.TaskId;
        Assert.Equal(TaskStatus.Created, created.Task.Status);
        Assert.Equal("requirement-import.v1", created.Task.TaskDefinitionId);

        var waiting = await tasks.StartAsync(taskId);
        Assert.Equal(TaskStatus.WaitingForUser, waiting.Status);
        var pending = Assert.Single(await interactions.GetPendingAsync(taskId));
        Assert.Equal(InteractionType.SingleChoice, pending.Type);
        Assert.Contains("CAN", pending.Title);
        Assert.NotEmpty(pending.Options);
        Assert.Contains("requirements-input.docx", waiting.InputSnapshotJson);
        Assert.Contains("需求测试组", waiting.BusinessContextJson);
        Assert.Contains("requirement-import.v1", waiting.DefinitionSnapshotJson);

        var toolCalls = await tasks.GetToolCallsAsync(taskId);
        var documentCall = Assert.Single(toolCalls);
        Assert.Equal(ExampleToolIds.DocumentRead, documentCall.ToolId);
        Assert.Equal(ToolCallStatus.Succeeded, documentCall.Status);
        Assert.Contains("电池热管理控制器需求说明", documentCall.ResultJson);
        Assert.Single(await tasks.GetModelCallsAsync(taskId));
        Assert.Contains((await tasks.GetMessagesAsync(taskId)), message => message.Type == MessageType.InteractionRequest);

        var firstAnswer = await interactions.SubmitAsync(new InteractionSubmission
        {
            InteractionId = pending.InteractionId,
            Response = InteractionResponse.ForChoice("500k"),
        });
        Assert.Equal(InteractionStatus.Answered, firstAnswer.Status);
        var afterFirst = await tasks.GetTaskAsync(taskId);
        Assert.NotNull(afterFirst);
        Assert.Equal(TaskStatus.WaitingForUser, afterFirst!.Status);
        var secondPending = Assert.Single(await interactions.GetPendingAsync(taskId));
        Assert.Equal(InteractionType.TextInput, secondPending.Type);
        Assert.Contains("初始值", secondPending.Title);
        Assert.NotEqual(pending.InteractionId, secondPending.InteractionId);

        var secondAnswer = await interactions.SubmitAsync(new InteractionSubmission
        {
            InteractionId = secondPending.InteractionId,
            Response = InteractionResponse.ForText("初始化输出0%，传感器无效时请求为0%并禁止驱动。"),
        });
        Assert.Equal(InteractionStatus.Answered, secondAnswer.Status);

        var formPending = Assert.Single(await interactions.GetPendingAsync(taskId));
        Assert.Equal(InteractionType.Form, formPending.Type);
        Assert.Equal(4, formPending.Fields.Count);
        Assert.Contains(formPending.Fields, field => field.Id == "max_temperature" && field.Type == FormFieldType.Number && field.Required);
        Assert.Contains(formPending.Fields, field => field.Id == "safety_level" && field.Type == FormFieldType.SingleChoice);
        Assert.Contains(formPending.Fields, field => field.Id == "recovery_conditions" && field.Type == FormFieldType.MultipleChoice);
        Assert.Contains(formPending.Fields, field => field.Id == "planned_validation_date" && field.Type == FormFieldType.Date && !field.Required);
        var formValues = new Dictionary<string, JsonElement>
        {
            ["max_temperature"] = JsonSerializer.SerializeToElement(55.5),
            ["safety_level"] = JsonSerializer.SerializeToElement("ASIL_B"),
            ["recovery_conditions"] = JsonSerializer.SerializeToElement(new[] { "feedback_debounced", "upper_reset" }),
            ["planned_validation_date"] = JsonSerializer.SerializeToElement("2027-01-15"),
        };
        await interactions.SubmitAsync(new InteractionSubmission { InteractionId = formPending.InteractionId, Response = InteractionResponse.ForForm(formValues) });
        var multiplePending = Assert.Single(await interactions.GetPendingAsync(taskId));
        Assert.Equal(InteractionType.MultipleChoice, multiplePending.Type);
        await interactions.SubmitAsync(new InteractionSubmission
        {
            InteractionId = multiplePending.InteractionId,
            Response = InteractionResponse.ForChoices("thermal", "diagnostic"),
        });

        var completed = await tasks.GetTaskAsync(taskId);
        Assert.NotNull(completed);
        Assert.Equal(TaskStatus.Completed, completed!.Status);
        Assert.Equal(taskId, completed.TaskId);
        Assert.NotNull(completed.Result);
        Assert.Equal(TaskStatus.Completed, completed.Result!.Status);
        Assert.Contains("2 条候选需求", completed.Result.Summary);
        Assert.Contains("初始化输出0%", completed.Result.StructuredResultJson);
        Assert.Equal(2, completed.Result.Artifacts.Count);
        Assert.Contains(completed.Result.Artifacts, artifact => artifact.Name == "candidate-requirements.json" && artifact.Type == ArtifactType.StructuredData);
        Assert.Contains(completed.Result.Artifacts, artifact => artifact.Name == "候选需求报告.md" && artifact.Type == ArtifactType.Report);

        Assert.Equal(2, (await tasks.GetModelCallsAsync(taskId)).Count);
        Assert.Single(await tasks.GetToolCallsAsync(taskId));
        Assert.Empty(await interactions.GetPendingAsync(taskId));
        var history = await interactions.GetHistoryAsync(taskId);
        Assert.Equal(4, history.Count);
        Assert.All(history, item => Assert.Equal(InteractionStatus.Answered, item.Status));
        var messages = await tasks.GetMessagesAsync(taskId);
        Assert.Contains(messages, message => message.Type == MessageType.InteractionResponse && message.Content.Contains("500 kbps"));
        Assert.Contains(messages, message => message.Type == MessageType.InteractionResponse && message.Content.Contains("初始化输出0%"));
        Assert.Contains(messages, message => message.Type == MessageType.InteractionResponse && message.Content.Contains("ASIL B"));
        Assert.Contains(messages, message => message.Type == MessageType.InteractionResponse && message.Content.Contains("热管理"));
        Assert.Equal(1, (await tasks.QueryTasksAsync()).Count);

        await host.ReopenAsync();
        var reopenedTasks = host.Get<ITaskManager>();
        var reopenedInteractions = host.Get<IInteractionService>();
        var reloaded = await reopenedTasks.GetTaskAsync(taskId);
        Assert.NotNull(reloaded);
        Assert.Equal(TaskStatus.Completed, reloaded!.Status);
        Assert.Equal("需求导入多轮验证", reloaded.TaskName);
        Assert.Equal(2, reloaded.Result!.Artifacts.Count);
        Assert.Equal(messages.Count, (await reopenedTasks.GetMessagesAsync(taskId)).Count);
        Assert.Equal(4, (await reopenedInteractions.GetHistoryAsync(taskId)).Count);
        Assert.Single(await reopenedTasks.QueryTasksAsync());
    }

    [Fact]
    public async Task AiModeling_ConfirmPlan_ApproveHighRiskTool_AndCreateSimulatedFileArtifact()
    {
        await using var host = await TestEngineHost.CreateAsync();
        var tasks = host.Get<ITaskManager>();
        var interactions = host.Get<IInteractionService>();
        var created = await tasks.CreateTaskAsync(new CreateTaskRequest
        {
            TaskType = ExampleTaskTypes.AiModeling,
            TaskName = "建模两阶段审批验证",
            Input = TestEngineHost.ModelingInput(),
        });
        var taskId = created.TaskId;
        var waiting = await tasks.StartAsync(taskId);
        Assert.Equal(TaskStatus.WaitingForUser, waiting.Status);
        var question = Assert.Single(await interactions.GetPendingAsync(taskId));
        Assert.Equal(InteractionType.SingleChoice, question.Type);

        await interactions.SubmitAsync(new InteractionSubmission { InteractionId = question.InteractionId, Response = InteractionResponse.ForChoice("subsystem") });
        var confirmationPending = Assert.Single(await interactions.GetPendingAsync(taskId));
        Assert.Equal(InteractionType.Confirmation, confirmationPending.Type);
        Assert.Equal("确认建模方案", confirmationPending.Title);
        Assert.Contains("建模步骤", confirmationPending.Description);
        Assert.Empty(await tasks.GetToolCallsAsync(taskId));

        await interactions.SubmitAsync(new InteractionSubmission { InteractionId = confirmationPending.InteractionId, Response = InteractionResponse.ForConfirmation(true) });
        var approvalWaiting = await tasks.GetTaskAsync(taskId);
        Assert.Equal(TaskStatus.WaitingForApproval, approvalWaiting!.Status);
        var pendingApproval = Assert.Single(await interactions.GetPendingAsync(taskId));
        Assert.Equal(InteractionType.Approval, pendingApproval.Type);
        Assert.Contains("simulink.adapter", pendingApproval.Description);
        var pendingTool = Assert.Single(await tasks.GetToolCallsAsync(taskId));
        Assert.Equal(ToolCallStatus.PendingApproval, pendingTool.Status);
        Assert.False(pendingTool.WasApproved);
        Assert.Empty(await tasks.GetArtifactsAsync(taskId));

        await interactions.SubmitAsync(new InteractionSubmission { InteractionId = pendingApproval.InteractionId, Response = InteractionResponse.ForConfirmation(true) });
        var completed = await tasks.GetTaskAsync(taskId);
        Assert.NotNull(completed);
        Assert.Equal(TaskStatus.Completed, completed!.Status);
        Assert.Equal(taskId, completed.TaskId);
        var toolCall = Assert.Single(await tasks.GetToolCallsAsync(taskId));
        Assert.Equal(ToolCallStatus.Succeeded, toolCall.Status);
        Assert.True(toolCall.WasApproved);
        Assert.Equal(ToolPermission.HighRisk, toolCall.Permission);
        Assert.Equal(pendingApproval.InteractionId, toolCall.ApprovalInteractionId);
        Assert.NotNull(toolCall.ResultJson);
        Assert.Contains("\"simulated\":true", toolCall.ResultJson);

        var artifacts = await tasks.GetArtifactsAsync(taskId);
        Assert.Equal(3, artifacts.Count);
        var file = Assert.Single(artifacts, artifact => artifact.Type == ArtifactType.File);
        Assert.EndsWith(".simulated-model.json", file.Name);
        Assert.Null(file.Content);
        Assert.NotNull(file.StorageReference);
        var storage = host.Get<IArtifactStorage>();
        var fullPath = storage.ResolvePath(file.StorageReference!);
        Assert.NotNull(fullPath);
        Assert.True(File.Exists(fullPath));
        var fileContent = await File.ReadAllTextAsync(fullPath!);
        Assert.Contains("\"simulated\": true", fileContent);
        Assert.Contains("BatteryThermalController", fileContent);
        Assert.Equal(fileContent, await storage.ReadTextAsync(file.StorageReference!));
        Assert.Contains(artifacts, artifact => artifact.Type == ArtifactType.Report);
        Assert.Contains(artifacts, artifact => artifact.Type == ArtifactType.StructuredData);
        Assert.NotNull(completed.Result);
        Assert.Contains(completed.Result!.Warnings, warning => warning.Contains("模拟"));
        Assert.Equal(2, (await tasks.GetModelCallsAsync(taskId)).Count);
        Assert.Contains(await tasks.GetMessagesAsync(taskId), message => message.Content.Contains("用户回答") == false && message.Type == MessageType.InteractionResponse && message.Content.Contains("批准"));
    }

    [Fact]
    public async Task AiModeling_RejectingHighRiskTool_CancelsWithoutExecutingTool()
    {
        await using var host = await TestEngineHost.CreateAsync();
        var tasks = host.Get<ITaskManager>();
        var interactions = host.Get<IInteractionService>();
        var created = await tasks.CreateTaskAsync(new CreateTaskRequest
        {
            TaskType = ExampleTaskTypes.AiModeling,
            Input = TestEngineHost.ModelingInput(),
        });
        var taskId = created.TaskId;
        await tasks.StartAsync(taskId);
        var question = Assert.Single(await interactions.GetPendingAsync(taskId));
        await interactions.SubmitAsync(new InteractionSubmission { InteractionId = question.InteractionId, Response = InteractionResponse.ForChoice("standalone") });
        var confirmation = Assert.Single(await interactions.GetPendingAsync(taskId));
        await interactions.SubmitAsync(new InteractionSubmission { InteractionId = confirmation.InteractionId, Response = InteractionResponse.ForConfirmation(true) });
        var approval = Assert.Single(await interactions.GetPendingAsync(taskId));
        var rejected = await interactions.SubmitAsync(new InteractionSubmission { InteractionId = approval.InteractionId, Response = InteractionResponse.ForConfirmation(false, "暂不修改模型") });
        Assert.Equal(InteractionStatus.Rejected, rejected.Status);

        var finished = await tasks.GetTaskAsync(taskId);
        Assert.Equal(TaskStatus.Cancelled, finished!.Status);
        var toolCall = Assert.Single(await tasks.GetToolCallsAsync(taskId));
        Assert.Equal(ToolCallStatus.Denied, toolCall.Status);
        Assert.False(toolCall.WasApproved);
        Assert.Null(toolCall.ResultJson);
        Assert.Empty(await tasks.GetArtifactsAsync(taskId));
        Assert.Contains("未执行", finished.Result!.Summary);
        Assert.DoesNotContain(await tasks.GetMessagesAsync(taskId), message => message.Type == MessageType.ToolResult);
        await Assert.ThrowsAsync<InteractionValidationException>(() => interactions.SubmitAsync(new InteractionSubmission
        {
            InteractionId = approval.InteractionId,
            Response = InteractionResponse.ForConfirmation(true),
        }));
    }

    [Fact]
    public async Task AiModeling_RejectingPlan_CancelsBeforeAnyToolCall()
    {
        await using var host = await TestEngineHost.CreateAsync();
        var tasks = host.Get<ITaskManager>();
        var interactions = host.Get<IInteractionService>();
        var created = await tasks.CreateTaskAsync(new CreateTaskRequest { TaskType = ExampleTaskTypes.AiModeling, Input = TestEngineHost.ModelingInput() });
        var taskId = created.TaskId;
        await tasks.StartAsync(taskId);
        var question = Assert.Single(await interactions.GetPendingAsync(taskId));
        await interactions.SubmitAsync(new InteractionSubmission { InteractionId = question.InteractionId, Response = InteractionResponse.ForChoice("subsystem") });
        var confirmation = Assert.Single(await interactions.GetPendingAsync(taskId));
        await interactions.SubmitAsync(new InteractionSubmission { InteractionId = confirmation.InteractionId, Response = InteractionResponse.ForConfirmation(false) });

        var finished = await tasks.GetTaskAsync(taskId);
        Assert.Equal(TaskStatus.Cancelled, finished!.Status);
        Assert.Empty(await tasks.GetToolCallsAsync(taskId));
        Assert.Empty(await tasks.GetArtifactsAsync(taskId));
        Assert.Contains("拒绝", finished.Result!.Summary);
    }

    [Fact]
    public async Task CancelWhileWaitingForHighRiskApproval_CancelsInteractionAndToolCall_AndLateAnswerIsRejected()
    {
        await using var host = await TestEngineHost.CreateAsync();
        var tasks = host.Get<ITaskManager>();
        var interactions = host.Get<IInteractionService>();
        var created = await tasks.CreateTaskAsync(new CreateTaskRequest { TaskType = ExampleTaskTypes.AiModeling, Input = TestEngineHost.ModelingInput() });
        var taskId = created.TaskId;
        await tasks.StartAsync(taskId);
        var question = Assert.Single(await interactions.GetPendingAsync(taskId));
        await interactions.SubmitAsync(new InteractionSubmission { InteractionId = question.InteractionId, Response = InteractionResponse.ForChoice("subsystem") });
        var confirmation = Assert.Single(await interactions.GetPendingAsync(taskId));
        await interactions.SubmitAsync(new InteractionSubmission { InteractionId = confirmation.InteractionId, Response = InteractionResponse.ForConfirmation(true) });
        var approval = Assert.Single(await interactions.GetPendingAsync(taskId));
        Assert.Equal(TaskStatus.WaitingForApproval, (await tasks.GetTaskAsync(taskId))!.Status);

        var cancelled = await tasks.CancelAsync(taskId);
        Assert.Equal(TaskStatus.Cancelled, cancelled.Status);
        Assert.NotNull(cancelled.CompletedTime);
        var pendingAfter = await interactions.GetPendingAsync(taskId);
        Assert.Empty(pendingAfter);
        var cancelledInteraction = await interactions.GetAsync(approval.InteractionId);
        Assert.Equal(InteractionStatus.Cancelled, cancelledInteraction!.Status);
        var toolCall = Assert.Single(await tasks.GetToolCallsAsync(taskId));
        Assert.Equal(ToolCallStatus.Cancelled, toolCall.Status);
        Assert.False(toolCall.WasApproved);
        Assert.Empty(await tasks.GetArtifactsAsync(taskId));
        Assert.DoesNotContain(await tasks.GetMessagesAsync(taskId), message => message.Type == MessageType.ToolResult);
        await Assert.ThrowsAsync<InteractionValidationException>(() => interactions.SubmitAsync(new InteractionSubmission
        {
            InteractionId = approval.InteractionId,
            Response = InteractionResponse.ForConfirmation(true),
        }));
        await Assert.ThrowsAsync<TaskStateException>(() => tasks.ResumeAsync(taskId));
    }

    [Fact]
    public async Task MultipleTasks_KeepIndependentContexts_AndSearchFiltersWork()
    {
        await using var host = await TestEngineHost.CreateAsync();
        host.CreateFile("samples/doc-a.txt", "文档A：电池冷却阈值请求，需要确认 CAN 波特率。");
        host.CreateFile("samples/doc-b.txt", "文档B：扭矩请求限制，需要确认采样周期。");
        var tasks = host.Get<ITaskManager>();
        var interactions = host.Get<IInteractionService>();
        var taskA = await tasks.CreateTaskAsync(new CreateTaskRequest
        {
            TaskType = ExampleTaskTypes.RequirementImport,
            TaskName = "隔离任务A",
            Input = TestEngineHost.RequirementInput("samples/doc-a.txt"),
            BusinessContext = JsonSerializer.SerializeToElement(new { project = "项目A" }),
        });
        var taskB = await tasks.CreateTaskAsync(new CreateTaskRequest
        {
            TaskType = ExampleTaskTypes.RequirementImport,
            TaskName = "隔离任务B",
            Input = TestEngineHost.RequirementInput("samples/doc-b.txt"),
            BusinessContext = JsonSerializer.SerializeToElement(new { project = "项目B" }),
        });
        await Task.WhenAll(tasks.StartAsync(taskA.TaskId), tasks.StartAsync(taskB.TaskId));
        Assert.Equal(TaskStatus.WaitingForUser, (await tasks.GetTaskAsync(taskA.TaskId))!.Status);
        Assert.Equal(TaskStatus.WaitingForUser, (await tasks.GetTaskAsync(taskB.TaskId))!.Status);

        var messagesB = (await tasks.GetMessagesAsync(taskB.TaskId)).Count;
        var pendingA = Assert.Single(await interactions.GetPendingAsync(taskA.TaskId));
        await interactions.SubmitAsync(new InteractionSubmission { InteractionId = pendingA.InteractionId, Response = InteractionResponse.ForChoice("500k") });
        Assert.Equal(TaskStatus.WaitingForUser, (await tasks.GetTaskAsync(taskA.TaskId))!.Status);
        Assert.Equal(TaskStatus.WaitingForUser, (await tasks.GetTaskAsync(taskB.TaskId))!.Status);
        Assert.Equal(messagesB, (await tasks.GetMessagesAsync(taskB.TaskId)).Count);
        var pendingB = Assert.Single(await interactions.GetPendingAsync(taskB.TaskId));
        Assert.Equal("can_baud", pendingB.Key.Split(':').Last());
        Assert.Equal(2, (await interactions.GetPendingAsync()).Count);

        var modelCallsA = await tasks.GetModelCallsAsync(taskA.TaskId);
        var modelCallsB = await tasks.GetModelCallsAsync(taskB.TaskId);
        Assert.Contains("doc-a.txt", Assert.Single(modelCallsA).RequestJson);
        Assert.DoesNotContain("doc-b.txt", Assert.Single(modelCallsA).RequestJson);
        Assert.Contains("doc-b.txt", Assert.Single(modelCallsB).RequestJson);
        Assert.DoesNotContain("doc-a.txt", Assert.Single(modelCallsB).RequestJson);

        var searchA = await tasks.QueryTasksAsync(new TaskQuery { SearchText = "隔离任务A" });
        Assert.Equal(taskA.TaskId, Assert.Single(searchA).TaskId);
        var waitingOnly = await tasks.QueryTasksAsync(new TaskQuery { Status = TaskStatus.WaitingForUser });
        Assert.Equal(2, waitingOnly.Count);
        Assert.Empty(await tasks.QueryTasksAsync(new TaskQuery { SearchText = "不存在的任务" }));

        var secondA = Assert.Single(await interactions.GetPendingAsync(taskA.TaskId));
        await interactions.SubmitAsync(new InteractionSubmission { InteractionId = secondA.InteractionId, Response = InteractionResponse.ForText("A 初始值 10%") });
        await CompleteRequirementRemainingAsync(tasks, interactions, taskA.TaskId);
        Assert.Equal(TaskStatus.Completed, (await tasks.GetTaskAsync(taskA.TaskId))!.Status);
        Assert.Equal(TaskStatus.WaitingForUser, (await tasks.GetTaskAsync(taskB.TaskId))!.Status);
        Assert.Single(await interactions.GetPendingAsync(taskB.TaskId));
        Assert.Empty(await interactions.GetPendingAsync(taskA.TaskId));
    }

    [Fact]
    public async Task Recovery_LeavesWaitingTasksWaiting_MarksInterruptedRunningFailed_WithReason()
    {
        await using var host = await TestEngineHost.CreateAsync();
        var tasks = host.Get<ITaskManager>();
        var interactions = host.Get<IInteractionService>();
        var waiting = await tasks.CreateTaskAsync(new CreateTaskRequest { TaskType = ExampleTaskTypes.RequirementImport, TaskName = "等待恢复任务", Input = TestEngineHost.RequirementInput() });
        await tasks.StartAsync(waiting.TaskId);
        var interrupted = await tasks.CreateTaskAsync(new CreateTaskRequest { TaskType = ExampleTaskTypes.RequirementImport, TaskName = "中断运行任务", Input = TestEngineHost.RequirementInput() });
        var store = host.Get<ITaskStore>();
        var interruptedRecord = await store.GetTaskAsync(interrupted.TaskId);
        await store.SaveTaskAsync(interruptedRecord! with { Status = TaskStatus.Running, StartedTime = DateTime.UtcNow, UpdatedTime = DateTime.UtcNow }, isNew: false);
        var pendingBefore = Assert.Single(await interactions.GetPendingAsync(waiting.TaskId));

        await host.ReopenAsync();
        var reopenedTasks = host.Get<ITaskManager>();
        var reopenedInteractions = host.Get<IInteractionService>();
        var report = await reopenedTasks.RecoverAsync();
        Assert.Equal(waiting.TaskId, Assert.Single(report.WaitingTasks).TaskId);
        var failed = Assert.Single(report.InterruptedTasks);
        Assert.Equal(interrupted.TaskId, failed.TaskId);
        Assert.Equal(TaskStatus.Failed, failed.Status);
        Assert.Equal("ExecutionInterrupted", failed.Error!.Code);
        Assert.Contains("未自动重新执行", failed.Error.Message);
        var persistedFailed = await reopenedTasks.GetTaskAsync(interrupted.TaskId);
        Assert.Equal(TaskStatus.Failed, persistedFailed!.Status);
        Assert.Equal("ExecutionInterrupted", persistedFailed.Error!.Code);
        Assert.Equal(TaskStatus.WaitingForUser, (await reopenedTasks.GetTaskAsync(waiting.TaskId))!.Status);
        Assert.Equal(pendingBefore.InteractionId, Assert.Single(await reopenedInteractions.GetPendingAsync(waiting.TaskId)).InteractionId);

        await reopenedInteractions.SubmitAsync(new InteractionSubmission { InteractionId = pendingBefore.InteractionId, Response = InteractionResponse.ForChoice("500k") });
        var resumed = await reopenedTasks.GetTaskAsync(waiting.TaskId);
        Assert.Equal(TaskStatus.WaitingForUser, resumed!.Status);
        Assert.Single(await reopenedInteractions.GetPendingAsync(waiting.TaskId));
        Assert.Equal(TaskStatus.Failed, (await reopenedTasks.GetTaskAsync(interrupted.TaskId))!.Status);
    }

    [Fact]
    public async Task PauseDuringModelCall_StopsRun_ResumeContinuesSameTaskFromCheckpoint()
    {
        var scripted = new ScriptedModelProvider();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var provider = new DelegateModelProvider(async (request, token) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
            }

            return await scripted.GenerateAsync(request, token).ConfigureAwait(false);
        });
        await using var host = await TestEngineHost.CreateWithResolverAsync(new FixedResolver(provider));
        var tasks = host.Get<ITaskManager>();
        var created = await tasks.CreateTaskAsync(new CreateTaskRequest { TaskType = ExampleTaskTypes.RequirementImport, Input = TestEngineHost.RequirementInput() });
        var startTask = tasks.StartAsync(created.TaskId);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(TaskStatus.Running, (await tasks.GetTaskAsync(created.TaskId))!.Status);

        var paused = await tasks.PauseAsync(created.TaskId);
        await startTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(TaskStatus.Paused, paused.Status);
        var callsWhilePaused = await tasks.GetModelCallsAsync(created.TaskId);
        Assert.Equal(ModelCallStatus.Cancelled, Assert.Single(callsWhilePaused).Status);
        Assert.Single(await tasks.GetToolCallsAsync(created.TaskId));
        Assert.Empty(await tasks.GetArtifactsAsync(created.TaskId));

        var resumed = await tasks.ResumeAsync(created.TaskId);
        Assert.Equal(TaskStatus.WaitingForUser, resumed.Status);
        Assert.Equal(created.TaskId, resumed.TaskId);
        Assert.Equal(2, calls);
        var callsAfterResume = await tasks.GetModelCallsAsync(created.TaskId);
        Assert.Equal(2, callsAfterResume.Count);
        Assert.Equal(ModelCallStatus.Succeeded, callsAfterResume.Single(call => call.Status == ModelCallStatus.Succeeded).Status);
        Assert.Single(await tasks.GetToolCallsAsync(created.TaskId));
        Assert.Equal(TaskStatus.WaitingForUser, (await tasks.GetTaskAsync(created.TaskId))!.Status);
    }

    [Fact]
    public async Task CancelDuringModelCall_StopsSameTaskAndPreventsFurtherModelCalls()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var provider = new DelegateModelProvider(async (request, token) =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
            return new ModelResponse();
        });
        await using var host = await TestEngineHost.CreateWithResolverAsync(new FixedResolver(provider));
        var tasks = host.Get<ITaskManager>();
        var created = await tasks.CreateTaskAsync(new CreateTaskRequest { TaskType = ExampleTaskTypes.RequirementImport, Input = TestEngineHost.RequirementInput() });
        var startTask = tasks.StartAsync(created.TaskId);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var cancelled = await tasks.CancelAsync(created.TaskId);
        await startTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(TaskStatus.Cancelled, cancelled.Status);
        Assert.Equal(1, calls);
        var call = Assert.Single(await tasks.GetModelCallsAsync(created.TaskId));
        Assert.Equal(ModelCallStatus.Cancelled, call.Status);
        Assert.Empty(await tasks.GetArtifactsAsync(created.TaskId));
        Assert.Single(await tasks.GetToolCallsAsync(created.TaskId));
        await Assert.ThrowsAsync<TaskStateException>(() => tasks.ResumeAsync(created.TaskId));
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("unauthorized")]
    [InlineData("invalid-args")]
    [InlineData("tool-exception")]
    public async Task ToolAuthorizationValidationAndException_AreRecordedAndFailOnlyThatTask(string scenario)
    {
        await using var host = await TestEngineHost.CreateAsync();
        var toolId = scenario == "tool-exception" ? "test.throw" : ExampleToolIds.DocumentRead;
        if (scenario == "tool-exception")
        {
            host.Get<IToolRegistry>().Register(new ThrowingTool());
        }

        var definition = new TaskDefinition
        {
            DefinitionId = "tool-test.v1",
            TaskType = "tool-test",
            TaskName = "工具约束测试",
            Version = "1.0.0",
            Enabled = true,
            InputSchema = JsonSchema.Any,
            OutputSchema = JsonSchema.Any,
            Tools = scenario == "unauthorized"
                ? []
                : [new ToolGrant { ToolId = toolId, Permission = scenario == "tool-exception" ? ToolPermission.Write : ToolPermission.ReadOnly }],
            Prompt = new PromptDefinition { Role = "test", UserTemplate = "${InputContent}" },
        };
        host.Get<ITaskDefinitionCatalog>().Register(definition);
        var args = scenario == "invalid-args"
            ? JsonSerializer.SerializeToElement(new { wrong = "missing filePath" })
            : JsonSerializer.SerializeToElement(new { filePath = "samples/requirements-input.docx" });
        host.Get<ITaskExecutorRegistry>().Register(new ToolCallingExecutor("tool-test", toolId, args));
        var tasks = host.Get<ITaskManager>();
        var created = await tasks.CreateTaskAsync(new CreateTaskRequest { TaskType = "tool-test", Input = JsonSerializer.SerializeToElement(new { test = true }) });
        var failed = await tasks.StartAsync(created.TaskId);
        Assert.Equal(TaskStatus.Failed, failed.Status);
        var expectedCode = scenario switch
        {
            "unauthorized" => "ToolAuthorizationError",
            "invalid-args" => "ToolArgumentValidationError",
            _ => "ToolExecutionError",
        };
        Assert.Equal(expectedCode, failed.Error!.Code);
        var call = Assert.Single(await tasks.GetToolCallsAsync(created.TaskId));
        Assert.Equal(ToolCallStatus.Failed, call.Status);
        Assert.False(string.IsNullOrWhiteSpace(call.Error));
        if (scenario == "tool-exception")
        {
            Assert.Contains("boom", call.Error);
            Assert.Equal(ToolPermission.Write, call.Permission);
            Assert.False(call.WasApproved);
        }

        Assert.Contains(await tasks.GetMessagesAsync(created.TaskId), message => message.Type == MessageType.Error);
    }

    [Fact]
    public async Task TaskDefinitionVersioning_SnapshotsTheChosenVersion_AndNewTasksUseLatest()
    {
        await using var host = await TestEngineHost.CreateAsync();
        var tasks = host.Get<ITaskManager>();
        var interactions = host.Get<IInteractionService>();
        var v1Task = await tasks.CreateTaskAsync(new CreateTaskRequest { TaskType = ExampleTaskTypes.RequirementImport, TaskName = "版本1任务", Input = TestEngineHost.RequirementInput() });
        Assert.Equal("1.0.0", v1Task.Task.TaskDefinitionVersion);
        Assert.Contains("requirement-import.v1", v1Task.Task.DefinitionSnapshotJson);

        var v2Definition = BuiltInTaskDefinitions.RequirementImportV1() with
        {
            Version = "2.0.0",
            Description = "V2 新描述：只影响新任务，不改变已创建任务的快照。",
            Prompt = BuiltInTaskDefinitions.RequirementImportV1().Prompt with { Role = "V2 角色" },
        };
        host.Get<ITaskDefinitionCatalog>().Register(v2Definition);
        await host.Get<ITaskStore>().SaveDefinitionAsync(v2Definition);
        var v2Task = await tasks.CreateTaskAsync(new CreateTaskRequest { TaskType = ExampleTaskTypes.RequirementImport, TaskName = "版本2任务", Input = TestEngineHost.RequirementInput() });
        Assert.Equal("2.0.0", v2Task.Task.TaskDefinitionVersion);
        Assert.Contains("V2 新描述", v2Task.Task.DefinitionSnapshotJson);

        var v1BeforeRun = await tasks.GetTaskAsync(v1Task.TaskId);
        Assert.Equal("1.0.0", v1BeforeRun!.TaskDefinitionVersion);
        Assert.DoesNotContain("V2 新描述", v1BeforeRun.DefinitionSnapshotJson);
        await tasks.StartAsync(v1Task.TaskId);
        var pending = Assert.Single(await interactions.GetPendingAsync(v1Task.TaskId));
        await interactions.SubmitAsync(new InteractionSubmission { InteractionId = pending.InteractionId, Response = InteractionResponse.ForChoice("500k") });
        pending = Assert.Single(await interactions.GetPendingAsync(v1Task.TaskId));
        await interactions.SubmitAsync(new InteractionSubmission { InteractionId = pending.InteractionId, Response = InteractionResponse.ForText("V1 用户回答") });
        await CompleteRequirementRemainingAsync(tasks, interactions, v1Task.TaskId);
        var v1Finished = await tasks.GetTaskAsync(v1Task.TaskId);
        Assert.Equal(TaskStatus.Completed, v1Finished!.Status);
        Assert.Equal("1.0.0", v1Finished.TaskDefinitionVersion);
        Assert.DoesNotContain("V2 新描述", v1Finished.DefinitionSnapshotJson);
        Assert.Equal("2.0.0", (await tasks.GetTaskAsync(v2Task.TaskId))!.TaskDefinitionVersion);
    }

    [Fact]
    public async Task LocalArtifactStorage_RejectsTraversal_AndSanitizesFileNames()
    {
        var root = Path.Combine(Path.GetTempPath(), "AI.HumanCollaboration.Tests", "storage-" + Guid.NewGuid().ToString("N"));
        try
        {
            var storage = new LocalArtifactStorage(root);
            var taskId = Guid.NewGuid();
            var artifactId = Guid.NewGuid();
            var reference = await storage.SaveTextAsync(taskId, artifactId, "../../evil.txt", "safe content");
            Assert.DoesNotContain("..", reference);
            var path = storage.ResolvePath(reference);
            Assert.NotNull(path);
            Assert.StartsWith(Path.GetFullPath(root), Path.GetFullPath(path!), StringComparison.OrdinalIgnoreCase);
            Assert.Equal("safe content", await storage.ReadTextAsync(reference));
            Assert.Null(storage.ResolvePath("../outside.txt"));
            Assert.Null(storage.ResolvePath(Path.Combine(root, "absolute.txt")));
            Assert.Null(storage.ResolvePath(""));
            Assert.Null(await storage.ReadTextAsync("missing/file.txt"));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private sealed class FixedResolver(IModelProvider provider) : IModelProviderResolver
    {
        public IReadOnlyCollection<string> ProfileNames { get; } = ["offline"];
        public string DefaultProfileName => "offline";
        public ModelProviderSelection Resolve(string? profileName = null) => new()
        {
            ProfileName = "offline",
            Provider = provider,
            ModelName = "test-model",
            Temperature = 0,
            MaxTokens = 2048,
        };
    }

    private static async Task CompleteRequirementRemainingAsync(ITaskManager tasks, IInteractionService interactions, Guid taskId)
    {
        var form = Assert.Single(await interactions.GetPendingAsync(taskId));
        Assert.Equal(InteractionType.Form, form.Type);
        var values = new Dictionary<string, JsonElement>
        {
            ["max_temperature"] = JsonSerializer.SerializeToElement(55.5),
            ["safety_level"] = JsonSerializer.SerializeToElement("ASIL_B"),
            ["recovery_conditions"] = JsonSerializer.SerializeToElement(new[] { "feedback_debounced", "upper_reset" }),
            ["planned_validation_date"] = JsonSerializer.SerializeToElement("2027-01-15"),
        };
        await interactions.SubmitAsync(new InteractionSubmission { InteractionId = form.InteractionId, Response = InteractionResponse.ForForm(values) });
        var multiple = Assert.Single(await interactions.GetPendingAsync(taskId));
        Assert.Equal(InteractionType.MultipleChoice, multiple.Type);
        await interactions.SubmitAsync(new InteractionSubmission
        {
            InteractionId = multiple.InteractionId,
            Response = InteractionResponse.ForChoices("thermal", "diagnostic"),
        });
    }

    private sealed class DelegateModelProvider(Func<ModelRequest, CancellationToken, Task<ModelResponse>> handler) : IModelProvider
    {
        public string ProviderId => "test-delegate";
        public Task<ModelResponse> GenerateAsync(ModelRequest request, CancellationToken cancellationToken) => handler(request, cancellationToken);
    }

    private sealed class ToolCallingExecutor(string taskType, string toolId, JsonElement arguments) : ITaskExecutor
    {
        public string TaskType => taskType;
        public async Task<TaskResult> ExecuteAsync(ITaskExecutionContext context, CancellationToken cancellationToken)
        {
            var result = await context.InvokeToolAsync(toolId, arguments, "call-1", cancellationToken);
            return new TaskResult { Status = TaskStatus.Completed, Summary = $"tool status={result.Status}" };
        }
    }

    private sealed class ThrowingTool : ITool
    {
        public string ToolId => "test.throw";
        public string Name => "Throwing test tool";
        public string Description => "Test only.";
        public ToolPermission Permission => ToolPermission.Write;
        public string ParametersSchemaJson => "{}";
        public Task<ToolResult> ExecuteAsync(ToolArguments arguments, ToolExecutionContext context, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("boom from test tool");
    }
}
