# 集成扩展接口与兼容说明（主应用接入）

> 2026-12-29。以下能力为独立主应用（工程工具箱）接入本基座时增加的**向后兼容增量**。现有 Demo、Examples、原 56 项测试与 `ITaskManager` 既有方法保持可用（Provider/Model 重构、模型列表发现、交互协议与 Provider 自定义 Header 增量后总计 139 项）；默认创建策略允许所有请求，旧数据库自动增量升级。

## 1. 任务来源与业务上下文

`TaskRecord`、`CreateTaskRequest` 新增可选字段：

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `SourceType` | `TaskSourceType?` | `User`（自由任务）/ `BusinessModule`（专业任务） |
| `BusinessModuleId` | `string?` | 业务模块标识 |
| `BusinessObjectId` | `string?` | 业务对象标识 |
| `ModelProfileVersion` | `string?` | 创建/切换时冻结的档案版本 |
| `ModelProfileSnapshotJson` | `string?` | 非敏感调用配置快照 JSON，不含 API Key |
| `ModelSelectionMode` | `ModelSelectionPolicyMode?` | `UseGlobalDefault` / `Fixed` / `Selectable` |
| `AllowedModelProfileIdsJson` | `string?` | `Selectable` 允许的档案 ID 字符串数组 |

`TaskQuery` 新增 `SourceType`、`BusinessModuleId`、`BusinessObjectId` 精确过滤。`ITaskStore` 接口方法签名不变；`SqliteTaskStore` 在 `InitializeAsync` 中通过 `PRAGMA table_info` + `ALTER TABLE ADD COLUMN` 幂等补充可空列，并创建 `ix_tasks_source_scope`；旧行保留且新字段为 null，旧数据无需重建。

`ModelCallRecord` 新增 `ProfileVersion`、`ProfileSnapshotJson`；`TaskEventType` 新增 `TaskUpdated`。

## 2. 模型快照与解析

`ModelProviderSelection` 新增可选：

```csharp
public string ProfileDisplayName { get; init; }
public string? ProfileVersion { get; init; }
public string? ProfileSnapshotJson { get; init; }
```

`ModelProfileSnapshot` 仅描述非敏感调用配置：`ProfileId, DisplayName, Version, Provider, Model, Endpoint, ApiKeyEnvironmentVariable, Temperature, MaxTokens, TimeoutSeconds, UseResponseFormat`。

可选能力接口：

```csharp
public interface IModelProviderSnapshotResolver
{
    ModelProviderSelection ResolveSnapshot(string profileName, string? profileVersion, string? snapshotJson);
}
```

- `TaskEngine.CreateTaskAsync` 在显式提供 `ModelProfile` 时调用 resolver，冻结版本/快照（实现方必须不把密钥放入 selection 的快照）。
- `TaskEngine` 执行模型调用时，若任务有快照且 resolver 实现 `IModelProviderSnapshotResolver`，优先按快照解析；否则退回 `Resolve(task.ModelProfile)`，保持旧实现兼容。
- 模型调用记录的版本/快照优先取自调用解析结果，其次取自任务快照。
- 工作流语义：自由任务/Selectable 业务任务在启动前可切换模型；切换会更新任务快照并发布 `TaskUpdated`。任务开始执行后不能再切换。

## 3. 任务创建策略

```csharp
public interface ITaskCreationPolicy
{
    ValueTask AuthorizeAsync(CreateTaskRequest request, CancellationToken cancellationToken = default);
}
```

- DI 默认注册 `AllowAllTaskCreationPolicy`；宿主可在 `AddAIHumanCollaboration` 之后注册自己的策略（后者生效）。
- `TaskEngine.CreateTaskAsync` 在持久化前调用策略；拒绝时抛 `TaskCreationDeniedException`（`Code = TaskCreationDenied`）。
- 主要主应用策略示例：`User` 仅允许通用助手定义、`BusinessModule` 必须带模块/对象与显式 `ModelSelectionMode`，`Selectable` 必须有非空允许列表。

## 4. 开始前模型切换

```csharp
public interface ITaskModelSwitchService
{
    Task<TaskRecord> UpdateModelBeforeStartAsync(Guid taskId, string? modelProfile, CancellationToken cancellationToken = default);
}
```

- 由 `TaskEngine` 实现并在 DI 中注册。
- 仅 `Created` 任务允许；`Pending/Running/Waiting/Paused/终态` 抛 `TaskStateException`。
- `Fixed` / `UseGlobalDefault` 模式抛 `TaskCreationDeniedException`；`Selectable` 必须命中允许档案；自由任务（mode=null）允许任意 resolver 可解析档案。
- 更新成功后写入状态消息并发布 `TaskUpdated`；不改变来源/业务上下文/策略。

## 5. WPF 宿主扩展

`AiWorkspaceViewModel` 构造函数增加可选末位参数 `AiWorkspaceHostOptions? hostOptions = null`（现有调用无需修改）：

```csharp
public sealed class AiWorkspaceHostOptions
{
    public bool AllowCreate { get; init; } = true;
    public bool ShowBuiltInCreatePanel { get; init; } = true;
    public bool ShowThemeToggle { get; init; } = true;
    public string HeaderTitle { get; init; } = "AI 人机协同工作区";
    public string HeaderSubtitle { get; init; } = "任务持续运行 · 人机交互 · 可恢复上下文";
    public TaskQuery? Scope { get; init; }
}
```

VM 暴露只读 `AllowCreate/ShowBuiltInCreatePanel/ShowThemeToggle/HeaderTitle/HeaderSubtitle/SelectedTaskRecord`，以及 `SelectedTaskChanged` 事件；`Scope` 会与搜索/状态筛选组合到所有任务查询中。

`AiWorkspaceControl` 新增依赖属性：

```csharp
CreationContent             // object?，宿主的自定义新建面板
CreationContentTemplate     // DataTemplate?
```

- `ShowBuiltInCreatePanel=false` 时隐藏 Demo 的“定义+JSON”表单；宿主通过 `CreationContent` 注入自己的创建面板（例如主应用自由任务面板）。
- `AllowCreate=false` 时内置创建命令会拒绝；结合 `Scope` 与 `ShowBuiltInCreatePanel=false` 用于联动模式。
- `HeaderTitle/HeaderSubtitle/ShowThemeToggle` 用于隐藏 Demo 专用主题按钮与标题。
- `AiWorkspaceControl` 不再强制 `MinWidth=1040/MinHeight=640`；当 ActualWidth < 1080 DIP 时，右栏折叠为底部“显示任务详情/返回任务列表”切换，宽屏仍三列。宿主页不显示 Demo 独立窗口标题栏。
- 主题资源色板/字体与主应用 Fluent 主题 token 对齐；`IsDarkTheme` 继续由宿主同步。
- 任务列表项、交互文本输入、单选/复选选项补充 `AutomationProperties.Name`，便于辅助技术和 UI 自动化。

## 6. 示例执行器对真实模型输出的容错

`Examples.ExecutorHelpers.ParseEnvelope` 改为手工读取信封：

- 问题数组接受 `key/id`、`title/label`、`question/description/text`、`kind/type`；
- `options` 接受字符串数组（生成 `opt-1...` 选项）或对象数组（`id/key/value` + `title/label/value/id`）；`fields` 沿用既有 JSON 结构；
- 最终阶段缺少 `status` 时默认 `ready`（与旧 `ModelEnvelope` 默认值一致）。

该改动解决真实模型常见输出 `questions:[{id,type,question,options:["A","B"]}]` 被严格 DTO 拒绝的问题，不改变脚本 Provider/既有测试数据格式。

## 7. 验证

- AI 基座 Debug/Release 构建 **0 警告 / 0 错误**；Debug/Release 非 live 测试 **139/139** 通过。历史阶段带 `AI_HUMAN_COLLAB_RUN_LIVE=1` 与 `DFRD_API_API_KEY` 为 61/61；Provider/Model 重构及模型列表发现历史验证时外部 Tokenhub 返回 HTTP 503，未将当次 live 测试标记为通过。同日后续主应用交互闭环与 OpenCodeGo Provider 真实 Responses 请求由主应用验证成功；AI 基座自身 opt-in live 测试未重复执行。
- 新增测试覆盖来源/快照/调用记录、创建策略、开始前切换与策略校验、快照解析、旧库升级、真实模型形态问题信封与交互恢复。
- 集成增量时为 56/56；长回复修复新增 5 项测试为 61/61；Provider/Model 重构新增 27 项（四协议 Adapter 21 项 + 任务推理 6 项）为 88/88；模型列表发现新增 10 个用例为 98/98；交互意图协议新增 28 个用例（`ModelInteractionProtocolTests`）+ 1 个完成保护测试（`TaskCompletionGuardTests`）为 127/127；Provider 自定义 Header 与任务会话新增 12 个用例（`ModelRequestHeaderTests` 8、`TaskSessionHeaderTests` 3、列表 Header 1）为 139/139。
- 主应用集成结果见主应用仓库 `docs/AiIntegrationTestReport.md`。

## 8. 兼容性注意

- 数据库新增列可空；旧行在 UI 中来源显示“未记录”、模型显示名回退 profile 字符串。旧主应用未配置快照的调用仍走 `Resolve(profile)`。
- `AiWorkspaceViewModel` 构造函数参数可选追加，不破坏旧调用（Microsoft DI 也能解析未注册的可选参数默认值）。
- 主应用提供自定义 `IModelProviderResolver` 时必须自行保证 `ProfileNames`/`DefaultProfileName` 与创建策略一致，并在快照中排除密钥。

## 9. 长回复 Markdown 渲染与长度上限提示（2026-12-28）

- `AI.HumanCollaboration.Abstractions.Common.Markdown` 提供无 WPF 依赖的 `MarkdownDocumentParser`/`MarkdownInlineParser` 与块/行内模型；支持 ATX 标题、段落、围栏代码块（未闭合围栏保留剩余行）、引用、有序/无序/嵌套列表、管道表格、分隔线、行内代码/粗体/斜体/链接，不支持的语法按字面文本保留，不截断内容。
- `AI.HumanCollaboration.Wpf.Controls.MarkdownMessageView` 将 Assistant Text 以原生 WPF 元素渲染（代码块自动换行、表格 Star 列宽与单元格换行、动态主题资源）；不创建内层 `ScrollViewer`，消息仍由 `AiWorkspaceControl` 的单一 `MessagesScroll` 纵向滚动，布局完成后滚动到底。
- `TaskEngine` 在 Assistant Text 消息现有 `MetadataJson` 中附加 `finishReason`/`truncated`；识别 `length/max_tokens/max_output_tokens/model_length/token_limit` 时追加“回复可能未完成”的 Status 警告，并将截断计数追加到 `TaskResult.Warnings`。模型实际返回内容原样持久化与展示，不自动续写、拼接或补全，不改变模型调用次数、选择策略、任务生命周期或 SQLite 表结构。
- 旧版本已持久化的截短完成状态/结果摘要不改写数据；WPF ViewModel 仅在显示层替换为“历史摘要曾被截短”的说明，完整内容仍指向原 Assistant Text/成果。新宿主若自行生成其他摘要截断，需要自行采用相同的显示层兼容策略。
- 已知边界：支持常用 Markdown 子集而非完整 CommonMark；未实现图片、数学公式、HTML、嵌套表格、语法高亮与流式递增渲染。

## 10. Provider / Model 两级配置、四协议与任务推理（2026-12-28）

- **模型调用契约增量**：`ModelRequest` 增加 `ReasoningLevel`、`TopP`、`Tools`；`ChatMessage` 支持 `ContentParts`、`ToolCallId`、`ToolCalls`；`ModelResponse` 增加 `ToolCalls`；`ModelProviderSelection`/`ModelProfileSnapshot` 增加 ModelId、ProviderId/ProviderName、Protocol、BaseUrl、推理等级与映射、能力、模型参数、配置版本；`ModelCallRecord` 增加 ModelId、ProviderName、Protocol、ReasoningLevel；`TaskRecord`/`CreateTaskRequest` 增加 `ReasoningLevel`、`AllowedReasoningLevelsJson`。
- **协议 Adapter**：`AI.HumanCollaboration.ModelProviders.Protocols` 提供 `IModelProtocolAdapter`、`ModelProtocolProvider` 及 OpenAI Chat Completions、OpenAI Responses、Anthropic Messages、Google Gemini 四个 Adapter；支持请求地址/认证/消息/多轮/JSON/工具/SSE 流式/Token 用量/错误分类；推理参数按 `ModelReasoningConfiguration` 配置的路径、位置与类型应用。
- **能力与推理校验**：`TaskEngine` 在要求能力非 Supported 时阻止调用（旧快照无能力字段保持兼容）；非 Off 推理等级若没有已确认映射，解析器或 AI 基座拒绝发送；Off 默认不发参数，只有显式确认映射时才发送。
- **任务配置冻结与切换**：`IModelProviderReasoningResolver` 为解析器可选扩展；`ITaskModelSwitchService` 增加 `UpdateExecutionConfigurationBeforeStartAsync(taskId, model, reasoningLevel)`，仅 `Created` 任务可切换；等待用户/审批、运行中及终态均拒绝。任务快照冻结配置，模型/Provider 后续修改或删除不影响历史快照解析。
- **存储升级**：`SqliteTaskStore` 为 tasks 增量补充 `reasoning_level`、`allowed_reasoning_levels_json`，为 model_calls 补充 `model_id`、`provider_name`、`protocol`、`reasoning_level`；旧行保持可读。
- **真实调用说明**：OpenAI Chat Completions 的请求/响应契约通过本地可复现 stub 与主应用联调；四种协议均通过模拟 HTTP/SSE 测试；2026-12-28 与 2026-12-29 早期验证时外部 Tokenhub 曾返回 HTTP 503；同日后续主应用交互闭环实网验证中 TokenHub 已恢复 HTTP 200 并完成真实模型 multi-call 任务（needs_info → Form → completed），AI 基座自身的 live opt-in 测试未在后续阶段重新执行。

## 11. 模型列表发现与 Anthropic 思考预算协调（2026-12-29）

- 新增 `AI.HumanCollaboration.ModelProviders.Protocols.ProtocolModelListingService`、`ModelListingContext`、`ModelListingItem`、`ModelListingResult`、`ModelListingStatus`。该服务独立于 `IModelProtocolAdapter` 和 `ModelProtocolProvider`，不依赖聊天请求结构，也不修改 Provider/Model 配置。
- 列表查询协议：OpenAI Chat Completions / Responses 使用 `GET {BaseUrl}/models` + Bearer；Anthropic 使用 `x-api-key`、`anthropic-version: 2023-06-01` 和 `limit=1000`/`after_id`；Gemini 使用 `x-goog-api-key`、`pageSize=1000`/`pageToken`，并在提供 `supportedGenerationMethods` 时过滤仅支持 `generateContent` 的模型，返回前剥离 `models/` 前缀。Anthropic/Gemini 分页最多 10 页。
- `404 / 405 / 501` 明确返回 `Unsupported`，不当作空模型列表；认证、限流、服务端、网络/DNS、超时与响应格式错误分别返回失败分类，错误文本中的 Key 被脱敏。
- 主应用可据此在“获取可用模型”弹窗中搜索、多选与批量添加；新增模型由主应用以安全默认值创建，AI 基座不猜测模型能力。
- `AnthropicMessagesAdapter` 在应用 `thinking` 映射后，若预算 `budget_tokens >= max_tokens`（含未配置输出时的默认 4096），自动把本次请求 `max_tokens` 提升为 `budget_tokens + 1024`。这是调用时的协议保护，不修改任务快照或配置。
- 测试：`ModelListingDiscoveryTests` 共 10 个用例覆盖四协议列表、分页/过滤、Unsupported、认证脱敏、无效 JSON 与 DNS 失败；另保留四协议聊天请求/响应、SSE、工具、JSON 与推理映射测试。

## 12. 统一模型交互意图与 Pending 交互完成保护（2026-12-29）

- 新增 `Abstractions.Common.ModelInteractionProtocol`：统一解析 `completed / needs_info / needs_choice / needs_confirmation / failed`（兼容 `ready`）的模型响应，校验 status、summary、questions、id、类型、required、options、validation、form fields、context，并转换为既有 `InteractionRequestDraft`。单问题映射 TextInput/SingleChoice/MultipleChoice/Confirmation/Form；多问题合并为一个 Form（字段保留各自必填/选项/校验）；`approval` 被拒绝，避免与工具权限审批混淆。
- 格式错误/未知状态/无效选项/非法正则/缺少 id 等抛出 `ModelOutputFormatException`；`needs_info`/`needs_confirmation` 仅返回 summary 时生成带 warning 的文本/确认交互，`needs_choice` 缺少 options 时失败。`ModelInteractionProtocol.ResponseSchema` 供执行器在 plan/final 调用中启用结构化输出。
- `TaskEngine.RunTaskAsync` 在提交 Completed 前检查该任务是否仍有 Pending 交互；若有则取消交互并抛 `TaskExecutionException`（任务 Failed），`FailRunAsync` 清空 PendingInteractionId。`TaskContextManager.AppendInteractionRequestAsync` 请求消息包含 Form 字段/约束，便于历史查看。
- WPF：交互字段模板显示必填 `*`；提交校验失败时保留原交互卡片、输入与 ValidationError；工作空间加载交互历史状态并显示“等待回答/已回答/已批准/已拒绝/已取消/已过期”。
- 测试与已验证流程：`ModelInteractionProtocolTests` 28 个用例、`TaskCompletionGuardTests`；主应用集成测试覆盖 Scripted Provider 完整加法交互、直接完成/多轮、真实 `ModelProtocolProvider` HTTP 轨迹、summary-only fallback、混合字段 Form、格式异常失败、取消旧交互、重启恢复与 Workspace ViewModel。主应用真实 TokenHub 端到端已完成（返回表单问题，回答 12/35/8 后得到 55，生成 assistant-answer.md）；实际验证记录位于主应用 `docs/diagnostics/ai-interaction-flow/`。

## 13. Provider 自定义 HTTP Header 与任务会话 ID（2026-12-29）

- **数据契约**：`ModelRequestHeader`（`Name` / `Value` / `ValueSource=Static|SessionId`）、`ModelResolvedRequestHeader` 与 `ModelRequestHeaderRules`；`ModelRequest.SessionId`、`ModelProfileSnapshot.CustomHeaders`、`ModelProtocolModelOptions.CustomHeaders`、`ModelProtocolCallContext.CustomHeaders`；`ModelListingContext.CustomHeaders/SessionId`。
- **校验**：名称符合 HTTP token、去重、最多 64 个；静态值禁止 CR/LF/控制字符并限长；`SessionId` 值必须为空；禁止 Authorization/Proxy-Authorization/协议认证头/Accept/内容与传输保留 Header。失败消息只引用 Header 名称，不回显敏感值。
- **解析与注入**：`ModelProtocolProvider` 每次调用按 `ModelRequest.SessionId` 解析；Provider 在 Adapter 构造 `HttpRequestMessage` 后、发送前用 `ProtocolRequestHelpers.ApplyCustomHeaders` 写入 `request.Headers`；不写入 Body、不替换 Authorization。未配置时保持协议原有请求。模型发现同样通过该路径发送 Provider Header。
- **会话**：`TaskEngine` 始终使用 `ModelSessionIds.ForTask(task.TaskId)`（持久化 TaskId 的 `D` 格式），不新增会话存储；同任务多轮、用户交互恢复、暂停/恢复、重启后不变，任务间隔离。连接测试与模型发现使用独立 `CreateEphemeral()` GUID；连接测试结束清除局部引用，临时 ID 不落盘。`ModelProfileSnapshot.CustomHeaders` 中的动态项 `Value` 恒为空。
- **脱敏**：HTTP/流式/网络错误对 API Key、静态 Header 值与当前 Session ID 做脱敏；日志不记录 Header 值；调用记录/消息不加入 Header 或 Session ID。
- **主应用接入**：`AiProvider.CustomHeaders` 与 `AiModelTestRequest/DiscoveryRequest.CustomHeaders`；`AiModelProviders.custom_headers_json` 幂等新增列；设置页以 `名称: 值` 编辑，`{sessionId}` 作为完整值绑定 `SessionId`；连接测试/模型发现为每次临时请求提供独立会话。OpenCodeGo 示例：`x-opencode-session: {sessionId}`，不需要改动任何协议专用调用引擎。
- **测试与真实验证**：AI 基座新增 12 个用例（`ModelRequestHeaderTests` 8、`TaskSessionHeaderTests` 3、模型列表 Header 1）验证实际 HTTP Header、两类 OpenAI 协议、流式、Body/Authorization 隔离、错误脱敏、任务多轮/暂停/重启与连接测试临时会话；主应用另有对应集成测试与真实 OpenCodeGo 验证。
