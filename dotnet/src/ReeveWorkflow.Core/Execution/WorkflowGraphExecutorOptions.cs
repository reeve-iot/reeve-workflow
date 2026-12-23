using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Core.Execution;

/// <summary>The settings a run is executed under: how much of a step is written down, what a local
/// wall-clock field means, and which blocks sleep as a wait.</summary>
public sealed class WorkflowGraphExecutorOptions
{
    /// <summary>The longest deadline or retry delay this engine can apply, in seconds: one day. Polly
    /// validates both <c>TimeoutStrategyOptions.Timeout</c> and <c>RetryStrategyOptions.Delay</c> against an
    /// upper bound of <c>1.00:00:00</c>, inclusive (their lower bounds differ and <c>Math.Max(1, t)</c> and
    /// <c>Math.Max(0.0, b)</c> keep the run clear of both), so a larger number is not a longer wait —
    /// building the node's pipeline throws instead, on every execution of it. It bounds one stated wait and
    /// not the wait a run performs: the backoff is exponential with no <c>MaxDelay</c>, so a second attempt
    /// waits twice what the node says and Polly takes that. Public because a host that validates its own
    /// configuration needs the number, and because the editor's boxes mirror it.</summary>
    public const int MaxResilienceSeconds = 86_400;

    /// <summary>Caps what a traced step writes, so a block returning a megabyte does not make the log unreadable.</summary>
    public int MaxPayloadValueBytes { get; init; } = 8 * 1024;

    /// <summary>The most steps, and the most node log entries, one segment of a run's run records, 10 000 of each by
    /// default. Both lists are held in memory until the run ends or parks and are then written in one batch, so a run
    /// executing more nodes keeps its first steps and entries and records no later one; the run itself goes on. A
    /// step or entry carrying an error is still recorded past the bound, up to twice it, so the step that failed the run
    /// is in its history.</summary>
    /// <remarks>A segment is the run from a start or a resume to its end or its next park: a resumed run starts a
    /// fresh count.</remarks>
    public int MaxRecordedSteps { get; init; } = 10_000;

    /// <summary>Whether a node that says nothing about retries inherits its block's answer to
    /// <see cref="IWorkflowBlockFactory.IsIdempotent"/> instead of being retried. On by default; a node's
    /// own <c>retryEnabled</c> wins either way, and a host not ready for it sets this false.</summary>
    public bool RetryOnlyIdempotentBlocks { get; init; } = true;

    /// <summary>The ceiling a container runs under when its own node names none. Null — no ceiling, the run's own
    /// deadline and nothing else — because the engine cannot size a body and a deadline it guesses kills a long
    /// loop and then repeats it whole. A host that knows its graphs are bounded may put a number here; a number on
    /// the node still wins, and leaf blocks are untouched either way.</summary>
    /// <remarks>Set by the host rather than read from the definition: the per-node number lives in a row the
    /// library owns, so a host with graphs it did not author has nowhere else to say this. A container nested in
    /// another gets the ceiling too, so an outer one has to cover everything its inner ones do. Non-positive is
    /// refused: "no ceiling" is null, and a zero would otherwise be clamped up to one second in silence.</remarks>
    public int? DefaultContainerTimeoutSeconds
    {
        get;
        init => field = value is null or (> 0 and <= MaxResilienceSeconds)
            ? value
            : throw new ArgumentOutOfRangeException(
                nameof(value), value,
                $"A container ceiling is a positive number of seconds, at most {MaxResilienceSeconds} (one "
                + "day, the longest deadline this engine can apply); use null for none.");
    }

    /// <summary>The zone a workflow's local wall-clock expression fields are read in, for a deployment whose
    /// zone is a setting. UTC when the host has no notion of place.</summary>
    public TimeZoneInfo TimeZone { get; init; } = TimeZoneInfo.Utc;

    /// <summary>The same zone for a host where it is a lookup rather than a setting — a home, a tenant. Called
    /// for each leaf the driver runs, with that leaf's scope; set, it is what <see cref="TimeZone"/> would have answered.</summary>
    public Func<IServiceProvider, CancellationToken, Task<TimeZoneInfo>>? ResolveTimeZone { get; init; }

    /// <summary>The namespaces registered together with their compile-time checks.</summary>
    public IReadOnlyList<WorkflowExpressionNamespace> ExpressionNamespaces { get; init; } = [];

    /// <summary>The block types whose delay the machine holds as a wait instead of executing the block.</summary>
    /// <remarks>Named by the host because the library ships no blocks. A named block whose inputs do not carry
    /// a duration is a run that fails at that node, so name only what waits.</remarks>
    public IReadOnlyCollection<string> DurableSleepBlockTypeIds { get; init; } = [];

    /// <summary>The default of <see cref="MaxNodeOutputBytes"/>: 16 MiB.</summary>
    public const long DefaultMaxNodeOutputBytes = 16L * 1024 * 1024;

    /// <summary>The hard cap on what one node may output, measured as the approximate size of its outputs written as
    /// JSON (a string counts its length). A node whose outputs are larger fails with
    /// <see cref="ReeveWorkflow.Abstractions.WorkflowErrorCodes.BlockOutputTooLarge"/> before the value is kept, so a graph
    /// that grows a value on every pass of a loop stops at this bound instead of exhausting the host's memory. Unlike
    /// <see cref="MaxPayloadValueBytes"/>, which only trims what a trace writes, this one fails the node. 16 MiB by default;
    /// must be positive.</summary>
    public long MaxNodeOutputBytes
    {
        get;
        init => field = value > 0
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, "MaxNodeOutputBytes must be positive.");
    } = DefaultMaxNodeOutputBytes;

    /// <summary>The clock a node's deadline and its retry backoff wait on, and the instant <c>${now}</c> reads. Null is the
    /// system clock.</summary>
    public TimeProvider? TimeProvider { get; init; }
}
