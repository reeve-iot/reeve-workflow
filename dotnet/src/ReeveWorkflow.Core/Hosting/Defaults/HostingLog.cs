using Microsoft.Extensions.Logging;

namespace ReeveWorkflow.Core.Hosting.Defaults;

internal static partial class HostingLog
{
    [LoggerMessage(Level = LogLevel.Debug,
        Message = "Not leading {LeaderKey} this tick; another replica holds it.")]
    internal static partial void NotLeadingThisTick(this ILogger logger, string leaderKey);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Workflow audit {Kind}: subject {SubjectId}, actor {ActorId}, data {Data}")]
    internal static partial void WorkflowAudit(
        this ILogger logger, string kind, Guid subjectId, Guid? actorId, string data);
}
