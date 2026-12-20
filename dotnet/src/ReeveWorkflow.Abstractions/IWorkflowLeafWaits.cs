using System.Diagnostics.CodeAnalysis;

namespace ReeveWorkflow.Abstractions;

/// <summary>Implemented by the plugin of a block that may ask the run to wait. The machine core calls <see cref="ExecuteOrWaitAsync"/> and never
/// <see cref="IWorkflowBlockPlugin.ExecuteAsync"/>; the 1.x executor keeps calling <c>ExecuteAsync</c>, which keeps throwing its suspend exception.</summary>
[Experimental("RWMACHINE001")]
public interface IWorkflowLeafWaits
{
    /// <summary>Runs the block, or answers the wait the run should hold instead.</summary>
    Task<WorkflowLeafAnswer> ExecuteOrWaitAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken);
}

/// <summary>What a block that may wait answers.</summary>
[Experimental("RWMACHINE001")]
public abstract record WorkflowLeafAnswer
{
    private protected WorkflowLeafAnswer()
    {
    }
}

/// <summary>The block finished and has its outputs.</summary>
[Experimental("RWMACHINE001")]
public sealed record WorkflowLeafDone(IReadOnlyDictionary<string, object?> Outputs) : WorkflowLeafAnswer;

/// <summary>The block asks the run to wait for <paramref name="Wait"/>.</summary>
[Experimental("RWMACHINE001")]
public sealed record WorkflowLeafWaits(WorkflowWait Wait) : WorkflowLeafAnswer;
