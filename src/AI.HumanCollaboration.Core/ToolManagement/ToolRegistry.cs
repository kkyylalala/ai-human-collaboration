using AI.HumanCollaboration.Abstractions.Contracts;
using AI.HumanCollaboration.Abstractions.Models;

namespace AI.HumanCollaboration.Core.ToolManagement;

public sealed class ToolRegistry : IToolRegistry
{
    private readonly object _sync = new();
    private readonly Dictionary<string, ITool> _tools = new(StringComparer.OrdinalIgnoreCase);

    public void Register(ITool tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        if (string.IsNullOrWhiteSpace(tool.ToolId))
        {
            throw new ArgumentException("ToolId 不能为空。", nameof(tool));
        }

        lock (_sync)
        {
            _tools[tool.ToolId] = tool;
        }
    }

    public bool Unregister(string toolId)
    {
        lock (_sync)
        {
            return _tools.Remove(toolId);
        }
    }

    public ITool? Find(string toolId)
    {
        lock (_sync)
        {
            return _tools.TryGetValue(toolId, out var tool) ? tool : null;
        }
    }

    public IReadOnlyList<ITool> List()
    {
        lock (_sync)
        {
            return _tools.Values.OrderBy(tool => tool.ToolId).ToArray();
        }
    }
}
