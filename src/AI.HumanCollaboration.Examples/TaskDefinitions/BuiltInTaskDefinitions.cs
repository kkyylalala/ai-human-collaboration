using System.Text.Json;
using AI.HumanCollaboration.Abstractions.Common;
using AI.HumanCollaboration.Abstractions.Models;

namespace AI.HumanCollaboration.Examples.TaskDefinitions;

public static class ExampleTaskTypes
{
    public const string RequirementImport = "requirement-import";
    public const string RequirementEngineering = "requirement-engineering";
    public const string AiModeling = "ai-modeling";
    public const string AiTesting = "ai-testing";
}

public static class ExampleToolIds
{
    public const string DocumentRead = "document.read";
    public const string SimulinkAdapter = "simulink.adapter";
}

/// <summary>
/// Developer-authored first-phase task definitions. All are data, versioned by DefinitionId+Version;
/// the engine snapshots the chosen definition into every task record.
/// </summary>
public static class BuiltInTaskDefinitions
{
    public static IReadOnlyList<TaskDefinition> All() =>
    [
        RequirementImportV1(),
        AiModelingV1(),
        Reserved(ExampleTaskTypes.RequirementEngineering, "requirement-engineering.v1", "AI 需求工程化（预留）", "预留：将确认后的需求转换为工程化条目。"),
        Reserved(ExampleTaskTypes.AiTesting, "ai-testing.v1", "AI 测试生成（预留）", "预留：测试用例生成、测试执行与结果分析。"),
    ];

    public static TaskDefinition RequirementImportV1()
    {
        const string inputSchema = """
            {
              "type": "object",
              "required": ["filePath"],
              "properties": {
                "filePath": { "type": "string", "minLength": 1, "description": "允许范围内 Word(.docx)/Markdown/TXT 文档路径" },
                "projectContext": { "type": "string" },
                "instructions": { "type": "string" }
              }
            }
            """;
        const string outputSchema = """
            {
              "type": "object",
              "required": ["summary", "candidates"],
              "properties": {
                "summary": { "type": "string", "minLength": 1 },
                "candidates": {
                  "type": "array",
                  "minItems": 1,
                  "items": {
                    "type": "object",
                    "required": ["id", "title", "description", "source", "confidence"],
                    "properties": {
                      "id": { "type": "string", "minLength": 1 },
                      "title": { "type": "string", "minLength": 1 },
                      "description": { "type": "string", "minLength": 1 },
                      "source": { "type": "string", "minLength": 1 },
                      "priority": { "type": "string", "enum": ["High", "Medium", "Low"] },
                      "confidence": { "type": "number", "minimum": 0, "maximum": 1 }
                    }
                  }
                }
              }
            }
            """;
        var sample = JsonSerializer.Serialize(new
        {
            filePath = "samples/requirements-input.docx",
            projectContext = "VCU 电池热管理需求导入场景",
            instructions = "识别候选需求，保留不确定性并优先向用户提问。",
        }, JsonOptions);
        return new TaskDefinition
        {
            DefinitionId = "requirement-import.v1",
            TaskType = ExampleTaskTypes.RequirementImport,
            TaskName = "AI 需求文档导入",
            Description = "读取原始需求文档，提取可追踪的候选需求；信息缺失时先向用户提问，最终只返回候选成果供业务模块审核，不直接写入任何业务数据库。",
            Version = "1.0.0",
            Enabled = true,
            InputSchema = new JsonSchema { Schema = inputSchema },
            OutputSchema = new JsonSchema { Schema = outputSchema },
            SampleInputJson = sample,
            InteractionPolicy = new InteractionPolicy
            {
                AllowModelQuestions = true,
                RequireConfirmationForHighRiskTools = true,
                InteractionTimeoutMinutes = 1440,
                MaxQuestionsPerRun = 5,
                Instructions = "优先向用户澄清信号初值、控制阈值、通讯参数、范围与边界；回答后继续同一个任务。",
            },
            Tools = [new ToolGrant { ToolId = ExampleToolIds.DocumentRead, Permission = ToolPermission.ReadOnly }],
            Prompt = new PromptDefinition
            {
                Role = "你是一名资深汽车电子需求工程师，擅长从原始资料中提取可追踪、可验证的候选需求。",
                Objective = "阅读需求文档并结合项目背景，形成结构化候选需求，明确列出不确定信息。",
                Background = "当前项目背景：\n${ProjectContext}",
                Principles = "1. 只依据文档内容和用户回答，不编造事实。\n2. 每条候选需求应包含唯一 id、标题、描述、来源、优先级和置信度。\n3. 无法确认的关键参数必须通过 questions 请求用户补充，不能假设。",
                Steps = "1. 阅读提供的文档文本。\n2. 识别候选需求与不确定点。\n3. 若需澄清，先提问并等待用户在同一任务中回答。\n4. 用户回答后生成最终候选清单并标注来源。",
                Constraints = "候选需求只是建议，不得声称已写入业务数据库或已获正式批准。输出必须符合任务阶段给出的 JSON Schema；不得输出 Markdown 代码块之外的解释性闲聊。",
                OutputRequirements = "最终输出 JSON：{\"summary\":\"...\",\"candidates\":[...]}；候选字段：id, title, description, source, priority(High|Medium|Low), confidence(0..1)。中间分析可输出 {\"status\":\"needs_info|ready\",\"summary\":\"...\",\"questions\":[...],\"candidates\":[...]}。",
                SupplementaryPrompt = "如果用户回答了问题，必须把回答内容反映到相关候选需求的描述或置信度中；不要重新上传文档或重新创建任务。",
                UserTemplate = "当前任务：${TaskName}\n任务说明：${TaskDescription}\n项目背景：\n${ProjectContext}\n任务输入（JSON）：\n${InputContent}\n请按照当前阶段说明输出 JSON。",
            },
        };
    }

    public static TaskDefinition AiModelingV1()
    {
        const string inputSchema = """
            {
              "type": "object",
              "required": ["requirements", "modelingStandard"],
              "properties": {
                "requirements": { "type": "array", "minItems": 1, "items": { "type": "object" } },
                "modelingStandard": { "type": "string", "minLength": 1 },
                "expectedModelName": { "type": "string" }
              }
            }
            """;
        const string outputSchema = """
            {
              "type": "object",
              "required": ["summary", "modelReference", "checks"],
              "properties": {
                "summary": { "type": "string", "minLength": 1 },
                "modelReference": { "type": "string", "minLength": 1 },
                "checks": { "type": "array", "items": { "type": "string" } }
              }
            }
            """;
        var sample = JsonSerializer.Serialize(new
        {
            requirements = new[]
            {
                new { id = "REQ-001", title = "电池冷却请求", description = "电芯温度超过阈值时，请求冷却回路工作，并限制请求速率。" },
                new { id = "REQ-002", title = "故障降级", description = "泵反馈无效时进入安全状态并上报诊断。" },
            },
            modelingStandard = "使用分层清晰、可测试的子系统结构；信号单位与范围必须在注释中说明。",
            expectedModelName = "BatteryThermalController",
        }, JsonOptions);
        return new TaskDefinition
        {
            DefinitionId = "ai-modeling.v1",
            TaskType = ExampleTaskTypes.AiModeling,
            TaskName = "AI 建模方案与模拟生成",
            Description = "基于已确认的工程化需求生成建模方案；通过用户确认和高风险工具审批后调用建模适配器；首期使用模拟适配器，不声称生成真实 MATLAB/Simulink 模型。",
            Version = "1.0.0",
            Enabled = true,
            InputSchema = new JsonSchema { Schema = inputSchema },
            OutputSchema = new JsonSchema { Schema = outputSchema },
            SampleInputJson = sample,
            InteractionPolicy = new InteractionPolicy
            {
                AllowModelQuestions = true,
                RequireConfirmationForHighRiskTools = true,
                InteractionTimeoutMinutes = 1440,
                MaxQuestionsPerRun = 3,
                Instructions = "建模接口不明确时先提问；调用高风险适配器前必须等待人工批准。",
            },
            Tools = [new ToolGrant { ToolId = ExampleToolIds.SimulinkAdapter, Permission = ToolPermission.HighRisk }],
            Prompt = new PromptDefinition
            {
                Role = "你是一名汽车控制算法与 Simulink 建模工程师，负责把已确认需求转换为清晰、可测试的建模方案。",
                Objective = "根据已确认的需求、建模规范和上下文提出可审查的建模步骤和接口选择；不直接执行模型生成。",
                Background = "项目背景：\n${ProjectContext}",
                Principles = "1. 不编造未给出的工程需求。\n2. 建模步骤应覆盖输入输出、状态、诊断和降级行为。\n3. 影响模型结构的接口选择不明确时，向用户提问。",
                Steps = "1. 检查输入需求与建模规范。\n2. 标记不确定的接口或参数。\n3. 给出建模方案与步骤，等待用户确认。\n4. 经授权后由程序调用建模适配器并返回检查结果。",
                Constraints = "不得绕过审批或自行声称已生成 .slx 文件。只能输出 JSON；最终必须满足给定 Schema。",
                OutputRequirements = "中间分析 JSON 可包含 status、summary、planSteps、questions；最终方案 JSON 包含 summary、planSteps、modelName；任务结果摘要需说明是否使用模拟适配器。",
                SupplementaryPrompt = "用户选择和回答已写入对话上下文；请据此调整建模步骤与风险说明。",
                UserTemplate = "当前任务：${TaskName}\n任务说明：${TaskDescription}\n项目背景：\n${ProjectContext}\n任务输入（JSON）：\n${InputContent}\n请按照当前阶段说明输出 JSON。",
            },
        };
    }

    private static TaskDefinition Reserved(string taskType, string definitionId, string name, string description) => new()
    {
        DefinitionId = definitionId,
        TaskType = taskType,
        TaskName = name,
        Description = description,
        Version = "1.0.0",
        Enabled = false,
        InputSchema = JsonSchema.Any,
        OutputSchema = JsonSchema.Any,
        Prompt = new PromptDefinition
        {
            Role = "预留专业任务执行器接口。",
            Objective = "待后续专业模块实现对应的 ITaskExecutor 与任务定义。",
            UserTemplate = "当前任务：${TaskName}\n${InputContent}",
        },
    };

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}
