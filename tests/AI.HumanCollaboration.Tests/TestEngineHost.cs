using System.Text.Json;
using AI.HumanCollaboration.Abstractions.Common;
using AI.HumanCollaboration.Abstractions.Contracts;
using AI.HumanCollaboration.Abstractions.Models;
using AI.HumanCollaboration.Examples;
using AI.HumanCollaboration.Examples.TaskDefinitions;
using AI.HumanCollaboration.Infrastructure;
using AI.HumanCollaboration.Infrastructure.Configuration;
using AI.HumanCollaboration.ModelProviders.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AI.HumanCollaboration.Tests;

internal sealed class TestEngineHost : IAsyncDisposable
{
    private ServiceProvider _provider;
    private readonly bool _ownsDirectory;
    private readonly string _cleanupDirectory;

    private TestEngineHost(string cleanupDirectory, string root, AppPathsLike paths, ServiceProvider provider, AiCollaborationOptions options, bool ownsDirectory, Action<IServiceCollection>? configureServices = null)
    {
        _cleanupDirectory = cleanupDirectory;
        Root = root;
        Paths = paths;
        _provider = provider;
        Options = options;
        _ownsDirectory = ownsDirectory;
        _configureServices = configureServices;
    }

    public string Root { get; }
    public AppPathsLike Paths { get; }
    public AiCollaborationOptions Options { get; }
    public ServiceProvider Provider => _provider;

    public static async Task<TestEngineHost> CreateAsync(
        IModelProviderResolver? resolverOverride = null,
        Action<AiCollaborationOptions>? configureOptions = null,
        Action<IServiceCollection>? configureServices = null)
    {
        var root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "AI.HumanCollaboration.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var repoRoot = FindRepositoryRoot();
        var samples = System.IO.Path.Combine(root, "samples");
        Directory.CreateDirectory(samples);
        File.Copy(System.IO.Path.Combine(repoRoot, "samples", "requirements-input.docx"), System.IO.Path.Combine(samples, "requirements-input.docx"), overwrite: true);
        var options = new AiCollaborationOptions
        {
            DatabasePath = System.IO.Path.Combine(root, "ai-collaboration.db"),
            ArtifactRoot = System.IO.Path.Combine(root, "artifacts"),
            ModelProfiles = new ModelProfilesOptions
            {
                DefaultProfileName = "offline",
                Profiles = new Dictionary<string, ModelProfileOptions>(StringComparer.OrdinalIgnoreCase)
                {
                    ["offline"] = new ModelProfileOptions
                    {
                        Provider = "scripted-demo",
                        Model = "scripted-demo",
                        Temperature = 0,
                        MaxTokens = 2048,
                        TimeoutSeconds = 30,
                    },
                },
            },
        };
        configureOptions?.Invoke(options);
        var paths = new AppPathsLike(root);
        var provider = await BuildProviderAsync(options, root, resolverOverride, configureServices).ConfigureAwait(false);
        return new TestEngineHost(root, root, paths, provider, options, ownsDirectory: true, configureServices);
    }

    public T Get<T>() where T : notnull => _provider.GetRequiredService<T>();

    public async Task ReopenAsync()
    {
        await _provider.DisposeAsync().ConfigureAwait(false);
        _provider = await BuildProviderAsync(Options, Root, _resolverOverride, _configureServices).ConfigureAwait(false);
    }

    private IModelProviderResolver? _resolverOverride;
    private readonly Action<IServiceCollection>? _configureServices;

    public void SetResolverOverride(IModelProviderResolver resolver) => _resolverOverride = resolver;

    public string CreateFile(string relativePath, string content)
    {
        var full = System.IO.Path.Combine(Root, relativePath.Replace('/', System.IO.Path.DirectorySeparatorChar));
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        return full;
    }

    public static JsonElement RequirementInput(string? filePath = "samples/requirements-input.docx", string? instructions = null) =>
        JsonSerializer.SerializeToElement(new
        {
            filePath = filePath ?? "samples/requirements-input.docx",
            projectContext = "VCU 电池热管理测试上下文",
            instructions = instructions ?? "测试需求导入场景",
        }, JsonDefaults.Options);

    public static JsonElement ModelingInput(string? modelName = "BatteryThermalController") =>
        JsonSerializer.SerializeToElement(new
        {
            requirements = new[]
            {
                new { id = "REQ-001", title = "电池冷却请求", description = "温度超过阈值时请求冷却并限速。" },
                new { id = "REQ-002", title = "故障降级", description = "泵反馈无效时进入安全状态。" },
            },
            modelingStandard = "分层清晰、可测试；接口和单位需明确。",
            expectedModelName = modelName ?? "BatteryThermalController",
        }, JsonDefaults.Options);

    public static async Task<TestEngineHost> CreateWithResolverAsync(IModelProviderResolver resolver)
    {
        var host = await CreateAsync().ConfigureAwait(false);
        host.SetResolverOverride(resolver);
        await host.ReopenAsync().ConfigureAwait(false);
        return host;
    }

    public async ValueTask DisposeAsync()
    {
        await _provider.DisposeAsync().ConfigureAwait(false);
        if (!_ownsDirectory)
        {
            return;
        }

        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (Directory.Exists(_cleanupDirectory))
                {
                    Directory.Delete(_cleanupDirectory, recursive: true);
                }

                return;
            }
            catch (IOException)
            {
                await Task.Delay(80).ConfigureAwait(false);
            }
            catch (UnauthorizedAccessException)
            {
                await Task.Delay(80).ConfigureAwait(false);
            }
        }
    }

    private static async Task<ServiceProvider> BuildProviderAsync(
        AiCollaborationOptions options,
        string root,
        IModelProviderResolver? resolverOverride,
        Action<IServiceCollection>? configureServices)
    {
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Warning));
        services.AddAIHumanCollaboration(options);
        services.AddAIHumanCollaborationExamples(document =>
        {
            document.AllowedRoots.Add(root);
            document.AllowedRoots.Add(System.IO.Path.Combine(root, "samples"));
        });
        if (resolverOverride is not null)
        {
            services.AddSingleton<IModelProviderResolver>(resolverOverride);
        }

        configureServices?.Invoke(services);

        var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        await provider.GetRequiredService<ExampleRegistrar>().RegisterAsync().ConfigureAwait(false);
        await provider.GetRequiredService<IAiEngineRuntime>().InitializeAsync().ConfigureAwait(false);
        return provider;
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(System.IO.Path.Combine(directory.FullName, "AI.HumanCollaboration.sln")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("无法定位 AI.HumanCollaboration.sln，测试需要仓库 samples 目录。");
    }
}

/// <summary>Small path holder used by tests without coupling to the production AppPaths type.</summary>
internal sealed record AppPathsLike(string Root);
