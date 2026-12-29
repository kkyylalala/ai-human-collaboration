using System.Text.Json;
using System.Text.RegularExpressions;
using AI.HumanCollaboration.Abstractions.Common;
using AI.HumanCollaboration.Abstractions.Models;

namespace AI.HumanCollaboration.Examples.Tools;

/// <summary>
/// First-phase simulated Simulink adapter. It performs no MATLAB/Simulink calls and writes no
/// model file itself; it returns model-description content that the engine stores as an artifact.
/// The tool is HighRisk, so the engine's approval gate is exercised end-to-end.
/// </summary>
public sealed class SimulinkAdapterTool : ITool
{
    public string ToolId => "simulink.adapter";
    public string Name => "Simulink Adapter（首期模拟器）";
    public string Description => "首期模拟 Simulink 建模适配器：接收模型名、建模步骤与需求，返回模拟模型描述与检查结果。不会启动 MATLAB/Simulink，不产生真实 .slx 模型。高风险，需人工审批。";
    public ToolPermission Permission => ToolPermission.HighRisk;
    public string ParametersSchemaJson => """
        {
          "type": "object",
          "required": ["modelName", "planSteps", "requirements"],
          "properties": {
            "modelName": { "type": "string", "minLength": 1, "maxLength": 80 },
            "planSteps": { "type": "array", "minItems": 1, "items": { "type": "string", "minLength": 1 } },
            "requirements": { "type": "array", "minItems": 1, "items": { "type": "object" } },
            "simulateDelayMs": { "type": "integer", "minimum": 0, "maximum": 2000 }
          }
        }
        """;

    public async Task<ToolResult> ExecuteAsync(ToolArguments arguments, ToolExecutionContext context, CancellationToken cancellationToken)
    {
        var root = arguments.Json;
        var modelName = root.TryGetProperty("modelName", out var nameElement) ? nameElement.GetString() : null;
        if (string.IsNullOrWhiteSpace(modelName) || !Regex.IsMatch(modelName, @"^[\p{L}\p{N}_\- ]{1,80}$", RegexOptions.CultureInvariant))
        {
            throw new ToolExecutionException("模型名只能是 1-80 个字母、数字、中文、下划线、短横线或空格。");
        }

        if (!root.TryGetProperty("planSteps", out var stepsElement) || stepsElement.ValueKind != JsonValueKind.Array)
        {
            throw new ToolExecutionException("模拟适配器缺少 planSteps。");
        }

        var steps = stepsElement.EnumerateArray().Select(item => item.GetString() ?? string.Empty).Where(item => item.Length > 0).ToArray();
        if (steps.Length == 0)
        {
            throw new ToolExecutionException("建模步骤不能为空。");
        }

        var requirements = root.TryGetProperty("requirements", out var requirementsElement) ? requirementsElement.Clone() : default;
        if (root.TryGetProperty("simulateDelayMs", out var delayElement) && delayElement.TryGetInt32(out var delay) && delay > 0)
        {
            await Task.Delay(Math.Min(delay, 2000), cancellationToken).ConfigureAwait(false);
        }

        var safeFileStem = Regex.Replace(modelName, @"[^\p{L}\p{N}_\-]+", "_");
        var fileName = $"{safeFileStem}.simulated-model.json";
        var checks = new[]
        {
            "模拟检查：输入/输出接口已由建模方案声明。",
            "模拟检查：包含安全状态与故障诊断条目。",
            "模拟检查：本次仅生成模拟模型描述，未连接 MATLAB/Simulink。",
        };
        object requirementPayload = requirements.ValueKind == JsonValueKind.Undefined ? Array.Empty<object>() : requirements;
        var modelContent = JsonSerializer.Serialize(new
        {
            schema = "ai-human-collaboration.simulated-model.v1",
            simulated = true,
            modelName,
            taskId = context.TaskId,
            generatedAtUtc = DateTime.UtcNow,
            planSteps = steps,
            requirements = requirementPayload,
            checks,
            note = "This is a simulated adapter artifact for the collaboration engine demo; it is not a MATLAB/Simulink .slx model.",
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
        var data = JsonSerializer.SerializeToElement(new
        {
            modelFileName = fileName,
            modelContent,
            checks,
            simulated = true,
        });
        return ToolResult.Succeeded($"模拟 Simulink Adapter 已为 {modelName} 生成模型描述（未调用 MATLAB/Simulink）。", data);
    }
}
