using Microsoft.Extensions.Logging;

namespace ReeveWorkflow.History;

internal static partial class HistoryLog
{
    [LoggerMessage(Level = LogLevel.Information,
        Message = "Workflow execution history retention starting. RetentionDays={RetentionDays}, ValueRetentionDays={ValueRetentionDays}, SweepIntervalHours={IntervalHours}, MaxSweepSeconds={SweepSeconds}.")]
    internal static partial void ExecutionHistoryRetentionStarting(
        this ILogger logger, int retentionDays, int valueRetentionDays, double intervalHours, double sweepSeconds);

    [LoggerMessage(Level = LogLevel.Debug,
        Message = "Workflow execution history retention: nothing expired (cutoff={Cutoff:O}).")]
    internal static partial void ExecutionHistoryNothingExpired(this ILogger logger, DateTimeOffset cutoff);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Workflow execution history retention: deleted {LogCount} execution log(s) and {MachineRunCount} finished machine run(s) (cutoff={Cutoff:O}); more expired: {BacklogLeft}.")]
    internal static partial void ExecutionHistoryDeleted(
        this ILogger logger, int logCount, int machineRunCount, DateTimeOffset cutoff, bool backlogLeft);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Workflow execution history retention: processed {Count} finished run image(s) past their value retention (cutoff={Cutoff:O}); more due: {BacklogLeft}.")]
    internal static partial void FinishedRunImagesScrubbed(
        this ILogger logger, int count, DateTimeOffset cutoff, bool backlogLeft);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "The image of finished machine run {ExecutionId} does not read, so its values were not removed: it stays as it is until the run is deleted.")]
    internal static partial void FinishedRunImageUnreadable(this ILogger logger, Exception exception, Guid executionId);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Workflow version retention starting. MaxVersions={MaxVersions}, RetentionDays={RetentionDays}, SweepIntervalHours={IntervalHours}.")]
    internal static partial void VersionRetentionStarting(
        this ILogger logger, int maxVersions, int retentionDays, double intervalHours);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Deleted {Count} old workflow version(s).")]
    internal static partial void OldVersionsDeleted(this ILogger logger, int count);
}
