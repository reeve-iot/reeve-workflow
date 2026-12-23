using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting;

namespace ReeveWorkflow.EntityFrameworkCore;

/// <summary>The few things the library's own host seams cannot guess. Everything else about them is decided by
/// the seam's default implementation, so a host with nothing to say here says nothing.</summary>
/// <remarks>These configure the defaults, they do not switch them on: <c>AddWorkflows</c> registers each default
/// with <c>TryAdd</c>, and a host that registers its own implementation of a seam replaces the default whether it
/// does so before or after that call. Leaving this untouched is the supported configuration.</remarks>
public sealed class WorkflowHostDefaultsOptions
{
    /// <summary>The zone a workflow's local wall-clock expression fields are read in. UTC unless the host has a
    /// notion of place — a home, a tenant.</summary>
    public TimeZoneInfo TimeZone { get; set; } = TimeZoneInfo.Utc;

    /// <summary>The same zone, for a host where it is a lookup and not a setting. Set, it is what
    /// <see cref="TimeZone"/> would have answered.</summary>
    /// <remarks>Asked with the run's own scope when a block is executed, so it may resolve a scoped context out of
    /// it, and once per expression preview that reads the clock, from the request's scope, where a failure is a preview
    /// error.</remarks>
    public Func<IServiceProvider, CancellationToken, Task<TimeZoneInfo>>? ResolveTimeZoneAsync { get; set; }

    /// <summary>Host namespaces shared by compilation, workflow runs, waits and preview.</summary>
    public IList<WorkflowExpressionNamespace> ExpressionNamespaces { get; } = new List<WorkflowExpressionNamespace>();

    /// <summary>The block types whose delay the machine holds as a wait instead of executing the block.</summary>
    /// <remarks>Named here because the library ships no blocks. A named block is handed no chance to run its
    /// own <c>ExecuteAsync</c>: its inputs must carry the duration, and its outputs are the machine's.</remarks>
    public IList<string> DurableSleepBlockTypeIds { get; } = [];

    /// <summary>The meter's name and its instrument names. Left alone, the metrics seam records on a meter
    /// called <c>ReeveWorkflow</c> and a host needs one <c>AddMeter</c> line and no adapter.</summary>
    public WorkflowMetricsOptions Metrics { get; } = new();

    /// <summary>The capability names this deployment grants to everyone — see <c>WorkflowCapabilities</c>. Empty
    /// denies every one of them, which is the reading of a host that has not been asked the question; a host with
    /// real per-principal answers registers its own <c>IWorkflowAuthorization</c> instead of filling this.</summary>
    public IList<string> GrantedCapabilities { get; } = [];
}

internal sealed record WorkflowExpressionNamespaceSnapshot(IReadOnlyList<WorkflowExpressionNamespace> Registrations);
