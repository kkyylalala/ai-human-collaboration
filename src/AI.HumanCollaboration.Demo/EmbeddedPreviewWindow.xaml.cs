using System.Windows;
using AI.HumanCollaboration.Wpf.ViewModels;

namespace AI.HumanCollaboration.Demo;

/// <summary>Demo host for the reusable single-task panel (set AI_HUMAN_COLLAB_EMBED_TASK_ID to open).</summary>
public partial class EmbeddedPreviewWindow : Window
{
#if DEBUG
    private UiDebugCapture? _capture;
#endif

    public EmbeddedPreviewWindow(AiWorkspaceViewModel viewModel, Guid taskId)
    {
        InitializeComponent();
        DataContext = viewModel;
        Panel.TaskId = taskId;
        Closed += (_, _) =>
        {
#if DEBUG
            _capture?.Dispose();
#endif
            viewModel.Dispose();
        };
#if DEBUG
        Loaded += (_, _) => _capture ??= UiDebugCapture.Attach(Panel, App.DataDirectory);
#endif
    }
}
