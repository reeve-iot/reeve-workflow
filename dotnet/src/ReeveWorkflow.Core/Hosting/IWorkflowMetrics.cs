using System.Diagnostics.CodeAnalysis;

namespace ReeveWorkflow.Core.Hosting;

/// <summary>Every moment of a run worth counting. The host owns the meter, the instrument names and the
/// export; this only says when something happened and with which labels.</summary>
/// <remarks>The library itself records only the size of a run image; a host's driver records the rest.</remarks>
public interface IWorkflowMetrics
{
    void RecordExecutionStarted();

    void RecordExecutionCompleted(string status, double durationSeconds, string? triggerType = null);

    void RecordNodeError(string blockType, string policy, bool caught, string exceptionType);

    void RecordSupersession(Guid workflowId, string mode, string outcome);

    void RecordDebugSession(string outcome);

    void RecordDebugPauseDuration(double durationSeconds);

    void RecordSuspensionStarted(string kind);

    void RecordSuspensionResolved(string kind, string outcome, double durationSeconds);

    /// <summary>The image of a machine run was written, with this many bytes: on its admission and on every commit that writes one.</summary>
    /// <remarks>Default-bodied, so a host's own implementation keeps working without being recompiled against it. There is no cap and no warning here; the size is a histogram to watch.</remarks>
    [Experimental("RWMACHINE001")]
    void RecordRunImageSize(long bytes) { }
}

/// <summary>Status values for <see cref="IWorkflowMetrics.RecordExecutionCompleted"/>. They are exported as
/// label values, so changing one renames a series an operator's dashboard already reads.</summary>
public static class WorkflowRunStatusLabels
{
    public const string Succeeded = "succeeded";

    public const string Failed = "failed";

    public const string Cancelled = "cancelled";

    public const string TimedOut = "timed_out";
}

/// <summary>The closed set of outcomes a debug session can end with. These are metric label VALUES, so a
/// host reading the counter groups on exactly these strings and a new one is a new series.</summary>
public static class WorkflowDebugSessionOutcomes
{
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";
    public const string Killed = "killed";
    public const string Abandoned = "abandoned";
}
