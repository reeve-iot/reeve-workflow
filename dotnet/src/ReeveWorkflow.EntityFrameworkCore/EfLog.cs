using Microsoft.Extensions.Logging;

namespace ReeveWorkflow.EntityFrameworkCore;

internal static partial class EfLog
{
    [LoggerMessage(Level = LogLevel.Information,
        Message = "Applying {Count} workflow migration(s): {Migrations}")]
    internal static partial void ApplyingMigrations(this ILogger logger, int count, string migrations);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "The compilation sweep ran: {Counts}.")]
    internal static partial void CompilationSweepRan(this ILogger logger, string counts);
}
