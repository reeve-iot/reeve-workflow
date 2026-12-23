namespace ReeveWorkflow.Core.Execution;

/// <summary>The limit on workflow calls that a start and a call are held to.</summary>
public static class WorkflowRunAdmission
{
    /// <summary>The most runs that may call down to one run.</summary>
    public const int MaxWorkflowCallDepth = 10;
}
