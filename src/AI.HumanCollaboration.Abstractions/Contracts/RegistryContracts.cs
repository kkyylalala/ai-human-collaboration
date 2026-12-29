using AI.HumanCollaboration.Abstractions.Models;

namespace AI.HumanCollaboration.Abstractions.Contracts;

public interface IToolRegistry
{
    void Register(ITool tool);
    bool Unregister(string toolId);
    ITool? Find(string toolId);
    IReadOnlyList<ITool> List();
}
