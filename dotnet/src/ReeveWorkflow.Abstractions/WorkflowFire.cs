using System.Collections.ObjectModel;

namespace ReeveWorkflow.Abstractions;

/// <summary>One fire: the single occurrence that made a workflow run, as a start receives it. The library carries a fire, it does not interpret one — what decided the moment was worth a run stays the host's concern.</summary>
/// <remarks><c>TriggerId</c>, <c>FiredAtUtc</c> and <c>Payload</c> are serialised under exactly those names into stored runs, so adding a field here is safe while renaming or removing one makes stored runs unreadable.</remarks>
public sealed record WorkflowFire
{
    /// <summary>A fire that said nothing — a cron or sun trigger, or a plugin that opted out. Shared
    /// process-wide, so it is wrapped: a cast-and-Add through the interface would poison every such fire.</summary>
    public static readonly IReadOnlyDictionary<string, object?> EmptyPayload =
        new ReadOnlyDictionary<string, object?>(new Dictionary<string, object?>(StringComparer.Ordinal));

    /// <summary>The automation that bound a trigger to this workflow, when one did. Opaque to the library:
    /// it is recorded on the execution log and never interpreted.</summary>
    public Guid? AutomationId { get; init; }

    /// <summary>The trigger row that fired, when the fire came from one. Persisted with the run as
    /// <c>triggerId</c>.</summary>
    public Guid? TriggerId { get; init; }

    /// <summary>When the host observed the fire. Null means the start decides, once for
    /// the whole run so <c>${trigger.firedAt}</c> cannot drift between nodes.</summary>
    public DateTimeOffset? FiredAtUtc { get; init; }

    /// <summary>What the trigger said about the fire — the values exposed as <c>${trigger.*}</c>. Scalars, and
    /// objects or arrays of them; the bound is enforced where the payload is admitted, not here.</summary>
    public IReadOnlyDictionary<string, object?> Payload { get; init; } = EmptyPayload;

    /// <summary>Names one logical fire that reached several replicas, for a host that collapses it into a single run. Null means
    /// no deduplication for this fire, which is correct for a fire only one replica can observe.</summary>
    /// <remarks>The library does not read it. Name one fire of one trigger or workflow, not only the event — two workflows
    /// one event fires would share a claim and the second is dropped. Every replica must derive the same key.</remarks>
    public string? DedupKey { get; init; }
}
