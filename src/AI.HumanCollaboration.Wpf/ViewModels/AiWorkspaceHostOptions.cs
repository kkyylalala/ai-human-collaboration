using AI.HumanCollaboration.Abstractions.Models;

namespace AI.HumanCollaboration.Wpf.ViewModels;

/// <summary>
/// Optional host integration profile. The standalone Demo uses all defaults; an embedding app
/// can scope the task list, disable its own built-in creation form and hide Demo-only chrome.
/// </summary>
public sealed class AiWorkspaceHostOptions
{
    /// <summary>Allows the built-in create command. Embedding apps may enforce their own creation service.</summary>
    public bool AllowCreate { get; init; } = true;
    public bool ShowBuiltInCreatePanel { get; init; } = true;
    public bool ShowThemeToggle { get; init; } = true;
    public string HeaderTitle { get; init; } = "AI 人机协同工作区";
    public string HeaderSubtitle { get; init; } = "任务持续运行 · 人机交互 · 可恢复上下文";

    /// <summary>Optional fixed task scope applied to every query (combined with search and status).</summary>
    public TaskQuery? Scope { get; init; }
}
