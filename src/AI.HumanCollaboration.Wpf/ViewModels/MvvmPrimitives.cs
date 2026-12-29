using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace AI.HumanCollaboration.Wpf.ViewModels;

public abstract class BindableBase : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

/// <summary>Minimal async ICommand used by view models. Execution errors are handled by the view model action.</summary>
public sealed class AsyncRelayCommand : ICommand
{
    private readonly Func<Task> _execute;
    private bool _isExecuting;

    public AsyncRelayCommand(Func<Task> execute) => _execute = execute;

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => !_isExecuting;

    public async void Execute(object? parameter)
    {
        if (_isExecuting)
        {
            return;
        }

        _isExecuting = true;
        CanExecuteChanged?.Invoke(this, EventArgs.Empty);
        try
        {
            await _execute();
        }
        finally
        {
            _isExecuting = false;
            CanExecuteChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}

public static class StatusDisplay
{
    public static string Label(AI.HumanCollaboration.Abstractions.Common.TaskStatus status) => status switch
    {
        AI.HumanCollaboration.Abstractions.Common.TaskStatus.Created => "已创建",
        AI.HumanCollaboration.Abstractions.Common.TaskStatus.Pending => "等待执行",
        AI.HumanCollaboration.Abstractions.Common.TaskStatus.Running => "执行中",
        AI.HumanCollaboration.Abstractions.Common.TaskStatus.WaitingForUser => "等待用户回答",
        AI.HumanCollaboration.Abstractions.Common.TaskStatus.WaitingForApproval => "等待用户审批",
        AI.HumanCollaboration.Abstractions.Common.TaskStatus.Paused => "已暂停",
        AI.HumanCollaboration.Abstractions.Common.TaskStatus.Completed => "已完成",
        AI.HumanCollaboration.Abstractions.Common.TaskStatus.Failed => "执行失败",
        AI.HumanCollaboration.Abstractions.Common.TaskStatus.Cancelled => "已取消",
        _ => status.ToString(),
    };

    public static string InteractionLabel(AI.HumanCollaboration.Abstractions.Common.InteractionType type) => type switch
    {
        AI.HumanCollaboration.Abstractions.Common.InteractionType.TextInput => "文本输入",
        AI.HumanCollaboration.Abstractions.Common.InteractionType.SingleChoice => "单选",
        AI.HumanCollaboration.Abstractions.Common.InteractionType.MultipleChoice => "多选",
        AI.HumanCollaboration.Abstractions.Common.InteractionType.Confirmation => "确认",
        AI.HumanCollaboration.Abstractions.Common.InteractionType.Approval => "审批",
        AI.HumanCollaboration.Abstractions.Common.InteractionType.Form => "结构化表单",
        _ => type.ToString(),
    };
}
