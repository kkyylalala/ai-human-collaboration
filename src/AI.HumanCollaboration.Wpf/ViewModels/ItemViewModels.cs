using System.Collections.ObjectModel;
using System.Text.Json;
using System.Windows.Input;
using AI.HumanCollaboration.Abstractions.Common;
using AI.HumanCollaboration.Abstractions.Models;

namespace AI.HumanCollaboration.Wpf.ViewModels;

public sealed class TaskItemViewModel
{
    public TaskItemViewModel(TaskRecord task)
    {
        Id = task.TaskId;
        Name = task.TaskName;
        TaskType = task.TaskType;
        Status = task.Status;
        CreatedTime = task.CreatedTime;
        UpdatedTime = task.UpdatedTime;
    }

    public Guid Id { get; }
    public string Name { get; }
    public string TaskType { get; }
    public TaskStatus Status { get; }
    public DateTime CreatedTime { get; }
    public DateTime UpdatedTime { get; }
    public string StatusLabel => StatusDisplay.Label(Status);
    public string CreatedText => CreatedTime.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public string UpdatedText => UpdatedTime.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public bool IsWaiting => Status is TaskStatus.WaitingForUser or TaskStatus.WaitingForApproval;
    public bool IsFailed => Status == TaskStatus.Failed;
    public bool IsCompleted => Status == TaskStatus.Completed;
    public bool IsRunning => Status == TaskStatus.Running;
}

public sealed class DefinitionOptionViewModel
{
    public DefinitionOptionViewModel(TaskDefinition definition)
    {
        Definition = definition;
    }

    public TaskDefinition Definition { get; }
    public string DisplayName => $"{Definition.TaskName} · v{Definition.Version}";
    public override string ToString() => DisplayName;
}

public sealed class StatusFilterOption
{
    public string Label { get; init; } = "全部状态";
    public TaskStatus? Value { get; init; }
    public override string ToString() => Label;
}

public sealed class MessageItemViewModel
{
    public MessageItemViewModel(TaskMessage message, InteractionStatus? interactionStatus = null)
    {
        Role = message.Role;
        Type = message.Type;
        InteractionStatus = interactionStatus;
        Content = FormatContent(message, out var prettyPrintedJson);
        if (message.Type == MessageType.Status && IsLegacyTruncatedCompletionSummary(Content))
        {
            // Older builds persisted a truncated copy of a long answer as a completion Status
            // message. Never rewrite persisted messages; only replace the misleading snippet
            // in the view with a pointer to the complete assistant message/artifacts.
            Content = Content.StartsWith("任务已完成：", StringComparison.Ordinal)
                ? "任务已完成（该历史完成摘要在旧版本中被截短；完整回答见上方的 AI 回复消息与任务成果）。"
                : "任务已取消（该历史完成摘要在旧版本中被截短；完整内容见任务成果与模型调用记录）。";
        }

        UseMarkdown = message.Type == MessageType.Text
            && message.Role == MessageRole.Assistant
            && !prettyPrintedJson
            && !string.IsNullOrWhiteSpace(Content);
        TimeText = message.CreatedTime.ToLocalTime().ToString("HH:mm:ss");
        RoleLabel = message.Role switch
        {
            MessageRole.User => "用户",
            MessageRole.Assistant => "AI 引擎",
            MessageRole.Tool => "工具",
            MessageRole.System => "系统",
            _ => message.Role.ToString(),
        };
        TypeLabel = message.Type == MessageType.Text ? "消息" : message.Type switch
        {
            MessageType.Status => "状态",
            MessageType.InteractionRequest => "交互请求",
            MessageType.InteractionResponse => "用户回答",
            MessageType.ToolCall => "工具调用",
            MessageType.ToolResult => "工具结果",
            MessageType.Error => "错误",
            _ => message.Type.ToString(),
        };
    }

    public MessageRole Role { get; }
    public MessageType Type { get; }
    public InteractionStatus? InteractionStatus { get; }
    public string Content { get; }
    public string TimeText { get; }
    public string RoleLabel { get; }
    public string TypeLabel { get; }
    public bool IsUser => Role == MessageRole.User;
    public bool IsTool => Role == MessageRole.Tool;
    public bool IsStatus => Type is MessageType.Status;
    public bool IsError => Type is MessageType.Error;
    public bool IsInteraction => Type is MessageType.InteractionRequest or MessageType.InteractionResponse;
    public bool HasInteractionStatus => InteractionStatus is not null;
    public string InteractionStatusText => InteractionStatus switch
    {
        AI.HumanCollaboration.Abstractions.Common.InteractionStatus.Pending => "等待回答",
        AI.HumanCollaboration.Abstractions.Common.InteractionStatus.Answered => "已回答",
        AI.HumanCollaboration.Abstractions.Common.InteractionStatus.Approved => "已批准",
        AI.HumanCollaboration.Abstractions.Common.InteractionStatus.Rejected => "已拒绝",
        AI.HumanCollaboration.Abstractions.Common.InteractionStatus.Cancelled => "已取消",
        AI.HumanCollaboration.Abstractions.Common.InteractionStatus.Expired => "已过期",
        _ => string.Empty,
    };
    public bool UseMarkdown { get; }
    public bool UsePlainText => !UseMarkdown;

    private static string FormatContent(TaskMessage message, out bool prettyPrintedJson)
    {
        prettyPrintedJson = false;
        var content = message.Content;
        if (message.Type == MessageType.ToolResult)
        {
            // Full raw tool payload is persisted and shown via tool records; keep chat readable.
            var firstLineEnd = content.IndexOf('\n');
            return firstLineEnd > 0 ? content[..firstLineEnd] : content;
        }

        if (message.Type == MessageType.Text && message.Role == MessageRole.Assistant && content.Length > 0
            && (content.TrimStart().StartsWith('{') || content.TrimStart().StartsWith('[')))
        {
            try
            {
                using var document = JsonDocument.Parse(content);
                if (document.RootElement.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                {
                    prettyPrintedJson = true;
                    return JsonSerializer.Serialize(document.RootElement, new JsonSerializerOptions(JsonSerializerDefaults.Web)
                    {
                        WriteIndented = true,
                        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                    });
                }
            }
            catch (JsonException)
            {
            }
        }

        return content;
    }

    private static bool IsLegacyTruncatedCompletionSummary(string content) =>
        content.Length >= 590
        && content.EndsWith("…", StringComparison.Ordinal)
        && (content.StartsWith("任务已完成：", StringComparison.Ordinal)
            || content.StartsWith("任务终止（Cancelled）：", StringComparison.Ordinal));
}

public sealed class ToolCallItemViewModel
{
    public ToolCallItemViewModel(ToolCallRecord call)
    {
        Name = call.ToolName;
        ToolId = call.ToolId;
        Status = call.Status.ToString();
        Summary = string.IsNullOrWhiteSpace(call.Summary) ? (call.Error ?? "—") : call.Summary!;
        ApprovalText = call.Status == ToolCallStatus.PendingApproval ? "等待审批" : call.WasApproved ? "已获人工批准" : call.Permission == ToolPermission.HighRisk ? "高风险" : "无需审批";
        TimeText = call.StartedTime.ToLocalTime().ToString("HH:mm:ss");
    }

    public string Name { get; }
    public string ToolId { get; }
    public string Status { get; }
    public string Summary { get; }
    public string ApprovalText { get; }
    public string TimeText { get; }
    public string Display => $"{Name} · {Status} · {ApprovalText}";
}

public sealed class ArtifactItemViewModel
{
    public ArtifactItemViewModel(Artifact artifact)
    {
        Name = artifact.Name;
        Type = artifact.Type.ToString();
        Description = string.IsNullOrWhiteSpace(artifact.Description) ? "—" : artifact.Description;
        Reference = artifact.StorageReference ?? (artifact.Content is null ? "—" : $"{artifact.Content.Length} 字符内联内容");
    }

    public string Name { get; }
    public string Type { get; }
    public string Description { get; }
    public string Reference { get; }
}

public sealed class OptionItemViewModel : BindableBase
{
    private readonly Action<OptionItemViewModel> _selectedChanged;
    private bool _isSelected;

    public OptionItemViewModel(InteractionOption option, Action<OptionItemViewModel> selectedChanged)
    {
        Id = option.Id;
        Title = option.Title;
        Description = option.Description ?? string.Empty;
        _selectedChanged = selectedChanged;
    }

    public string Id { get; }
    public string Title { get; }
    public string Description { get; }
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);
    public override string ToString() => Title;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
            {
                _selectedChanged(this);
            }
        }
    }
}

public sealed class InteractionFieldViewModel : BindableBase
{
    private string _text = string.Empty;
    private OptionItemViewModel? _selectedOption;

    public InteractionFieldViewModel(FormFieldDefinition definition)
    {
        Definition = definition;
        foreach (var option in definition.Options)
        {
            Options.Add(new OptionItemViewModel(option, OnOptionSelected));
        }
    }

    public FormFieldDefinition Definition { get; }
    public string Id => Definition.Id;
    public string Label => Definition.Label;
    public string Description => Definition.Description ?? string.Empty;
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);
    public bool Required => Definition.Required;
    public string RequiredMark => Definition.Required ? " *" : string.Empty;
    public string LabelWithRequiredMark => $"{Label}{RequiredMark}";
    public bool IsSelect => Definition.Type is FormFieldType.Select or FormFieldType.SingleChoice;
    public bool IsMultipleChoice => Definition.Type == FormFieldType.MultipleChoice;
    public bool IsTextInput => !IsSelect && !IsMultipleChoice;
    public string Placeholder => Definition.Placeholder ?? (Definition.Type switch
    {
        FormFieldType.Number => "请输入数字",
        FormFieldType.Date => "YYYY-MM-DD",
        FormFieldType.DateTime => "YYYY-MM-DD HH:mm",
        _ => string.Empty,
    });
    public string FieldHint => Definition.Type == FormFieldType.Number && (Definition.MinValue is not null || Definition.MaxValue is not null)
        ? $"范围：{Definition.MinValue?.ToString() ?? "−∞"} ~ {Definition.MaxValue?.ToString() ?? "+∞"}"
        : string.Empty;
    public ObservableCollection<OptionItemViewModel> Options { get; } = [];

    public string Text
    {
        get => _text;
        set => SetProperty(ref _text, value);
    }

    public OptionItemViewModel? SelectedOption
    {
        get => _selectedOption;
        set => SetProperty(ref _selectedOption, value);
    }

    private void OnOptionSelected(OptionItemViewModel item)
    {
        if (IsSelect && item.IsSelected)
        {
            foreach (var other in Options.Where(other => !ReferenceEquals(other, item)))
            {
                other.IsSelected = false;
            }

            SelectedOption = item;
        }
    }
}

public sealed class InteractionViewModel : BindableBase
{
    private readonly Func<InteractionViewModel, string?, Task> _submit;
    private string _text = string.Empty;
    private string _validationError = string.Empty;

    public InteractionViewModel(InteractionRequest request, Func<InteractionViewModel, string?, Task> submit)
    {
        Request = request;
        _submit = submit;
        foreach (var option in request.Options)
        {
            Options.Add(new OptionItemViewModel(option, OnOptionSelected));
        }

        foreach (var field in request.Fields)
        {
            Fields.Add(new InteractionFieldViewModel(field));
        }

        SubmitCommand = new AsyncRelayCommand(() => _submit(this, null));
        ApproveCommand = new AsyncRelayCommand(() => _submit(this, "approve"));
        RejectCommand = new AsyncRelayCommand(() => _submit(this, "reject"));
    }

    public InteractionRequest Request { get; }
    public Guid InteractionId => Request.InteractionId;
    public string Title => Request.Title;
    public string Description => Request.Description;
    public string KindLabel => StatusDisplay.InteractionLabel(Request.Type) + (Request.Required ? " · 必填" : " · 可选");
    public ObservableCollection<OptionItemViewModel> Options { get; } = [];
    public ObservableCollection<InteractionFieldViewModel> Fields { get; } = [];
    public bool ShowTextInput => Request.Type == InteractionType.TextInput;
    public bool ShowSingleOptions => Request.Type == InteractionType.SingleChoice;
    public bool ShowMultipleOptions => Request.Type == InteractionType.MultipleChoice;
    public bool ShowConfirmation => Request.Type is InteractionType.Confirmation or InteractionType.Approval;
    public bool ShowForm => Request.Type == InteractionType.Form;
    public bool ShowSubmitButton => !ShowConfirmation;
    public string SubmitLabel => Request.Type == InteractionType.Approval ? "提交审批" : "提交回答";
    public string ApproveLabel => Request.Type == InteractionType.Approval ? "批准并继续" : "确认";
    public string RejectLabel => Request.Type == InteractionType.Approval ? "拒绝" : "拒绝";
    public bool AllowCustomOption => Request.Type is InteractionType.SingleChoice or InteractionType.MultipleChoice;
    public string Text
    {
        get => _text;
        set => SetProperty(ref _text, value);
    }

    public string ValidationError
    {
        get => _validationError;
        set
        {
            if (SetProperty(ref _validationError, value))
            {
                OnPropertyChanged(nameof(HasValidationError));
            }
        }
    }

    public bool HasValidationError => !string.IsNullOrWhiteSpace(ValidationError);
    public ICommand SubmitCommand { get; }
    public ICommand ApproveCommand { get; }
    public ICommand RejectCommand { get; }

    public InteractionResponse BuildResponse(string? action, out string? error)
    {
        error = null;
        switch (Request.Type)
        {
            case InteractionType.TextInput:
                return InteractionResponse.ForText(Text);
            case InteractionType.SingleChoice:
                var single = Options.FirstOrDefault(option => option.IsSelected);
                if (single is null)
                {
                    error = "请选择一个选项。";
                    return new InteractionResponse();
                }

                return new InteractionResponse { SelectedOptionIds = [single.Id], Text = string.IsNullOrWhiteSpace(Text) ? null : Text };
            case InteractionType.MultipleChoice:
                var selected = Options.Where(option => option.IsSelected).Select(option => option.Id).ToArray();
                if (Request.Required && selected.Length == 0)
                {
                    error = "请至少选择一个选项。";
                    return new InteractionResponse();
                }

                return new InteractionResponse { SelectedOptionIds = selected, Text = string.IsNullOrWhiteSpace(Text) ? null : Text };
            case InteractionType.Confirmation:
            case InteractionType.Approval:
                if (action is not ("approve" or "reject"))
                {
                    error = "请明确选择确认/批准或拒绝。";
                    return new InteractionResponse();
                }

                return InteractionResponse.ForConfirmation(action == "approve");
            case InteractionType.Form:
                var values = new Dictionary<string, JsonElement>();
                foreach (var field in Fields)
                {
                    if (!TryAddFormValue(field, values, out var fieldError))
                    {
                        error = fieldError;
                        return new InteractionResponse();
                    }
                }

                return InteractionResponse.ForForm(values);
            default:
                error = "不支持的交互类型。";
                return new InteractionResponse();
        }
    }

    private static bool TryAddFormValue(InteractionFieldViewModel field, Dictionary<string, JsonElement> values, out string? error)
    {
        error = null;
        var definition = field.Definition;
        if (field.IsSelect)
        {
            if (field.SelectedOption is null)
            {
                if (definition.Required)
                {
                    error = $"请选择“{definition.Label}”。";
                    return false;
                }

                return true;
            }

            values[field.Id] = JsonSerializer.SerializeToElement(field.SelectedOption.Id);
            return true;
        }

        if (field.IsMultipleChoice)
        {
            var selected = field.Options.Where(option => option.IsSelected).Select(option => option.Id).ToArray();
            if (definition.Required && selected.Length == 0)
            {
                error = $"请至少选择“{definition.Label}”中的一项。";
                return false;
            }

            if (selected.Length > 0 || definition.Required)
            {
                values[field.Id] = JsonSerializer.SerializeToElement(selected);
            }

            return true;
        }

        var text = field.Text ?? string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            if (definition.Required)
            {
                error = $"“{definition.Label}”为必填字段。";
                return false;
            }

            return true;
        }

        if (definition.Type == FormFieldType.Number)
        {
            if (!double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number) || double.IsNaN(number) || double.IsInfinity(number))
            {
                error = $"“{definition.Label}”必须是有效数字。";
                return false;
            }

            values[field.Id] = JsonSerializer.SerializeToElement(number);
            return true;
        }

        if (definition.Type == FormFieldType.Date
            && !DateOnly.TryParseExact(text, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _))
        {
            error = $"“{definition.Label}”必须是 YYYY-MM-DD 格式日期。";
            return false;
        }

        if (definition.Type == FormFieldType.DateTime
            && !DateTime.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out _))
        {
            error = $"“{definition.Label}”必须是有效日期时间。";
            return false;
        }

        values[field.Id] = JsonSerializer.SerializeToElement(text);
        return true;
    }

    private void OnOptionSelected(OptionItemViewModel item)
    {
        if (Request.Type == InteractionType.SingleChoice && item.IsSelected)
        {
            foreach (var other in Options.Where(other => !ReferenceEquals(other, item)))
            {
                other.IsSelected = false;
            }
        }
    }
}
