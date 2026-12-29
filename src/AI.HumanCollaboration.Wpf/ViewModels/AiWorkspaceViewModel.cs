using System.Collections.ObjectModel;
using System.Text.Json;
using System.Windows.Input;
using System.Windows.Threading;
using AI.HumanCollaboration.Abstractions.Common;
using AI.HumanCollaboration.Abstractions.Contracts;
using AI.HumanCollaboration.Abstractions.Models;

namespace AI.HumanCollaboration.Wpf.ViewModels;

/// <summary>
/// MVVM facade used by both the full three-column workspace and embedded task panel. All task
/// execution is delegated to core services; this class only displays state and forwards commands.
/// </summary>
public sealed class AiWorkspaceViewModel : BindableBase, IDisposable
{
    private readonly ITaskManager _tasks;
    private readonly IInteractionService _interactions;
    private readonly ITaskDefinitionCatalog _definitions;
    private readonly ITaskEventBus _events;
    private readonly IModelProviderResolver? _modelProviders;
    private readonly AiWorkspaceHostOptions _hostOptions;
    private readonly Dispatcher _dispatcher;
    private readonly SemaphoreSlim _initGate = new(1, 1);
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private IDisposable? _subscription;
    private bool _initialized;
    private bool _disposed;
    private int _refreshScheduled;
    private bool _suppressSelection;
    private bool _suppressFilterRefresh;
    private Guid? _boundTaskId;
    private Guid? _selectedTaskId;
    private Guid? _selectAfterRefreshTaskId;
    private CancellationTokenSource? _filterDebounce;

    private TaskItemViewModel? _selectedTask;
    private TaskRecord? _selectedTaskRecord;
    private InteractionViewModel? _pendingInteraction;
    private DefinitionOptionViewModel? _selectedDefinition;
    private StatusFilterOption? _selectedStatusFilter;
    private string? _selectedModelProfile;
    private string _searchText = string.Empty;
    private string _newTaskName = string.Empty;
    private string _newTaskInputJson = "{}";
    private string _statusMessage = "就绪";
    private string _errorMessage = string.Empty;
    private bool _busy;
    private bool _isDarkTheme;

    public AiWorkspaceViewModel(
        ITaskManager tasks,
        IInteractionService interactions,
        ITaskDefinitionCatalog definitions,
        ITaskEventBus events,
        IModelProviderResolver? modelProviders = null,
        AiWorkspaceHostOptions? hostOptions = null)
    {
        _tasks = tasks;
        _interactions = interactions;
        _definitions = definitions;
        _events = events;
        _modelProviders = modelProviders;
        _hostOptions = hostOptions ?? new AiWorkspaceHostOptions();
        _dispatcher = System.Windows.Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        RefreshCommand = new AsyncRelayCommand(() => ExecuteAsync(() => Task.CompletedTask));
        CreateTaskCommand = new AsyncRelayCommand(CreateAndStartAsync);
        StartSelectedCommand = new AsyncRelayCommand(StartSelectedAsync);
        PauseSelectedCommand = new AsyncRelayCommand(PauseSelectedAsync);
        ResumeSelectedCommand = new AsyncRelayCommand(ResumeSelectedAsync);
        CancelSelectedCommand = new AsyncRelayCommand(CancelSelectedAsync);
        ToggleThemeCommand = new AsyncRelayCommand(() =>
        {
            IsDarkTheme = !IsDarkTheme;
            return Task.CompletedTask;
        });
    }

    public ObservableCollection<TaskItemViewModel> Tasks { get; } = [];
    public ObservableCollection<MessageItemViewModel> Messages { get; } = [];
    public ObservableCollection<ToolCallItemViewModel> ToolCalls { get; } = [];
    public ObservableCollection<ArtifactItemViewModel> Artifacts { get; } = [];
    public ObservableCollection<DefinitionOptionViewModel> Definitions { get; } = [];
    public ObservableCollection<StatusFilterOption> StatusFilters { get; } = [];
    public ObservableCollection<string> ModelProfiles { get; } = [];
    public event EventHandler? SelectedTaskChanged;
    public TaskRecord? SelectedTaskRecord => _selectedTaskRecord;
    public bool AllowCreate => _hostOptions.AllowCreate;
    public bool ShowBuiltInCreatePanel => _hostOptions.ShowBuiltInCreatePanel;
    public bool ShowThemeToggle => _hostOptions.ShowThemeToggle;
    public string HeaderTitle => _hostOptions.HeaderTitle;
    public string HeaderSubtitle => _hostOptions.HeaderSubtitle;

    public ICommand RefreshCommand { get; }
    public ICommand CreateTaskCommand { get; }
    public ICommand StartSelectedCommand { get; }
    public ICommand PauseSelectedCommand { get; }
    public ICommand ResumeSelectedCommand { get; }
    public ICommand CancelSelectedCommand { get; }
    public ICommand ToggleThemeCommand { get; }

    public TaskItemViewModel? SelectedTask
    {
        get => _selectedTask;
        set
        {
            if (!SetProperty(ref _selectedTask, value) || _suppressSelection)
            {
                return;
            }

            _selectedTaskId = value?.Id;
            _ = LoadSelectionSafeAsync(value?.Id);
        }
    }

    public InteractionViewModel? PendingInteraction
    {
        get => _pendingInteraction;
        private set
        {
            if (SetProperty(ref _pendingInteraction, value))
            {
                OnPropertyChanged(nameof(HasPendingInteraction));
            }
        }
    }

    public DefinitionOptionViewModel? SelectedDefinition
    {
        get => _selectedDefinition;
        set
        {
            if (SetProperty(ref _selectedDefinition, value) && value is not null)
            {
                NewTaskName = value.Definition.TaskName;
                NewTaskInputJson = string.IsNullOrWhiteSpace(value.Definition.SampleInputJson) ? "{}" : value.Definition.SampleInputJson!;
            }
        }
    }

    public StatusFilterOption? SelectedStatusFilter
    {
        get => _selectedStatusFilter;
        set
        {
            if (SetProperty(ref _selectedStatusFilter, value) && _initialized && !_suppressFilterRefresh)
            {
                ScheduleRefresh();
            }
        }
    }

    public string? SelectedModelProfile
    {
        get => _selectedModelProfile;
        set => SetProperty(ref _selectedModelProfile, value);
    }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value) && _initialized && !_suppressFilterRefresh)
            {
                ScheduleFilterDebounce();
            }
        }
    }

    public string NewTaskName
    {
        get => _newTaskName;
        set => SetProperty(ref _newTaskName, value);
    }

    public string NewTaskInputJson
    {
        get => _newTaskInputJson;
        set => SetProperty(ref _newTaskInputJson, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public string ErrorMessage
    {
        get => _errorMessage;
        private set
        {
            if (SetProperty(ref _errorMessage, value))
            {
                OnPropertyChanged(nameof(HasError));
            }
        }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);
    public bool Busy => _busy;
    public bool IsDarkTheme
    {
        get => _isDarkTheme;
        set => SetProperty(ref _isDarkTheme, value);
    }

    public bool HasSelectedTask => _selectedTaskRecord is not null;
    public string SelectedTaskName => _selectedTaskRecord?.TaskName ?? "请选择或创建任务";
    public string SelectedTaskType => _selectedTaskRecord?.TaskType ?? "—";
    public string SelectedStatusLabel => _selectedTaskRecord is null ? "未选择" : StatusDisplay.Label(_selectedTaskRecord.Status);
    public string SelectedDefinitionText => _selectedTaskRecord is null ? "—" : $"{_selectedTaskRecord.TaskDefinitionId}@{_selectedTaskRecord.TaskDefinitionVersion}";
    public string SelectedModelProfileText
    {
        get
        {
            if (_selectedTaskRecord is null)
            {
                return "—";
            }

            var snapshot = TryParseProfileSnapshot(_selectedTaskRecord.ModelProfileSnapshotJson);
            if (snapshot is not null && !string.IsNullOrWhiteSpace(snapshot.DisplayName))
            {
                var modelText = string.IsNullOrWhiteSpace(snapshot.Version)
                    ? snapshot.DisplayName
                    : $"{snapshot.DisplayName}（v{snapshot.Version}）";
                var parts = new List<string> { modelText };
                if (!string.IsNullOrWhiteSpace(snapshot.ProviderName))
                {
                    parts.Add($"Provider：{snapshot.ProviderName}");
                }

                var reasoning = !string.IsNullOrWhiteSpace(snapshot.ReasoningLevel)
                    ? snapshot.ReasoningLevel
                    : _selectedTaskRecord.ReasoningLevel;
                if (!string.IsNullOrWhiteSpace(reasoning))
                {
                    parts.Add($"推理等级：{reasoning}");
                }

                return string.Join(" · ", parts);
            }

            if (string.IsNullOrWhiteSpace(_selectedTaskRecord.ModelProfile))
            {
                return "—";
            }

            return string.IsNullOrWhiteSpace(_selectedTaskRecord.ReasoningLevel)
                ? _selectedTaskRecord.ModelProfile!
                : $"{_selectedTaskRecord.ModelProfile} · 推理等级：{_selectedTaskRecord.ReasoningLevel}";
        }
    }
    public string SelectedSourceText => _selectedTaskRecord?.SourceType switch
    {
        TaskSourceType.User => "用户（自由任务）",
        TaskSourceType.BusinessModule => "业务模块",
        _ => _selectedTaskRecord is null ? "—" : "未记录",
    };
    public string SelectedBusinessModuleText => string.IsNullOrWhiteSpace(_selectedTaskRecord?.BusinessModuleId) ? "—" : _selectedTaskRecord!.BusinessModuleId!;
    public string SelectedBusinessObjectText => string.IsNullOrWhiteSpace(_selectedTaskRecord?.BusinessObjectId) ? "—" : _selectedTaskRecord!.BusinessObjectId!;
    public string SelectedModelPolicyText => _selectedTaskRecord?.ModelSelectionMode switch
    {
        ModelSelectionPolicyMode.Fixed => "固定模型",
        ModelSelectionPolicyMode.Selectable => "允许在指定列表中选择",
        ModelSelectionPolicyMode.UseGlobalDefault => "使用全局默认模型",
        _ => _selectedTaskRecord is null ? "—" : "未指定（默认允许）",
    };
    public string SelectedCreatedTimeText => FormatTime(_selectedTaskRecord?.CreatedTime);
    public string SelectedStartedTimeText => FormatTime(_selectedTaskRecord?.StartedTime);
    public string SelectedCompletedTimeText => FormatTime(_selectedTaskRecord?.CompletedTime);
    public string CurrentStageText => string.IsNullOrWhiteSpace(_selectedTaskRecord?.CurrentStage) ? "—" : _selectedTaskRecord!.CurrentStage!;
    public double ProgressValue => _selectedTaskRecord?.Progress ?? 0;
    public string ProgressText => _selectedTaskRecord is null ? "—" : $"{_selectedTaskRecord.Progress:0}%";
    public string ResultSummary
    {
        get
        {
            var summary = _selectedTaskRecord?.Result?.Summary ?? string.Empty;
            return summary.Length >= 590 && summary.EndsWith("…", StringComparison.Ordinal)
                ? "该历史任务的结果摘要曾在旧版本中被截短；完整内容请查看对话消息与任务成果。"
                : summary;
        }
    }
    public string WarningsText => _selectedTaskRecord?.Result is { Warnings.Count: > 0 } result ? string.Join("\n", result.Warnings) : string.Empty;
    public string TaskErrorText => _selectedTaskRecord?.Error is { } error ? $"{error.Code}：{error.Message}" : string.Empty;
    public bool HasResultSummary => !string.IsNullOrWhiteSpace(ResultSummary);
    public bool HasWarnings => !string.IsNullOrWhiteSpace(WarningsText);
    public bool HasTaskError => !string.IsNullOrWhiteSpace(TaskErrorText);
    public string InputPreview => _selectedTaskRecord is null ? string.Empty : FormatJsonPreview(_selectedTaskRecord.InputSnapshotJson);
    public bool HasPendingInteraction => PendingInteraction is not null;
    public bool CanStart => !_busy && _selectedTaskRecord?.Status is TaskStatus.Created or TaskStatus.Pending;
    public bool CanPause => !_busy && _selectedTaskRecord?.Status is TaskStatus.Running or TaskStatus.Pending;
    public bool CanResume => !_busy && _selectedTaskRecord?.Status == TaskStatus.Paused;
    public bool CanCancel => !_busy && _selectedTaskRecord is not null && _selectedTaskRecord.Status is not (TaskStatus.Completed or TaskStatus.Failed or TaskStatus.Cancelled);
    public bool CanCreate => !_busy && AllowCreate && SelectedDefinition is not null;

    public async Task InitializeAsync(Guid? boundTaskId = null)
    {
        await _initGate.WaitAsync().ConfigureAwait(true);
        try
        {
            if (_disposed)
            {
                return;
            }

            if (_initialized)
            {
                if (boundTaskId is { } id && id != _selectedTaskId)
                {
                    _boundTaskId = id;
                    await RefreshCoreAsync().ConfigureAwait(true);
                }

                return;
            }

            _boundTaskId = boundTaskId;
            _subscription = _events.Subscribe(OnTaskEvent);
            _suppressFilterRefresh = true;
            StatusFilters.Clear();
            StatusFilters.Add(new StatusFilterOption { Label = "全部状态", Value = null });
            foreach (var status in Enum.GetValues<TaskStatus>())
            {
                StatusFilters.Add(new StatusFilterOption { Label = StatusDisplay.Label(status), Value = status });
            }

            SelectedStatusFilter = StatusFilters[0];
            Definitions.Clear();
            foreach (var definition in _definitions.List().Where(definition => definition.Enabled))
            {
                Definitions.Add(new DefinitionOptionViewModel(definition));
            }

            SelectedDefinition = Definitions.FirstOrDefault();
            ModelProfiles.Clear();
            if (_modelProviders is not null)
            {
                foreach (var profile in _modelProviders.ProfileNames)
                {
                    ModelProfiles.Add(profile);
                }
            }

            if (ModelProfiles.Count == 0 && _hostOptions.ShowBuiltInCreatePanel)
            {
                ModelProfiles.Add("default");
            }

            var preferredProfile = _modelProviders?.DefaultProfileName;
            SelectedModelProfile = ModelProfiles.Count == 0
                ? null
                : ModelProfiles.FirstOrDefault(
                    name => string.Equals(name, preferredProfile, StringComparison.OrdinalIgnoreCase)) ?? ModelProfiles[0];
            _suppressFilterRefresh = false;
            _initialized = true;
            await RefreshCoreAsync().ConfigureAwait(true);
        }
        finally
        {
            _initGate.Release();
        }
    }

    public async Task SelectTaskByIdAsync(Guid? taskId)
    {
        if (!_initialized)
        {
            await InitializeAsync(taskId).ConfigureAwait(true);
            return;
        }

        _boundTaskId = taskId;
        _suppressFilterRefresh = true;
        try
        {
            if (_searchText.Length > 0)
            {
                _searchText = string.Empty;
                OnPropertyChanged(nameof(SearchText));
            }

            if (_selectedStatusFilter?.Value is not null)
            {
                _selectedStatusFilter = StatusFilters.FirstOrDefault();
                OnPropertyChanged(nameof(SelectedStatusFilter));
            }
        }
        finally
        {
            _suppressFilterRefresh = false;
        }

        _selectedTaskId = taskId;
        await RefreshCoreAsync().ConfigureAwait(true);
    }

    private async Task RefreshCoreAsync()
    {
        if (!_initialized || _disposed)
        {
            return;
        }

        await _refreshGate.WaitAsync().ConfigureAwait(true);
        try
        {
            var scope = _hostOptions.Scope;
            var query = new TaskQuery
            {
                SearchText = string.IsNullOrWhiteSpace(SearchText) ? null : SearchText,
                Status = SelectedStatusFilter?.Value,
                SourceType = scope?.SourceType,
                BusinessModuleId = scope?.BusinessModuleId,
                BusinessObjectId = scope?.BusinessObjectId,
            };
            var taskRecords = await _tasks.QueryTasksAsync(query).ConfigureAwait(true);
            _suppressSelection = true;
            try
            {
                Tasks.Clear();
                foreach (var task in taskRecords)
                {
                    Tasks.Add(new TaskItemViewModel(task));
                }

                var desiredId = _selectAfterRefreshTaskId ?? _selectedTaskId ?? _boundTaskId;
                _selectAfterRefreshTaskId = null;
                var selected = desiredId is { } id ? Tasks.FirstOrDefault(item => item.Id == id) : null;
                SelectedTask = selected ?? Tasks.FirstOrDefault();
                _selectedTaskId = SelectedTask?.Id;
            }
            finally
            {
                _suppressSelection = false;
            }

            await LoadDetailsCoreAsync(_selectedTaskId).ConfigureAwait(true);
            StatusMessage = $"共 {Tasks.Count} 个任务";
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private async Task LoadSelectionSafeAsync(Guid? taskId)
    {
        try
        {
            await RefreshCoreAsync().ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            ErrorMessage = FriendlyError(exception);
        }
    }

    private async Task LoadDetailsCoreAsync(Guid? taskId)
    {
        if (taskId is not { } id)
        {
            _selectedTaskRecord = null;
            PendingInteraction = null;
            Messages.Clear();
            ToolCalls.Clear();
            Artifacts.Clear();
            OnPropertyChanged(string.Empty);
            SelectedTaskChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        var task = await _tasks.GetTaskAsync(id).ConfigureAwait(true);
        var messages = await _tasks.GetMessagesAsync(id).ConfigureAwait(true);
        var toolCalls = await _tasks.GetToolCallsAsync(id).ConfigureAwait(true);
        var artifacts = await _tasks.GetArtifactsAsync(id).ConfigureAwait(true);
        var pending = await _interactions.GetPendingAsync(id).ConfigureAwait(true);
        var interactionHistory = await _interactions.GetHistoryAsync(id).ConfigureAwait(true);
        var interactionStatuses = interactionHistory
            .GroupBy(item => item.InteractionId)
            .ToDictionary(group => group.Key, group => group.First().Status);

        _selectedTaskRecord = task;
        Messages.Clear();
        foreach (var message in messages)
        {
            AI.HumanCollaboration.Abstractions.Common.InteractionStatus? interactionStatus = null;
            if (!string.IsNullOrWhiteSpace(message.InteractionId)
                && Guid.TryParse(message.InteractionId, out var interactionId)
                && interactionStatuses.TryGetValue(interactionId, out var status))
            {
                interactionStatus = status;
            }

            Messages.Add(new MessageItemViewModel(message, interactionStatus));
        }

        ToolCalls.Clear();
        foreach (var call in toolCalls)
        {
            ToolCalls.Add(new ToolCallItemViewModel(call));
        }

        Artifacts.Clear();
        foreach (var artifact in artifacts)
        {
            Artifacts.Add(new ArtifactItemViewModel(artifact));
        }

        PendingInteraction = pending.FirstOrDefault() is { } interaction
            ? new InteractionViewModel(interaction, SubmitInteractionAsync)
            : null;
        OnPropertyChanged(string.Empty);
        SelectedTaskChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task SubmitInteractionAsync(InteractionViewModel interaction, string? action)
    {
        if (_busy)
        {
            return;
        }

        var response = interaction.BuildResponse(action, out var validationError);
        if (!string.IsNullOrWhiteSpace(validationError))
        {
            interaction.ValidationError = validationError!;
            return;
        }

        interaction.ValidationError = string.Empty;
        _busy = true;
        OnPropertyChanged(nameof(Busy));
        ErrorMessage = string.Empty;
        var submitted = false;
        try
        {
            await _interactions.SubmitAsync(new InteractionSubmission
            {
                InteractionId = interaction.InteractionId,
                Response = response,
            }).ConfigureAwait(true);
            submitted = true;
        }
        catch (InteractionValidationException exception)
        {
            interaction.ValidationError = exception.Message;
        }
        catch (Exception exception)
        {
            ErrorMessage = FriendlyError(exception);
        }
        finally
        {
            _busy = false;
            OnPropertyChanged(string.Empty);
        }

        if (submitted)
        {
            // Keep the same interaction VM (and its typed values / validation error) when a
            // submission is rejected. Only a successful submission should reload the task.
            await RefreshCoreAsync().ConfigureAwait(true);
        }
    }

    private async Task CreateAndStartAsync()
    {
        if (_busy)
        {
            return;
        }

        if (!_hostOptions.AllowCreate)
        {
            ErrorMessage = "当前工作空间模式不允许创建任务；请通过业务模块或自由任务创建入口创建。";
            return;
        }

        if (SelectedDefinition is null)
        {
            ErrorMessage = "没有可用的任务定义。";
            return;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(NewTaskInputJson);
        }
        catch (JsonException exception)
        {
            ErrorMessage = $"任务输入不是有效 JSON：{exception.Message}";
            return;
        }

        using (document)
        {
            _busy = true;
            OnPropertyChanged(string.Empty);
            ErrorMessage = string.Empty;
            try
            {
                var response = await _tasks.CreateTaskAsync(new CreateTaskRequest
                {
                    TaskType = SelectedDefinition.Definition.TaskType,
                    TaskDefinitionId = SelectedDefinition.Definition.DefinitionId,
                    TaskDefinitionVersion = SelectedDefinition.Definition.Version,
                    TaskName = string.IsNullOrWhiteSpace(NewTaskName) ? SelectedDefinition.Definition.TaskName : NewTaskName,
                    Input = document.RootElement.Clone(),
                    ModelProfile = SelectedModelProfile,
                }).ConfigureAwait(true);
                _selectAfterRefreshTaskId = response.TaskId;
                _selectedTaskId = response.TaskId;
                await _tasks.StartAsync(response.TaskId).ConfigureAwait(true);
            }
            catch (Exception exception)
            {
                ErrorMessage = FriendlyError(exception);
            }
            finally
            {
                _busy = false;
                OnPropertyChanged(string.Empty);
                await RefreshCoreAsync().ConfigureAwait(true);
            }
        }
    }

    private async Task StartSelectedAsync()
    {
        if (_selectedTaskId is Guid id)
        {
            await ExecuteAsync(() => _tasks.StartAsync(id)).ConfigureAwait(true);
        }
    }

    private async Task PauseSelectedAsync()
    {
        if (_selectedTaskId is Guid id)
        {
            await ExecuteAsync(() => _tasks.PauseAsync(id)).ConfigureAwait(true);
        }
    }

    private async Task ResumeSelectedAsync()
    {
        if (_selectedTaskId is Guid id)
        {
            await ExecuteAsync(() => _tasks.ResumeAsync(id)).ConfigureAwait(true);
        }
    }

    private async Task CancelSelectedAsync()
    {
        if (_selectedTaskId is Guid id)
        {
            await ExecuteAsync(() => _tasks.CancelAsync(id)).ConfigureAwait(true);
        }
    }

    private async Task ExecuteAsync(Func<Task> action)
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        ErrorMessage = string.Empty;
        OnPropertyChanged(string.Empty);
        try
        {
            await action().ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            ErrorMessage = FriendlyError(exception);
        }
        finally
        {
            _busy = false;
            OnPropertyChanged(string.Empty);
            await RefreshCoreAsync().ConfigureAwait(true);
        }
    }

    private void OnTaskEvent(TaskEvent taskEvent)
    {
        if (_disposed)
        {
            return;
        }

        _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(ScheduleRefresh));
    }

    private void ScheduleRefresh()
    {
        if (_disposed || !_initialized)
        {
            return;
        }

        if (Interlocked.Exchange(ref _refreshScheduled, 1) == 1)
        {
            return;
        }

        _ = RefreshScheduledSafeAsync();
    }

    private async Task RefreshScheduledSafeAsync()
    {
        try
        {
            await RefreshCoreAsync().ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            ErrorMessage = FriendlyError(exception);
        }
        finally
        {
            Interlocked.Exchange(ref _refreshScheduled, 0);
        }
    }

    private void ScheduleFilterDebounce()
    {
        _filterDebounce?.Cancel();
        _filterDebounce = new CancellationTokenSource();
        var token = _filterDebounce.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(250, token).ConfigureAwait(false);
                if (!token.IsCancellationRequested && !_disposed)
                {
                    _ = _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(ScheduleRefresh));
                }
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    private static string FriendlyError(Exception exception) => exception switch
    {
        AiCollaborationException expected => expected.Message,
        _ => exception.Message,
    };

    private static string FormatJsonPreview(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return JsonSerializer.Serialize(document.RootElement, new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            });
        }
        catch (JsonException)
        {
            return json;
        }
    }

    private static string FormatTime(DateTime? value) =>
        value is { } time ? time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") : "—";

    private static ModelProfileSnapshot? TryParseProfileSnapshot(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonDefaults.Deserialize<ModelProfileSnapshot>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _subscription?.Dispose();
        _filterDebounce?.Cancel();
        _filterDebounce?.Dispose();
        _initGate.Dispose();
        _refreshGate.Dispose();
    }
}
