namespace ReeveWorkflow.Core.Execution;

/// <summary>The values a wait's outcome (<c>outcome</c>) takes.</summary>
public static class WorkflowWaitOutcomes
{
    /// <summary>What it was waiting for happened.</summary>
    public const string Satisfied = "satisfied";

    /// <summary>It did not happen before the block's timeout.</summary>
    public const string TimedOut = "timed_out";

    /// <summary>The condition threw: the outcome's <c>error</c> fails the resumed node through its policy.</summary>
    public const string Faulted = "faulted";

    /// <summary>The pinned version could not be compiled or the wait's data could not be read: the run is abandoned.</summary>
    public const string Unevaluable = "unevaluable";
}
