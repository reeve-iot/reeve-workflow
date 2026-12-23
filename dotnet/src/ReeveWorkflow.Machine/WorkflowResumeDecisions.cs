using ReeveWorkflow.Core.Execution;

namespace ReeveWorkflow.Machine;
internal static class WorkflowResumeDecisions
{
    public const string ResumeReasonKey = "_resumeReason";
    public const string OutcomeKey = "outcome";
    public const string TimedOutOutcome = "timed_out";

    internal const string LastEvaluationKey = "lastEvaluation";

    internal const string TriggerReason = "trigger";
    internal const string HelperChangeReason = "helper_change";
    internal const string PollReason = "poll";
    internal const string TimeoutReason = "timeout";
    internal const string SleepReason = "sleep";
}
