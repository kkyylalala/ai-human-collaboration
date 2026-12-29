using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AI.HumanCollaboration.Wpf.ViewModels;

namespace AI.HumanCollaboration.Wpf.Controls;

/// <summary>
/// Reusable three-column AI workspace. Hosts bind a ViewModel via constructor or Attach(); an
/// optional TaskId dependency property selects a specific task for embedded usage.
/// </summary>
public partial class AiWorkspaceControl : UserControl
{
    public static readonly DependencyProperty TaskIdProperty = DependencyProperty.Register(
        nameof(TaskId), typeof(Guid?), typeof(AiWorkspaceControl), new PropertyMetadata(null, OnTaskIdChanged));

    public static readonly DependencyProperty IsDarkThemeProperty = DependencyProperty.Register(
        nameof(IsDarkTheme), typeof(bool), typeof(AiWorkspaceControl), new PropertyMetadata(false, OnThemeChanged));

    public static readonly DependencyProperty CreationContentProperty = DependencyProperty.Register(
        nameof(CreationContent), typeof(object), typeof(AiWorkspaceControl), new PropertyMetadata(null, OnCreationContentChanged));

    public static readonly DependencyProperty CreationContentTemplateProperty = DependencyProperty.Register(
        nameof(CreationContentTemplate), typeof(DataTemplate), typeof(AiWorkspaceControl), new PropertyMetadata(null));

    private ResourceDictionary? _themeDictionary;
    private AiWorkspaceViewModel? _attachedViewModel;
    private bool _showDetailsInCompactMode;

    public AiWorkspaceControl()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        SizeChanged += OnControlSizeChanged;
        ApplyTheme(IsDarkTheme);
        UpdateCustomCreationHost();
    }

    public AiWorkspaceControl(AiWorkspaceViewModel viewModel) : this()
    {
        Attach(viewModel);
    }

    public Guid? TaskId
    {
        get => (Guid?)GetValue(TaskIdProperty);
        set => SetValue(TaskIdProperty, value);
    }

    public bool IsDarkTheme
    {
        get => (bool)GetValue(IsDarkThemeProperty);
        set => SetValue(IsDarkThemeProperty, value);
    }

    /// <summary>Optional host-owned creation panel rendered instead of the built-in Demo form.</summary>
    public object? CreationContent
    {
        get => GetValue(CreationContentProperty);
        set => SetValue(CreationContentProperty, value);
    }

    public DataTemplate? CreationContentTemplate
    {
        get => (DataTemplate?)GetValue(CreationContentTemplateProperty);
        set => SetValue(CreationContentTemplateProperty, value);
    }

    public void Attach(AiWorkspaceViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        if (_attachedViewModel is not null)
        {
            _attachedViewModel.Messages.CollectionChanged -= OnMessagesChanged;
        }

        _attachedViewModel = viewModel;
        DataContext = viewModel;
        viewModel.Messages.CollectionChanged += OnMessagesChanged;
        if (IsLoaded)
        {
            _ = InitializeAndReportAsync(viewModel);
        }
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is AiWorkspaceViewModel viewModel)
        {
            await InitializeAndReportAsync(viewModel);
            ScheduleScrollToEnd();
        }
    }

    private async Task InitializeAndReportAsync(AiWorkspaceViewModel viewModel)
    {
        try
        {
            await viewModel.InitializeAsync(TaskId);
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine($"AI workspace initialization failed: {exception.Message}");
        }
    }

    private void OnMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action is NotifyCollectionChangedAction.Add or NotifyCollectionChangedAction.Reset)
        {
            ScheduleScrollToEnd();
        }
    }

    /// <summary>
    /// Wait until the newly added message (including Markdown blocks with variable height) has
    /// been measured before scrolling the single message region to its end. This keeps the
    /// latest content visible without creating a second scroll region.
    /// </summary>
    private void ScheduleScrollToEnd()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!MessagesScroll.IsLoaded)
            {
                return;
            }

            MessagesScroll.UpdateLayout();
            MessagesScroll.ScrollToEnd();
        }), System.Windows.Threading.DispatcherPriority.ContextIdle);
    }

    private static void OnTaskIdChanged(DependencyObject dependencyObject, DependencyPropertyChangedEventArgs e)
    {
        if (dependencyObject is AiWorkspaceControl control && control.IsLoaded)
        {
            _ = control.SelectTaskAsync(e.NewValue as Guid?);
        }
    }

    private async Task SelectTaskAsync(Guid? taskId)
    {
        if (DataContext is AiWorkspaceViewModel viewModel)
        {
            try
            {
                await viewModel.SelectTaskByIdAsync(taskId);
            }
            catch (Exception exception)
            {
                System.Diagnostics.Debug.WriteLine($"AI workspace task selection failed: {exception.Message}");
            }
        }
    }

    private static void OnThemeChanged(DependencyObject dependencyObject, DependencyPropertyChangedEventArgs e)
    {
        if (dependencyObject is AiWorkspaceControl control)
        {
            control.ApplyTheme((bool)e.NewValue);
        }
    }

    private void ApplyTheme(bool dark)
    {
        var source = new Uri(
            $"pack://application:,,,/AI.HumanCollaboration.Wpf;component/Themes/{(dark ? "DarkTheme" : "LightTheme")}.xaml",
            UriKind.Absolute);
        var dictionary = new ResourceDictionary { Source = source };
        if (_themeDictionary is not null)
        {
            Resources.MergedDictionaries.Remove(_themeDictionary);
        }

        _themeDictionary = dictionary;
        Resources.MergedDictionaries.Insert(0, dictionary);
    }

    private static void OnCreationContentChanged(DependencyObject dependencyObject, DependencyPropertyChangedEventArgs e)
    {
        if (dependencyObject is AiWorkspaceControl control)
        {
            control.UpdateCustomCreationHost();
        }
    }

    private void UpdateCustomCreationHost()
    {
        if (CustomCreationHost is null)
        {
            return;
        }

        CustomCreationHost.Visibility = CreationContent is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnControlSizeChanged(object sender, SizeChangedEventArgs e) => ApplyResponsiveLayout();

    /// <summary>
    /// The left panel owns one vertical scroll region. Route wheel/trackpad input to it even when
    /// the pointer is over a closed ComboBox, the task list or another nested control. A multiline
    /// TextBox may keep the wheel only while its own text actually has somewhere to scroll.
    /// </summary>
    private void LeftContentScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || LeftContentScroll is null)
        {
            return;
        }

        if (ShouldEmbeddedTextBoxHandleWheel(e))
        {
            return;
        }

        var wheelLines = SystemParameters.WheelScrollLines;
        var pixelsPerNotch = wheelLines > 0
            ? wheelLines * 16.0
            : Math.Max(48.0, LeftContentScroll.ViewportHeight * 0.8);
        var deltaPixels = e.Delta / 120.0 * pixelsPerNotch;
        var maxOffset = Math.Max(0, LeftContentScroll.ScrollableHeight);
        var nextOffset = Math.Clamp(LeftContentScroll.VerticalOffset - deltaPixels, 0, maxOffset);
        LeftContentScroll.ScrollToVerticalOffset(nextOffset);
        e.Handled = true;
    }

    private bool ShouldEmbeddedTextBoxHandleWheel(MouseWheelEventArgs e)
    {
        DependencyObject? current = e.OriginalSource as DependencyObject;
        while (current is not null && !ReferenceEquals(current, LeftContentScroll))
        {
            if (current is TextBox textBox)
            {
                if (textBox.VerticalScrollBarVisibility == ScrollBarVisibility.Disabled
                    || textBox.Template?.FindName("PART_ContentHost", textBox) is not ScrollViewer inner
                    || inner.ScrollableHeight <= 0)
                {
                    return false;
                }

                return e.Delta > 0
                    ? inner.VerticalOffset > 0
                    : e.Delta < 0 && inner.VerticalOffset < inner.ScrollableHeight;
            }

            current = current is Visual
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    private void CompactDetailsButton_Click(object sender, RoutedEventArgs e)
    {
        _showDetailsInCompactMode = !_showDetailsInCompactMode;
        ApplyResponsiveLayout();
    }

    /// <summary>
    /// The host shell may be as narrow as its minimum window width. In compact mode the right
    /// details column is reached through a toggle button; the conversation column stays wide
    /// enough to be usable. Wide layouts keep all three columns visible.
    /// </summary>
    private void ApplyResponsiveLayout()
    {
        if (LeftColumn is null || RightColumn is null || LeftPanel is null || RightPanel is null)
        {
            return;
        }

        var compact = ActualWidth > 0 && ActualWidth < 1080;
        if (!compact)
        {
            _showDetailsInCompactMode = false;
            LeftColumn.Width = new GridLength(320);
            LeftGap.Width = new GridLength(12);
            RightGap.Width = new GridLength(12);
            RightColumn.Width = new GridLength(340);
            LeftPanel.Visibility = Visibility.Visible;
            RightPanel.Visibility = Visibility.Visible;
            CompactDetailsButton.Visibility = Visibility.Collapsed;
            return;
        }

        CompactDetailsButton.Visibility = Visibility.Visible;
        if (_showDetailsInCompactMode)
        {
            LeftColumn.Width = new GridLength(0);
            LeftGap.Width = new GridLength(0);
            RightGap.Width = new GridLength(12);
            RightColumn.Width = new GridLength(320);
            LeftPanel.Visibility = Visibility.Collapsed;
            RightPanel.Visibility = Visibility.Visible;
            CompactDetailsButton.Content = "返回任务列表";
        }
        else
        {
            LeftColumn.Width = new GridLength(296);
            LeftGap.Width = new GridLength(12);
            RightGap.Width = new GridLength(0);
            RightColumn.Width = new GridLength(0);
            LeftPanel.Visibility = Visibility.Visible;
            RightPanel.Visibility = Visibility.Collapsed;
            CompactDetailsButton.Content = "显示任务详情";
        }
    }
}
