using AI.HumanCollaboration.Abstractions.Contracts;
using AI.HumanCollaboration.Abstractions.Models;
using AI.HumanCollaboration.Core.TaskExecution;
using AI.HumanCollaboration.Core.TaskManagement;
using AI.HumanCollaboration.Core.ToolManagement;
using AI.HumanCollaboration.Infrastructure.Configuration;
using AI.HumanCollaboration.Infrastructure.Persistence;
using AI.HumanCollaboration.Infrastructure.Storage;
using AI.HumanCollaboration.ModelProviders.OpenAI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace AI.HumanCollaboration.Infrastructure;

public static class DependencyInjection
{
    public const string ConfigurationSectionName = "AIHumanCollaboration";

    public static AiCollaborationOptions ReadOptions(IConfiguration configuration, string sectionName = ConfigurationSectionName)
    {
        var options = new AiCollaborationOptions();
        configuration.GetSection(sectionName).Bind(options);
        options.ModelProfiles.Profiles = new Dictionary<string, ModelProviders.Configuration.ModelProfileOptions>(
            options.ModelProfiles.Profiles ?? new(),
            StringComparer.OrdinalIgnoreCase);
        return options;
    }

    /// <summary>
    /// Registers the engine as singleton services. Persistence is resolved through ITaskStore and
    /// IArtifactStorage; callers may register a replacement before or replace a registration in tests.
    /// </summary>
    public static IServiceCollection AddAIHumanCollaboration(
        this IServiceCollection services,
        AiCollaborationOptions options,
        Action<ILoggingBuilder>? configureLogging = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        services.AddSingleton(options);
        services.AddSingleton<ITaskStore>(_ => new SqliteTaskStore(options.DatabasePath));
        services.AddSingleton<IArtifactStorage>(_ => new LocalArtifactStorage(options.ArtifactRoot));
        services.AddSingleton<ITaskDefinitionCatalog, TaskDefinitionCatalog>();
        services.AddSingleton<ITaskExecutorRegistry, TaskExecutorRegistry>();
        services.AddSingleton<IToolRegistry, ToolRegistry>();
        services.AddSingleton<ITaskEventBus, TaskEventBus>();
        services.AddSingleton<ITaskCreationPolicy, AllowAllTaskCreationPolicy>();
        services.AddSingleton<IModelProviderResolver>(sp =>
            new ModelProviderRegistry(options.ModelProfiles, loggerFactory: sp.GetService<ILoggerFactory>()));
        services.AddSingleton<TaskEngine>();
        services.AddSingleton<ITaskManager>(sp => sp.GetRequiredService<TaskEngine>());
        services.AddSingleton<IInteractionService>(sp => sp.GetRequiredService<TaskEngine>());
        services.AddSingleton<IAiEngineRuntime>(sp => sp.GetRequiredService<TaskEngine>());
        services.AddSingleton<ITaskModelSwitchService>(sp => sp.GetRequiredService<TaskEngine>());
        if (configureLogging is not null)
        {
            services.AddLogging(configureLogging);
        }
        else
        {
            services.AddLogging();
        }

        return services;
    }

    public static IServiceCollection AddAIHumanCollaboration(
        this IServiceCollection services,
        IConfiguration configuration,
        Action<ILoggingBuilder>? configureLogging = null,
        Action<AiCollaborationOptions>? configure = null)
    {
        var options = ReadOptions(configuration);
        configure?.Invoke(options);
        return services.AddAIHumanCollaboration(options, configureLogging);
    }

    /// <summary>Registers a custom tool after engine registration (used by Demo/Examples).</summary>
    public static IServiceCollection AddAiTool<TTool>(this IServiceCollection services)
        where TTool : class, ITool
    {
        services.AddSingleton<ITool, TTool>();
        return services;
    }
}
