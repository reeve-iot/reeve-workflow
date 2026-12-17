namespace ReeveWorkflow.Core.Execution;

/// <summary>Thrown to the caller of a run that something other than the caller cancelled while it ran: its state row was
/// cancelled in the store, or its workflow was forgotten.</summary>
/// <remarks>The caller's own cancellation is never reported with this type, so a caller can tell a run that was stopped
/// elsewhere from a request that was aborted. Like <see cref="WorkflowSupersededException"/> it is an
/// <see cref="OperationCanceledException"/>, so code that handles a cancelled run keeps handling it.</remarks>
public sealed class WorkflowRunCancelledException : OperationCanceledException
{
    public WorkflowRunCancelledException(Guid workflowId, Guid? stateExecutionId, Exception? innerException = null)
        : base(BuildMessage(workflowId), innerException)
    {
        WorkflowId = workflowId;
        StateExecutionId = stateExecutionId;
    }

    public Guid WorkflowId { get; }

    /// <summary>The run's state row, or null when the host keeps none.</summary>
    public Guid? StateExecutionId { get; }

    private static string BuildMessage(Guid workflowId) =>
        $"Workflow '{workflowId}' run was cancelled by something other than its caller while it was running.";
}
