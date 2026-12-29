using System.IO;
using System.Windows;
using AI.HumanCollaboration.Abstractions.Contracts;
using AI.HumanCollaboration.Examples;
using AI.HumanCollaboration.Examples.Tools;
using AI.HumanCollaboration.Infrastructure;
using AI.HumanCollaboration.Infrastructure.Logging;
using AI.HumanCollaboration.Wpf.ViewModels;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AI.HumanCollaboration.Demo;

public partial class App : Application
{
    private ServiceProvider? _provider;
    public static string DataDirectory { get; private set; } = string.Empty;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        try
        {
            var baseDirectory = AppContext.BaseDirectory;
            var dataDirectory = Environment.GetEnvironmentVariable("AI_HUMAN_COLLAB_DATA_DIR");
            if (string.IsNullOrWhiteSpace(dataDirectory))
            {
                dataDirectory = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "AI.HumanCollaboration.Demo");
            }

            Directory.CreateDirectory(dataDirectory);
            DataDirectory = dataDirectory;
            var configuration = new ConfigurationBuilder()
                .SetBasePath(baseDirectory)
                .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
                .AddEnvironmentVariables(prefix: "AIHUMAN_")
                .Build();
            var options = DependencyInjection.ReadOptions(configuration);
            options.DatabasePath = Path.Combine(dataDirectory, "ai-human-collaboration.db");
            options.ArtifactRoot = Path.Combine(dataDirectory, "artifacts");
            var profileOverride = Environment.GetEnvironmentVariable("AI_HUMAN_COLLAB_MODEL_PROFILE");
            if (!string.IsNullOrWhiteSpace(profileOverride) && options.ModelProfiles.Profiles.ContainsKey(profileOverride!))
            {
                options.ModelProfiles.DefaultProfileName = profileOverride!;
            }

            var sampleDirectory = Path.Combine(baseDirectory, "samples");
            var services = new ServiceCollection();
            services.AddAIHumanCollaboration(options, logging =>
            {
                logging.SetMinimumLevel(LogLevel.Information);
                logging.AddAiFileLogger(Path.Combine(dataDirectory, "logs"));
            });
            services.AddAIHumanCollaborationExamples(document =>
            {
                document.AllowedRoots.Add(sampleDirectory);
                document.AllowedRoots.Add(baseDirectory);
                document.AllowedRoots.Add(Environment.CurrentDirectory);
            });
            services.AddSingleton<AiWorkspaceViewModel>();
            services.AddSingleton<MainWindow>();
            _provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

            // Register definitions/tools/executors before the runtime persists definitions and opens the UI.
            await _provider.GetRequiredService<ExampleRegistrar>().RegisterAsync();
            await _provider.GetRequiredService<IAiEngineRuntime>().InitializeAsync();
            await _provider.GetRequiredService<ITaskManager>().RecoverAsync();

            var viewModel = _provider.GetRequiredService<AiWorkspaceViewModel>();
            var embedValue = Environment.GetEnvironmentVariable("AI_HUMAN_COLLAB_EMBED_TASK_ID");
            if (Guid.TryParse(embedValue, out var embedTaskId))
            {
                var embeddedWindow = new EmbeddedPreviewWindow(viewModel, embedTaskId);
                MainWindow = embeddedWindow;
                embeddedWindow.Show();
            }
            else
            {
                var window = _provider.GetRequiredService<MainWindow>();
                MainWindow = window;
                window.Show();
            }
        }
        catch (Exception exception)
        {
            MessageBox.Show($"Demo 启动失败：{exception.Message}", "AI.HumanCollaboration Demo", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _provider?.Dispose();
        base.OnExit(e);
    }
}
