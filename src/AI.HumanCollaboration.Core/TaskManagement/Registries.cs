using AI.HumanCollaboration.Abstractions.Common;
using AI.HumanCollaboration.Abstractions.Contracts;
using AI.HumanCollaboration.Abstractions.Models;

namespace AI.HumanCollaboration.Core.TaskManagement;

public sealed class TaskDefinitionCatalog : ITaskDefinitionCatalog
{
    private readonly object _sync = new();
    private readonly Dictionary<(string Id, string Version), TaskDefinition> _definitions = new();

    public void Register(TaskDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (string.IsNullOrWhiteSpace(definition.DefinitionId) || string.IsNullOrWhiteSpace(definition.TaskType)
            || string.IsNullOrWhiteSpace(definition.Version))
        {
            throw new TaskDefinitionException("任务定义必须包含 DefinitionId、TaskType 与 Version。");
        }

        lock (_sync)
        {
            _definitions[(definition.DefinitionId, definition.Version)] = definition;
        }
    }

    public TaskDefinition? Get(string definitionId, string? version = null)
    {
        lock (_sync)
        {
            if (!string.IsNullOrWhiteSpace(version))
            {
                return _definitions.TryGetValue((definitionId, version), out var exact) ? exact : null;
            }

            return _definitions.Values
                .Where(definition => definition.DefinitionId == definitionId && definition.Enabled)
                .OrderByDescending(definition => ParseVersion(definition.Version))
                .FirstOrDefault();
        }
    }

    public TaskDefinition? FindLatestForType(string taskType)
    {
        lock (_sync)
        {
            return _definitions.Values
                .Where(definition => definition.TaskType == taskType && definition.Enabled)
                .OrderByDescending(definition => ParseVersion(definition.Version))
                .FirstOrDefault();
        }
    }

    public IReadOnlyList<TaskDefinition> List()
    {
        lock (_sync)
        {
            return _definitions.Values.OrderBy(definition => definition.TaskType).ThenBy(definition => ParseVersion(definition.Version)).ToArray();
        }
    }

    private static Version ParseVersion(string version) =>
        Version.TryParse(version.Split('-')[0], out var parsed) ? parsed : new Version(0, 0);
}

public sealed class TaskExecutorRegistry : ITaskExecutorRegistry
{
    private readonly object _sync = new();
    private readonly Dictionary<string, ITaskExecutor> _executors = new(StringComparer.OrdinalIgnoreCase);

    public void Register(ITaskExecutor executor)
    {
        ArgumentNullException.ThrowIfNull(executor);
        if (string.IsNullOrWhiteSpace(executor.TaskType))
        {
            throw new TaskDefinitionException("执行器的 TaskType 不能为空。");
        }

        lock (_sync)
        {
            _executors[executor.TaskType] = executor;
        }
    }

    public bool Unregister(string taskType)
    {
        lock (_sync)
        {
            return _executors.Remove(taskType);
        }
    }

    public ITaskExecutor? Find(string taskType)
    {
        lock (_sync)
        {
            return _executors.TryGetValue(taskType, out var executor) ? executor : null;
        }
    }

    public IReadOnlyList<ITaskExecutor> List()
    {
        lock (_sync)
        {
            return _executors.Values.ToArray();
        }
    }
}
