using ReeveWorkflow.Abstractions;

namespace ReeveWorkflow.Core.Execution;

/// <summary>A node's outputs were larger than <see cref="WorkflowGraphExecutorOptions.MaxNodeOutputBytes"/>.</summary>
public sealed class WorkflowNodeOutputTooLargeException(string nodeId, long limitBytes)
    : Exception($"{WorkflowErrorCodes.BlockOutputTooLarge}: the outputs of node '{nodeId}' are larger than the {limitBytes}-byte limit on one node's outputs."),
        IWorkflowCodedException
{
    /// <summary>Always <see cref="WorkflowErrorCodes.BlockOutputTooLarge"/>.</summary>
    public string Code => WorkflowErrorCodes.BlockOutputTooLarge;

    /// <summary>The node whose outputs were too large.</summary>
    public string NodeId { get; } = nodeId;

    /// <summary>The limit they broke, in bytes.</summary>
    public long LimitBytes { get; } = limitBytes;
}
