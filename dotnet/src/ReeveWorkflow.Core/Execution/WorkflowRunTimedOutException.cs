namespace ReeveWorkflow.Core.Execution;

/// <summary>Thrown to the caller of a run that the workflow's own timeout stopped.</summary>
/// <remarks>It is an <see cref="OperationCanceledException"/> because the timeout stops the run by cancelling it, and
/// callers that handle a cancelled run keep doing so. The caller's own cancellation is never reported with this type,
/// so a caller can tell a run that timed out from a request that was aborted.</remarks>
public sealed class WorkflowRunTimedOutException : OperationCanceledException
{
    public WorkflowRunTimedOutException(Guid workflowId, int? timeoutSeconds, Exception? innerException = null)
        : base(BuildMessage(timeoutSeconds), innerException)
    {
        WorkflowId = workflowId;
        TimeoutSeconds = timeoutSeconds;
    }

    public Guid WorkflowId { get; }

    public int? TimeoutSeconds { get; }

    private static string BuildMessage(int? timeoutSeconds) => $"Workflow execution timed out after {timeoutSeconds} seconds.";
}
