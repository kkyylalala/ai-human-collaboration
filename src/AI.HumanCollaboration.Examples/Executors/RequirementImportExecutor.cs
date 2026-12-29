using System.Text;
using System.Text.Json;
using AI.HumanCollaboration.Abstractions.Common;
using AI.HumanCollaboration.Abstractions.Models;
using AI.HumanCollaboration.Core.Common;
using AI.HumanCollaboration.Examples.TaskDefinitions;

namespace AI.HumanCollaboration.Examples.Executors;

public sealed class RequirementImportExecutor : ITaskExecutor
{
    public const string Type = "requirement-import";
    public string TaskType => Type;

    private const string AnalysisSchema = """
        {
          "type": "object",
          "required": ["status", "summary"],
          "properties": {
            "status": { "type": "string", "enum": ["needs_info", "ready"] },
            "summary": { "type": "string" },
            "questions": { "type": "array", "items": { "type": "object" } },
            "candidates": { "type": "array", "items": { "type": "object" } }
          }
        }
        """;

    public async Task<TaskResult> ExecuteAsync(ITaskExecutionContext context, CancellationToken cancellationToken)
    {
        await context.ReportProgressAsync("读取需求文档", 5, cancellationToken).ConfigureAwait(false);

        var documentDataJson = context.GetCheckpoint<string>("document-data");
        JsonElement documentData;
        if (string.IsNullOrWhiteSpace(documentDataJson))
        {
            var input = context.Input;
            var filePath = input.TryGetProperty("filePath", out var pathElement) ? pathElement.GetString() : null;
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new TaskExecutionException("任务输入缺少 filePath。");
            }

            var arguments = JsonSerializer.SerializeToElement(new { filePath }, JsonDefaults.Options);
            var toolResult = await context.InvokeToolAsync(ExampleToolIds.DocumentRead, arguments, "document-read", cancellationToken).ConfigureAwait(false);
            if (!toolResult.Success || toolResult.Data is null)
            {
                throw new TaskExecutionException($"读取需求文档失败：{toolResult.Error ?? toolResult.Summary ?? "未知错误"}");
            }

            documentData = toolResult.Data.Value;
            documentDataJson = documentData.GetRawText();
            await context.SaveCheckpointAsync("document-data", documentDataJson, cancellationToken).ConfigureAwait(false);
            await context.SaveCheckpointAsync("document-content", ExecutorHelpers.JsonString(documentData, "content"), cancellationToken).ConfigureAwait(false);
            await context.SaveCheckpointAsync("document-file", ExecutorHelpers.JsonString(documentData, "fileName"), cancellationToken).ConfigureAwait(false);
        }
        else
        {
            documentData = JsonDefaults.ParseElement(documentDataJson!);
        }

        var documentContent = context.GetCheckpoint<string>("document-content") ?? ExecutorHelpers.JsonString(documentData, "content");
        var documentFile = context.GetCheckpoint<string>("document-file") ?? ExecutorHelpers.JsonString(documentData, "fileName", "document");
        if (string.IsNullOrWhiteSpace(documentContent))
        {
            throw new TaskExecutionException("已读取的文档内容为空。");
        }

        await context.ReportProgressAsync("分析候选需求", 25, cancellationToken).ConfigureAwait(false);
        var analysisRaw = context.GetCheckpoint<string>("analysis");
        if (string.IsNullOrWhiteSpace(analysisRaw))
        {
            var instructions = context.Input.TryGetProperty("instructions", out var instructionElement) ? instructionElement.GetString() : null;
            var prompt = $$"""
                StageKey=requirement.analysis
                请依据文档内容、项目背景{{(string.IsNullOrWhiteSpace(instructions) ? "" : "及业务方特别说明")}}完成第一轮需求分析。
                业务方特别说明：{{instructions ?? "（无）"}}
                文档正文：
                {{documentContent}}
                {{(string.IsNullOrWhiteSpace(instructions) ? "" : "")}}
                如果确实存在影响需求正确性的缺失信息，请通过 questions 向用户提问（优先 TextInput/SingleChoice/MultipleChoice/Form）；无需提问则 status=ready 并直接给出 candidates。
                返回 JSON 信封：{"status":"needs_info|ready","summary":"...","questions":[...],"candidates":[...]}。
                中间结果示意 Schema：
                {{AnalysisSchema}}
                """;
            var turn = await context.CallModelAsync(prompt, AnalysisSchema, cancellationToken).ConfigureAwait(false);
            analysisRaw = ExecutorHelpers.GetStructuredJson(turn);
            await context.SaveCheckpointAsync("analysis", analysisRaw, cancellationToken).ConfigureAwait(false);
        }

        var analysis = ExecutorHelpers.ParseEnvelope(analysisRaw);
        if (analysis.Questions.Count > 0 && context.Definition.InteractionPolicy.AllowModelQuestions)
        {
            await ExecutorHelpers.AskQuestionsAsync(context, analysis.Questions, "requirement", cancellationToken).ConfigureAwait(false);
        }

        await context.ReportProgressAsync("生成候选需求", 70, cancellationToken).ConfigureAwait(false);
        var finalRaw = context.GetCheckpoint<string>("final");
        JsonElement finalElement;
        if (string.IsNullOrWhiteSpace(finalRaw))
        {
            var finalPrompt = $$"""
                StageKey=requirement.finalize
                请基于输入文档、项目背景和全部用户回答生成最终候选需求。不要再提问，不要声称已保存到业务数据库。
                最终只返回 JSON 对象：{"summary":"...","candidates":[{"id":"...","title":"...","description":"...","source":"{{documentFile}}","priority":"High|Medium|Low","confidence":0.0}]}。
                必须满足任务定义的 OutputSchema：
                {{context.Definition.OutputSchema.Schema}}
                """;
            var turn = await context.CallModelAsync(finalPrompt, context.Definition.OutputSchema.Schema, cancellationToken).ConfigureAwait(false);
            finalRaw = ExecutorHelpers.GetStructuredJson(turn);
            finalElement = JsonDefaults.ParseElement(finalRaw);
            var validation = SimpleJsonSchemaValidator.Validate(finalElement, context.Definition.OutputSchema.Schema);
            if (!validation.IsValid)
            {
                throw new TaskExecutionException($"最终候选需求未通过 OutputSchema 校验：{string.Join("；", validation.Errors)}");
            }

            await context.SaveCheckpointAsync("final", finalRaw, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            finalElement = JsonDefaults.ParseElement(finalRaw!);
        }

        var finalEnvelope = ExecutorHelpers.ParseEnvelope(finalElement.GetRawText());
        if (!context.GetCheckpoint<bool>("artifacts-saved"))
        {
            await context.SaveArtifactAsync(new ArtifactDraft
            {
                Type = ArtifactType.StructuredData,
                Name = "candidate-requirements.json",
                Description = "AI 生成的候选需求（仅引擎成果，需业务模块校验后决定是否正式保存）",
                Content = finalElement.GetRawText(),
                Metadata = new Dictionary<string, string> { ["schema"] = context.Definition.OutputSchema.SchemaVersion, ["taskType"] = TaskType },
            }, cancellationToken).ConfigureAwait(false);

            var report = new StringBuilder();
            report.AppendLine("# 候选需求报告（AI 引擎成果）");
            report.AppendLine();
            report.AppendLine(finalEnvelope.Summary);
            report.AppendLine();
            report.AppendLine("> 本报告由示例任务执行器生成，候选需求不是正式业务数据，尚未写入任何业务数据库。");
            report.AppendLine();
            if (finalElement.TryGetProperty("candidates", out var candidates) && candidates.ValueKind == JsonValueKind.Array)
            {
                foreach (var candidate in candidates.EnumerateArray())
                {
                    report.AppendLine($"## {ExecutorHelpers.JsonString(candidate, "id")} · {ExecutorHelpers.JsonString(candidate, "title")}");
                    report.AppendLine();
                    report.AppendLine(ExecutorHelpers.JsonString(candidate, "description"));
                    report.AppendLine();
                    report.AppendLine($"- 来源：{ExecutorHelpers.JsonString(candidate, "source")}");
                    report.AppendLine($"- 优先级：{ExecutorHelpers.JsonString(candidate, "priority", "Medium")}");
                    if (candidate.TryGetProperty("confidence", out var confidence) && confidence.TryGetDouble(out var number))
                    {
                        report.AppendLine($"- 置信度：{number:0.00}");
                    }
                    report.AppendLine();
                }
            }
            await context.SaveArtifactAsync(new ArtifactDraft
            {
                Type = ArtifactType.Report,
                Name = "候选需求报告.md",
                Description = "候选需求可读报告（Markdown）",
                Content = report.ToString(),
            }, cancellationToken).ConfigureAwait(false);
            await context.SaveCheckpointAsync("artifacts-saved", true, cancellationToken).ConfigureAwait(false);
        }

        await context.ReportProgressAsync("候选需求已完成", 100, cancellationToken).ConfigureAwait(false);
        return new TaskResult
        {
            Status = TaskStatus.Completed,
            Summary = finalEnvelope.Summary,
            StructuredResultJson = finalElement.GetRawText(),
            Warnings = ["候选需求仅为 AI 引擎成果；业务模块必须校验后才能正式保存。", "首期示例执行器未写入需求管理数据库。"],
        };
    }
}
