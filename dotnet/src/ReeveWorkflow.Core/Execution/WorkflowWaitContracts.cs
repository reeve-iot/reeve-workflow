namespace ReeveWorkflow.Core.Execution;

/// <summary>The values a wait's outcome (<c>outcome</c>) takes.</summary>
public static class WorkflowWaitOutcomes
{
    /// <summary>What it was waiting for happened.</summary>
    public const string Satisfied = "satisfied";

    /// <summary>It did not happen before the block's timeout.</summary>
    public const string TimedOut = "timed_out";
}
