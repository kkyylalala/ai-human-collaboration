using AI.HumanCollaboration.Abstractions.Contracts;
using AI.HumanCollaboration.Abstractions.Models;
using AI.HumanCollaboration.Examples.Executors;
using AI.HumanCollaboration.Examples.ModelProviders;
using AI.HumanCollaboration.Examples.TaskDefinitions;
using AI.HumanCollaboration.Examples.Tools;
using AI.HumanCollaboration.Infrastructure;
using AI.HumanCollaboration.Infrastructure.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AI.HumanCollaboration.Examples;

public sealed class ExampleRegistrar
{
    private readonly ITaskDefinitionCatalog _definitions;
    private readonly ITaskExecutorRegistry _executors;
    private readonly IToolRegistry _tools;
    private readonly IEnumerable<ITaskExecutor> _executorServices;
    private readonly IEnumerable<ITool> _toolServices;

    public ExampleRegistrar(
        ITaskDefinitionCatalog definitions,
        ITaskExecutorRegistry executors,
        IToolRegistry tools,
        IEnumerable<ITaskExecutor> executorServices,
        IEnumerable<ITool> toolServices)
    {
        _definitions = definitions;
        _executors = executors;
        _tools = tools;
        _executorServices = executorServices;
        _toolServices = toolServices;
    }

    /// <summary>Registers the sample definitions, tools and executors. Call before IAiEngineRuntime.InitializeAsync.</summary>
    public Task RegisterAsync(CancellationToken cancellationToken = default)
    {
        foreach (var definition in BuiltInTaskDefinitions.All())
        {
            _definitions.Register(definition);
        }

        foreach (var tool in _toolServices)
        {
            _tools.Register(tool);
        }

        foreach (var executor in _executorServices)
        {
            _executors.Register(executor);
        }

        return Task.CompletedTask;
    }
}

public static class ExamplesServiceCollectionExtensions
{
    public static IServiceCollection AddAIHumanCollaborationExamples(
        this IServiceCollection services,
        Action<DocumentToolOptions>? configureDocumentTool = null)
    {
        services.AddSingleton(_ =>
        {
            var options = new DocumentToolOptions();
            configureDocumentTool?.Invoke(options);
            if (options.AllowedRoots.Count == 0)
            {
                options.AllowedRoots.Add(AppContext.BaseDirectory);
                options.AllowedRoots.Add(Environment.CurrentDirectory);
            }

            return options;
        });
        services.AddSingleton<ITool, DocumentReaderTool>();
        services.AddSingleton<ITool, SimulinkAdapterTool>();
        services.AddSingleton<ITaskExecutor, RequirementImportExecutor>();
        services.AddSingleton<ITaskExecutor, AiModelingExecutor>();
        services.AddSingleton<IModelProviderResolver>(sp =>
            new DemoModelProviderResolver(
                sp.GetRequiredService<AiCollaborationOptions>(),
                sp.GetService<ILoggerFactory>()));
        services.AddSingleton<ExampleRegistrar>();
        return services;
    }
}
