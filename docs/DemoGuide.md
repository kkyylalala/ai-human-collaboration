# Demo 使用说明

## 1. 运行环境

- Windows 10/11 x64（本次真实验证：Windows 10.0.19045，150% DPI，1920×1200）
- .NET 9 Desktop Runtime / SDK（验证 SDK `9.0.321`，运行时 `9.0.23`）
- 源码运行：`dotnet run --project src\AI.HumanCollaboration.Demo\AI.HumanCollaboration.Demo.csproj -c Release --no-build`
- 发布包运行：解压 `artifacts/release/AI.HumanCollaboration.Demo-1.0.0-win-x64.zip`（framework-dependent，需要 .NET 9 Desktop Runtime x64），运行 `AI.HumanCollaboration.Demo.exe`

当前 `appsettings.json` 的 `DefaultProfileName` 为 `tokenhub`，界面初始会选中 `tokenhub`（真实 OpenAI 兼容服务，需进程环境变量 `DFRD_API_API_KEY`）。如需无密钥、无网络的脚本演示，在左侧“模型档案”选 `offline`，或在启动前设置 `AI_HUMAN_COLLAB_MODEL_PROFILE=offline`。数据默认在 `%LOCALAPPDATA%\AI.HumanCollaboration.Demo`。可用环境变量指定隔离目录：

```powershell
$env:AI_HUMAN_COLLAB_DATA_DIR = "D:\Temp\AIHumanCollabDemoData"
```

数据目录包含 `ai-human-collaboration.db`（SQLite）、`artifacts/`（文件成果）、`logs/`（文件日志）；不会写入程序目录或用户业务数据库。

## 2. 模型 Profile

`appsettings.json`：

| Profile | Provider | Model | Endpoint | 说明 |
| --- | --- | --- | --- | --- |
| `tokenhub`（当前默认） | `openai-compatible` | `DeepSeek-V4.1-Flash-1017` | `http://tokenhub.dfmc.com.cn/red/v1` | 真实 OpenAI 兼容模型调用，密钥从环境变量 `DFRD_API_API_KEY` 读取 |
| `offline` | `scripted-demo` | `scripted-demo` | 无 | 无网络确定性演示，用于复现全部交互、表单、审批、重启流程；可手动选择或设置 `AI_HUMAN_COLLAB_MODEL_PROFILE=offline` |

```powershell
$env:DFRD_API_API_KEY = "<自行注入的密钥，不写入文件>"
```

不要将密钥写入 `appsettings.json`、脚本、截图或 Git；应用不会记录密钥，HTTP 错误信息中如回显密钥会替换为 `[REDACTED]`。当前页面仅显示 Profile 名称，不收集密钥；真实调用通过环境变量+配置文件完成。当前 Profile 配置 `ApiKeyEnvironmentVariable=DFRD_API_API_KEY`、模型 `DeepSeek-V4.1-Flash-1017`；本机已设置 Machine 级 `DFRD_API_API_KEY`，启动 Demo 的进程需继承该环境变量（新终端/重新登录后启动，或在进程环境显式设置）。模型参数 temperature=0.1、max_tokens=2048、timeout=120 秒按 Profile 传入。

> `DefaultProfileName=tokenhub` 同时控制 API 默认和 WPF 初始“模型档案”选择；修改 `appsettings.json` 或 `AI_HUMAN_COLLAB_MODEL_PROFILE` 可切换默认。`offline` 流程与真实 Provider 使用同一引擎、同一数据表/事件/审批规则，只有模型调用层不同。离线截图/流程使用 `offline` 脚本 Provider；真实 Provider 只做独立 live 调用验证。

## 3. 界面布局

| 区域 | 功能 |
| --- | --- |
| 左侧 | 标题/切换主题；搜索框（250ms 防抖，匹配任务名/类型/输入/结果）；状态筛选；新建任务（定义下拉、任务名、输入 JSON、模型 Profile、创建并启动）；任务列表（名称、类型、状态、更新时间；选中高亮） |
| 中间 | 当前任务标题/状态；多轮消息流（AI 解析、工具调用/结果、交互请求、用户回答、状态、错误）；底部动态交互编辑器（仅当存在等待交互时显示） |
| 右侧 | 任务定义版本、模型档案、当前阶段、进度；启动/暂停/恢复/取消/刷新；结果摘要与警告、任务错误；输入快照；工具调用记录（含审批状态与结果摘要）；任务成果列表 |
| 底部 | 状态提示；非交互时无残留控件、无空交互框 |

动态交互编辑器按 `InteractionRequest.Type` 显示：TextInput（多行 TextBox）、SingleChoice（RadioButton+提交）、MultipleChoice（CheckBox+提交）、Confirmation（确认/拒绝）、Approval（批准并继续/拒绝）、Form（数字/文本/下拉/多选/日期等字段动态模板）。提交校验失败在交互框内显示红色错误，不清空已输入内容。

## 4. 场景 A：需求文档导入（offline 验证）

1. 左侧“新建任务”下拉选择 **AI 需求文档导入 · v1.0.0**（如未选中），输入 JSON 自动预填：
   ```json
   {"filePath":"samples/requirements-input.docx","projectContext":"VCU 电池热管理需求导入场景","instructions":"识别候选需求，保留不确定性并优先向用户提问。"}
   ```
   点击“创建并启动”。
2. 任务开始：读取 `samples/requirements-input.docx`（WordprocessingML XML 正文提取，共 487 字符）；右侧工具调用显示 `Succeeded · 无需审批`；任务转到 `WaitingForUser`。
3. 依次动态交互：
   - **SingleChoice**：“请选择 CAN 通讯波特率”（500 kbps / 250 kbps）。
   - **TextInput**：“补充冷却请求初始值/边界”。
   - **Form**：“补充需求边界（结构化表单）”：
     - 电芯过温阈值（°C） Number，必填，20–120，例如 `55.5`
     - 安全等级 SingleChoice：ASIL B / QM
     - 故障恢复条件 MultipleChoice：至少选一项
     - 计划验证日期 Date：可选，`YYYY-MM-DD`
   - **MultipleChoice**：“选择本次导入关注的候选范围”（热管理控制/故障诊断与降级/CAN 通讯参数，至少一项）。
4. 所有回答都通过同一 TaskId 提交；每次回答消息显示在对话流；表单/多选选项以标题显示。最终任务 `Completed`，右侧显示结果摘要、两条候选需求 JSON 成果与 Markdown 报告；底部/任务列表显示完成状态。
5. 结束状态：`candidate-requirements.json`（StructuredData）与 `候选需求报告.md`（Report），内容明确标记为 AI 引擎候选成果，业务模块必须校验后正式保存；示例执行器未写任何业务数据库。

截图：[初始](screenshots/01-workspace-initial-light.png) → [单选](screenshots/02-requirement-single-choice.png) → [文本](screenshots/03-requirement-text-input.png) → [表单空/校验](screenshots/04-requirement-form-empty.png) → [表单填写](screenshots/05-requirement-form-filled.png) → [多选](screenshots/06-requirement-multiple-choice.png) → [完成](screenshots/07-requirement-complete-all-types.png)。

## 5. 场景 B：AI 建模（offline 验证）

1. 左侧新建任务选择 **AI 建模方案与模拟生成 · v1.0.0**；预填输入包含已确认需求（REQ-001 电池冷却请求、REQ-002 故障降级）、建模规范与期望模型名 `BatteryThermalController`。
2. 点击“创建并启动”：模型给出初步方案并触发 **SingleChoice**（模型生成方式：子系统引用/独立模型）。选择并提交。
3. 显示 **Confirmation“确认建模方案”**：描述包含建模步骤与拒绝后果；选择“确认”会继续，选择“拒绝”会终止任务且不调用工具。
4. 确认后进入 **Approval“批准执行高风险工具：Simulink Adapter（首期模拟器）”**：右侧工具调用记录为 `PendingApproval · 等待审批`，还没有成果。此处必须批准才可继续。
5. 点击“批准并继续”：工具执行成功（`Succeeded · 已获人工批准`），任务完成；成果包含：
   - File：`BatteryThermalController.simulated-model.json`（真实 WPF 文件成果，位于数据目录 `artifacts/<taskId>/<artifactId>/`）
   - Report：`建模检查报告.md`
   - StructuredData：`model-result.json`
   结果警告明确：首期使用模拟适配器，未调用 MATLAB/Simulink，未产生真实 `.slx`。
6. 若在审批处点“拒绝”：任务变为 Cancelled，工具调用 Denied、无成果、无 ToolResult 消息。若在方案确认处拒绝：任务 Cancelled 且不产生工具调用。
7. 重启验证：关闭 Demo 再打开，任务列表/消息/工具调用/成果/结果摘要从 SQLite + 文件存储恢复；可在任务列表切换两条已完成任务。

截图：[建模单选](screenshots/08-modeling-approach-question.png) → [方案确认](screenshots/09-modeling-plan-confirmation.png) → [高风险审批](screenshots/10-modeling-high-risk-approval.png) → [完成后重启仍显示](screenshots/11-modeling-completed-restart.png)；[深色主题](screenshots/12-workspace-dark-theme.png)。

## 6. 内嵌面板示例

`AiTaskPanelControl` 为可复用单任务控件，不包含任务列表与详情列；业务页面可把它放在任何容器中并绑定 `TaskId`：

```xml
<wpf:AiTaskPanelControl x:Name="AiPanel" DataContext="{Binding AiWorkspaceViewModel}"
                         TaskId="{Binding CurrentAiTaskId}" IsDarkTheme="{Binding IsDark}" />
```

Demo 内置验证宿主：设置环境变量后启动会打开“业务页面内嵌 AI 任务面板 · Demo”窗口（代替主窗口），显示指定 TaskId 的状态、消息、待处理交互、结果摘要。

```powershell
$env:AI_HUMAN_COLLAB_EMBED_TASK_ID = "<已存在的任务 GUID>"
# 使用与主 Demo 相同的 AI_HUMAN_COLLAB_DATA_DIR，运行发布包 exe
```

内嵌面板与三栏工作区共用同一个 `IAiEngineRuntime`、`ITaskManager`、`IInteractionService` 和 SQLite 数据；关闭面板/宿主窗口不取消任务，重新打开仍能继续。截图见 [内嵌面板](screenshots/13-embedded-task-panel.png)。

## 7. 重启、等待与取消

- 在 `WaitingForUser/WaitingForApproval` 时直接关闭 Demo（及进程），重新打开：原任务仍为等待状态，原交互与已填上下文（消息/检查点/已保存回答）仍在，继续回答会恢复原 TaskId。已通过真实 UI 验证：等待中的 Form 在重启后重新显示，填写并提交成功；建模任务完成后重启仍完整显示。
- “暂停”只在 Running/Pending 可用；取消运行中的模型/工具调用并使任务进入 Paused；恢复后从检查点继续（未完成模型调用可能重跑，已成功工具按 stepKey 幂等复用）。“恢复”只对 Paused 可用；等待交互需在交互面板提交。
- “取消任务”将任务置 Cancelled，pending 交互/待审批工具置 Cancelled，不执行后续高风险操作；之后对已取消交互提交会被拒绝。
- 对于启动时仍为 Running 的中断任务，Demo 的 `RecoverAsync` 标记 `Failed / ExecutionInterrupted` 并在结果/错误区显示原因；不会静默重跑整个任务。此行为由集成测试覆盖，UI 可直接观察 Failed 状态。

## 8. 自动化验证

```powershell
dotnet build AI.HumanCollaboration.sln -c Debug --nologo
dotnet tests\AI.HumanCollaboration.Tests\bin\Debug\net9.0\AI.HumanCollaboration.Tests.dll
```

当前 **52/52** 通过（Debug 与 Release）。真实 Provider opt-in 测试：

```powershell
$env:AI_HUMAN_COLLAB_RUN_LIVE = "1"
$env:DFRD_API_API_KEY = "<密钥>"
dotnet tests\AI.HumanCollaboration.Tests\bin\Debug\net9.0\AI.HumanCollaboration.Tests.dll
```

不设置 `AI_HUMAN_COLLAB_RUN_LIVE` 时该用例不发网络请求。2026-12-28 14:49 在更新后的 `DeepSeek-V4.1-Flash-1017` 配置与 `DFRD_API_API_KEY` 下，Debug、Release 带 live 标志均 52/52 通过，覆盖真实请求/结构化 JSON/usage（日志见 `docs/diagnostics/live-provider-test-20261228-final-debug.log`、`live-provider-test-20261228-final-release.log` 与探针摘要 `live-provider-probe.txt`）。

## 9. 常见问题

| 现象 | 处理 |
| --- | --- |
| 启动提示“Demo 启动失败” | 确认 .NET 9 Desktop Runtime、数据目录可写；查看 `数据目录/logs`；检查是否与已有 Demo 同时使用同一数据库目录导致锁定 |
| 真实模型调用失败 `未配置 API Key` | 当前默认 Profile 是 `tokenhub`，需进程环境变量 `DFRD_API_API_KEY`（本机 Machine 级已配置；新终端/重新登录继承，或进程内显式设置）；密钥缺失时任务 Failed 并显示可理解错误。无密钥时可在下拉框选择 `offline` 或启动前设置 `AI_HUMAN_COLLAB_MODEL_PROFILE=offline` |
| 模型返回 JSON 格式错误/超时/网络失败 | 任务 Failed，右侧显示具体错误码/消息；模型调用记录保留；可重新创建/继续其他任务；脚本 Provider 不依赖网络 |
| 找不到示例文档/文件被拒绝 | 任务输入 `filePath` 必须在允许根目录（Demo 输出目录、其 `samples/`、当时工作目录）内；使用 `samples/requirements-input.docx` |
| 端口/网络 DNS 失败 | 属于外部模型服务可达性问题；离线 Profile 仍可完整演示与测试；不要在前端输入/记录密钥 |
| 切换深浅主题后控件文字不清 | 使用内置主题化 ComboBox/输入样式；如自定义业务 UI 覆盖了主题资源，需使用 `Brush.*` DynamicResource 键 |
| 任务停在 Waiting | 查看中间交互面板并提交回答/审批；或点击“取消任务”。关闭窗口不是取消任务 |
| 重启后任务显示 Failed `ExecutionInterrupted` | 该任务在中断时位于 Running，为避免重复副作用按设计失败，需要人工查看历史并重新创建/后续重试机制；等待中的任务不会失败 |

发布包没有安装器/代码签名；发布目录只读使用，运行数据写入 `AI_HUMAN_COLLAB_DATA_DIR` 或 `%LOCALAPPDATA%`。
