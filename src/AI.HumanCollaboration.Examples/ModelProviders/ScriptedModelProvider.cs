using System.Text.Json;
using System.Text.RegularExpressions;
using AI.HumanCollaboration.Abstractions.Common;
using AI.HumanCollaboration.Abstractions.Models;

namespace AI.HumanCollaboration.Examples.ModelProviders;

/// <summary>
/// Deterministic demonstration/reference provider. It does not call any network. It is selected
/// explicitly via a model profile whose Provider is "scripted-demo"; it is never used to claim
/// real model-provider validation.
/// </summary>
public sealed class ScriptedModelProvider : IModelProvider
{
    private static readonly Regex StageRegex = new(@"StageKey=([A-Za-z0-9_.\-]+)", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private readonly TimeSpan _simulatedDelay;

    public ScriptedModelProvider(TimeSpan? simulatedDelay = null)
    {
        _simulatedDelay = simulatedDelay ?? TimeSpan.Zero;
    }

    public string ProviderId => "scripted-demo";

    public async Task<ModelResponse> GenerateAsync(ModelRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_simulatedDelay > TimeSpan.Zero)
        {
            await Task.Delay(_simulatedDelay, cancellationToken).ConfigureAwait(false);
        }

        var userContent = string.Join("\n", request.Messages.Where(message => message.Role == MessageRole.User).Select(message => message.Content));
        var match = StageRegex.Match(userContent);
        var stage = match.Success ? match.Groups[1].Value : "unknown";
        var answers = request.Messages
            .Where(message => message.Role == MessageRole.User && message.Content.Contains("[用户回答]", StringComparison.Ordinal))
            .Select(message => message.Content)
            .ToList();
        var answerTail = answers.Count == 0 ? "（尚无用户回答）" : string.Join(" | ", answers.TakeLast(4));
        object payload = stage switch
        {
            "requirement.analysis" => new
            {
                status = "needs_info",
                summary = "已完成首轮文档阅读，发现通讯参数和信号初值需要用户确认，随后才能给出高置信度候选需求。",
                questions = new object[]
                {
                    new
                    {
                        key = "can_baud",
                        title = "请选择 CAN 通讯波特率",
                        question = "文档未明确电池热管理控制器的 CAN 通讯波特率。请选择本次需求解析采用的速率。",
                        kind = "SingleChoice",
                        options = new object[]
                        {
                            new { id = "500k", title = "500 kbps", description = "本项目常规整车 CAN 通道速率" },
                            new { id = "250k", title = "250 kbps", description = "较旧平台或独立热管理通道" },
                        },
                    },
                    new
                    {
                        key = "initial_value",
                        title = "补充冷却请求初始值/边界",
                        question = "请用一句话说明冷却请求在初始化以及传感器无效时的期望输出或约束（例如默认 0%，初始化前禁止驱动）。",
                        kind = "TextInput",
                    },
                    new
                    {
                        key = "requirement_boundaries",
                        title = "补充需求边界（结构化表单）",
                        question = "请填写过温阈值、安全等级、故障恢复条件和计划验证日期。",
                        kind = "Form",
                        fields = new object[]
                        {
                            new
                            {
                                id = "max_temperature",
                                label = "电芯过温阈值（°C）",
                                type = "Number",
                                required = true,
                                minValue = 20,
                                maxValue = 120,
                            },
                            new
                            {
                                id = "safety_level",
                                label = "安全等级",
                                type = "SingleChoice",
                                required = true,
                                options = new object[]
                                {
                                    new { id = "ASIL_B", title = "ASIL B" },
                                    new { id = "QM", title = "QM" },
                                },
                            },
                            new
                            {
                                id = "recovery_conditions",
                                label = "故障恢复条件（可多选）",
                                type = "MultipleChoice",
                                required = true,
                                options = new object[]
                                {
                                    new { id = "feedback_debounced", title = "泵反馈连续有效达到去抖时间" },
                                    new { id = "upper_reset", title = "上层控制器发送复位确认" },
                                    new { id = "manual_clear", title = "维修人员手动清除" },
                                },
                            },
                            new
                            {
                                id = "planned_validation_date",
                                label = "计划验证日期（可选）",
                                type = "Date",
                                required = false,
                            },
                        },
                    },
                    new
                    {
                        key = "import_scope",
                        title = "选择本次导入关注的候选范围",
                        question = "请选择本次候选需求报告需要覆盖的范围（至少一项）。",
                        kind = "MultipleChoice",
                        options = new object[]
                        {
                            new { id = "thermal", title = "热管理控制" },
                            new { id = "diagnostic", title = "故障诊断与降级" },
                            new { id = "communication", title = "CAN 通讯参数" },
                        },
                    },
                },
            },
            "requirement.finalize" => new
            {
                status = "ready",
                summary = "结合文档与用户回答，已生成 2 条候选需求，等待业务模块校验与审核。",
                candidates = new object[]
                {
                    new
                    {
                        id = "REQ-001",
                        title = "电池冷却请求与速率限制",
                        description = $"电芯温度超过阈值时请求冷却回路按允许速率工作，并依据用户确认的 CAN 参数与边界处理初始化/传感器无效场景。补充信息：{answerTail}",
                        source = "samples/requirements-input.docx",
                        priority = "High",
                        confidence = 0.94,
                    },
                    new
                    {
                        id = "REQ-002",
                        title = "泵反馈故障时的安全降级",
                        description = "当泵反馈信号无效或超出范围时，进入安全输出状态并上报诊断；不得编造具体诊断码，需后续工程确认。",
                        source = "samples/requirements-input.docx",
                        priority = "Medium",
                        confidence = 0.88,
                    },
                },
            },
            "modeling.plan" => new
            {
                status = "needs_info",
                summary = "基于已确认需求形成初步建模方案，模型接口粒度和故障注入方式需要用户选择。",
                planSteps = new[]
                {
                    "建立输入、输出与标定参数接口",
                    "实现冷却请求与速率限制逻辑",
                    "实现泵反馈有效性检查与故障降级状态",
                    "生成模型检查清单并等待人工确认",
                },
                questions = new object[]
                {
                    new
                    {
                        key = "modeling_approach",
                        title = "请选择模型生成方式",
                        question = "该方案应以哪种方式交付模型结构？",
                        kind = "SingleChoice",
                        options = new object[]
                        {
                            new { id = "subsystem", title = "子系统引用", description = "在整车控制器模型中作为子系统引用，便于集成和版本管理。" },
                            new { id = "standalone", title = "独立模型", description = "生成可独立仿真验证的控制器模型，稍后人工集成。" },
                        },
                    },
                },
            },
            "modeling.refine" => new
            {
                status = "ready",
                summary = $"已根据用户选择“{answerTail}”形成最终建模方案，等待用户确认后才会调用高风险建模适配器。",
                planSteps = new[]
                {
                    "建立输入、输出与标定参数接口（按用户选择的结构）",
                    "实现冷却请求与速率限制逻辑",
                    "实现泵反馈诊断与安全降级状态",
                    "执行模拟模型检查并输出检查结果",
                },
                modelName = "BatteryThermalController",
            },
            "assistant.plan" => BuildAssistantPlan(userContent),
            "assistant.final" => BuildAssistantFinal(userContent, answers),
            _ => new
            {
                status = "ready",
                summary = "脚本演示 Provider 收到未定义阶段，返回空候选结果。",
                candidates = Array.Empty<object>(),
            },
        };
        var json = JsonSerializer.Serialize(payload, JsonDefaults.Options);
        var structured = request.OutputFormat == ModelOutputFormat.JsonObject ? StructuredOutputParser.Parse(json) : (JsonElement?)null;
        var completionTokens = Math.Max(1, json.Length / 4);
        return new ModelResponse
        {
            Content = json,
            StructuredContent = structured,
            Usage = new ModelUsage
            {
                PromptTokens = Math.Max(1, userContent.Length / 4),
                CompletionTokens = completionTokens,
                TotalTokens = Math.Max(1, userContent.Length / 4) + completionTokens,
            },
            FinishReason = "stop",
            ResponseId = $"scripted-{Guid.NewGuid():N}",
        };
    }

    private static object BuildAssistantPlan(string userContent)
    {
        var goal = ExtractPromptSection(userContent, "【任务目标】", "【附件名称】");
        if (IsAdditionGoal(goal) && ExtractIntegers(goal).Count < 2)
        {
            return new
            {
                status = "needs_info",
                summary = "已理解这是一个加法任务，但缺少参与计算的数字。需要先获取至少两个数字，才能进行计算并给出结果。",
                questions = new object[]
                {
                    new
                    {
                        id = "numbers",
                        type = "text",
                        label = "请提供需要相加的数字",
                        description = "请用加号分隔两个或多个数字，例如 12 + 35 + 8。",
                        required = true,
                    },
                },
            };
        }

        return new
        {
            status = "completed",
            summary = "已分析任务目标，可以直接生成最终回答。",
        };
    }

    private static object BuildAssistantFinal(string userContent, IReadOnlyList<string> answers)
    {
        var goal = ExtractPromptSection(userContent, "【任务目标】", "【附件名称】");
        if (!IsAdditionGoal(goal))
        {
            return new
            {
                status = "completed",
                summary = "已生成确定性回答。",
                answer = "已收到任务目标。\n\n这是脚本演示 Provider 生成的确定性回答。",
            };
        }

        var numbers = ExtractIntegers(answers.Count == 0 ? string.Empty : answers[^1]);
        if (numbers.Count == 0)
        {
            numbers = ExtractIntegers(goal);
        }

        if (numbers.Count < 2)
        {
            return new
            {
                status = "needs_info",
                summary = "目前提供的数字不足两个，无法完成加法。",
                questions = new object[]
                {
                    new
                    {
                        id = "numbers_more",
                        type = "text",
                        label = "还需要至少两个数字",
                        description = "请一次提供至少两个数字，例如 12 + 35。",
                        required = true,
                    },
                },
            };
        }

        decimal sum = 0;
        foreach (var number in numbers)
        {
            sum += number;
        }

        var expression = string.Join(" + ", numbers.Select(number => number.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var sumText = sum.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return new
        {
            status = "completed",
            summary = $"已完成加法计算，结果为 {sumText}。",
            answer = $"# 加法结果\n\n{expression} = **{sumText}**\n\n已根据你提供的数字完成计算。",
        };
    }

    private static string ExtractPromptSection(string content, string startMarker, string endMarker)
    {
        var start = content.LastIndexOf(startMarker, StringComparison.Ordinal);
        if (start < 0)
        {
            return string.Empty;
        }

        start += startMarker.Length;
        if (start < content.Length && content[start] == '\n')
        {
            start++;
        }

        var end = content.IndexOf(endMarker, start, StringComparison.Ordinal);
        return (end < 0 ? content[start..] : content[start..end]).Trim();
    }

    private static bool IsAdditionGoal(string goal) =>
        goal.Contains("加法", StringComparison.Ordinal)
        || goal.Contains("相加", StringComparison.Ordinal)
        || goal.Contains("加总", StringComparison.Ordinal)
        || Regex.IsMatch(goal, @"\d+\s*\+\s*\d+", RegexOptions.CultureInvariant);

    private static IReadOnlyList<decimal> ExtractIntegers(string text)
    {
        var result = new List<decimal>();
        foreach (Match match in Regex.Matches(text, @"-?\d+", RegexOptions.CultureInvariant))
        {
            if (decimal.TryParse(
                    match.Value,
                    System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var number))
            {
                result.Add(number);
            }
        }

        return result;
    }
}
