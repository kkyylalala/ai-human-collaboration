# 首期开发与验收报告（v1.0.0，2026-12-28）

## 1. 实际完成的功能

- 独立 Visual Studio Solution：`AI.HumanCollaboration.sln`，.NET 9，7 个库/宿主工程 + 1 个独立测试工程。
- 通用任务引擎：任务创建、启动、暂停、恢复、取消、状态机、历史/消息/工具/模型调用/成果查询、任务定义版本快照、检查点。
- 模型层：`IModelProvider`、OpenAI 兼容真实 Provider、Profile 配置、JSON 结构化输出、Token usage、超时/取消/网络/HTTP 错误映射、可选 SSE 流式实现、密钥脱敏。
- 多轮上下文：每任务独立消息历史、定义/输入/业务上下文快照、Prompt 参数注入、用户回答/工具结果进入上下文、重启重建。
- 交互：TextInput、SingleChoice、MultipleChoice、Confirmation、Approval、Form（文本/数字/下拉/单选/多选/日期/日期时间）。交互等待持久化，回答关联原 TaskId 与检查点恢复。
- 工具：统一注册/注销/查询、JSON Schema 参数校验、权限等级、定义授权检查、高风险审批、`(taskId,stepKey)` 幂等、取消、异常反馈、完整调用记录。
- 成果：Text/Json/File/Report/StructuredData/ExternalReference 模型；示例成果含结构化 JSON、Markdown 报告、本地文件成果（带隔离引用）；引擎不写业务 DB。
- 持久化：可替换 `ITaskStore` + 首期 SQLite（WAL）；可替换 `IArtifactStorage` + 首期本地文件；启动恢复检查。
- 日志与事件：`ILogger` + 文件日志；线程安全任务事件总线，UI 异步刷新；单任务异常不导致进程崩溃。
- WPF：三栏 `AiWorkspaceControl`（任务列表/搜索/状态筛选/新建任务/多轮消息/动态交互/任务详情/工具/成果/主题切换）；嵌入式 `AiTaskPanelControl`（TaskId 绑定）；浅/深色 DynamicResource 主题、主题化 ComboBox；MVVM，界面不含任务运行逻辑。
- 示例/场景：需求文档导入（真实 DOCX 文本读取 → 模型 → SingleChoice/TextInput/Form/MultipleChoice → 候选成果）；AI 建模（方案 → SingleChoice → Confirmation → HighRisk Approval → 模拟 Adapter → 模型描述文件/报告/结构成果）；其余两种任务类型提供禁用预留定义。
- Demo：独立 WinExe，可离线脚本 Provider 完整演示；可通过环境变量切换真实 tokenhub Profile；内嵌面板示例宿主窗口；数据隔离；Debug/Release 构建与 framework-dependent Release 发布包。

## 2. 最终项目结构

```text
D:\DSH_WorkSpace\ai-human-collaboration
├── AI.HumanCollaboration.sln
├── Directory.Build.props / Directory.Packages.props / global.json
├── .gitignore
├── README.md
├── docs/ (Architecture, CoreInterfaces, DemoGuide, DevelopmentReport, diagnostics/, screenshots/)
├── samples/ (requirements-input.docx, README.md, generate-sample-docx.py)
├── src/
│   ├── AI.HumanCollaboration.Abstractions/   14 个源码/配置资源文件
│   ├── AI.HumanCollaboration.Core/           12
│   ├── AI.HumanCollaboration.ModelProviders/ 4
│   ├── AI.HumanCollaboration.Infrastructure/ 6
│   ├── AI.HumanCollaboration.Examples/       11
│   ├── AI.HumanCollaboration.Wpf/            14
│   └── AI.HumanCollaboration.Demo/           9
├── tests/AI.HumanCollaboration.Tests/        5 个测试/宿主 .cs 文件
└── artifacts/
    ├── publish/demo-win-x64/                 42 文件 / 3,930,334 字节（framework-dependent）
    └── release/
        ├── AI.HumanCollaboration.Demo-1.0.0-win-x64.zip   1,964,352 字节 / 42 条目
        └── AI.HumanCollaboration.Demo-1.0.0-win-x64.zip.sha256
```

## 3. 核心架构

- 三层架构：通用引擎 `Abstractions/Core/ModelProviders/Infrastructure`；示例专业执行器 `Examples`；WPF `Wpf` + 宿主 `Demo`。Core 不引用 WPF/SQLite/具体 Provider/专业业务模块。
- 统一 DI：`AddAIHumanCollaboration(options, logging)` 注册引擎、存储、事件、Provider Registry；`AddAIHumanCollaborationExamples` 在 Demo/测试追加示例工具/执行器/定义/脚本 Provider。所有存储、模型、工具、执行器接口均可替换/扩展。
- 状态机：非法流转抛 `TaskStateException`；等待状态不占用执行线程；同一 TaskId 通过用户回答恢复；Pause/Cancel 取消当前 run token 并等待退出；Running→Failed 保留错误与结果。
- Prompt/程序双约束：Prompt 由定义提供且支持参数注入；模型输出必须经执行器解析/OutputSchema 校验，工具调用必须经引擎权限检查/参数校验/高风险审批，模型不能自行改变状态或绕过高风险审批。
- 详细设计见 [Architecture.md](Architecture.md)。

## 4. 核心接口（摘要）

- `ITaskManager`：`CreateTaskAsync`, `StartAsync`, `PauseAsync`, `ResumeAsync`, `CancelAsync`, `GetTaskAsync`, `QueryTasksAsync`, `GetMessagesAsync`, `GetResultAsync`, `GetArtifactsAsync`, `GetToolCallsAsync`, `GetModelCallsAsync`, `RecoverAsync`。
- `IInteractionService`：`GetPendingAsync`, `GetHistoryAsync`, `GetAsync`, `SubmitAsync`。
- `ITaskExecutor`：`TaskType`, `ExecuteAsync(ITaskExecutionContext, ct)`；`ITaskExecutorRegistry` 注册/注销/查找。
- `ITaskExecutionContext`：`CallModelAsync`, `AskAsync`, `InvokeToolAsync`, `SaveCheckpointAsync<T>`, `GetCheckpoint<T>`, `ReportProgressAsync`, `SaveArtifactAsync`, `AppendMessageAsync`。
- `IModelProvider` + 可选 `IModelStreamingProvider` + `IModelProviderResolver`；`OpenAiCompatibleModelProvider` 真实实现。
- `ITool` / `IToolRegistry`：`ToolId, Name, Description, Permission, ParametersSchemaJson, ExecuteAsync`。
- `ITaskStore`、`IArtifactStorage`：持久化/成果存储替换点。`ITaskEventBus`、`ITaskDefinitionCatalog`、`IAiEngineRuntime`。
- 完整签名、字段和代码示例见 [CoreInterfaces.md](CoreInterfaces.md)。

## 5. 任务执行流程

1. 调用方 `CreateTaskAsync` 指定任务类型、输入 JSON、可选业务上下文/模型档案/定义版本；引擎选择定义版本、校验输入 Schema、保存完整定义/输入/上下文快照并创建 Created 任务。
2. `StartAsync` 在控制门内将 Created→Pending→Running，保存 StartedTime；释放门后启动 `RunTaskAsync`（避免同步完成异步链在门内重入死锁）。
3. `RunTaskAsync` 解析任务定义快照并查找对应 `ITaskExecutor`，运行执行器；执行器通过上下文调用模型、工具、交互或保存检查点/成果。
4. 交互或高风险工具审批时 `TaskSuspendedException` 终止当前运行栈，但交互/任务 waiting 已持久化；UI/进程关闭不影响等待。
5. 用户 `SubmitAsync` 验证回答并保存 → 任务 Running → 新 run 从检查点/消息重建上下文继续同一 TaskId。
6. 执行器返回 Completed 或 Cancelled；引擎聚合成果、CompletedTime、Result、消息/状态事件。任何普通异常被捕获为 Failure/TaskError/TaskResult.Errors，不影响进程/其他任务。
7. 启动恢复 `RecoverAsync` 仅保持等待/暂停/待启动，并把 Running 中断任务显式标记 Failed/ExecutionInterrupted，不重跑整个任务。

## 6. 人机交互流程

- 执行器 `AskAsync(draft)`：Key 幂等查重；新请求验证 Draft 后写 interactions、`InteractionRequest` 消息、状态 WaitingForUser（审批为 WaitingForApproval）并挂起。
- 动态 UI：`InteractionViewModel` 按 Type 控制可见区并构建 Response；Form 字段由 `InteractionFieldTemplateSelector` 选择模板，Text/Number/Date 为 TextBox，Select/Single 为 ComboBox，Multiple 为 CheckBox 组；错误显示在交互框内并保留输入。
- Submit：`InteractionValidator` 程序校验必填/范围/选项/表单字段/时间格式；保存响应、追加 `InteractionResponse` 消息；任务 Running 并恢复原任务；重复提交/过期/取消后被拒。
- 实测所有类型：SingleChoice、TextInput、Form、MultipleChoice（需求导入）；Confirmation、Approval（AI 建模）；错误空表单提交显示必填错误；重启后等待 Form 可继续填写并完成。
- 选型理由：把等待交互和审批建模为任务持久状态的子状态，执行栈以挂起异常安全退出，再由新 run 从检查点重建；避免占用线程/UI，避免等待期间任务丢失，也避免将用户回答误当成新任务。

## 7. 数据持久化结构

SQLite 表（详列见 [Architecture.md](Architecture.md) §10）：`tasks`、`messages`、`interactions`、`tool_calls`、`model_calls`、`artifacts`、`task_definitions`。

- tasks 包含定义版本/完整快照、输入/业务上下文、检查点 JSON、当前阶段/进度、pending interaction、最终结果与错误；
- messages 按 task_id + sequence 排序，角色/类型/内容/时间/交互关联/元数据；
- interactions 以 task_id+key 唯一约束幂等，保存类型/字段/选项/约束/到期/状态/响应；
- tool_calls 以 task_id+step_key 唯一约束幂等，保存权限/参数/状态/结果/审批关联/是否批准；
- model_calls 保存 Provider/Profile/Model/请求消息与参数（无 headers/API Key）、响应、Token、耗时、错误（已脱敏）；
- artifacts 保存类型/描述/内容或本地引用/元数据；artifacts/ 目录保存 File 内容（`artifacts/<taskId:N>/<artifactId:N>/<file>`）；
- 应用重启由 `RecoverAsync` 显式检查；SQLite WAL 持久化，任务读写独立连接。

真实 SQLite 集成测试验证了 Created/Waiting→Completed 持久化、重启读取、同 TaskId、多任务、中断恢复、版本快照等。

## 8. Demo 运行方式

- 源码：`dotnet run --project src\AI.HumanCollaboration.Demo\AI.HumanCollaboration.Demo.csproj -c Release --no-build`
- 发布包：解压 `artifacts/release/AI.HumanCollaboration.Demo-1.0.0-win-x64.zip`（需要 .NET 9 Desktop Runtime x64）运行 `AI.HumanCollaboration.Demo.exe`
- 数据隔离：`AI_HUMAN_COLLAB_DATA_DIR`；默认 `%LOCALAPPDATA%\AI.HumanCollaboration.Demo`
- Profile：2026-12-28 配置同步后 `DefaultProfileName=tokenhub`（真实端点/模型 `DeepSeek-V4.1-Flash-1017`，密钥从 `DFRD_API_API_KEY` 读取；配置只存环境变量名，不含密钥）。WPF 初始“模型档案”按 `IModelProviderResolver.DefaultProfileName` 选中，`AI_HUMAN_COLLAB_MODEL_PROFILE` 环境变量可覆盖；无密钥或离线演示可选 `offline`（脚本 Provider）或设置该变量为 `offline`。
- 内嵌面板预览：`AI_HUMAN_COLLAB_EMBED_TASK_ID=<GUID>` 启动显示 `EmbeddedPreviewWindow`（`AiTaskPanelControl`）。
- 详细按钮/表单/取消/拒绝步骤与常见问题见 [DemoGuide.md](DemoGuide.md)。

## 9. 测试与构建结果

### 9.1 自动化测试

测试工程 xUnit v3 4.0.4 / MTP；直接运行 DLL：

| 配置 | 结果 | 日志 |
| --- | --- | --- |
| Debug 完整解决方案 | 0 警告 / 0 错误 | [build-debug.log](diagnostics/build-debug.log) |
| Release 完整解决方案 | 0 警告 / 0 错误 | [build-release.log](diagnostics/build-release.log) |
| Debug 测试 | **52/52 通过，0 失败、0 跳过**（最终一次带 live 标志） | [live-provider-test-20261228-final-debug.log](diagnostics/live-provider-test-20261228-final-debug.log) |
| Release 测试 | **52/52 通过，0 失败、0 跳过**（最终一次带 live 标志） | [live-provider-test-20261228-final-release.log](diagnostics/live-provider-test-20261228-final-release.log) |

说明：opt-in live 测试在未设置 `AI_HUMAN_COLLAB_RUN_LIVE=1` 时提前返回；最终 Debug/Release 运行均设置该标志并从 Machine 环境加载 `DFRD_API_API_KEY`，因此包含真实网络调用。`OpenAiProviderTests` 新增 `DefaultProfileName` 属性断言，`TaskFlowTests.FixedResolver` 实现该接口属性；总用例数保持 52（新增断言在现有测试/无新 Fact）。

覆盖清单：

- `StateAndValidationTests`（状态机合法/非法/终态；Prompt 注入与递归变量；结构化 JSON 解析代码块/异常；Schema 校验 required/type/range/enum/additionalProperties/items；交互 Text/Single/Multiple/Confirm/Approval/Form 全类型必填/范围/日期/选项/重复字段；注册表）。
- `OpenAiProviderTests`（请求 URL 与 Bearer header、请求模型/消息/JSON mode/max_tokens；response_format 被拒回退一次；HTTP 401 错误信息脱敏；网络/超时/取消；无效结构输出；缺密钥；Profile 解析与未知 Provider）。
- `TaskFlowTests`（真实 DI + SQLite + 示例执行器/工具）：
  - 需求导入四阶段多轮（含 Form/MultipleChoice）：同 TaskId、Checkpoint、模型调用数（仅 2 次：分析+最终，不重复）、工具一次、交互历史 4、成果 2、重启后持久；
  - AI 建模确认→高风险审批→工具执行→3 成果/文件内容/审批标记；拒绝工具不执行、无成果、TaskResult Cancelled；拒绝方案无工具调用；
  - 高风险等待时取消：交互/工具 Cancelled、无成果、迟交回答拒绝、终态不能 Resume；
  - 两任务隔离上下文/模型请求不串；搜索/状态筛选/计数；
  - 恢复：Waiting 保持且可继续、Running 模拟中断→Failed/ExecutionInterrupted 且原因持久、Failed 任务不自动重跑；
  - 模型调用阻塞时 Pause→Cancelled 调用记录→Resume 同 ID 继续（2 次模型调用）且不重复文档工具；Cancel 阻塞模型→Cancelled 不再恢复/再调用；
  - 工具未授权/参数无效/工具异常分别失败为 ToolAuthorizationError/ToolArgumentValidationError/ToolExecutionError 且写失败调用与任务消息；
  - 定义版本：已有任务 v1 快照不变、新任务选 v2；
  - 本地成果存储路径穿越拒绝/文件名清洗/读回。
- `TestEngineHost` 管理临时 SQLite/文件、DI、示例注册、重启（与服务端真实实现共享源码）。

### 9.2 真实桌面 UI 验收（非 Mock/非编译替代）

环境：Windows 10.0.19045 x64，150% DPI（1920×1200 物理屏），Debug WPF Demo，隔离数据目录 `C:\ProgramData\AIHumanCollabDemo\Data`，通过 UIAutomation 操作真实运行应用；截图由 **Debug 专用 `UiDebugCapture` 对实际 WPF 工作区/面板进行 `RenderTargetBitmap` 渲染**（Release 不含该钩子）。13 张截图在 [docs/screenshots/](screenshots/)；操作证据见 [ui-evidence.txt](diagnostics/ui-evidence.txt)。

流程结果：

1. 初始三栏工作区、任务列表空态、新建任务定义/输入/Profile 正常；**该轮 UI 截图验证时配置仍默认 `offline`**（配置同步后另行启动更新后的发布版，经 UIA 验证模型档案初始选中 `tokenhub`）。
2. 通过 UIA 选择 **AI 需求文档导入** 并点击“创建并启动”：出现 DOCX 工具成功记录、等待 SingleChoice；选择 500 kbps → 提交（UIA SelectionItemPattern；当时桌面 `GetForegroundWindow=0`，物理鼠标点击未生效，故以可访问模式完成；非产品缺陷）→ 等待 TextInput；输入“初始化输出0%…” → 提交 → 等待结构化 Form。
3. 空表单提交显示“电芯过温阈值（°C）为必填字段”；填写 55.5、选择 ASIL B、勾选两个恢复条件、填日期 2027-01-15（UIA ValuePattern / ComboBox SelectionItem / CheckBox TogglePattern）→ 提交：用户回答消息按选项标题显示；进入 MultipleChoice。
4. 勾选热管理控制与故障诊断与降级 → 提交 → 任务 Completed，结果摘要、候选 JSON 成果、报告成果可见，消息历史保留；模型调用数/日志/DB 与测试功能匹配。
5. 新建 **AI 建模方案与模拟生成** → SingleChoice 模型方式（子系统引用）→ 确认方案界面文案/按钮确认 → 进入高风险 Simulink Adapter Approval；批准前工具记录 `PendingApproval · 等待审批`、无成果；点击“批准并继续” → `Succeeded · 已获人工批准`，任务 Completed，生成 `BatteryThermalController.simulated-model.json`/报告/结构结果；结果警告显示“未调用 MATLAB/Simulink、未产生真实 .slx”。文件在数据 artifacts 目录实际存在且含 `simulated: true`。
6. 重启 Demo（保留同一 SQLite/成果目录）：两/三个任务与完整消息、结果、成果仍显示；新的等待中 Form 在重启后重新显示并可填写提交完成（实际重启两次验证：建模完成态、Form waiting 态）。
7. 深色主题：点击“切换主题”即时切换；发现初始 ComboBox 在深色下白底白字不可读 → 新增共享 `Themes/InputStyles.xaml` 主题化 ComboBox 模板并重新验证，截图 `12-workspace-dark-theme.png` 可见组合框可读；表单 ComboBox（ASIL B）也用同一模板。
8. 内嵌面板：设置 `AI_HUMAN_COLLAB_EMBED_TASK_ID` 打开 `EmbeddedPreviewWindow`，真实显示绑定任务的已完成消息/状态/100% 进度（截图 `13-embedded-task-panel.png`）；与主工作区同一引擎数据。主工作区中 `AiTaskPanelControl` 同时以 `TaskId` DP 实现。

调试中发现并修复的产品/UI 问题：

- `ProgressBar.Value` 默认 TwoWay 绑定到只读 `ProgressValue` 导致 Demo 启动 Modal 异常 → 改 `Mode=OneWay`。
- 无 PendingInteraction 时 `ContentControl` 仍实例化空交互模板（空白卡片）→ 增加 `HasPendingInteraction` 绑定 Visibility 并通知。
- 深色下默认 ComboBox 主题白底白字 → 自定义主题化 InputCombo 模板 + 主题 ComboBoxItem 样式，浅/深色均验证。
- Form 单选项无 UIA 名称（OptionItemViewModel 未覆写 ToString，UIA 显示类型名）→ 覆写 `ToString()=>Title`；同时改善可访问性与下拉显示。
- 聊天区原始 JSON 与工具长 payload 可读性差 → `MessageItemViewModel` 对 Assistant JSON 做可读缩进（UnsafeRelaxedJsonEscaping 保留中文），ToolResult 只显示摘要行；完整数据仍持久化/可在工具与成果中查看。
- 任务定义增加 Form/MultipleChoice 问题后，策略 `MaxQuestionsPerRun=3` 截断第四问 → 调整需求导入定义策略为 5，并把测试扩展到四轮交互；Form 选项响应显示由原始 ID 改为标题。

### 9.3 发布构建

- 命令：`dotnet publish src\AI.HumanCollaboration.Demo\AI.HumanCollaboration.Demo.csproj -c Release -r win-x64 --self-contained false -o artifacts\publish\demo-win-x64`
- 结果（配置同步后重新发布）：**42 文件 / 3,930,334 字节**（framework-dependent；需目标机 .NET 9 Desktop Runtime x64），ZIP **1,964,352 字节 / 42 条目**，SHA-256 **`42c0d2758673d797564746180c365bc04145785dac05d96bdc3cf0a9a464a4fa`**；`.sha256` 112 字节；发布日志 [publish-demo.log](diagnostics/publish-demo.log)。
- Release 发布 exe 从 ProgramData 副本 + 全新隔离数据启动成功：进程存活、Responding=True、窗口标题“AI 人机协同引擎 · Demo”。未发布自包含包（仅 framework-dependent；如需自包含可改 `--self-contained true`，但当前未验证/交付）。
- 应用源码、配置文件、模板样本均包含在发布目录；`appsettings.json` 无密钥；`samples/requirements-input.docx` 已复制并通过启动验证。发布目录及 Debug/Release 输出中的 `appsettings.json` 哈希均与源配置一致；最终发布版启动后 UIA 读到初始模型档案为 `tokenhub`。

## 10. 真实模型 Provider 与 DeepSeek Harness 无头测试

### 10.1 真实 Provider（最终配置已实测通过）

- 当前用户配置（2026-12-28 14:37 更新，14:49 完成同步）：`DefaultProfileName=tokenhub`、Provider=`openai-compatible`、OpenAI 协议基址 `http://tokenhub.dfmc.com.cn/red/v1`、模型 `DeepSeek-V4.1-Flash-1017`、`ApiKeyEnvironmentVariable=DFRD_API_API_KEY`、Temperature=0.1、MaxTokens=2048、TimeoutSeconds=120、UseResponseFormat=true；JSON 中无内联密钥。WPF 默认档案选择逻辑已修改为读取 `IModelProviderResolver.DefaultProfileName`；`offline` 可手动选择或通过 `AI_HUMAN_COLLAB_MODEL_PROFILE=offline` 切回。
- 历史记录（旧配置）：早期用请求模型 `DeepSeek-V4-Flash` 与旧环境变量名探测返回 HTTP OK（约 1.26 s），服务返回的实际模型为 `DeepSeek-V4.1-Flash-1017`，usage prompt=58 completion=15 total=73；[live-provider-smoke-20261228.log](diagnostics/live-provider-smoke-20261228.log)。这条历史证据说明了服务返回的模型标识来源；当前配置已使用该具体 ID。
- 13:20 左右本机 DNS 一度无法解析 `tokenhub.dfmc.com.cn`，14:38 已恢复。
- 最终配置直接 HTTP 探针（14:38 后）：`POST /red/v1/chat/completions`，`model=DeepSeek-V4.1-Flash-1017`，`response_format=json_object`，返回 **HTTP 200**（约 4.5 s）、响应模型 `DeepSeek-V4.1-Flash-1017`、`finish_reason=stop`、结构化 JSON 解析成功、usage prompt=54 completion=20 total=74。认证使用 Machine 级 `DFRD_API_API_KEY`，未打印或写入密钥。摘要见 [live-provider-probe.txt](diagnostics/live-provider-probe.txt)。
- 使用最终配置更新 `LiveModelProviderTests`（读取 `DFRD_API_API_KEY`，默认模型 `DeepSeek-V4.1-Flash-1017`），并带 `AI_HUMAN_COLLAB_RUN_LIVE=1` 与从 Machine 环境加载的密钥运行完整测试：**Debug 52/52、Release 52/52 通过**（失败 0、跳过 0）；其中 live 用例实际通过 Provider 请求端点并断言结构化 JSON（`ok=true`、`provider=live`、`answer=中文测试`）与 usage.total_tokens>0，且响应不含密钥。最终日志 [live-provider-test-20261228-final-debug.log](diagnostics/live-provider-test-20261228-final-debug.log)、[live-provider-test-20261228-final-release.log](diagnostics/live-provider-test-20261228-final-release.log)。
- 配置同步验证：源 `appsettings.json` 与 Debug/Release 输出、`artifacts/publish/demo-win-x64/appsettings.json` 哈希一致；更新后的发布版（framework-dependent）启动后经 UIA 确认左侧模型档案下拉初始选中 `tokenhub`。重新发布 ZIP 为 42 条目 / 1,964,352 字节 / SHA-256 `42c0d2758673d797564746180c365bc04145785dac05d96bdc3cf0a9a464a4fa`。
- 限制：真实模型 Provider 的独立 live 调用和测试已通过，但仍**未**执行“真实模型驱动完整需求导入/建模多轮 UI 流程”的端到端点击验收；13 张既有 UI 截图来自 `offline` 脚本 Provider 的多轮流程。真实模型 Profile 的可重复自动化多轮端到端验证留作后续。

### 10.2 DeepSeek Harness headless

- 用户指定 profile：`%USERPROFILE%\.dsh\profiles\headless`（CLI `dsh --profile headless`）。
- 第一次直接运行：`MISSING_CREDENTIAL: llm-pi-ai: no credential for provider route "my-gateway"; its profile resolves MY_GATEWAY_API_KEY, which is not set`。用户 profile 中原有 provider 指向另一网关；没有擅自修改用户 profile。
- 第二次用临时 overlay（放在系统临时目录，未写入仓库，事后已清理）将 `llm-pi-ai` 增加 tokenhub-review Profile（OpenAI 兼容端点+历史请求模型 `DeepSeek-V4-Flash`，`apiKeyEnv: MY_GATEWAY_API_KEY`），并通过进程环境注入密钥运行 `dsh --profile headless --patch ... "<只读审查/测试任务>"`：失败 `TRANSPORT: Connection error.: getaddrinfo ENOTFOUND tokenhub.dfmc.com.cn`。同时刻 PowerShell/Node DNS 也失败（见上）。
- 因此 **DSH headless 独立审查/测试未完成**；没有把失败当作通过。失败日志见 [headless-review-failure.log](diagnostics/headless-review-failure.log)。密钥未写入 profile、overlay 或仓库；overlay 只含环境变量名。14:38 DNS 恢复后本轮用当前 tokenhub 配置完成了真实 Provider 直连与 live 测试（见 §10.1），但**未重新运行 headless 审查**；原用户 profile 未被修改。

## 11. 尚未完成 / 已知限制

1. 真实 MATLAB/Simulink 自动建模未实现；`simulink.adapter` 仅模拟器，未调用 MATLAB、未生成 `.slx`。
2. 需求工程化、AI 测试执行器未实现（仅禁用预留定义）；演示只有需求导入与建模两个专业执行器。
3. 第一个专业场景中的候选需求为 AI 候选成果，未写需求管理数据库；业务模块正式校验/入库/版本未实现。
4. 真实模型 Provider 级 live 验证已用最终配置通过（Debug/Release 测试包含真实调用）；尚未实现真实模型驱动的完整需求导入/建模多轮 UI 端到端演示验收（既有 UI 流程/截图使用 offline 脚本 Provider）。
5. DSH headless 独立审查在 DNS 故障时未完成（§10.2）；DNS 后续恢复后尚未重新完成该审查（如后续完成将另行记录）。
6. 流式 SSE 已在 Provider 实现但 UI 未订阅增量；没有完成流式真实端点验证；未做上下文摘要/压缩、长期记忆、RAG。
7. 运行中任务重启后无法安全恢复（标记 Failed/ExecutionInterrupted，不自动重跑）；没有分布式锁/多实例并发执行、多用户权限/审计签名。
8. 密钥仅环境变量注入；Demo 无密钥录入/加密凭据管理 UI；生产环境应接入安全凭据存储；数据目录未内置加密。
9. 未打包 NuGet（用 Project Reference 嵌入）；没有安装器/代码签名；仅发布 framework-dependent 包（未发布自包含包）。
10. 未做大规模性能/压力/内存基准、多显示器跨 DPI、Windows 11、触摸/辅助技术完整验收；实际 UI 验证为 150% 单屏、少数主要流程与截图。
11. 测试工程 VSTest `dotnet test` 在本机受限环境遇到 testhost 进程访问问题，采用 xUnit v3 MTP 直接运行 DLL；未把 VSTest 作为验证方式。
12. 工程 Git 仓库已初始化但 **未 Commit、未 Push**；文件保留待用户审查。

## 12. 后续扩展建议

- 专业执行器接入：按 `ITaskExecutor` 实现需求工程化/测试执行器，添加 JSON 定义、工具与输出 Schema；用 `ITool` 封装真实 MATLAB/Simulink、文档解析、测试平台，并把工具调用纳入定义权限表。
- 模型层：接入更多 Provider（本地 vLLM/Ollama 等），实现 Profile 选择 UI/加密凭据存储；为真实模型输出增加一次受控 Schema 修复/模型重试策略（仍由程序校验约束）。
- 上下文：摘要压缩、检索式历史、业务上下文引用对象（避免大 JSON 快照）、流式 UI 增量展示与取消点。
- 运行可靠性：执行租约/心跳、多实例协调、可恢复检查点/幂等工具外部效果、崩溃后恢复策略分级；为失败任务提供显式“从最后安全检查点重试”而不自动重跑。
- 交付：打包内部 NuGet、API 版本策略、更多模板定义加载器、可视化任务定义编辑器、变更事件细粒度载荷与 UI 虚拟化/性能。
- 运维：结构化指标/OpenTelemetry、日志脱敏策略与日志轮转、数据清理/保留策略、依赖安全扫描、正式安装器/签名。
