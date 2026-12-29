using System.Text.Json;
using AI.HumanCollaboration.Abstractions.Common;
using AI.HumanCollaboration.Abstractions.Models;
using Xunit;

namespace AI.HumanCollaboration.Tests;

public sealed class ModelInteractionProtocolTests
{
    [Fact]
    public void NeedsInfoWithQuestions_MapsToTextInputDraft()
    {
        var intent = ModelInteractionProtocol.Parse("""
            {
              "status": "needs_info",
              "summary": "当前缺少待相加的数字。",
              "questions": [
                {
                  "id": "numbers",
                  "type": "text",
                  "label": "请提供需要相加的数字",
                  "description": "可以输入两个或多个数字，例如：12 + 35 + 8。",
                  "required": true
                }
              ]
            }
            """);

        Assert.Equal(ModelInteractionStatus.NeedsInfo, intent.Status);
        Assert.True(intent.RequiresInteraction);
        Assert.Equal("needs_info", intent.RawStatus);
        Assert.Equal(1, intent.QuestionCount);
        Assert.Empty(intent.Warnings);
        var draft = Assert.Single(intent.Interactions);
        Assert.Equal(InteractionType.TextInput, draft.Type);
        Assert.Equal("请提供需要相加的数字", draft.Title);
        Assert.Contains("12 + 35 + 8", draft.Description, StringComparison.Ordinal);
        Assert.Contains("当前缺少待相加的数字", draft.Description, StringComparison.Ordinal);
        Assert.True(draft.Required);
        Assert.Null(draft.Constraints);
        Assert.Empty(draft.Options);
    }

    [Fact]
    public void NeedsInfoWithSummaryOnly_CreatesExplicitFallbackTextInput()
    {
        var intent = ModelInteractionProtocol.Parse("""
            {"status":"needs_info","summary":"用户希望完成一次加法运算，但未提供参与加法的具体数值，也无附件内容。需先获取待相加的数字，随后即可直接计算并给出结果。"}
            """);

        Assert.Equal(ModelInteractionStatus.NeedsInfo, intent.Status);
        var draft = Assert.Single(intent.Interactions);
        Assert.Equal(InteractionType.TextInput, draft.Type);
        Assert.Contains("待相加的数字", draft.Description, StringComparison.Ordinal);
        Assert.Contains("未提供", draft.Description, StringComparison.Ordinal);
        Assert.True(draft.Required);
        var warning = Assert.Single(intent.Warnings);
        Assert.Contains("未提供 questions", warning, StringComparison.Ordinal);
        Assert.Equal(1, intent.QuestionCount);
    }

    [Fact]
    public void LegacyQuestionShorthand_MapsToTextInputWithSummaryContext()
    {
        var intent = ModelInteractionProtocol.Parse("""
            {"status":"needs_info","question":"请补充关键目标？","summary":"需要澄清"}
            """);

        var draft = Assert.Single(intent.Interactions);
        Assert.Equal(InteractionType.TextInput, draft.Type);
        Assert.Equal("请补充关键目标？", draft.Title);
        Assert.Contains("需要澄清", draft.Description, StringComparison.Ordinal);
        Assert.Empty(intent.Warnings);
    }

    [Fact]
    public void NeedsChoiceAndConfirmation_UseExistingInteractionTypes()
    {
        var choice = ModelInteractionProtocol.Parse("""
            {
              "status":"needs_choice",
              "summary":"请选择所需方案。",
              "questions":[
                {
                  "id":"mode",
                  "type":"single_choice",
                  "label":"选择方案",
                  "required":true,
                  "options":[{"id":"a","title":"方案 A","description":"先做 A"},{"id":"b","title":"方案 B"}]
                }
              ]
            }
            """);
        var choiceDraft = Assert.Single(choice.Interactions);
        Assert.Equal(InteractionType.SingleChoice, choiceDraft.Type);
        Assert.Equal(new[] { "a", "b" }, choiceDraft.Options.Select(option => option.Id));
        Assert.Equal("方案 A", choiceDraft.Options[0].Title);

        var confirmation = ModelInteractionProtocol.Parse("""
            {"status":"needs_confirmation","summary":"是否继续执行当前方案？"}
            """);
        var confirmationDraft = Assert.Single(confirmation.Interactions);
        Assert.Equal(InteractionType.Confirmation, confirmationDraft.Type);
        Assert.Equal("请确认", confirmationDraft.Title);
        Assert.Contains("是否继续", confirmationDraft.Description, StringComparison.Ordinal);
        Assert.Equal(InteractionType.Confirmation, confirmationDraft.Type);

        var topLevelChoice = ModelInteractionProtocol.Parse("""
            {
              "status":"needs_choice",
              "summary":"请选择输出格式。",
              "interactionType":"single_choice",
              "question":"输出格式",
              "options":["Markdown","纯文本"],
              "required":false
            }
            """);
        var topDraft = Assert.Single(topLevelChoice.Interactions);
        Assert.Equal(InteractionType.SingleChoice, topDraft.Type);
        Assert.False(topDraft.Required);
        Assert.Equal(2, topDraft.Options.Count);
        Assert.Equal("Markdown", topDraft.Options[0].Title);
    }

    [Fact]
    public void MultipleQuestions_MapToOneFormWithHeterogeneousFields()
    {
        var intent = ModelInteractionProtocol.Parse("""
            {
              "status": "needs_info",
              "summary": "请一次提供加法的数字、输出偏好与确认。",
              "title": "请补充加法信息",
              "questions": [
                {
                  "id": "numbers",
                  "type": "text",
                  "label": "待相加的数字",
                  "description": "例如 12 + 35 + 8",
                  "required": true,
                  "validation": {"minLength": 3, "maxLength": 100, "pattern": "[0-9+\\s]+"}
                },
                {
                  "id": "precision",
                  "type": "single_choice",
                  "label": "结果展示",
                  "required": true,
                  "options": [{"id": "exact", "title": "精确整数"}, {"id": "rounded", "title": "四舍五入"}]
                },
                {
                  "id": "extras",
                  "type": "multiple_choice",
                  "label": "附加说明",
                  "required": false,
                  "options": ["计算步骤", "验算"]
                },
                {
                  "id": "confirm",
                  "type": "confirmation",
                  "label": "确认按以上设置计算？",
                  "required": true
                },
                {
                  "id": "batch",
                  "type": "number",
                  "label": "批次数",
                  "required": false,
                  "validation": {"min": 1, "max": 10}
                }
              ],
              "context": {"source": "goal"}
            }
            """);

        Assert.Equal(5, intent.QuestionCount);
        var draft = Assert.Single(intent.Interactions);
        Assert.Equal(InteractionType.Form, draft.Type);
        Assert.Equal("请补充加法信息", draft.Title);
        Assert.Contains("请一次提供加法", draft.Description, StringComparison.Ordinal);
        Assert.Contains("source", draft.Description, StringComparison.Ordinal);
        Assert.True(draft.Required);
        Assert.Equal(5, draft.Fields.Count);

        var numbers = draft.Fields.Single(field => field.Id == "numbers");
        Assert.Equal(FormFieldType.Text, numbers.Type);
        Assert.True(numbers.Required);
        Assert.Equal(3, numbers.MinLength);
        Assert.Equal(100, numbers.MaxLength);
        Assert.Equal("[0-9+\\s]+", numbers.Pattern);

        var precision = draft.Fields.Single(field => field.Id == "precision");
        Assert.Equal(FormFieldType.SingleChoice, precision.Type);
        Assert.Equal(new[] { "exact", "rounded" }, precision.Options.Select(option => option.Id));
        Assert.True(precision.Required);

        var extras = draft.Fields.Single(field => field.Id == "extras");
        Assert.Equal(FormFieldType.MultipleChoice, extras.Type);
        Assert.False(extras.Required);
        Assert.Equal(2, extras.Options.Count);

        var confirm = draft.Fields.Single(field => field.Id == "confirm");
        Assert.Equal(FormFieldType.SingleChoice, confirm.Type);
        Assert.Equal(new[] { "yes", "no" }, confirm.Options.Select(option => option.Id));
        Assert.Equal(new[] { "是", "否" }, confirm.Options.Select(option => option.Title));

        var batch = draft.Fields.Single(field => field.Id == "batch");
        Assert.Equal(FormFieldType.Number, batch.Type);
        Assert.Equal(1, batch.MinValue);
        Assert.Equal(10, batch.MaxValue);
        Assert.False(batch.Required);
    }

    [Fact]
    public void FormQuestion_ReusesExistingFormFieldDefinition()
    {
        var intent = ModelInteractionProtocol.Parse("""
            {
              "status":"needs_info",
              "summary":"需要更多边界信息。",
              "questions":[
                {
                  "id":"details",
                  "type":"form",
                  "label":"填写边界条件",
                  "description":"以下字段均为模型生成的交互内容。",
                  "fields":[
                    {"id":"limit","type":"number","label":"过温阈值","minValue":20,"maxValue":120,"required":true},
                    {"id":"level","type":"select","label":"安全等级","options":[{"id":"QM","title":"QM"},{"id":"ASIL_B","title":"ASIL B"}],"required":true},
                    {"id":"date","type":"date","label":"验证日期","required":false},
                    {"id":"confirm","type":"confirmation","label":"是否保留余量","required":true}
                  ]
                }
              ]
            }
            """);

        Assert.Equal(4, intent.QuestionCount);
        var draft = Assert.Single(intent.Interactions);
        Assert.Equal(InteractionType.Form, draft.Type);
        Assert.Equal("填写边界条件", draft.Title);
        Assert.Equal(4, draft.Fields.Count);
        var limit = draft.Fields.Single(field => field.Id == "limit");
        Assert.Equal(FormFieldType.Number, limit.Type);
        Assert.Equal(20, limit.MinValue);
        Assert.Equal(120, limit.MaxValue);
        var level = draft.Fields.Single(field => field.Id == "level");
        Assert.Equal(FormFieldType.SingleChoice, level.Type);
        Assert.Equal(2, level.Options.Count);
        Assert.Equal(FormFieldType.Date, draft.Fields.Single(field => field.Id == "date").Type);
        Assert.False(draft.Fields.Single(field => field.Id == "date").Required);
        var confirm = draft.Fields.Single(field => field.Id == "confirm");
        Assert.Equal(FormFieldType.SingleChoice, confirm.Type);
        Assert.Equal(new[] { "yes", "no" }, confirm.Options.Select(option => option.Id));
    }

    [Fact]
    public void CompletedReadyAndFailed_DoNotCreateInteractions()
    {
        var completed = ModelInteractionProtocol.Parse("""
            {"status":"completed","summary":"已完成计算。","answer":"12 + 35 + 8 = 55"}
            """);
        Assert.Equal(ModelInteractionStatus.Completed, completed.Status);
        Assert.False(completed.RequiresInteraction);
        Assert.Equal("12 + 35 + 8 = 55", completed.Answer);
        Assert.Empty(completed.Interactions);

        var ready = ModelInteractionProtocol.Parse("""
            {"status":"ready","summary":"可以进入最终回答。","questions":[]}
            """);
        Assert.Equal(ModelInteractionStatus.Completed, ready.Status);
        Assert.Equal("ready", ready.RawStatus);
        Assert.Empty(ready.Interactions);

        var failed = ModelInteractionProtocol.Parse("""
            {"status":"failed","summary":"缺少必要的业务数据，无法继续。","content":"ignored"}
            """);
        Assert.Equal(ModelInteractionStatus.Failed, failed.Status);
        Assert.Equal("缺少必要的业务数据，无法继续。", failed.Summary);
        Assert.False(failed.RequiresInteraction);
        Assert.Empty(failed.Interactions);
    }

    [Fact]
    public void ResponseSchema_IsValidJsonAndContainsSupportedStatuses()
    {
        var schema = StructuredOutputParser.Parse(ModelInteractionProtocol.ResponseSchema);
        Assert.Equal(JsonValueKind.Object, schema.ValueKind);
        var status = schema.GetProperty("properties").GetProperty("status");
        var statuses = status.GetProperty("enum").EnumerateArray().Select(item => item.GetString()).ToArray();
        Assert.Contains("completed", statuses);
        Assert.Contains("needs_info", statuses);
        Assert.Contains("needs_confirmation", statuses);
        Assert.Contains("needs_choice", statuses);
        Assert.Contains("failed", statuses);
        Assert.True(schema.GetProperty("properties").TryGetProperty("questions", out _));
        Assert.True(schema.GetProperty("properties").TryGetProperty("answer", out _));
    }

    [Theory]
    [InlineData("纯文本问题，不是 JSON。", "JSON")]
    [InlineData("""{"status":"unknown","summary":"x"}""", "不受支持")]
    [InlineData("""{"status":"needs_info","summary":"x","questions":{}}""", "必须是数组")]
    [InlineData("""{"status":"needs_info","summary":"x","questions":[{"type":"text","label":"缺少 id"}]}""", "id")]
    [InlineData("""{"status":"needs_info","summary":"x","questions":[{"id":"q","type":"magic","label":"未知类型"}]}""", "不受支持")]
    [InlineData("""{"status":"needs_choice","summary":"x","questions":[{"id":"q","type":"single_choice","label":"选择"}]}""", "options")]
    [InlineData("""{"status":"needs_choice","summary":"x"}""", "needs_choice")]
    [InlineData("""{"status":"needs_info","questions":[{"id":"q","type":"text","label":"缺少 summary"}]}""", "summary")]
    [InlineData("""{"status":"needs_info","summary":"x","questions":[{"id":"q","type":"single_choice","label":"选择","options":[{"id":"a","title":"A"},{"id":"a","title":"B"}]}]}""", "重复选项")]
    [InlineData("""{"status":"needs_info","summary":"x","questions":[{"id":"q","type":"text","label":"文本","required":"yes"}]}""", "布尔")]
    [InlineData("""{"status":"needs_info","summary":"x","questions":[{"id":"q","type":"text","label":"文本","validation":{"pattern":"["}}]}""", "正则")]
    [InlineData("""{"status":"needs_info","summary":"x","questions":[{"id":"q","type":"text","label":"文本","validation":{"minLength":5,"maxLength":2}}]}""", "minLength")]
    [InlineData("""{"status":"needs_info","summary":"x","questions":[{"id":"q","type":"number","label":"数字","validation":{"min":5,"max":2}}]}""", "min")]
    [InlineData("""{"status":"needs_info","summary":"x","questions":[{"id":"q","type":"approval","label":"审批"}]}""", "approval")]
    [InlineData("""{"status":"needs_info","summary":"x","questions":[{"id":"q","type":"form","label":"表单"}]}""", "fields")]
    [InlineData("""{"status":"completed","summary":"x","questions":[{"id":"q","type":"text","label":"不应存在"}]}""", "不应同时包含")]
    [InlineData("""{"status":"needs_info","summary":"x","questions":[{"id":"q","type":"text","label":"文本","options":["a"]}]}""", "options")]
    [InlineData("""{"status":"needs_info","summary":"x","questions":[{"id":"q","type":"number","label":"数字","validation":{"min":1,"minLength":1}}]}""", "validation")]
    [InlineData("""{"status":"needs_info","summary":"x","questions":[{"id":"q","type":"text","label":"一"},{"id":"q","type":"text","label":"二"}]}""", "重复的问题 id")]
    [InlineData("""{"status":"needs_info","summary":"x","questions":[{"id":"q","type":"text","label":"一","fields":[{"id":"f","type":"text","label":"字段"}]}]}""", "仅适用于 type=form")]
    public void InvalidEnvelope_ThrowsModelOutputFormatException(string json, string expectedMessageFragment)
    {
        var exception = Assert.Throws<ModelOutputFormatException>(() => ModelInteractionProtocol.Parse(json));
        Assert.Contains(expectedMessageFragment, exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("ModelOutputFormatError", exception.Code);
    }
}
