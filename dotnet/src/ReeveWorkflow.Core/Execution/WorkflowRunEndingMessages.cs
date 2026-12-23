namespace ReeveWorkflow.Core.Execution;

internal static class WorkflowRunEndingMessages
{
    internal const string Cancelled = "Workflow execution was cancelled.";

    internal static string TimedOut(int? timeoutSeconds) => $"Workflow execution timed out after {timeoutSeconds} seconds.";
}
