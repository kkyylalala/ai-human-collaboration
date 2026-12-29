using System.Windows;
using System.Windows.Controls;
using AI.HumanCollaboration.Wpf.ViewModels;

namespace AI.HumanCollaboration.Wpf.Controls;

/// <summary>Compact embeddable panel for a single task bound by TaskId (for a business page).</summary>
public partial class AiTaskPanelControl : UserControl
{
    public static readonly DependencyProperty TaskIdProperty = DependencyProperty.Register(
        nameof(TaskId), typeof(Guid?), typeof(AiTaskPanelControl), new PropertyMetadata(null, OnTaskIdChanged));

    public static readonly DependencyProperty IsDarkThemeProperty = DependencyProperty.Register(
        nameof(IsDarkTheme), typeof(bool), typeof(AiTaskPanelControl), new PropertyMetadata(false, OnThemeChanged));

    private ResourceDictionary? _themeDictionary;

    public AiTaskPanelControl()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        ApplyTheme(IsDarkTheme);
    }

    public AiTaskPanelControl(AiWorkspaceViewModel viewModel) : this()
    {
        DataContext = viewModel;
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

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is AiWorkspaceViewModel viewModel)
        {
            try
            {
                await viewModel.InitializeAsync(TaskId);
            }
            catch (Exception exception)
            {
                System.Diagnostics.Debug.WriteLine($"AI task panel initialization failed: {exception.Message}");
            }
        }
    }

    private static void OnTaskIdChanged(DependencyObject dependencyObject, DependencyPropertyChangedEventArgs e)
    {
        if (dependencyObject is AiTaskPanelControl control && control.IsLoaded && control.DataContext is AiWorkspaceViewModel viewModel)
        {
            _ = viewModel.SelectTaskByIdAsync(e.NewValue as Guid?);
        }
    }

    private static void OnThemeChanged(DependencyObject dependencyObject, DependencyPropertyChangedEventArgs e)
    {
        if (dependencyObject is AiTaskPanelControl control)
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
}
