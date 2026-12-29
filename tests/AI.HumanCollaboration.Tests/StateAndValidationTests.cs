using System.Text.Json;
using AI.HumanCollaboration.Abstractions.Common;
using AI.HumanCollaboration.Abstractions.Models;
using AI.HumanCollaboration.Core.Common;
using AI.HumanCollaboration.Core.InteractionManagement;
using AI.HumanCollaboration.Core.TaskManagement;
using AI.HumanCollaboration.Core.ToolManagement;
using Xunit;

namespace AI.HumanCollaboration.Tests;

public sealed class StateAndValidationTests
{
    [Theory]
    [InlineData(TaskStatus.Created, TaskStatus.Pending, true)]
    [InlineData(TaskStatus.Created, TaskStatus.Running, false)]
    [InlineData(TaskStatus.Pending, TaskStatus.Running, true)]
    [InlineData(TaskStatus.Running, TaskStatus.WaitingForUser, true)]
    [InlineData(TaskStatus.Running, TaskStatus.WaitingForApproval, true)]
    [InlineData(TaskStatus.Running, TaskStatus.Paused, true)]
    [InlineData(TaskStatus.Running, TaskStatus.Completed, true)]
    [InlineData(TaskStatus.Running, TaskStatus.Failed, true)]
    [InlineData(TaskStatus.Running, TaskStatus.Cancelled, true)]
    [InlineData(TaskStatus.WaitingForUser, TaskStatus.Running, true)]
    [InlineData(TaskStatus.WaitingForUser, TaskStatus.Paused, false)]
    [InlineData(TaskStatus.WaitingForApproval, TaskStatus.Running, true)]
    [InlineData(TaskStatus.Paused, TaskStatus.Running, true)]
    [InlineData(TaskStatus.Paused, TaskStatus.Completed, false)]
    [InlineData(TaskStatus.Completed, TaskStatus.Running, false)]
    [InlineData(TaskStatus.Failed, TaskStatus.Running, false)]
    [InlineData(TaskStatus.Cancelled, TaskStatus.Completed, false)]
    [InlineData(TaskStatus.WaitingForUser, TaskStatus.Cancelled, true)]
    public void StateMachine_OnlyAllowsExplicitTransitions(TaskStatus from, TaskStatus to, bool allowed)
    {
        Assert.Equal(allowed, TaskStateMachine.CanTransition(from, to));
        if (allowed)
        {
            TaskStateMachine.EnsureTransition(from, to);
        }
        else
        {
            Assert.Throws<TaskStateException>(() => TaskStateMachine.EnsureTransition(from, to));
        }
    }

    [Fact]
    public void StateMachine_TerminalStatesHaveNoNormalNextState()
    {
        foreach (var status in new[] { TaskStatus.Completed, TaskStatus.Failed, TaskStatus.Cancelled })
        {
            Assert.True(TaskStateMachine.IsTerminal(status));
            Assert.Empty(TaskStateMachine.GetAllowedNext(status));
        }

        Assert.False(TaskStateMachine.IsTerminal(TaskStatus.WaitingForUser));
    }

    [Fact]
    public void PromptRenderer_InjectsTaskInputAndBusinessContextIntoAllTemplates()
    {
        var definition = new TaskDefinition
        {
            DefinitionId = "prompt-test",
            TaskType = "prompt-test",
            TaskName = "提示词测试",
            Description = "测试任务定义",
            Version = "1.0.0",
            Prompt = new PromptDefinition
            {
                Role = "资深工程师",
                Objective = "分析 ${TaskName}",
                Background = "项目：${Context.project}",
                SystemTemplate = "角色：${Role}\n目标：${Objective}\n背景：${Background}\n输入文件：${Input.filePath}",
                UserTemplate = "任务：${TaskDescription}\n背景：${ProjectContext}\n内容：${InputContent}\n文件：${Input.filePath}\n缺失：${MissingVar}",
            },
        };
        var task = new TaskRecord
        {
            TaskId = Guid.NewGuid(),
            TaskType = "prompt-test",
            TaskName = "电池需求",
            TaskDefinitionId = "prompt-test",
            TaskDefinitionVersion = "1.0.0",
            InputSnapshotJson = """{"filePath":"samples/a.docx","project":"热管理"}""",
            BusinessContextJson = """{"project":"VCU","owner":"测试组"}""",
        };

        var rendered = PromptRenderer.Render(definition, task);

        Assert.Contains("角色：资深工程师", rendered.SystemPrompt);
        Assert.Contains("目标：分析 电池需求", rendered.SystemPrompt);
        Assert.Contains("项目：VCU", rendered.SystemPrompt);
        Assert.Contains("输入文件：samples/a.docx", rendered.SystemPrompt);
        Assert.Contains("任务：电池需求", rendered.UserPrompt);
        Assert.Contains("VCU", rendered.UserPrompt);
        Assert.Contains("\"project\"", rendered.UserPrompt);
        Assert.Contains("内容：{", rendered.UserPrompt);
        Assert.Contains("samples/a.docx", rendered.UserPrompt);
        Assert.Contains("${MissingVar}", rendered.UserPrompt);
        Assert.Equal("samples/a.docx", rendered.Variables["Input.filePath"]);
        Assert.Equal("VCU", rendered.Variables["Context.project"]);
    }

    [Theory]
    [InlineData("{\"a\":1}")]
    [InlineData("```json\n{\"a\":1}\n```")]
    [InlineData("结果如下：\n```json\n{\"a\":{\"b\":[1,2]}}\n```\n请查收")]
    [InlineData("prefix {\"text\":\"brace } inside string\"} suffix")]
    public void StructuredOutputParser_AcceptsPlainOrFencedJson(string content)
    {
        var result = StructuredOutputParser.Parse(content);
        Assert.Equal(JsonValueKind.Object, result.ValueKind);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"a\": }")]
    [InlineData("\"just a string\"")]
    public void StructuredOutputParser_RejectsInvalidOrNonStructuredOutput(string content)
    {
        Assert.Throws<ModelOutputFormatException>(() => StructuredOutputParser.Parse(content));
    }

    [Fact]
    public void SimpleSchemaValidator_ValidatesRequiredTypesEnumsRangesAndAdditionalProperties()
    {
        const string schema = """
            {
              "type": "object",
              "required": ["name", "items"],
              "additionalProperties": false,
              "properties": {
                "name": { "type": "string", "minLength": 2, "maxLength": 10 },
                "mode": { "type": "string", "enum": ["fast", "safe"] },
                "count": { "type": "integer", "minimum": 1, "maximum": 5 },
                "items": { "type": "array", "minItems": 1, "items": { "type": "string", "pattern": "^[A-Z]+$" } }
              }
            }
            """;
        var valid = JsonDefaults.ParseElement("""{"name":"ok","mode":"safe","count":3,"items":["ABC","XYZ"]}""");
        Assert.True(SimpleJsonSchemaValidator.Validate(valid, schema).IsValid);

        var missing = JsonDefaults.ParseElement("""{"name":"ok"}""");
        Assert.False(SimpleJsonSchemaValidator.Validate(missing, schema).IsValid);
        var extra = JsonDefaults.ParseElement("""{"name":"ok","items":["A"],"unknown":1}""");
        Assert.False(SimpleJsonSchemaValidator.Validate(extra, schema).IsValid);
        var invalidEnum = JsonDefaults.ParseElement("""{"name":"ok","mode":"other","items":["A"]}""");
        Assert.False(SimpleJsonSchemaValidator.Validate(invalidEnum, schema).IsValid);
        var invalidItem = JsonDefaults.ParseElement("""{"name":"ok","items":["lower"]}""");
        Assert.False(SimpleJsonSchemaValidator.Validate(invalidItem, schema).IsValid);
        var decimalForInteger = JsonDefaults.ParseElement("""{"name":"ok","count":1.5,"items":["A"]}""");
        Assert.False(SimpleJsonSchemaValidator.Validate(decimalForInteger, schema).IsValid);
        Assert.True(SimpleJsonSchemaValidator.Validate(JsonDefaults.ParseElement("1"), "{}").IsValid);
        Assert.False(SimpleJsonSchemaValidator.Validate(valid, "{bad schema").IsValid);
    }

    private static InteractionRequest Request(InteractionType type, IReadOnlyList<InteractionOption>? options = null, IReadOnlyList<FormFieldDefinition>? fields = null, InputConstraints? constraints = null, bool required = true) =>
        new()
        {
            InteractionId = Guid.NewGuid(),
            TaskId = Guid.NewGuid(),
            Key = "key",
            Title = "测试交互",
            Description = "说明",
            Type = type,
            Options = options ?? [],
            Fields = fields ?? [],
            Constraints = constraints,
            Required = required,
        };

    [Fact]
    public void InteractionValidator_TextSingleMultipleConfirmationRules()
    {
        var text = Request(InteractionType.TextInput, constraints: new InputConstraints { MinLength = 2, MaxLength = 5, Pattern = "^[A-Z]+$" });
        InteractionValidator.ValidateResponse(text, InteractionResponse.ForText("ABC"));
        Assert.Throws<InteractionValidationException>(() => InteractionValidator.ValidateResponse(text, InteractionResponse.ForText(" ")));
        Assert.Throws<InteractionValidationException>(() => InteractionValidator.ValidateResponse(text, InteractionResponse.ForText("A")));
        Assert.Throws<InteractionValidationException>(() => InteractionValidator.ValidateResponse(text, InteractionResponse.ForText("abc")));

        var options = new[] { new InteractionOption { Id = "a", Title = "A" }, new InteractionOption { Id = "b", Title = "B" } };
        var single = Request(InteractionType.SingleChoice, options);
        InteractionValidator.ValidateResponse(single, InteractionResponse.ForChoice("a"));
        Assert.Equal(InteractionStatus.Answered, InteractionValidator.GetFinalStatus(single.Type, InteractionResponse.ForChoice("a")));
        Assert.Throws<InteractionValidationException>(() => InteractionValidator.ValidateResponse(single, InteractionResponse.ForChoices("a", "b")));
        Assert.Throws<InteractionValidationException>(() => InteractionValidator.ValidateResponse(single, InteractionResponse.ForChoice("missing")));
        Assert.Throws<InteractionValidationException>(() => InteractionValidator.ValidateResponse(single, InteractionResponse.ForChoices()));

        var multiple = Request(InteractionType.MultipleChoice, options);
        InteractionValidator.ValidateResponse(multiple, InteractionResponse.ForChoices("a", "b"));
        Assert.Throws<InteractionValidationException>(() => InteractionValidator.ValidateResponse(multiple, InteractionResponse.ForChoices("a", "a")));
        Assert.Throws<InteractionValidationException>(() => InteractionValidator.ValidateResponse(multiple, InteractionResponse.ForChoices()));

        var confirmation = Request(InteractionType.Confirmation);
        Assert.Equal(InteractionStatus.Approved, InteractionValidator.GetFinalStatus(confirmation.Type, InteractionResponse.ForConfirmation(true)));
        Assert.Equal(InteractionStatus.Rejected, InteractionValidator.GetFinalStatus(confirmation.Type, InteractionResponse.ForConfirmation(false)));
        Assert.Throws<InteractionValidationException>(() => InteractionValidator.ValidateResponse(confirmation, new InteractionResponse()));
        var approval = Request(InteractionType.Approval);
        InteractionValidator.ValidateResponse(approval, InteractionResponse.ForConfirmation(false));
    }

    [Fact]
    public void InteractionValidator_FormSupportsAllFieldTypesAndRequiredValidation()
    {
        var options = new[] { new InteractionOption { Id = "x", Title = "X" }, new InteractionOption { Id = "y", Title = "Y" } };
        var fields = new[]
        {
            new FormFieldDefinition { Id = "text", Label = "文本", Type = FormFieldType.Text, Required = true, MinLength = 2, MaxLength = 6 },
            new FormFieldDefinition { Id = "number", Label = "数字", Type = FormFieldType.Number, Required = true, MinValue = 1, MaxValue = 10 },
            new FormFieldDefinition { Id = "select", Label = "下拉", Type = FormFieldType.Select, Required = true, Options = options },
            new FormFieldDefinition { Id = "multi", Label = "多选", Type = FormFieldType.MultipleChoice, Required = true, Options = options },
            new FormFieldDefinition { Id = "date", Label = "日期", Type = FormFieldType.Date, Required = true },
            new FormFieldDefinition { Id = "datetime", Label = "时间", Type = FormFieldType.DateTime, Required = false },
        };
        var form = Request(InteractionType.Form, fields: fields);
        InteractionValidator.ValidateDraft(new InteractionRequestDraft { Title = "表单", Type = InteractionType.Form, Fields = fields });
        var values = new Dictionary<string, JsonElement>
        {
            ["text"] = JsonSerializer.SerializeToElement("合格文本"),
            ["number"] = JsonSerializer.SerializeToElement(5.5),
            ["select"] = JsonSerializer.SerializeToElement("x"),
            ["multi"] = JsonSerializer.SerializeToElement(new[] { "x", "y" }),
            ["date"] = JsonSerializer.SerializeToElement("2026-12-28"),
            ["datetime"] = JsonSerializer.SerializeToElement("2026-12-28 10:30"),
        };
        InteractionValidator.ValidateResponse(form, InteractionResponse.ForForm(values));

        void Reject(string field, JsonElement value)
        {
            var invalid = new Dictionary<string, JsonElement>(values) { [field] = value };
            Assert.Throws<InteractionValidationException>(() => InteractionValidator.ValidateResponse(form, InteractionResponse.ForForm(invalid)));
        }

        Reject("text", JsonSerializer.SerializeToElement("x"));
        Reject("number", JsonSerializer.SerializeToElement(11));
        Reject("number", JsonSerializer.SerializeToElement("five"));
        Reject("select", JsonSerializer.SerializeToElement("z"));
        Reject("multi", JsonSerializer.SerializeToElement(Array.Empty<string>()));
        Reject("date", JsonSerializer.SerializeToElement("28/12/2026"));
        Reject("datetime", JsonSerializer.SerializeToElement("not-a-date"));
        var missing = new Dictionary<string, JsonElement>(values);
        missing.Remove("text");
        Assert.Throws<InteractionValidationException>(() => InteractionValidator.ValidateResponse(form, InteractionResponse.ForForm(missing)));

        Assert.Throws<InteractionValidationException>(() => InteractionValidator.ValidateDraft(new InteractionRequestDraft { Title = "", Type = InteractionType.TextInput }));
        Assert.Throws<InteractionValidationException>(() => InteractionValidator.ValidateDraft(new InteractionRequestDraft { Title = "单选", Type = InteractionType.SingleChoice }));
        Assert.Throws<InteractionValidationException>(() => InteractionValidator.ValidateDraft(new InteractionRequestDraft
        {
            Title = "表单",
            Type = InteractionType.Form,
            Fields = [new FormFieldDefinition { Id = "same", Label = "A" }, new FormFieldDefinition { Id = "same", Label = "B" }],
        }));
    }

    [Fact]
    public void GenericRegistries_RegisterQueryReplaceAndUnregister()
    {
        var definitions = new TaskDefinitionCatalog();
        var v1 = new TaskDefinition { DefinitionId = "demo", Version = "1.0.0", TaskType = "demo", TaskName = "v1", Enabled = true };
        var v2 = new TaskDefinition { DefinitionId = "demo", Version = "2.0.0", TaskType = "demo", TaskName = "v2", Enabled = true };
        definitions.Register(v1);
        definitions.Register(v2);
        Assert.Equal("v2", definitions.Get("demo")!.TaskName);
        Assert.Equal("v1", definitions.Get("demo", "1.0.0")!.TaskName);
        Assert.Null(definitions.Get("missing"));

        var tools = new ToolRegistry();
        var tool = new DummyTool("t1");
        tools.Register(tool);
        Assert.Same(tool, tools.Find("T1"));
        Assert.Single(tools.List());
        Assert.True(tools.Unregister("t1"));
        Assert.Null(tools.Find("t1"));

        var executors = new TaskExecutorRegistry();
        var executor = new DummyExecutor("type-x");
        executors.Register(executor);
        Assert.Same(executor, executors.Find("TYPE-X"));
        Assert.True(executors.Unregister("type-x"));
        Assert.Null(executors.Find("type-x"));
    }

    private sealed class DummyTool(string id) : ITool
    {
        public string ToolId => id;
        public string Name => id;
        public string Description => id;
        public ToolPermission Permission => ToolPermission.ReadOnly;
        public string ParametersSchemaJson => "{}";
        public Task<ToolResult> ExecuteAsync(ToolArguments arguments, ToolExecutionContext context, CancellationToken cancellationToken) =>
            Task.FromResult(ToolResult.Succeeded("ok", JsonSerializer.SerializeToElement(new { ok = true })));
    }

    private sealed class DummyExecutor(string type) : ITaskExecutor
    {
        public string TaskType => type;
        public Task<TaskResult> ExecuteAsync(ITaskExecutionContext context, CancellationToken cancellationToken) =>
            Task.FromResult(new TaskResult { Status = TaskStatus.Completed, Summary = "ok" });
    }
}
