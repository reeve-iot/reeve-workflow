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

/// <summary>What a block that may wait answers: <see cref="Done"/> with its outputs, or <see cref="Wait"/> for the run to hold.</summary>
[Experimental("RWMACHINE001")]
public abstract record WorkflowLeafAnswer
{
    private WorkflowLeafAnswer()
    {
    }

    /// <summary>The block finished and has its outputs.</summary>
    public static WorkflowLeafAnswer Done(IReadOnlyDictionary<string, object?> outputs) => new DoneAnswer(outputs);

    /// <summary>The block asks the run to wait for <paramref name="request"/>.</summary>
    public static WorkflowLeafAnswer Wait(WorkflowWait request) => new WaitAnswer(request);

    /// <summary>The block finished and has its outputs.</summary>
    public sealed record DoneAnswer(IReadOnlyDictionary<string, object?> Outputs) : WorkflowLeafAnswer;

    /// <summary>The block asks the run to wait for <see cref="Request"/>.</summary>
    public sealed record WaitAnswer(WorkflowWait Request) : WorkflowLeafAnswer;
}
