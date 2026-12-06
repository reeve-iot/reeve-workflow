using Microsoft.Extensions.Logging;

namespace ReeveWorkflow.Debug;

internal static partial class DebugLog
{
    [LoggerMessage(Level = LogLevel.Information,
        Message = "Workflow debug session retention starting. RetentionDays={RetentionDays}, OrphanedTimeoutSeconds={OrphanedTimeoutSeconds}.")]
    internal static partial void RetentionStarting(this ILogger logger, int retentionDays, int orphanedTimeoutSeconds);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Workflow debug session retention: deleted {Count} expired debug session(s) (cutoff={Cutoff:O}).")]
    internal static partial void ExpiredSessionsDeleted(this ILogger logger, int count, DateTimeOffset cutoff);
}
