namespace ReeveWorkflow.Abstractions;

/// <summary>Thrown by <see cref="IWorkflowBlockPlugin.ExecuteAsync"/> of a block that the machine drives without calling it: a container or
/// a call, which it lowers into the program, or a block that waits through <see cref="IWorkflowLeafWaits"/>.</summary>
public sealed class WorkflowBlockNotExecutableException(string blockTypeId)
    : InvalidOperationException($"Block '{blockTypeId}' is not executed through ExecuteAsync: the machine drives it itself.")
{
    /// <summary>The block type that was asked to execute.</summary>
    public string BlockTypeId { get; } = blockTypeId;
}
