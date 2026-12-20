using ReeveWorkflow.Abstractions;

namespace ReeveWorkflow.Machine.Tests.Core;

internal sealed class ProbeBlock(List<(string Node, Guid User, Guid Execution)> seen) : IWorkflowBlockFactory, IWorkflowBlockPlugin
{
    public const string Id = "probe";

    public string BlockTypeId => Id;
    public string DisplayName => "Probe";
    public string Description => "";
    public string Category => "test";
    public bool IsIdempotent => true;
    public IReadOnlyCollection<BlockPortDefinition> Inputs => [new("In", "In", PortValueType.String, false)];
    public IReadOnlyCollection<BlockPortDefinition> Outputs => [new("Out", "Out", PortValueType.String, false)];

    public IWorkflowBlockPlugin Create() => this;

    public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        seen.Add((context.NodeId!, context.UserId, context.ExecutionId));
        return Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?> { ["Out"] = "probed" });
    }
}
