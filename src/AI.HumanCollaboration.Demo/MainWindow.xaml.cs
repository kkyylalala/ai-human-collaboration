using System.Windows;
using AI.HumanCollaboration.Wpf.ViewModels;

namespace AI.HumanCollaboration.Demo;

public partial class MainWindow : Window
{
#if DEBUG
    private UiDebugCapture? _capture;
#endif

    public MainWindow(AiWorkspaceViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        Workspace.Attach(viewModel);
        Closed += (_, _) =>
        {
#if DEBUG
            _capture?.Dispose();
#endif
            viewModel.Dispose();
        };
#if DEBUG
        Loaded += (_, _) => _capture ??= UiDebugCapture.Attach(Workspace, App.DataDirectory);
#endif
    }
}
