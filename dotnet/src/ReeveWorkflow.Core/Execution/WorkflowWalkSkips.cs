
namespace ReeveWorkflow.Core.Execution;

internal sealed class WorkflowWalkSkips
{
    private readonly HashSet<string> skipped = [];

    public bool Caught { get; private set; }

    public bool Contains(string nodeId) => skipped.Contains(nodeId);

    public void SkipDownstreamOf(CompiledWalk walk, string nodeId)
    {
        Caught = true;
        foreach (var downstreamId in walk.Downstream(nodeId))
            skipped.Add(downstreamId);
    }
}
