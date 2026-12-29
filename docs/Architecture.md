# 架构说明

## 1. 目标与边界

AI.HumanCollaboration 是一个可独立开发、维护、嵌入 WPF 应用的通用 AI 任务与人机协同基础设施。它只处理所有专业任务共有的运行能力；需求领域分析、Simulink 建模、测试执行等由独立执行器或专业工具实现。引擎不直接向需求/模型业务数据库写入，业务模块消费引擎成果后自行校验、入库、版本化。

三层职责：

| 层 | 所在工程 | 职责 |
| --- | --- | --- |
| 通用引擎层 | Abstractions / Core / ModelProviders / Infrastructure | 任务生命周期、定义版本快照、Prompt/上下文、模型调用、交互等待恢复、工具授权审批、成果、事件、SQLite/本地存储、日志 |
| 专业执行器层 | Examples 与未来业务程序集 | 通过 `ITaskExecutor` 注册；按任务定义组织步骤、Prompt、模型/工具调用和业务校验 |
| 专业工具/业务接口层 | Examples 与未来业务程序集 | 通过 `ITool` 注册；文档解析、MATLAB/Simulink Adapter、需求查询/保存等由业务方提供；引擎只调度 |

## 2. 程序集与依赖

```text
AI.HumanCollaboration.Abstractions   net9.0
    ↑  ↑  ↑  ↑  ↑
Core (net9.0)  ModelProviders (net9.0)  Wpf (net9.0-windows)  Examples
    ↑               ↑                        ↑                    ↑
Infrastructure ─────┴────────────────────────┴────────────────────┘
    ↑
Demo (WinExe net9.0-windows, 不反向被引用)
```

- **Core** 只引用 Abstractions 和 `Microsoft.Extensions.Logging.Abstractions`。无 WPF/SQLite/Provider SDK/具体业务类型。
- **ModelProviders** 仅依赖 Abstractions；使用 `HttpClient` + `System.Text.Json` 实现真实 OpenAI 兼容协议，不绑定厂商 SDK。
- **Infrastructure** 引用 Abstractions/Core/ModelProviders，实现 `ITaskStore`（SQLite）、`IArtifactStorage`（本地文件）、配置绑定、DI 扩展、文件日志。
- **Wpf** 引用 Abstractions/Core，不直接操作数据库或文件；ViewModel 仅经 `ITaskManager`/`IInteractionService`/`ITaskEventBus`/模型档案查询工作。
- **Examples** 引用 Abstractions/Core/ModelProviders/Infrastructure（为了注册示例 DI 扩展），只包含示例定义、执行器、工具和脚本 Provider。
- **Demo** 引用所有库用于装配；引擎/库项目不引用 Demo。

## 3. 核心对象与创建流程

```text
CreateTaskRequest (TaskType, DefinitionId/Version?, Input, BusinessContext, ModelProfile?)
        │
        ├─ TaskDefinitionCatalog 查找定义（指定版本或同类型最新启用版本）
        ├─ 校验 InputSchema（SimpleJsonSchemaValidator）
        ├─ 可选 ModelProfile 存在性检查（默认使用 resolver 的 DefaultProfile）
        └─ 创建 TaskRecord: Id + 定义完整快照 + 输入快照 + 业务上下文快照 + Created
```

`TaskRecord` 是不可变 record；每次持久化写入完整记录并通过 `TaskStateMachine` 改变状态。任务定义后续更新不会改变已有任务快照。

## 4. 任务状态机

```text
Created ──► Pending ──► Running ──► Completed
               │           ├──────► Failed
               │           ├──────► Cancelled
               │           ├──────► Paused ──► Running
               │           ├──────► WaitingForUser ──► Running
               │           └──────► WaitingForApproval ──► Running
               ├──────► Cancelled
               └──────► Paused ──► Running
WaitingForUser / WaitingForApproval ──► Cancelled
Paused ──► Cancelled
```

终态 `Completed/Failed/Cancelled` 无普通后继；运行中异常不会使进程崩溃，仅当前任务 `Failed` 并保留 `TaskError` 与 `TaskResult.Errors`。`StartAsync` 从 Created 经 Pending 到 Running；`ResumeAsync` 只接受 Paused（等待中的任务须提交交互回答）；`PauseAsync/CancelAsync` 可并发调用，内部用 `_controlGate` 串行化状态变更并在释放后等待运行栈退出。

任务运行器 `RunTaskAsync`：

1. 从 store 取最新 TaskRecord 和定义快照，解析执行器（无执行器 → 失败，不崩溃）。
2. 创建 `TaskExecutionContext`（实现 `ITaskExecutionContext`）代理给执行器。
3. 捕获 `TaskSuspendedException`：交互已持久化且任务已是 waiting，保持运行栈退出。
4. OperationCanceled（暂停/取消导致）不覆盖已经设置的 Paused/Cancelled。
5. 其他异常映射为 `TaskError(code,message)`、`TaskResult.Errors` 持久化并发布 `TaskFailed`。
6. 正常返回的 `TaskResult` 仅接受 Completed 或 Cancelled；聚合已存成果，写 CompletedTime / Result。

## 5. Prompt 与上下文

- `PromptRenderer.Render(definition, task)` 由 `PromptDefinition` 生成 SystemPrompt/UserPrompt；`SystemTemplate` 可显式覆盖默认段落组装；`UserTemplate` 支持 `TaskName/TaskDescription/ProjectContext/InputContent/Input.*/Context.*`。Prompt 各字段自身可以是模板（如 `Objective = "分析 ${TaskName}"`），构建变量时做一次基于当前变量的递归展开。
- `TaskContextManager.BuildModelMessagesAsync` 每次从 store 重建：System 提示 + User 任务输入模板 + 历史可对话消息（Assistant Text、User InteractionResponse、ToolResult 转为用户可见上下文等）。状态/错误/请求消息不进模型上下文，避免无意义的 UI 状态膨胀。新增的额外阶段指令作为最后一条 User 消息。
- 所有用户回答保存在 `InteractionResponse` 消息，带有原交互 ID；执行器恢复重跑时通过任务内交互幂等键读取同一回答，不创建新任务、不重新上传源文档。
- `ITaskExecutionContext.SaveCheckpointAsync/GetCheckpoint` 保存业务步骤检查点 JSON；`ReportProgressAsync` 更新阶段与百分比。Checkpoint 是示例执行器避免重复调模型/工具的方式，核心不内置业务步骤。
- 未来上下文压缩/摘要可在 `TaskContextManager` 中实现，不影响执行器接口和消息持久化模型。

## 6. 人机交互

`ITaskExecutionContext.AskAsync(draft)` → `TaskEngine.SuspendForInteractionAsync`：

1. 以任务内 `Key` 查重；存在且已处理时直接返回保存的 `InteractionResponse`（恢复幂等）；存在且 Pending 时返回并以 `TaskSuspendedException` 退出。
2. 新请求经 `InteractionValidator.ValidateDraft` 后写 interactions + `InteractionRequest` 消息；任务状态置 `WaitingForUser`（Approval 类型为 `WaitingForApproval`），记录 PendingInteractionId，发布事件。
3. 执行器收到异常/挂起返回后，运行栈结束；不阻塞 UI。
4. `IInteractionService.SubmitAsync`（TaskEngine 实现）：检查 Pending、过期、类型/必填/范围/选项/表单字段；写回答并更新状态；追加 `InteractionResponse` 消息；将任务状态置 Running；启动同一 TaskId 的执行（从检查点重建上下文）；返回更新后的交互（已走到下一个等待/终态）。
5. 交互种类及程序校验：TextInput（必填/长度/正则）；SingleChoice（必须且仅一个有效选项）；MultipleChoice（有效、去重、至少一个如必填）；Confirmation/Approval（必须明确确认/拒绝，映射 Approved/Rejected）；Form（字段定义、未知字段拒绝、必填、文本长度/正则、Number 类型与范围、Select/Single/Multiple 成员校验、Date/DateTime 格式）。
6. 过期回答（ExpiresAt 已到）将交互置 Expired、任务 Failed（InteractionExpired）并抛 `InteractionExpiredException`；同一交互重复提交抛 `InteractionValidationException`。
7. 取消任务会把 Pending 交互置 Cancelled，晚到回答被拒绝。

状态为 Waiting 的交互（包括 PendingApproval 的工具关联交互）持久化；重启后保持等待，可通过同一 `SubmitAsync` 恢复原任务。

## 7. 工具、授权与审批

`ITool` 声明 `ToolId/Name/Description/Permission/ParametersSchemaJson/ExecuteAsync`。`ToolRegistry` 可注册/注销/查询；`ToolInvoker` 由引擎独占：

1. 参数先经 `SimpleJsonSchemaValidator` 校验（JSON Schema 子集：object/array/string/number/integer/boolean/null，required、properties、additionalProperties:false、items、enum、const、minimum/maximum、minLength/maxLength、pattern、minItems/maxItems）。
2. 任务定义的 `Tools` 授权表必须包含工具且授予权限 ≥ 工具所需（ReadOnly=0, Write=1, HighRisk=2）；否则抛 `ToolAuthorizationException`。
3. 按 `(TaskId, StepKey)` 查已有 ToolCall：
   - Succeeded/Failed/Denied/Cancelled：返回缓存结果，不重复执行（防重放/重复副作用）。
   - PendingApproval：查询关联交互。Pending → 返回等待；Approved → 执行（WasApproved=true）；Rejected → Denied；Cancelled/Expired → Cancelled。
   - Running：无法确定是否已产生副作用，抛 `ToolExecutionException`，不自动重试。
4. 新调用：先写 ToolCall Running（高风险写 PendingApproval）；HighRisk 工具无条件需要人工审批（`InteractionType.Approval`，幂等键 `tool-approval:<step>`），创建交互并暂停任务。批准后执行；拒绝/取消不执行。普通 ReadOnly/Write 工具直接执行。
5. 执行结果写 `ToolResult`、状态/摘要/错误/ResultJson/WasApproved、时间；追加 ToolCall 与 ToolResult 消息（UI 将长工具 payload 摘要显示，完整 payload 持久化在 ToolCall.ResultJson）；异常捕获为 ToolExecutionException 并保留错误调用记录。
6. 工具本身不直接写业务数据/文件；示例模型工具返回描述内容，由执行器经 `SaveArtifactAsync` 把 File 内容交给 `IArtifactStorage` 保存。真实业务工具未来按相同权限/审批约束注册。

## 8. 模型调用

- `IModelProvider.GenerateAsync(ModelRequest, ct)`；`ModelRequest` 包含模型名、`ChatMessage` 列表、Temperature、MaxTokens、OutputFormat(Text/JsonObject)、JsonSchema 提示；`ModelResponse` 包含正文、可选结构化 JsonElement、Usage、FinishReason、ResponseId。
- `ModelProviderRegistry` 按 `ModelProfilesOptions` 解析 Profile；`OpenAiCompatibleModelProvider` 将 `endpoint + /chat/completions` 作为 URL，密钥只放 Authorization Bearer 头；发送 JSON 请求；当请求 JsonObject 时先尝试 `response_format: json_object`，若网关以 400 且错误含 `response_format` 则自动回退一次去掉该字段，仍由 `StructuredOutputParser` 校验 JSON。
- 超时由 linked CTS（Profile.TimeoutSeconds）执行，外部调用取消透传；HTTP 非成功状态映射 `ModelProviderException(StatusCode)`；网络错误 `IsNetworkError=true`；超时 `ModelTimeoutException`；无效 JSON → `ModelOutputFormatException`；配置缺密钥 → `ModelConfigurationException`。错误与日志不包含 Authorization/密钥（响应正文如回显密钥会替换为 `[REDACTED]`）。
- 每次调用（成功/失败/取消）在 Core 持久化 `ModelCallRecord`：Provider/Model/Profile、请求 JSON（消息/参数，无 headers/API key）、响应正文、Token usage、耗时、错误代码/信息；成功消息进入上下文。
- `OpenAiCompatibleModelProvider` 也实现 `IModelStreamingProvider.GenerateStreamAsync`（SSE `data:` 解析、增量 content、finish_reason、usage）；首期 WPF 不消费流式增量，仅展示完成消息；流式路径为后续保留。
- 示例 `ScriptedModelProvider` 显式 ProviderId `scripted-demo`，仅用于离线 Demo/测试，不参与真实模型验证；真实模型通过 `tokenhub` Profile 调用。
- 当前 Demo 的 `DefaultProfileName` 为 `tokenhub`，模型 `DeepSeek-V4.1-Flash-1017`，密钥环境变量名 `DFRD_API_API_KEY`（配置中仅保存变量名）。`IModelProviderResolver.DefaultProfileName` 同时供 `Resolve(null)` 默认调用和 WPF 初始 Profile 选择使用；`AI_HUMAN_COLLAB_MODEL_PROFILE` 环境变量覆盖后两者均跟随。`offline` 可通过界面下拉或该环境变量切回。

## 9. 成果管理

`Artifact` 字段：ArtifactId、TaskId、Type、Name、Description、Content 或 StorageReference、CreatedTime、Metadata。`ArtifactDraft` 支持 FileName。Core `SaveArtifactAsync`：

- 非文件类型（Text/Json/Report/StructuredData 等）可内联 Content；UI 显示摘要/引用。
- File 类型或带 FileName 的成果写 `IArtifactStorage.SaveTextAsync(taskId, artifactId, fileName, content)` 到 `ArtifactRoot/<taskId:N>/<artifactId:N>/<safeName>`，返回相对引用，Content 为空；启动/配置根目录外遍历被拒绝。
- 成果表按 TaskId 查询；Engine 完成时将成果列表聚合进 `TaskResult.Artifacts`；中等异常时保留已存成果引用。业务模块负责专业结构校验/正式入库/版本。

## 10. 持久化

`SqliteTaskStore` 使用 `Microsoft.Data.Sqlite`（无 EF 依赖），WAL 模式、连接池、写操作经单进程 `SemaphoreSlim` 串行、参数化 SQL、外键级联。表：

| 表 | 关键列 |
| --- | --- |
| tasks | task_id PK, task_type, task_name, definition_id/version, definition_snapshot_json, status, created/started/completed/updated_time, input_snapshot_json, business_context_json, model_profile, current_stage, progress, checkpoint_json, pending_interaction_id, result_json, error_json |
| messages | task_id, sequence, message_id, role, type, content, created_time, interaction_id, metadata_json; PK(task_id,sequence) |
| interactions | interaction_id PK, task_id, key, title, description, type, options_json, fields_json, constraints_json, required, created_time, expires_at, status, response_json, answered_time; UNIQUE(task_id,key) |
| tool_calls | tool_call_id PK, task_id, step_key, tool_id/name, permission, arguments_json, status, started/completed_time, result_json, summary, error, approval_interaction_id, was_approved; UNIQUE(task_id,step_key) |
| model_calls | model_call_id PK, task_id, provider_id, model_name, profile_name, request_json, response_content, prompt/completion/total_tokens, status, started/completed_time, duration_ms, error_code, error_message |
| artifacts | artifact_id PK, task_id, type, name, description, content, storage_reference, created_time, metadata_json |
| task_definitions | definition_id + version PK, task_type, name, enabled, json, created_time |

所有时间 UTC 往返；定义快照、输入快照和复杂对象用 `System.Text.Json` Web 默认选项（String enum、不写 null、中文可读）。`ITaskStore` 可被其他数据库/内存实现替换；Core 不依赖 SQLite。`LocalArtifactStorage` 可被其他 `IArtifactStorage` 实现替换。

## 11. 恢复

`RecoverAsync()` 是应用启动的显式检查（Demo 启动调用），不会执行任务：

- WaitingForUser/WaitingForApproval：保持原状态与 PendingInteractionId，报告到 `WaitingTasks`；原回答继续提交即可恢复。
- Paused：报告到 `PausedTasks`，`ResumeAsync` 可继续。
- Running：当前进程无内存 RunHandle（重启丢失）；为防重复副作用，标记 Failed / `ExecutionInterrupted`，写 Error、TaskResult.Errors、无法恢复原因和记录消息，报告到 `InterruptedTasks`。不静默重跑。
- Pending：报告到 `PendingTasks`，可显式 StartAsync。
- Completed/Failed/Cancelled：保持不变。

应用重新启动后可查询历史任务、消息、交互/回答、工具调用、模型调用、成果；`GetResultAsync` 返回 Completed/Cancelled/Failed 的结果（失败时 Errors 包含原因）。

## 12. 事件与线程

`TaskEventBus` 进程内线程安全发布 TaskCreated、TaskStatusChanged、MessageAdded、InteractionCreated/Updated、ToolCallChanged、ModelCallChanged、ArtifactAdded、TaskCompleted/Failed。订阅者异常被日志记录且不影响任务。WPF ViewModel 收到事件后用 `Dispatcher.BeginInvoke` 调度后台优先级刷新，并合并连续刷新；`TaskEngine` 的 `RunTaskAsync` 不依赖 UI 线程，不使用 `Dispatcher`，Core 只使用 async/await 和可取消 token。

## 13. 安全边界

- API Key：仅 Profile 配置的环境变量解析，不写配置文件模板，不写日志、异常（脱敏）、请求记录/事件/仓库。Demo 页面仅显示 Profile 名。
- 文件工具：显式允许根目录 + canonical/full path 校验 + 文件存在/大小/扩展名白名单；相对路径逐一解析允许根；禁止根外路径与目录穿越。
- 成果存储：根外 `ResolvePath` 返回 null；保存时 `Path.GetFileName` 清洗/无效字符替换，仍检查规范化根前缀。
- 模型输出不能直接调用工具/改变状态：输出必须经执行器解析、`SimpleJsonSchemaValidator` 与 `OutputSchema` 校验；工具只能由执行器通过 `ITaskExecutionContext.InvokeToolAsync` 请求并由引擎再校验权限/参数/审批。
- 高风险工具必须审批；拒绝/取消不执行；取消后的 late answer 被拒绝；已成功工具/已答交互按幂等键不重复副作用。
- 日志不写密钥/headers；持久化输入/提示/messages 可能包含业务数据，部署时应按业务数据敏感级别保护数据目录（未内置静态加密）。

## 14. 扩展点

| 需求 | 扩展方式 |
| --- | --- |
| 新增任务类型 | 写 `TaskDefinition`（JSON/C#/配置加载器），实现 `ITaskExecutor` 并 `ITaskExecutorRegistry.Register`；无需修改 Core 状态机/任务引擎。 |
| 新增工具 | 实现 `ITool` 并 `IToolRegistry.Register`（可通过 DI `AddSingleton<ITool,...>` 与示例注册流程），在定义 `Tools` 中授权。 |
| 新增模型提供商 | 实现 `IModelProvider` + `IModelProviderResolver` 注册新 Profile 类型/路由；核心调用不变。 |
| 更换存储 | 实现 `ITaskStore`/`IArtifactStorage` 并替换 DI 注册。 |
| 新业务页面嵌入 | 引用 Wpf 程序集，承载 `AiWorkspaceControl` 或 `AiTaskPanelControl`，通过 TaskId 绑定；同一 `ITaskManager`/事件总线。 |
| 新交互字段 | 扩展 FormFieldType+`InteractionValidator`+Wpf 模板/字段 ViewModel；现有类型保持兼容。 |
| 任务定义加载 | 未来可在 Core 增加 JSON 定义加载器/可视化编辑器；`ITaskDefinitionCatalog.Register` 已支持版本化对象。 |

## 15. 主应用集成增量（2026-12-28）

- 引擎增量：任务保存 `SourceType/BusinessModuleId/BusinessObjectId/ModelProfileVersion/ModelProfileSnapshotJson/ModelSelectionMode/AllowedModelProfileIdsJson`；模型调用保存档案版本/快照；`TaskQuery` 支持来源作用域；SQLite 幂等增量加列与索引，旧库旧行保持可读。
- 可选策略/服务：`ITaskCreationPolicy`（默认全允许）、`ITaskModelSwitchService`（仅 Created；Fixed/UseGlobalDefault 拒绝，Selectable 校验列表）；`IModelProviderSnapshotResolver` 让执行按创建/切换时冻结的快照解析 Provider，未实现时保持原 `Resolve` 行为。
- 安全边界：快照不得包含 API Key；密钥由宿主 resolver 在执行时注入（主应用使用 DPAPI/环境变量）；`TaskEngine` 只持久化非敏感配置与调用元数据。
- WPF 宿主适配：`AiWorkspaceHostOptions`（作用域、是否允许创建、是否显示内置创建面板/主题按钮、页头）、`CreationContent/CreationContentTemplate` 注入自定义创建面板、响应式右栏、主题色板对齐、可访问名称；默认参数保持 Demo 兼容。
- `Examples` 信封解析对真实模型输出做容错（问题 options 字符串/对象、id/type 等键名、最终阶段缺省 status=ready）；无业务写入。
- 设计边界：主应用设置、模型档案管理、DPAPI 密钥保护、业务模块默认模型策略均由宿主负责；本基座不依赖主应用。

## 16. 长回复 Markdown 渲染与截断提示（2026-12-28）

- **渲染分层**：`AI.HumanCollaboration.Abstractions.Common.Markdown` 提供纯 net9.0、无 WPF 依赖的块/行内解析模型；`AI.HumanCollaboration.Wpf.Controls.MarkdownMessageView` 只负责把解析结果映射为原生 WPF 元素（标题、段落、可换行代码块、列表、Star 列宽表格、引用、分隔线、超链接）。解析与渲染不截断内容，不支持的语法按字面文本保留。
- **单一滚动与自动到底**：`MarkdownMessageView` 不创建内层 `ScrollViewer`；消息区保持一个纵向滚动容器。`AiWorkspaceControl` 在消息 Add/Reset 及页面加载后，以待消息布局完成再滚动，避免可变高度 Markdown 测量滞后造成停在半途。
- **截断识别**：`TaskEngine` 在成功模型响应的 Assistant Text 消息 `MetadataJson` 中记录 `finishReason`/`truncated`；识别 `length/max_tokens/max_output_tokens/model_length/token_limit` 时追加 `MessageType.Status` 警告，并把带截断标记的 Text 消息数量作为警告追加至 `TaskResult.Warnings`。模型实际返回的正文原样保留；系统不自动续写、拼接或补全，不改变调用次数/任务策略/生命周期，也不需要 SQLite schema 迁移。
- **历史兼容**：旧版本宿主或旧引擎可能已经持久化了截短的完成状态/摘要；WPF ViewModel 仅在显示层将其替换为“历史摘要曾被截短、完整内容见消息/成果”的说明，不修改底层记录。新宿主仍应确保完整模型回答以 Assistant Text 消息和成果保存。
- **边界**：轻量 Markdown 子集（非完整 CommonMark）；不支持图片、数学公式、HTML、嵌套表格、语法高亮；首期仍只渲染完成消息，不处理流式增量。

## 17. 多协议适配与任务级推理（2026-12-28）

- **协议层**：`ModelProviders.Protocols.IModelProtocolAdapter` 由四个独立 Adapter 实现（OpenAI Chat Completions、OpenAI Responses、Anthropic Messages、Google Gemini），统一负责 URL/认证、消息与多模态转换、System、JSON 输出、工具定义/调用、SSE 解析、usage/finish reason、错误映射。`ModelProtocolProvider` 只做协议无关的 HTTP、超时、错误分类与密钥脱敏，不包含按协议判断的分支。
- **推理映射**：`ModelReasoningConfiguration` 包含支持状态、全局确认、每级 `ParameterName`（支持点分路径）、`Location`、`ValueType`、`ParameterValue`、`IsConfirmed`。Adapter 通过共享映射助手把所选等级写入请求体/查询字符串；Off 无显式确认映射时不发送参数，未确认/缺映射的非 Off 等级被拒绝。
- **任务级配置与快照**：`TaskRecord` 增加 `ReasoningLevel`、`AllowedReasoningLevelsJson`；`TaskEngine` 创建/启动前切换时解析模型与推理等级，冻结到 `ModelProfileSnapshotJson`（含能力、映射、参数、版本）；执行时优先按快照解析，历史/旧快照兼容。模型调用记录补充 ModelId/ProviderName/Protocol/ReasoningLevel。
- **能力与策略校验**：`TaskEngine` 对文本/图片/文件输入、JSON、工具、非 Off 推理做能力校验；`IModelProviderReasoningResolver` 为可选解析器扩展，未实现时旧 Provider 保持兼容；`ITaskModelSwitchService.UpdateExecutionConfigurationBeforeStartAsync` 仅允许 Created 任务并校验业务允许列表/固定模型/推理范围。
- **边界**：模型原生工具调用循环尚未接入任务执行器（适配器已支持请求/响应转换）；图片/文件输入未在现有业务执行器/UI 中开放；Anthropic JSON 采用提示词约束；上下文 Token 预计算未实现。

## 18. 模型列表发现与推理预算协调（2026-12-29）

- **独立发现服务**：`ModelProviders.Protocols.ProtocolModelListingService` 根据 `ModelListingContext`（协议、BaseUrl、API Key、超时）查询模型列表；它是独立于 `IModelProtocolAdapter` 的能力，支持聊天调用不代表服务提供模型列表，未提供时可转手动新增。
- **四协议规则**：
  - OpenAI Chat Completions / OpenAI Responses：`GET {BaseUrl}/models`，`Authorization: Bearer`；读取 `data[].id` 及可选显示名/说明/归属。
  - Anthropic Messages：`GET {BaseUrl}/models?limit=1000`，`x-api-key` 与 `anthropic-version: 2023-06-01`；按 `has_more` / `last_id` 使用 `after_id` 分页，最多 10 页。
  - Google Gemini：`GET {BaseUrl}/models?pageSize=1000`，`x-goog-api-key`；使用 `nextPageToken/pageToken` 分页（最多 10 页），剥离 `models/` 前缀；当服务提供 `supportedGenerationMethods` 时仅保留含 `generateContent` 的模型。
- **错误语义**：`404 / 405 / 501` 返回 `Unsupported`（不是空成功）；`401/403`、`429`、5xx、网络/DNS、超时与无效 JSON/缺少列表数组分别返回失败状态与分类。错误文本/响应体中的 API Key 被脱敏，不记录认证头。
- **Anthropic 思考预算协调**：适配器应用推理映射后，若 `thinking.type=enabled` 且 `budget_tokens >= max_tokens`（包含未配置最大输出时的默认 4096），将本次请求 `max_tokens` 提高到 `budget_tokens + 1024`；不改变客户端选择的最大输出配置或任务快照。
- **测试边界**：四协议列表发现由本地 HTTP 替身测试认证、分页、过滤、Unsupported 与错误分类；2026-12-28 与 2026-12-29 早期模型列表增量验证时真实外部 Tokenhub 服务返回 HTTP 503；同日后续交互闭环实网验证时 Tokenhub 已恢复 HTTP 200（见 §19）。

## 19. 统一模型交互意图与完成保护（2026-12-29）

- **统一协议**：`Abstractions.Common.ModelInteractionProtocol` 将模型响应的 `completed / needs_info / needs_choice / needs_confirmation / failed`（兼容 `ready`）解析为 `ModelInteractionIntent`。`ResponseSchema` 作为规划/最终回答调用的 JSON schema；`Parse(JsonElement)` 严格校验 status、summary、questions、id、类型、required、options、validation、form fields 与 context，错误统一为 `ModelOutputFormatException`。
- **复用现有交互模型**：协议的输出是既有 `InteractionRequestDraft` 列表，不创建第二套交互数据模型。单问题映射 TextInput / SingleChoice / MultipleChoice / Confirmation / Form（number/date/datetime 单问题以 Form 字段承载）；多个问题合并为一个 Form，字段保留各自 id、label、description、required、options、validation；模型不能请求 `Approval`（高风险工具审批仍由 ToolInvoker 权限机制产生）。`needs_info`/`needs_confirmation` 若没有 questions 但 summary 非空，会生成带 warning 的文本/确认交互；`needs_choice` 必须提供有效 options。
- **执行与完成保护**：执行器（通用助手）在规划与最终回答阶段均调用该协议；`needs_*` 经 `context.AskAsync` 创建 InteractionRequest，TaskEngine 进入 WaitingForUser 并挂起执行器；用户在 SubmitAsync 校验保存 InteractionResponse 后以同一 TaskId 恢复。`TaskEngine.RunTaskAsync` 在写 Completed 前查询 Pending interactions，存在时取消 Pending 并抛 `TaskExecutionException`，FailRunAsync 清空 PendingInteractionId，避免执行器忽略交互直接完成任务。
- **上下文与历史**：TaskEngine 将 InteractionResponse 作为 `[用户回答]` 加入后续模型上下文；TaskContextManager 的 InteractionRequest 消息保留 Form 字段/约束明细；WPF 交互视图显示必填标记与错误，提交失败保留输入和验证错误，历史消息加载时映射交互状态。
- **测试**：`ModelInteractionProtocolTests` 28 个用例覆盖协议与校验；`TaskCompletionGuardTests` 覆盖 Pending 交互完成兜底；四协议现有测试全部保留通过。后续主应用真实 TokenHub 端到端验证已完成（2026-12-29 外部服务恢复 HTTP 200，模型返回 Form 交互并由用户回答后完成），本仓库 live opt-in 测试未另行执行。

## 20. Provider 自定义请求头与任务会话 ID（2026-12-29）

- **配置模型**：`Abstractions.Models.ModelRequestHeader` 包含 `Name`、`Value` 与 `ValueSource`（`Static` / `SessionId`）。`ModelRequestHeaderRules` 统一校验名称、长度、保留 Header、重复项与静态值控制字符；`SessionId` 项强制 `Value` 为空，并在请求时从 `ModelRequest.SessionId` 解析，避免将实际 Session ID 固定在 Provider 配置中。
- **会话生命周期**：`ModelSessionIds.ForTask(Guid taskId)` 直接复用持久化 TaskId 的 `D` 格式字符串。`TaskEngine.ExecuteModelTurnAsync` 对每次模型调用设置该值，因此同一任务跨规划/最终回答、WaitingForUser 回答恢复、暂停/恢复与应用重启保持同一 Session ID；不同任务因 TaskId 不同而隔离。连接测试和模型列表发现使用 `ModelSessionIds.CreateEphemeral()` 生成的独立临时 GUID，不持久化、不复用为正式任务会话。`ModelProfileSnapshot.CustomHeaders` 仅保存定义（`SessionId` 的 `Value` 为空）。
- **发送前注入**：`ModelProtocolProvider.BuildContext` 解析 Header；`ModelProtocolCallContext.CustomHeaders` 只保存当前请求的解析结果。Provider 在 `IModelProtocolAdapter.CreateRequest` 后、`HttpClient.SendAsync` 前调用 `ProtocolRequestHelpers.ApplyCustomHeaders`，将值写入 `HttpRequestMessage.Headers`；普通与流式请求均使用同一路径。Header 不进入 JSON Body/模型消息；校验拒绝 `Authorization`、协议认证头、`Accept` 与内容/传输保留 Header，协议适配器原有 Authorization 不被替换。未配置自定义 Header 时不产生任何专用 Header 或会话依赖。
- **通用性**：支持四种协议（Chat Completions、Responses、Anthropic、Gemini）；模型发现 `ProtocolModelListingService` 也接收自定义 Header 与显式/临时 Session ID。没有 OpenCodeGo 专用分支，任何 Provider 都可通过相同配置复用。
- **安全与日志**：Provider 在 HTTP 错误、流式错误、DNS/网络错误中同时脱敏 API Key、静态 Header 值与解析后的 Session ID；连接测试/模型发现结果复用脱敏路径，日志只记录 Provider/协议/模型与错误类别，不记录 Header 内容。任务/调用记录不加入 Header 值或 Session ID；Header 配置中的静态值可能随 Provider/任务快照保存，API Key 仍始终由宿主 DPAPI/环境变量负责。
- **测试**：新增 `ModelRequestHeaderTests`（8）、`TaskSessionHeaderTests`（3）、模型列表自定义 Header 用例（1），共 12 个用例；使用模拟 HTTP Handler 捕获实际请求的 Header、Content Header、Authorization 与 Body，验证两类 OpenAI 协议、流式路径、保留 Header 拒绝、错误脱敏、连接测试临时会话、任务等待/暂停/重启后的 Session 稳定性与任务隔离。Debug/Release 总计 **139/139** 通过。宿主主应用另完成真实 OpenCodeGo Responses 连接测试与 `deepseek-v4.1-flash` 正式任务实网验证（详见主应用修复报告）。

## 21. 工作空间左栏约束滚动与滚轮路由（2026-12-29）

- **根因**：三栏工作区的左侧 `LeftPanel` 原为 5 行 Grid，宿主注入的 `CreationContent`（主应用新建通用任务表单）放在 `Height="Auto"` 行且没有 ScrollViewer。展开表单的测量高度不受面板高度约束，内容溢出卡片底部并挤占任务列表，滚轮和滚动条均无法访问隐藏内容。
- **布局修复**：左侧 Grid 缩减为 3 行：标题 `Auto`、搜索/状态筛选 `Auto`、剩余高度 `*`。第三行唯一的 `ScrollViewer`（`LeftContentScroll`）承载内置新建任务面板、宿主自定义创建内容、任务列表标题与任务列表；`VerticalScrollBarVisibility=Auto`、`HorizontalScrollBarVisibility=Disabled`、`CanContentScroll=False`、`PanningMode=VerticalOnly`。任务列表内部纵向滚动条禁用，避免嵌套纵向滚动。中间对话区与右侧详情区不在该 ScrollViewer 内，未修改其结构。
- **滚轮/触控板路由**：`PreviewMouseWheel` 在滚动容器层统一处理，按 `SystemParameters.WheelScrollLines` 与 `e.Delta / 120.0` 换算，支持鼠标及精密触控板小增量；位于闭合 ComboBox、任务列表或其他嵌套控件上时滚动外层，避免下拉选择被误改。多行 TextBox 仅在其内部仍有对应方向可滚动空间时保留内部滚动，到边界后交回外层。
- **视觉与回归**：浅色、深色主题共用相同的受限布局；最大化、还原及缩放窗口时滚动高度自动重算。主应用在完整主应用隔离副本中通过真实 UI 自动化/鼠标事件验证滚轮、精密滚轮小增量、滚动条拖动、窗口尺寸变化与浅/深色主题；AI 基座现有 139 项自动化测试保持全部通过（本轮为纯 WPF 布局与输入处理，无后端契约变更）。
