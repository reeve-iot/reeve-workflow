using Microsoft.Extensions.Logging;

namespace ReeveWorkflow.Core.Hosting.Defaults;

internal static partial class HostingLog
{
    [LoggerMessage(Level = LogLevel.Information,
        Message = "Workflow audit {Kind}: subject {SubjectId}, actor {ActorId}, data {Data}")]
    internal static partial void WorkflowAudit(
        this ILogger logger, string kind, Guid subjectId, Guid? actorId, string data);
}
