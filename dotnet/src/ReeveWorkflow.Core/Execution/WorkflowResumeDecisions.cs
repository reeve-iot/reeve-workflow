namespace ReeveWorkflow.Core.Execution;

/// <summary>The keys and values a woken wait reads to say why it woke.</summary>
public static class WorkflowResumeDecisions
{
    /// <summary>The key of a wake's outcome that says why the run woke.</summary>
    public const string ResumeReasonKey = "_resumeReason";

    /// <summary>The key the wait block itself writes. Its one interesting value is the timeout.</summary>
    public const string OutcomeKey = "outcome";

    /// <summary>The outcome value that means the wait expired rather than being satisfied.</summary>
    public const string TimedOutOutcome = "timed_out";

    internal const string LastEvaluationKey = "lastEvaluation";

    internal const string TriggerReason = "trigger";
    internal const string HelperChangeReason = "helper_change";
    internal const string PollReason = "poll";
    internal const string TimeoutReason = "timeout";
    internal const string SleepReason = "sleep";
}
