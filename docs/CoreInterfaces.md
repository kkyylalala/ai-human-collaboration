# 核心接口说明

所有公共类型位于 `AI.HumanCollaboration.Abstractions`；实现主要在 `AI.HumanCollaboration.Core`。以下示例省略 `using` 与异常处理；完整契约见源码。

## 1. 服务注册与启动

```csharp
using AI.HumanCollaboration.Infrastructure;
using AI.HumanCollaboration.Abstractions.Contracts;

var configuration = new ConfigurationBuilder()
    .AddJsonFile("appsettings.json").Build();
var options = DependencyInjection.ReadOptions(configuration); // 读取节 AIHumanCollaboration
options.DatabasePath = absoluteDataPath;   // 生产/测试建议解析为绝对路径
options.ArtifactRoot = absoluteArtifactPath;

var services = new ServiceCollection();
services.AddAIHumanCollaboration(options, logging => logging.AddAiFileLogger(logDirectory));
// 业务方注册前：自定义 ITool / ITaskExecutor / IModelProviderResolver ...
services.AddSingleton<AiWorkspaceViewModel>(); // 可选 WPF host

var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
// 若使用示例定义/执行器，先注册它们，再初始化引擎（确保定义被持久化）：
await provider.GetRequiredService<ExampleRegistrar>().RegisterAsync();
await provider.GetRequiredService<IAiEngineRuntime>().InitializeAsync();
await provider.GetRequiredService<ITaskManager>().RecoverAsync();
```

`AddAIHumanCollaboration` 默认注册 `TaskEngine`（同时暴露 `ITaskManager`、`IInteractionService`、`IAiEngineRuntime`）、`SqliteTaskStore`、`LocalArtifactStorage`、内存注册表/事件总线、`ModelProviderRegistry`。替换存储可在构建 provider 前替换 `ITaskStore`/`IArtifactStorage`；`AddAIHumanCollaborationExamples` 会追加示例 `ITool`、`ITaskExecutor`、`TaskDefinition` 以及 `DemoModelProviderResolver`（对 `scripted-demo` Profile 使用脚本 Provider，对 `openai-compatible` Profile 走真实 Provider）。

## 2. 任务定义与执行器

```csharp
public interface ITaskExecutor
{
    string TaskType { get; }
    Task<TaskResult> ExecuteAsync(ITaskExecutionContext context, CancellationToken cancellationToken);
}

public interface ITaskExecutorRegistry
{
    void Register(ITaskExecutor executor);
    bool Unregister(string taskType);
    ITaskExecutor? Find(string taskType);
    IReadOnlyList<ITaskExecutor> List();
}

public interface ITaskDefinitionCatalog
{
    void Register(TaskDefinition definition);
    TaskDefinition? Get(string definitionId, string? version = null);
    TaskDefinition? FindLatestForType(string taskType);
    IReadOnlyList<TaskDefinition> List();
}
```

`TaskDefinition`：

| 属性 | 说明 |
| --- | --- |
| `DefinitionId`, `TaskType`, `TaskName`, `Description`, `Version`, `Enabled` | 基本信息；Catalog 默认取同类型最新启用版本。 |
| `InputSchema` (`JsonSchema{SchemaVersion, Schema}`) | 输入校验 Schema 原文。 |
| `Prompt` (`PromptDefinition`) | `Role/Objective/Background/Principles/Steps/Constraints/OutputRequirements/SupplementaryPrompt/SystemTemplate/UserTemplate`。 |
| `InteractionPolicy` | `AllowModelQuestions`、`RequireConfirmationForHighRiskTools`（高风险始终需审批；该字段记录任务策略并保留给未来策略扩展）、`InteractionTimeoutMinutes`、`MaxQuestionsPerRun`、`Instructions`。 |
| `OutputSchema` | 最终 TaskResult 结构化内容校验 Schema 原文（示例执行器校验后写入 `StructuredResultJson`）。 |
| `Tools` (`ToolGrant[]`) | 每个工具允许的最高权限 `ReadOnly/Write/HighRisk`。 |
| `SampleInputJson` | Demo 预填输入；执行逻辑不使用，可省略。 |

定义版本升级只需 `Register(newerVersion)`；新任务选最新启用版本，旧任务继续用已存 `DefinitionSnapshotJson`。

### 执行上下文 `ITaskExecutionContext`

| 成员 | 说明 |
| --- | --- |
| `TaskId`, `Task`, `Definition`, `Input`, `BusinessContext` | 当前任务只读快照与输入。 |
| `CallModelAsync(prompt?, responseSchema?, ct)` | 经 Provider 调一次模型；`prompt` 追加为用户阶段说明；`responseSchema` 非空则要求 JSON 并解析 `StructuredContent`；返回 `ModelTurnResult{ModelCallId,Text,StructuredContent,Usage}`。模型调用自动记录并进入消息上下文。 |
| `AskAsync(draft, ct)` | 第一次调用持久化交互、暂停任务并抛 `TaskSuspendedException`；同一稳定 `Key` 恢复运行时返回用户回答 `InteractionAnswer{Interaction,Response}`。请为每个可恢复交互使用稳定 Key。 |
| `InvokeToolAsync(toolId, argsJson, stepKey?, ct)` | 调已授权工具；首次高风险调用创建 Approval 交互并抛 `TaskSuspendedException`；恢复后同 stepKey 返回审批后结果；被拒返回 `Denied`；已成功结果缓存，不再重复执行。**请为每步提供唯一稳定 stepKey。** |
| `SaveCheckpointAsync<T>(name, value, ct)`, `GetCheckpoint<T>(name)` | 持久化/恢复业务检查点，默认值 `default`。 |
| `ReportProgressAsync(stage, progress, ct)` | 更新 `CurrentStage` 和 `0..100` 进度并发布事件。 |
| `SaveArtifactAsync(draft, ct)` | 立即持久化成果并返回 `Artifact`；File 类型/含 FileName 时写入 `IArtifactStorage`，Content 置空并返回 StorageReference。 |
| `AppendMessageAsync(role, type, content, ct)` | 追加自定义消息（一般不需要，模型/工具/交互自动记录）。 |

`TaskResult{TaskId, TaskType, Status, Summary, StructuredResultJson, StartedTime, CompletedTime, Artifacts, Warnings, Errors}`。执行器只能返回 `Completed` 或 `Cancelled`；其他状态由引擎管理。引擎会自动填 TaskId/TaskType/时间/成果列表。

## 3. 任务管理 `ITaskManager`

```csharp
var created = await tasks.CreateTaskAsync(new CreateTaskRequest
{
    TaskType = "requirement-import",
    TaskDefinitionId = "requirement-import.v1", // 可省略，默认同类型最新启用
    TaskDefinitionVersion = null,
    TaskName = "导入电池热管理需求",
    Input = JsonSerializer.SerializeToElement(new { filePath = "samples/requirements-input.docx" }),
    BusinessContext = JsonSerializer.SerializeToElement(new { project = "VCU" }),
    ModelProfile = "offline", // 省略则使用 resolver DefaultProfile
});
Guid id = created.TaskId;

TaskRecord state = await tasks.StartAsync(id); // 等待到稳定状态：Waiting*/Paused/终态
// state.Status == WaitingForUser
var pending = await interactions.GetPendingAsync(id);
await interactions.SubmitAsync(new InteractionSubmission { InteractionId = pending[0].InteractionId, Response = InteractionResponse.ForText("...") });
// SubmitAsync 内部恢复同一 id；返回值是更新后的交互；用 GetTaskAsync/GetResultAsync 查看最终状态

await tasks.PauseAsync(id);     // 仅 Running/Pending → Paused；取消当前 run 并等待退出
await tasks.ResumeAsync(id);    // 仅 Paused → Running；按保存的检查点继续
await tasks.CancelAsync(id);    // 任意非终态 → Cancelled；会取消 pending 交互/待审批工具
```

| 方法 | 行为 |
| --- | --- |
| `CreateTaskAsync` | 先调用可选 `ITaskCreationPolicy`；解析/校验定义快照与 InputSchema；校验 ModelProfile 存在性并解析冻结档案版本/非敏感快照；保存来源/业务对象/选择策略；状态 Created；不启动。 |
| `StartAsync` | Created→Pending→Running 并运行到稳定状态；若已 Waiting/Paused/终态则 `TaskStateException`；重复启动防护。 |
| `PauseAsync` | 仅 Running/Pending；设置 Paused 后取消 run token，等待运行栈退出。正在执行的工具/模型调用被取消并写取消记录。 |
| `ResumeAsync` | 仅 Paused；恢复同一 TaskId；未完成模型阶段会重新调用，已成功工具/已答交互幂等复用。Waiting 必须用 `IInteractionService.SubmitAsync`。 |
| `CancelAsync` | 非终态→Cancelled；记录 TaskResult；Pending 交互→Cancelled，PendingApproval 工具→Cancelled；发布事件。 |
| `GetTaskAsync`, `QueryTasksAsync(TaskQuery{SearchText,Status})` | 单任务/历史查询；搜索覆盖任务名/类型/定义ID/输入/业务上下文/结果 JSON；按更新时间倒序。 |
| `GetMessagesAsync`, `GetResultAsync`, `GetArtifactsAsync`, `GetToolCallsAsync`, `GetModelCallsAsync` | 历史与追溯查询。 |
| `RecoverAsync()` | 启动显式恢复检查，返回 `RecoveryReport{CheckedTime,WaitingTasks,InterruptedTasks,PausedTasks,PendingTasks}`；Running→Failed/ExecutionInterrupted（不自动重跑）。 |

`TaskRecord` 关键字段：`TaskId/TaskType/TaskName/TaskDefinitionId/TaskDefinitionVersion/DefinitionSnapshotJson/Status/CreatedTime/StartedTime/CompletedTime/UpdatedTime/InputSnapshotJson/BusinessContextJson/ModelProfile/CurrentStage/Progress/CheckpointJson/PendingInteractionId/Result/Error`。

集成增量字段（全部可空，旧行兼容）：`SourceType`（`User`/`BusinessModule`）、`BusinessModuleId`、`BusinessObjectId`、`ModelProfileVersion`、`ModelProfileSnapshotJson`、`ModelSelectionMode`（`UseGlobalDefault`/`Fixed`/`Selectable`）、`AllowedModelProfileIdsJson`。`TaskQuery` 相应支持 `SourceType/BusinessModuleId/BusinessObjectId` 过滤。

可选扩展服务：

| 接口 | 行为 |
| --- | --- |
| `ITaskCreationPolicy.AuthorizeAsync(CreateTaskRequest)` | 默认 `AllowAllTaskCreationPolicy`；宿主替换后 `CreateTaskAsync` 在持久化前调用；拒绝抛 `TaskCreationDeniedException`。 |
| `ITaskModelSwitchService.UpdateModelBeforeStartAsync(taskId, modelProfile)` | 仅 `Created`；`Fixed`/`UseGlobalDefault` 拒绝；`Selectable` 校验允许列表；更新任务档案与版本/快照、写状态消息、发布 `TaskUpdated`。 |

## 4. 人机交互 `IInteractionService`

```csharp
Task<IReadOnlyList<InteractionRequest>> GetPendingAsync(Guid? taskId = null, CancellationToken ct = default);
Task<IReadOnlyList<InteractionRequest>> GetHistoryAsync(Guid taskId, CancellationToken ct = default);
Task<InteractionRequest?> GetAsync(Guid interactionId, CancellationToken ct = default);
Task<InteractionRequest> SubmitAsync(InteractionSubmission submission, CancellationToken ct = default);
```

`InteractionRequest`：`InteractionId, TaskId, Key, Title, Description, Type, Options, Fields, Constraints, Required, CreatedTime, ExpiresAt, Status(Pending/Answered/Approved/Rejected/Cancelled/Expired), Response, AnsweredTime`。

`InteractionRequestDraft` 用于 `AskAsync`：`Key, Title, Description, Type, Options, Fields, Constraints, Required, TimeoutMinutes`。

`InteractionResponse` 工厂：`ForText(text)`、`ForChoice(optionId)`、`ForChoices(ids...)`、`ForConfirmation(bool, comment?)`、`ForForm(IReadOnlyDictionary<string,JsonElement>)`。`InteractionAnswer.AsDisplayText()` 用于消息显示，解析选项标题（Form 的 Select/Single/Multiple 也解析标题）。

交互类型与 Response 约定：

| Type | 提交内容 |
| --- | --- |
| TextInput | `Text`（Constraints：MinLength/MaxLength/Pattern/Required） |
| SingleChoice | `SelectedOptionIds` 恰好 1 个有效 option.Id；可选 `Text` 补充说明 |
| MultipleChoice | 1..n 个不同有效 option.Id；可选 `Text` |
| Confirmation | `Confirmed=true/false`（Approved/Rejected） |
| Approval | `Confirmed=true/false`（Approved/Rejected；高风险工具必须） |
| Form | `FormValues`：Text/String、Number、Select/SingleChoice=选项 Id 字符串、MultipleChoice=字符串数组、Date=`yyyy-MM-dd`、DateTime 可解析时间字符串；未知字段/类型不符/必填缺失/范围不符均拒绝 |

`SubmitAsync` 校验后保存回答、写入 `InteractionResponse` 消息、更新任务 Running 并恢复原 TaskId；任务到下一个 Waiting/终态后返回更新后的交互。重复提交/过期/状态不匹配会被拒绝（`InteractionValidationException`/`InteractionExpiredException`）。

## 5. 模型 Provider

```csharp
public interface IModelProvider
{
    string ProviderId { get; }
    Task<ModelResponse> GenerateAsync(ModelRequest request, CancellationToken cancellationToken);
}

public interface IModelStreamingProvider : IModelProvider
{
    IAsyncEnumerable<ModelStreamChunk> GenerateStreamAsync(ModelRequest request, CancellationToken cancellationToken);
}

public interface IModelProviderResolver
{
    IReadOnlyCollection<string> ProfileNames { get; }
    string DefaultProfileName { get; }
    ModelProviderSelection Resolve(string? profileName = null);
}

public interface IModelProviderSnapshotResolver
{
    ModelProviderSelection ResolveSnapshot(string profileName, string? profileVersion, string? snapshotJson);
}
```

`ModelProviderSelection{ProfileName,ProfileDisplayName,ProfileVersion,ProfileSnapshotJson,Provider,ModelName,Temperature,MaxTokens}`；`ModelRequest{ModelName,Messages,Temperature,MaxTokens,OutputFormat,JsonSchema}`；`ModelResponse{Content,StructuredContent,Usage,FinishReason,ResponseId}`；`ModelUsage{PromptTokens,CompletionTokens,TotalTokens}`。Profile 定义在 `ModelProfilesOptions{DefaultProfileName,Profiles}`，每个 `ModelProfileOptions{Provider,Model,Endpoint,ApiKey,ApiKeyEnvironmentVariable,Temperature,MaxTokens,TimeoutSeconds,UseResponseFormat}`。`DefaultProfileName` 同时用于 `Resolve(null)` 默认和 WPF ViewModel 的初始“模型档案”选择（找不到该名称时回退第一个可用 Profile）。`ApiKey` 仅允许本地运行时覆盖；共享配置/仓库使用环境变量名，密钥本身不入库/日志。Demo 当前配置：`DefaultProfileName=tokenhub`、`Model=DeepSeek-V4.1-Flash-1017`、`ApiKeyEnvironmentVariable=DFRD_API_API_KEY`；`offline` 为脚本演示。

集成增量：`ProfileDisplayName/ProfileVersion/ProfileSnapshotJson` 可选；`ModelProfileSnapshot` 仅保存非敏感调用配置（**不得含 API Key**）。`TaskEngine` 创建显式档案任务时冻结这些字段；执行时若 resolver 实现 `IModelProviderSnapshotResolver` 则优先按快照解析，否则回退 `Resolve(profileName)`。`ModelCallRecord` 新增 `ProfileVersion/ProfileSnapshotJson`。详见 [IntegrationExtensions.md](IntegrationExtensions.md)。

`OpenAiCompatibleModelProvider` 构造签名：`(string providerId, string modelName, string endpoint, Func<string?> keyResolver, HttpClient httpClient, int timeoutSeconds = 120, bool useResponseFormat = true, ILogger? logger = null)`。可直接实例化用于测试/自定义路由；`ModelProviderRegistry` 按 Profile 创建。

## 6. 工具

```csharp
public interface ITool
{
    string ToolId { get; }
    string Name { get; }
    string Description { get; }
    ToolPermission Permission { get; } // ReadOnly, Write, HighRisk
    string ParametersSchemaJson { get; }
    Task<ToolResult> ExecuteAsync(ToolArguments arguments, ToolExecutionContext context, CancellationToken ct);
}

public interface IToolRegistry
{
    void Register(ITool tool);
    bool Unregister(string toolId);
    ITool? Find(string toolId);
    IReadOnlyList<ITool> List();
}
```

`ToolArguments.Json` 为已校验的 `JsonElement`；`ToolExecutionContext{TaskId,TaskType,RunId}`；`ToolResult{Success,Summary,Data(JsonElement?),Error}`，工厂 `Succeeded(summary, data)`、`Failed(error, summary)`。工具抛异常由 ToolInvoker 记录 Failed 并包装为 `ToolExecutionException`。**工具实现只做专业操作；不能直接改任务状态，不能决定权限/审批。**

## 7. 存储/成果扩展

`ITaskStore`（`Abstractions.Contracts.StorageContracts`）包含任务、消息、交互、工具调用、模型调用、成果、定义的异步 CRUD/查询方法；`SqliteTaskStore(string databasePath)` 为默认实现。替换持久化需实现全部方法并在 DI 中替换 `ITaskStore` 注册；无需修改 Core。

`IArtifactStorage`：

```csharp
Task<string> SaveTextAsync(Guid taskId, Guid artifactId, string fileName, string content, CancellationToken ct = default);
Task<string?> ReadTextAsync(string storageReference, CancellationToken ct = default);
string? ResolvePath(string storageReference);
```

`LocalArtifactStorage(string root)` 将内容写入 `<root>/<taskId:N>/<artifactId:N>/<fileName>`；`ResolvePath` 仅接受 root 内相对引用；`../` 或绝对路径返回 null；`SaveTextAsync` 清理文件名无效字符。`Artifact`/`ArtifactDraft` 字段见 Models/TaskModels.cs。

## 8. 事件

```csharp
public enum TaskEventType
{
    TaskCreated, TaskUpdated, TaskStatusChanged, MessageAdded, InteractionCreated, InteractionUpdated,
    ToolCallChanged, ModelCallChanged, ArtifactAdded, TaskCompleted, TaskFailed
}

public sealed record TaskEvent { TaskEventType Type; Guid TaskId; string? Message; DateTime Timestamp; }

public interface ITaskEventBus
{
    IDisposable Subscribe(Action<TaskEvent> handler);
    void Publish(TaskEvent taskEvent);
}
```

发布在调用线程同步分发；订阅者必须快速返回（WPF 用 `Dispatcher.BeginInvoke`）。订阅者异常被事件总线捕获记录，不会把任务变成 Failed。`Subscribe` 返回的 `IDisposable` 应随 ViewModel Dispose 释放。

## 9. WPF 复用 API

| 类型 | 说明 |
| --- | --- |
| `AI.HumanCollaboration.Wpf.ViewModels.AiWorkspaceViewModel` | 构造 `(ITaskManager tasks, IInteractionService interactions, ITaskDefinitionCatalog definitions, ITaskEventBus events, IModelProviderResolver? modelProviders = null, AiWorkspaceHostOptions? hostOptions = null)`；实现 `InitializeAsync(Guid? boundTaskId = null)`, `SelectTaskByIdAsync(Guid?)`, `Dispose()`；暴露 Tasks/Messages/ToolCalls/Artifacts/Definitions/StatusFilters/ModelProfiles、命令（Refresh/CreateTask/StartSelected/PauseSelected/ResumeSelected/CancelSelected/ToggleTheme）与动态 `PendingInteraction`。初始化时将 `SelectedModelProfile` 设为 `IModelProviderResolver.DefaultProfileName` 匹配的 Profile，未匹配才回退第一个。宿主选项 `AiWorkspaceHostOptions{AllowCreate,ShowBuiltInCreatePanel,ShowThemeToggle,HeaderTitle,HeaderSubtitle,Scope}` 可限定作用域/隐藏 Demo 专用创建/主题切换；另暴露只读 `SelectedTaskRecord` 与 `SelectedTaskChanged`。 |
| `Controls.AiWorkspaceControl` | `AiWorkspaceControl()` + `Attach(AiWorkspaceViewModel)` 或构造 `AiWorkspaceControl(AiWorkspaceViewModel)`；依赖属性 `TaskId: Guid?`、`IsDarkTheme: bool`、`CreationContent: object?`、`CreationContentTemplate: DataTemplate?`；三栏视图，浅/深色资源，宽度 &lt; 1080 DIP 时右栏折叠为底部切换按钮。 |
| `Controls.AiTaskPanelControl` | 单任务紧凑面板（绑定 `TaskId`/`IsDarkTheme`）；放入任意 WPF 页面，设置同一 `DataContext`（`AiWorkspaceViewModel`）；所有消息/等待交互/回答/状态/结果来自同一引擎。 |
| `Controls.InteractionEditorControl` | 根据 `InteractionViewModel.Request.Type` 动态切换 TextBox/RadioButton/CheckBox/ComboBox/Form 字段模板/确认按钮；输入验证由 ViewModel 和 Core 双层兜底。 |
| `Converters.InteractionFieldTemplateSelector` | Form 字段类型→模板选择（Select、Multiple、Text/Number/Date/DateTime）。 |
| `ViewModels.InteractionViewModel` | `BuildResponse(action, out error)` 产生 `InteractionResponse`；`SubmitCommand/ApproveCommand/RejectCommand` 通过父 VM 调用 `IInteractionService.SubmitAsync`；校验失败设置 `ValidationError` 不清空输入。 |

主题资源：`Themes/LightTheme.xaml`、`Themes/DarkTheme.xaml`（颜色 Brush.*）、`Themes/InputStyles.xaml`（主题化 ComboBox）。控件内所有颜色使用 `DynamicResource`，`IsDarkTheme` 运行时切换无需重建窗口；`InteractionEditorControl` 合并同一主题输入样式并与宿主共享资源。
