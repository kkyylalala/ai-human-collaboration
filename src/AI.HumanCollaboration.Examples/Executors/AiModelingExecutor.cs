using System.Text;
using System.Text.Json;
using AI.HumanCollaboration.Abstractions.Common;
using AI.HumanCollaboration.Abstractions.Models;
using AI.HumanCollaboration.Core.Common;
using AI.HumanCollaboration.Examples.Models;
using AI.HumanCollaboration.Examples.TaskDefinitions;

namespace AI.HumanCollaboration.Examples.Executors;

public sealed class AiModelingExecutor : ITaskExecutor
{
    public const string Type = "ai-modeling";
    public string TaskType => Type;

    private const string PlanSchema = """
        {
          "type": "object",
          "required": ["status", "summary"],
          "properties": {
            "status": { "type": "string", "enum": ["needs_info", "ready"] },
            "summary": { "type": "string" },
            "planSteps": { "type": "array", "items": { "type": "string" } },
            "questions": { "type": "array", "items": { "type": "object" } }
          }
        }
        """;

    private const string FinalPlanSchema = """
        {
          "type": "object",
          "required": ["summary", "planSteps", "modelName"],
          "properties": {
            "summary": { "type": "string", "minLength": 1 },
            "planSteps": { "type": "array", "minItems": 1, "items": { "type": "string", "minLength": 1 } },
            "modelName": { "type": "string", "minLength": 1 }
          }
        }
        """;

    public async Task<TaskResult> ExecuteAsync(ITaskExecutionContext context, CancellationToken cancellationToken)
    {
        await context.ReportProgressAsync("分析建模需求", 10, cancellationToken).ConfigureAwait(false);
        if (!context.Input.TryGetProperty("requirements", out var requirements) || requirements.ValueKind != JsonValueKind.Array || requirements.GetArrayLength() == 0)
        {
            throw new TaskExecutionException("建模任务输入缺少非空 requirements 数组。");
        }

        var planRaw = context.GetCheckpoint<string>("plan");
        if (string.IsNullOrWhiteSpace(planRaw))
        {
            const string planPrompt = """
                StageKey=modeling.plan
                请分析已确认的工程化需求与建模规范，形成初步建模方案。
                如果存在影响模型结构的接口或参数选择，请通过 questions 向用户提问；否则 status=ready 并给出 planSteps。
                返回 JSON 信封：{"status":"needs_info|ready","summary":"...","planSteps":[...],"questions":[...]}。
                """;
            var turn = await context.CallModelAsync(planPrompt, PlanSchema, cancellationToken).ConfigureAwait(false);
            planRaw = ExecutorHelpers.GetStructuredJson(turn);
            await context.SaveCheckpointAsync("plan", planRaw, cancellationToken).ConfigureAwait(false);
        }

        var plan = ExecutorHelpers.ParseEnvelope(planRaw);
        if (plan.Questions.Count > 0 && context.Definition.InteractionPolicy.AllowModelQuestions)
        {
            await ExecutorHelpers.AskQuestionsAsync(context, plan.Questions, "modeling", cancellationToken).ConfigureAwait(false);
        }

        await context.ReportProgressAsync("整理建模方案", 35, cancellationToken).ConfigureAwait(false);
        var finalPlanRaw = context.GetCheckpoint<string>("final-plan");
        ModelEnvelope finalPlan;
        if (string.IsNullOrWhiteSpace(finalPlanRaw))
        {
            var expectedName = context.Input.TryGetProperty("expectedModelName", out var nameElement) ? nameElement.GetString() : null;
            var refinePrompt = $$"""
                StageKey=modeling.refine
                请根据建模规格、需求、初步方案以及全部用户回答，形成最终可审查的建模方案。不要再提问。
                只返回 JSON：{"summary":"...","planSteps":["..."],"modelName":"{{(string.IsNullOrWhiteSpace(expectedName) ? "BatteryThermalController" : expectedName)}}" }。
                必须满足 Schema：
                {{FinalPlanSchema}}
                """;
            var turn = await context.CallModelAsync(refinePrompt, FinalPlanSchema, cancellationToken).ConfigureAwait(false);
            finalPlanRaw = ExecutorHelpers.GetStructuredJson(turn);
            finalPlan = ExecutorHelpers.ParseEnvelope(finalPlanRaw);
            if (finalPlan.PlanSteps.Count == 0 || string.IsNullOrWhiteSpace(finalPlan.ModelName))
            {
                throw new TaskExecutionException("建模方案缺少 planSteps 或 modelName。");
            }

            await context.SaveCheckpointAsync("final-plan", finalPlanRaw, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            finalPlan = ExecutorHelpers.ParseEnvelope(finalPlanRaw!);
        }

        await context.ReportProgressAsync("等待用户确认建模方案", 45, cancellationToken).ConfigureAwait(false);
        var planStepsText = string.Join("\n", finalPlan.PlanSteps.Select((step, index) => $"{index + 1}. {step}"));
        var confirmation = await context.AskAsync(new InteractionRequestDraft
        {
            Key = "modeling:confirm-plan",
            Title = "确认建模方案",
            Description = $"建模方案：{finalPlan.Summary}\n\n建模步骤：\n{planStepsText}\n\n确认后将进入高风险建模适配器调用审批；拒绝将终止任务，不执行建模工具。",
            Type = InteractionType.Confirmation,
            Required = true,
            TimeoutMinutes = context.Definition.InteractionPolicy.InteractionTimeoutMinutes,
        }, cancellationToken).ConfigureAwait(false);
        if (confirmation.Response.Confirmed != true)
        {
            return new TaskResult
            {
                Status = TaskStatus.Cancelled,
                Summary = "用户拒绝建模方案；任务终止，未调用 Simulink 适配器，未生成模型成果。",
                Warnings = ["用户拒绝方案属于明确终止，不是引擎异常。"],
            };
        }

        await context.ReportProgressAsync("调用模拟 Simulink 适配器", 65, cancellationToken).ConfigureAwait(false);
        var toolArgs = JsonSerializer.SerializeToElement(new
        {
            modelName = finalPlan.ModelName!,
            planSteps = finalPlan.PlanSteps,
            requirements = requirements.Clone(),
            simulateDelayMs = 0,
        }, JsonDefaults.Options);
        var toolResult = await context.InvokeToolAsync(ExampleToolIds.SimulinkAdapter, toolArgs, "simulink-adapter", cancellationToken).ConfigureAwait(false);
        if (toolResult.Status is ToolCallStatus.Denied or ToolCallStatus.Cancelled)
        {
            return new TaskResult
            {
                Status = TaskStatus.Cancelled,
                Summary = $"高风险建模工具未获批准，未执行建模操作。{toolResult.Error}",
                Warnings = ["工具因审批未通过而未执行。"],
            };
        }

        if (!toolResult.Success || toolResult.Data is null)
        {
            throw new TaskExecutionException($"建模适配器执行失败：{toolResult.Error ?? toolResult.Summary ?? "未知错误"}");
        }

        var data = toolResult.Data.Value;
        var modelFileName = ExecutorHelpers.JsonString(data, "modelFileName", $"{finalPlan.ModelName}.simulated-model.json");
        var modelContent = ExecutorHelpers.JsonString(data, "modelContent");
        var checks = data.TryGetProperty("checks", out var checksElement) && checksElement.ValueKind == JsonValueKind.Array
            ? checksElement.EnumerateArray().Select(item => item.GetString() ?? string.Empty).Where(item => item.Length > 0).ToArray()
            : [];
        if (string.IsNullOrWhiteSpace(modelContent))
        {
            throw new TaskExecutionException("建模适配器未返回模型内容。");
        }

        var resultJson = JsonSerializer.SerializeToElement(new
        {
            summary = finalPlan.Summary,
            modelReference = modelFileName,
            checks,
        }, JsonDefaults.Options);
        var validation = SimpleJsonSchemaValidator.Validate(resultJson, context.Definition.OutputSchema.Schema);
        if (!validation.IsValid)
        {
            throw new TaskExecutionException($"建模任务结果未通过 OutputSchema 校验：{string.Join("；", validation.Errors)}");
        }

        await context.ReportProgressAsync("保存模型成果", 90, cancellationToken).ConfigureAwait(false);
        if (!context.GetCheckpoint<bool>("artifacts-saved"))
        {
            await context.SaveArtifactAsync(new ArtifactDraft
            {
                Type = ArtifactType.File,
                Name = modelFileName,
                FileName = modelFileName,
                Description = "模拟 Simulink 适配器返回的模型描述文件；不是真实 MATLAB/Simulink .slx 模型",
                Content = modelContent,
                Metadata = new Dictionary<string, string> { ["simulated"] = "true", ["modelName"] = finalPlan.ModelName ?? "" },
            }, cancellationToken).ConfigureAwait(false);

            var report = new StringBuilder();
            report.AppendLine("# 建模检查报告（模拟适配器）");
            report.AppendLine();
            report.AppendLine(finalPlan.Summary);
            report.AppendLine();
            report.AppendLine($"模型名称：{finalPlan.ModelName}");
            report.AppendLine($"模型参考：{modelFileName}");
            report.AppendLine();
            report.AppendLine("## 建模步骤");
            report.AppendLine(planStepsText);
            report.AppendLine();
            report.AppendLine("## 检查结果");
            foreach (var check in checks)
            {
                report.AppendLine($"- {check}");
            }
            report.AppendLine();
            report.AppendLine("> 首期验证使用模拟 Adapter，未调用 MATLAB/Simulink，不代表已生成真实可运行模型。");
            await context.SaveArtifactAsync(new ArtifactDraft
            {
                Type = ArtifactType.Report,
                Name = "建模检查报告.md",
                Description = "模拟适配器检查报告（Markdown）",
                Content = report.ToString(),
            }, cancellationToken).ConfigureAwait(false);
            await context.SaveArtifactAsync(new ArtifactDraft
            {
                Type = ArtifactType.StructuredData,
                Name = "model-result.json",
                Description = "建模任务结构化结果摘要",
                Content = resultJson.GetRawText(),
            }, cancellationToken).ConfigureAwait(false);
            await context.SaveCheckpointAsync("artifacts-saved", true, cancellationToken).ConfigureAwait(false);
        }

        await context.ReportProgressAsync("建模任务已完成", 100, cancellationToken).ConfigureAwait(false);
        return new TaskResult
        {
            Status = TaskStatus.Completed,
            Summary = $"{finalPlan.Summary}（已生成模拟模型描述 {modelFileName}；真实 Simulink 集成由后续专业 Adapter 实现）",
            StructuredResultJson = resultJson.GetRawText(),
            Warnings = ["首期使用模拟 Simulink Adapter：未调用 MATLAB/Simulink，未产生真实 .slx 模型。", "业务模块需负责模型版本管理与需求追溯关系保存。"],
        };
    }
}
