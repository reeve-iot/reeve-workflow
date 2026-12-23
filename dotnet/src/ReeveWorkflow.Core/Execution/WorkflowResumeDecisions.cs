namespace ReeveWorkflow.Core.Execution;

/// <summary>The keys and values the machine writes into a wait's outcome, which <c>IWorkflowResumedOutputs</c> reads.</summary>
public static class WorkflowResumeDecisions
{
    /// <summary>The key that says why the run woke.</summary>
    public const string ResumeReasonKey = "_resumeReason";

    /// <summary>The key that says how the wait ended, one of <see cref="WorkflowWaitOutcomes"/>.</summary>
    public const string OutcomeKey = "outcome";

    /// <summary>The <see cref="OutcomeKey"/> value of a wait that ran out of time.</summary>
    public const string TimedOutOutcome = "timed_out";

    /// <summary>The key that holds the answer of the condition of a wait that is checked again.</summary>
    public const string LastEvaluationKey = "lastEvaluation";

    /// <summary>The <see cref="ResumeReasonKey"/> value of a delivery to a trigger wait.</summary>
    public const string TriggerReason = "trigger";

    /// <summary>The <see cref="ResumeReasonKey"/> value of a recheck wait woken by a delivery that names one of its keys.</summary>
    public const string HelperChangeReason = "helper_change";

    /// <summary>The <see cref="ResumeReasonKey"/> value of a condition that was found to hold.</summary>
    public const string PollReason = "poll";

    /// <summary>The <see cref="ResumeReasonKey"/> value of a wait that ran out of time.</summary>
    public const string TimeoutReason = "timeout";

    /// <summary>The <see cref="ResumeReasonKey"/> value of a wait until a time.</summary>
    public const string SleepReason = "sleep";
}
