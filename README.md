# AI.HumanCollaboration

通用、可嵌入的 **AI 人机协同交互引擎**（C# / .NET 9 / WPF / MVVM / SQLite）。它不是聊天窗口，而是能承载专业 AI 任务的统一运行基础设施：

- 通用能力归引擎：任务生命周期、任务定义版本快照、Prompt 渲染、多轮上下文、模型 Provider、交互、工具权限、成果、日志、持久化与恢复。
- 专业业务归执行器：`ITaskExecutor` 可独立注册、替换和扩展；Prompt、Schema、交互规则、步骤和工具授权都是任务定义数据，不写进核心状态机。
- Prompt 负责指导，程序负责约束：状态流转、参数/输出 Schema 校验、工具授权、高风险审批、等待/恢复、取消均由程序控制。

> 当前首期版本：1.0.0（2026-12-28）。工程状态与限制见 [DevelopmentReport.md](docs/DevelopmentReport.md)。
>
> **主应用集成增量**：新增任务来源/业务上下文、模型配置快照与档案版本、可选快照解析、任务创建策略、开始前模型切换及 WPF 宿主适配。均为向后兼容增量，详见 [IntegrationExtensions.md](docs/IntegrationExtensions.md)。

![工作区：需求导入与多轮交互](docs/screenshots/02-requirement-single-choice.png)

## 1. 首期已完成能力

| 能力 | 实现摘要 |
| --- | --- |
| 任务生命周期 | `Created / Pending / Running / WaitingForUser / WaitingForApproval / Paused / Completed / Failed / Cancelled`；集中式 `TaskStateMachine` 拒绝非法流转；同一 TaskId 在等待回答/审批/重启后保持不变。 |
| 任务定义 | `TaskDefinition` 包含基本信息、输入 JSON Schema、Prompt（角色/目标/背景/原则/步骤/约束/输出要求/补充/模板）、交互策略、输出 Schema、工具及权限、版本。每个任务保存完整定义版本快照，后续定义升级不改变既有任务。 |
| Prompt | `PromptRenderer` 支持 `${TaskName}`、`${TaskDescription}`、`${ProjectContext}`、`${InputContent}`、`${Input.*}`、`${Context.*}` 等注入，并递归展开 Prompt 段落内的引用。 |
| 模型 Provider | 抽象 `IModelProvider` / 可选 `IModelStreamingProvider`；独立协议适配层支持 OpenAI Chat Completions、OpenAI Responses、Anthropic Messages、Google Gemini（请求转换、多轮消息、JSON 输出、工具调用、SSE 流式、Token 用量、错误分类与脱敏）；任务级推理等级映射、能力校验与快照冻结；可选 Provider 自定义 HTTP Header（静态值或 `SessionId` 动态绑定，发送前注入 Header 而非 Body，不覆盖 Authorization）；旧 OpenAI 兼容 Provider/Profile 保持兼容。另有独立于聊天适配器的四协议模型列表发现服务（认证/分页/过滤/脱敏；404/405/501 归为 Unsupported，并支持 Provider 自定义 Header），Anthropic 适配器协调 thinking 预算与 `max_tokens`。 |
| 上下文 | 每任务独立持久化消息（系统/用户/AI/工具），类型包含 Text/ToolCall/ToolResult/InteractionRequest/InteractionResponse/Status/Error；上下文由定义快照、输入快照、业务上下文 JSON、消息历史与检查点重建。 |
| 人机交互 | TextInput、SingleChoice、MultipleChoice、Confirmation、Approval、Form（文本/数字/下拉/单选/多选/日期/日期时间，必填/范围/长度/正则校验）。交互键是任务内幂等键；用户回答关联原交互、加入上下文并恢复同一任务。 |
| 工具 | `ITool` 统一注册：ToolId、描述、JSON Schema 参数、只读/普通写入/高风险权限；调用前参数校验与任务定义权限检查；高风险工具必须审批。按 `(taskId, stepKey)` 幂等，支持取消、异常反馈和完整工具调用记录。 |
| 成果 | `Artifact` 支持 Text/Json/File/Report/StructuredData/ExternalReference；文本/JSON 可内联保存，文件写入隔离的本地成果目录并保存存储引用。引擎不写入业务数据库，示例需求/模型成果均显式标记为待业务校验。 |
| 持久化 | `ITaskStore` 可替换；首期 `SqliteTaskStore` 保存 tasks、messages、interactions、tool_calls、model_calls、artifacts、definitions。`IArtifactStorage` 首期本地文件实现。 |
| 恢复与追溯 | 查询历史任务/消息/交互/模型调用/工具调用/成果；重启后 `WaitingForUser/WaitingForApproval` 原样等待，`Paused` 可恢复，`Running` 中断任务明确标为 `Failed / ExecutionInterrupted` 并给出原因，不自动重跑整任务。 |
| 日志/事件 | `Microsoft.Extensions.Logging` + 可选文件日志；任务状态/消息/交互/工具/模型/成果事件经线程安全 `ITaskEventBus` 通知 UI，订阅者异常不会破坏任务执行。 |
| WPF UI | 可复用三栏 `AiWorkspaceControl`（任务列表/中间多轮交互与动态交互控件/右侧任务信息、进度、工具、成果）；单任务嵌入式 `AiTaskPanelControl`（TaskId DP）；浅/深色主题、MVVM；界面不持有执行逻辑。左侧标题、搜索、状态筛选固定，新建任务（含宿主注入的自定义表单）与任务列表放入受剩余高度约束的唯一纵向 `ScrollViewer`；滚轮/触控板事件统一路由到外层（仅多行 TextBox 内部实际可滚动时保留内部滚动），滚动条可拖动，窗口缩放与浅/深色主题自动适配。Assistant Text 使用原生 WPF Markdown 渲染（标题、列表、表格、代码块、引用、行内格式），长消息在消息区单一纵向滚动内自然扩展；`finish_reason` 命中长度上限时显示“回复可能未完成”警告，不自动续写。 |
| 交互意图协议 | 统一 `ModelInteractionProtocol` 解析 completed / needs_info / needs_choice / needs_confirmation / failed，校验问题、选项、必填、validation、form fields 后转换为现有 `InteractionRequestDraft`；单问题映射原生交互类型，多问题合并 Form；Warning/异常不静默降级。TaskEngine 禁止存在 Pending 交互的任务进入 Completed。 |
| Provider 请求头与会话 | `ModelRequestHeader`/`ModelRequestHeaderRules` 管理 Provider 自有 Header；`ModelRequest.SessionId` 由 TaskEngine 使用持久化 TaskId，跨多轮、用户交互、暂停/恢复与应用重启稳定；连接测试/模型发现使用独立临时 Session ID。`ModelProtocolProvider` 在发送前注入 Header；未配置则不发，解析后的动态值不落盘，错误/日志脱敏。 |
| 示例与 Demo | `AI.HumanCollaboration.Examples` 提供需求导入、AI 建模两个可运行执行器；文档读取（DOCX/受控只读）、模拟 Simulink Adapter 工具；脚本演示 Provider；独立 WPF Demo 与内嵌面板示例宿主。 |

## 2. 解决方案结构

```text
AI.HumanCollaboration.sln
├── src/
│   ├── AI.HumanCollaboration.Abstractions/       模型、状态、交互、工具、成果、存储/Provider 接口、事件、异常、无依赖 Markdown 解析模型
│   ├── AI.HumanCollaboration.Core/               状态机、任务引擎、上下文重建、Prompt/Schema 校验、工具调度、交互校验、事件总线
│   ├── AI.HumanCollaboration.ModelProviders/     四协议 Adapter（OpenAI Chat/Responses/Anthropic/Gemini）、四协议模型列表发现、协议无关 Provider、SSE、旧 OpenAI 兼容 Provider 与 Profile 注册表
│   ├── AI.HumanCollaboration.Infrastructure/     SQLite 存储、本地成果存储、JSON 配置绑定、DI 注册、文件日志
│   ├── AI.HumanCollaboration.Examples/           预置任务定义、需求导入/AI 建模执行器、文档工具、模拟 Adapter、脚本演示 Provider
│   ├── AI.HumanCollaboration.Wpf/                三栏工作区、单任务内嵌面板、动态交互控件、Markdown 消息控件、ViewModel、Converter、主题
│   └── AI.HumanCollaboration.Demo/               独立 WPF Demo（不被打包为引擎库依赖）
├── tests/
│   └── AI.HumanCollaboration.Tests/              xUnit v3 + Microsoft Testing Platform（139 用例）
├── docs/                                         架构、核心接口、Demo 指南、开发报告、诊断日志、真实 UI 截图
├── samples/                                      requirements-input.docx 示例文档
└── artifacts/                                    publish/、release/（本地发布包与 SHA-256，不纳入 Git）
```

依赖方向：

```text
Abstractions  ←  Core  ←  Infrastructure  ←  Examples  ←  Demo
      ↑             ↑             ↑              ↑           ↑
      └── ModelProviders ─────────┘              │           │
      └──────────── Wpf ───────────────────────────────────────┘
```

- **Core 不依赖 WPF、SQLite、具体 Provider SDK 或专业业务模块**；仅引用 Abstractions 与日志抽象。
- ModelProviders 只依赖 Abstractions 与 HTTP/JSON。
- Wpf 只依赖 Abstractions/Core 的公开接口；ViewModel 调用 `ITaskManager`/`IInteractionService`/`ITaskEventBus`。
- Demo 是示例宿主；引擎库不引用 Demo。Examples 中的专业定义/执行器也可由业务方替换。

## 3. 快速开始

环境：Windows x64、.NET 9 SDK（验证 `9.0.321`）。当前工程目标框架：库 `net9.0`，WPF/Demo `net9.0-windows`。

```powershell
cd D:\DSH_WorkSpace\ai-human-collaboration
dotnet restore AI.HumanCollaboration.sln
dotnet build AI.HumanCollaboration.sln -c Release --nologo
dotnet run --project src\AI.HumanCollaboration.Demo\AI.HumanCollaboration.Demo.csproj -c Release --no-build
```

也可直接运行 Release 发布包：

- 本地发布 ZIP（由 `dotnet publish` 生成，**不纳入 Git**）：`artifacts/release/AI.HumanCollaboration.Demo-1.0.0-win-x64.zip`（**framework-dependent**，1,964,352 字节 / 42 条目，SHA-256 `42c0d2758673d797564746180c365bc04145785dac05d96bdc3cf0a9a464a4fa`）
- 解压后运行 `AI.HumanCollaboration.Demo.exe`；需要目标机安装 **.NET 9 Desktop Runtime x64**。
- 应用数据默认保存在 `%LOCALAPPDATA%\AI.HumanCollaboration.Demo`，可用环境变量 `AI_HUMAN_COLLAB_DATA_DIR` 指定隔离目录。

### 3.1 模型 Profile 与密钥

`src/AI.HumanCollaboration.Demo/appsettings.json` 仅含 Profile 定义，**不包含任何密钥**：

| Profile | Provider | 用途 |
| --- | --- | --- |
| `tokenhub`（当前默认） | `openai-compatible` | 真实 OpenAI 兼容端点 `http://tokenhub.dfmc.com.cn/red/v1`，模型名 `DeepSeek-V4.1-Flash-1017`，密钥从 `DFRD_API_API_KEY` 读取。 |
| `offline` | `scripted-demo` | 无网络确定性演示，覆盖所有执行/交互/审批/恢复路径；可通过界面模型档案下拉框或 `AI_HUMAN_COLLAB_MODEL_PROFILE=offline` 临时切回。 |

当前 `DefaultProfileName` 已设为 `tokenhub`，WPF 界面初始化会遵循它并默认选中 `tokenhub`。真实调用示例（密钥只放到当前进程环境，不写入文件、日志或 Git）：

```powershell
$env:DFRD_API_API_KEY = "<从安全位置取得的密钥>"
dotnet run --project src\AI.HumanCollaboration.Demo\AI.HumanCollaboration.Demo.csproj -c Release --no-build
```

`tokenhub` 的密钥环境变量名由 Profile 的 `ApiKeyEnvironmentVariable` 指定为 `DFRD_API_API_KEY`；若缺失，调用会给出配置错误，日志和错误会脱敏，不输出密钥。当前验证机已配置 Machine 级 `DFRD_API_API_KEY`；启动 Demo 的进程需继承该环境变量（新终端/重新登录后启动，若仍缺失可在启动前设置）。无密钥时可在左侧“模型档案”手动选择 `offline`，或设置 `AI_HUMAN_COLLAB_MODEL_PROFILE=offline` 临时覆盖默认档案。OpenAI 兼容实现不绑定任何厂商 SDK。

### 3.2 嵌入现有 WPF 应用

```csharp
var options = DependencyInjection.ReadOptions(configuration); // appsettings 节 AIHumanCollaboration
services.AddAIHumanCollaboration(options, logging => logging.AddAiFileLogger(logDir));
// 可选：注册业务定义/执行器/工具/模型 Profile，然后：
services.AddSingleton<AiWorkspaceViewModel>();

var provider = services.BuildServiceProvider();
await provider.GetRequiredService<ExampleRegistrar>().RegisterAsync(); // 仅示例项目
await provider.GetRequiredService<IAiEngineRuntime>().InitializeAsync();
await provider.GetRequiredService<ITaskManager>().RecoverAsync();
```

在业务页面 XAML 中直接使用：

```xml
<wpf:AiTaskPanelControl x:Name="AiPanel" TaskId="{Binding CurrentAiTaskId}" IsDarkTheme="{Binding IsDark}" />
```

或完整工作区：

```xml
<wpf:AiWorkspaceControl x:Name="Workspace" IsDarkTheme="{Binding IsDark}" />
```

代码中 `Workspace.Attach(viewModel)` / `AiWorkspaceControl(viewModel)` 绑定同一 ViewModel；调用 `AiPanel.DataContext = viewModel` 即可。`TaskId` 绑定会显示该任务的等待交互、消息、状态和成果；关闭窗口/切换页面不会取消任务，只有显式 `ITaskManager.CancelAsync` 才取消。完整接口见 [CoreInterfaces.md](docs/CoreInterfaces.md)。

### 3.3 运行测试

测试工程采用 xUnit v3 4.0.4 + Microsoft Testing Platform（`OutputType=Exe`）；本机验证直接运行测试 DLL（VSTest 的 testhost 在受限环境曾因进程访问失败，故不使用 VSTest）：

```powershell
dotnet build AI.HumanCollaboration.sln -c Debug --nologo
dotnet tests\AI.HumanCollaboration.Tests\bin\Debug\net9.0\AI.HumanCollaboration.Tests.dll

dotnet build AI.HumanCollaboration.sln -c Release --nologo
dotnet tests\AI.HumanCollaboration.Tests\bin\Release\net9.0\AI.HumanCollaboration.Tests.dll
```

结果：**139/139 通过**（Debug、Release 均 0 失败、0 跳过；2026-12-29 Provider 自定义 Header 与会话绑定增量后，非 live 模式）。opt-in 的真实网络检查在设置 `AI_HUMAN_COLLAB_RUN_LIVE=1` 与 `DFRD_API_API_KEY` 后会对指定端点发起真实 `/chat/completions` 调用；未设置时不发网络请求直接返回。历史阶段长回复修复后 Debug/Release 带 live 标志曾均 61/61 通过；Provider/Model 重构与模型列表发现历史阶段外部 Tokenhub 曾返回 HTTP 503，未将当时的 live 通过作为结论。2026-12-29 主应用真实 Tokenhub 交互闭环以及 OpenCodeGo Responses（`/responses` + `x-opencode-session`）连接/正式任务验证成功，见主应用修复报告；AI 基座自身的 opt-in live 测试未在后续阶段重新执行，139 项为本地确定性测试 + 协议模拟测试结果。历史阶段 Provider/Model 重构新增 27 项、模型列表发现新增 10 项、交互协议新增 29 项；本轮新增 12 项：`ModelRequestHeaderTests` 8 个用例（静态/动态 Header、Body/Authorization/流式/错误脱敏/拒绝保留 Header）、`TaskSessionHeaderTests` 3 个用例（同任务/不同任务/暂停恢复/重启恢复）与模型列表发现自定义 Header 1 个用例。详见 [Architecture.md](docs/Architecture.md) §17–§20、[IntegrationExtensions.md](docs/IntegrationExtensions.md) §10–§13。

## 4. 两个核心验证场景

### 4.1 场景 A：AI 需求文档导入（`requirement-import`）

1. `RequirementImportExecutor` 调只读 `document.read` 读取 `samples/requirements-input.docx`（真实 DOCX XML 提取，路径限定允许根目录内），结果/参数记入工具调用；保存 `document-data` 检查点。
2. 按任务定义渲染 Prompt，调用 Provider 获得结构化分析；信息不足时由程序按模型返回的 questions 创建相应交互，任务进入 `WaitingForUser`（原 TaskId 不变，运行栈结束）。
3. 用户回答后恢复同一任务：已满足的问题由同一幂等键取回答案，继续下一问题。Demo 覆盖 TextInput、SingleChoice、Form（数字/下拉/多选/日期）、MultipleChoice。
4. 所有回答进入消息上下文；执行器保存 `analysis`、`answers`、`final` 检查点；最终结果经 `OutputSchema` 校验，生成 `candidate-requirements.json` 与 `候选需求报告.md` 两个成果。结果显式警告：候选需求不是正式业务数据，业务模块须校验后才能入库。

### 4.2 场景 B：AI 建模任务（`ai-modeling`）

1. 输入已确认的工程化需求、建模规范和期望模型名；定义、输入与业务上下文快照保存。
2. 建模执行器调模型形成方案；`SingleChoice` 澄清模型生成方式；用户回答后生成最终方案。
3. `Confirmation` 展示建模步骤，用户必须明确确认或拒绝；拒绝则任务 `Cancelled`，不调用工具。
4. 确认后调用 `simulink.adapter`；此工具为 **HighRisk**，首次调用不执行，任务进入 `WaitingForApproval`，工具调用记录为 `PendingApproval`。只有用户批准后恢复任务，工具才执行；拒绝/取消不执行。
5. 首期适配器是**模拟器**：返回 `BatteryThermalController.simulated-model.json` 描述与检查结果，经引擎保存为 File/Report/StructuredData 成果；**未调用 MATLAB/Simulink，不产生真实 `.slx` 模型**。真实 MATLAB Adapter 是后续专业模块。

界面截图：[需求导入多轮交互](docs/screenshots/02-requirement-single-choice.png) · [结构化表单](docs/screenshots/05-requirement-form-filled.png) · [多选](docs/screenshots/06-requirement-multiple-choice.png) · [建模方案确认](docs/screenshots/09-modeling-plan-confirmation.png) · [高风险审批](docs/screenshots/10-modeling-high-risk-approval.png) · [深色主题](docs/screenshots/12-workspace-dark-theme.png) · [内嵌面板](docs/screenshots/13-embedded-task-panel.png)。

## 5. 持久化与恢复规则

- 任务表保存：TaskId/Type/Name、DefinitionId/Version + 完整定义快照、状态、创建/开始/完成/更新时间、输入快照、业务上下文、检查点 JSON、当前阶段/进度、待处理交互、错误、最终结果（含成果元信息）。
- 消息表保存排序号、角色、类型、内容、时间、关联交互和元数据；交互表保存类型/选项/表单字段/约束/过期时间/状态/回答/回答时间；工具与模型调用表保存参数、结果、审批、Token、耗时与错误；成果表保存类型/名称/描述/内容或存储引用。
- `TaskStateMachine` 只允许明确状态流转；非法跳转抛 `TaskStateException`，不会产生半完成状态记录。
- `RecoverAsync()`：等待任务保持等待（用户回答后继续）；Paused 保持可恢复；Running 任务因无法确认模型/工具副作用是否已经发生，**不自动重跑**，标记 `Failed / ExecutionInterrupted` 并在 `Error` 与 `TaskResult.Errors` 给出原因；Pending 保留待启动。
- `PauseAsync` 取消当前模型/工具运行并等待执行栈退出，`ResumeAsync` 从已保存检查点继续；未完成的模型调用会重新调用，已成功且按 `(taskId, stepKey)` 记录的工具/交互不会重复产生副作用。`CancelAsync` 将待处理交互与待审批/运行中工具状态收敛为 Cancelled，后续高风险操作不执行。
- 任务执行不依赖 UI 窗口；WPF 关闭/切换只是停止展示，事件和恢复从 SQLite 读回。

## 6. 真实验证摘要

- 环境：Windows 10.0.19045 x64；.NET SDK 9.0.321（.NET 9.0.23）；150% DPI，物理屏 1920×1200，单显示器。
- 真实 Debug WPF Demo 使用隔离数据 `C:\ProgramData\AIHumanCollabDemo\Data`（未触碰用户默认数据目录），以 13 张实际 WPF `RenderTargetBitmap` 截图记录完整流程（[docs/screenshots](docs/screenshots)）。
- 实测需求导入：`SingleChoice → TextInput → Form（数字/下拉/多选/可选日期）→ MultipleChoice → Completed`；表单控件动态生成、必填校验拦截空提交；消息、工具调用、任务完成和成果可见。
- 实测 AI 建模：`SingleChoice → Confirmation → Approval(HighRisk) → Completed`；审批前工具记录 `PendingApproval`、无成果；批准后 `Succeeded · 已获人工批准`、生成 `BatteryThermalController.simulated-model.json` 与报告；重启 App 后两个任务及完整消息/成果仍在。
- 实测深色主题（含主题化 ComboBox）、嵌入面板 TaskId 展示（独立宿主窗口 + `AiTaskPanelControl`）。
- 自动化：Debug/Release 完整解决方案 **0 警告 / 0 错误**；**139/139** 测试通过（含多轮同 TaskId、四类交互、Form 字段校验、高风险工具拒绝/取消、暂停/恢复/取消、多任务隔离、恢复报告、版本快照、工具授权/参数校验/异常、SQLite 重启持久化、OpenAI Provider HTTP/超时/错误脱敏；以及主应用集成增量后的来源/快照/策略/切换/旧库升级测试、Markdown 解析、`finish_reason=length` 截断提示、四协议 Adapter、任务级推理/能力/切换约束、四协议模型列表发现与错误分类测试、统一模型交互协议解析/校验与 Pending 交互完成兜底测试、Provider 自定义请求头与任务会话稳定性测试）。
- DSH headless：早先按用户给出的 `%USERPROFILE%\.dsh\profiles\headless` 尝试执行独立只读审查时，首次因该 profile 引用的 `MY_GATEWAY_API_KEY` 未设置而退出；随后用临时 `--patch` 路由到 tokenhub 时遇到当时 DNS 无法解析，**当次未完成**（失败日志 [headless-review-failure.log](docs/diagnostics/headless-review-failure.log)）。未修改用户 profile，未把密钥写入 profile 或仓库。

## 7. 首期边界与未完成项

- 模拟 Simulink Adapter 不是真实建模；未连接 MATLAB/Simulink，不生成真实 `.slx`，不负责模型版本管理/需求追溯。
- `requirement-engineering` 与 `ai-testing` 仅提供禁用（Enabled=false）的预留定义；没有实现这两个专业执行器。
- 其他未做：SHA/多用户权限、独立 Web/微服务、多 Agent 群、可视化 Prompt 编辑器、在线任务市场、自定义脚本平台、完整需求管理/自动测试系统；未打包为 NuGet（目前以 Project Reference 嵌入）。
- Provider 流式传输实现于 OpenAI 适配层（SSE `GenerateStreamAsync`），首期 WPF 未订阅增量流，而是展示完成的模型消息；未对真实流式端点做验证。
- 真实模型 Provider 的 opt-in live 测试历史阶段已真实通过（集成增量前 52/52；长回复修复后 Debug/Release 均 61/61）；2026-12-28 Provider/Model 重构增量后，外部 Tokenhub 接口多次返回 HTTP 503，未将当时的 live 通过作为结论，改以四协议模拟测试验证请求契约；2026-12-29 后续主应用交互闭环实际运行中 TokenHub 已恢复 HTTP 200，真实模型完成了 needs_info（4 字段 Form）→ 用户回答 12、35、8 → completed（55）全链路（见主应用 `docs/AiInteractionFlowFixReport.md`）。AI 基座自身的 opt-in live 测试未在该后续阶段重新执行。本基座 Demo 自身的多轮 UI 流程仍以 `offline` 脚本 Provider 留档；增量后未重新发布 Demo ZIP。
- 正在执行的 Running 任务在重启后标记失败而非断点续跑；模型调用没有持久化流式中间结果；工具/模型调用在进程级取消时有取消记录，但没有跨进程分布式锁或租约。
- 本基座自身仅实现 Profile 内联临时值/环境变量读取，不内置密钥存储；宿主可通过自定义 `IModelProviderResolver` 适配外部安全存储（例如主应用工程工具箱使用 Windows DPAPI）。Demo 页面仅展示 Profile 名称，不收集密钥。环境变量的可见性依赖操作系统/用户权限，不应把 Machine 环境变量当作密钥保险库。
- 未做多显示器跨 DPI、Windows 11、触摸、性能基准/大规模任务压测。
- **Git**：本工程已初始化独立本地仓库（分支 `main`）；**未执行 Commit/Push**，所有交付文件保持待用户审查。未修改 `D:\DSH_WorkSpace\test5` 工程工具箱仓库或 `test6` 既有 AI Demo。

## 8. 文档

- [架构说明](docs/Architecture.md)
- [核心接口说明](docs/CoreInterfaces.md)
- [集成扩展接口（主应用接入增量）](docs/IntegrationExtensions.md)
- [Demo 使用说明](docs/DemoGuide.md)
- [首期开发与验收报告](docs/DevelopmentReport.md)
- [真实运行证据摘要](docs/diagnostics/ui-evidence.txt)
- [真实 Provider 探针摘要](docs/diagnostics/live-provider-probe.txt)
- [构建/测试/发布日志](docs/diagnostics/)
- [真实 WPF 截图](docs/screenshots/)
