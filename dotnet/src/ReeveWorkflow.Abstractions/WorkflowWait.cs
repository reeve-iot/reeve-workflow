using System.Diagnostics.CodeAnalysis;

namespace ReeveWorkflow.Abstractions;

/// <summary>What a block waits for. <see cref="HostJson"/> is the block's own data for the driver, canonical JSON text, never read by the library.</summary>
[Experimental("RWMACHINE001")]
public abstract record WorkflowWait
{
    private protected WorkflowWait(string? hostJson) => HostJson = hostJson;

    public string? HostJson { get; }
}

/// <summary>A wait for a delivery that names one of <paramref name="Keys"/>: a trigger wait without <paramref name="Check"/>, a predicate wait with one.</summary>
[Experimental("RWMACHINE001")]
public sealed record WorkflowWaitTrigger(
    IReadOnlyCollection<string> Keys, WorkflowWaitCheck? Check = null, TimeSpan? Timeout = null, string? HostJson = null) : WorkflowWait(HostJson);

/// <summary>A wait for the time <paramref name="Time"/>; <paramref name="DurationMs"/> is the length the block was asked for. It has no timeout: its timeout is its time.</summary>
[Experimental("RWMACHINE001")]
public sealed record WorkflowWaitUntil(DateTimeOffset Time, long DurationMs, string? HostJson = null) : WorkflowWait(HostJson);

/// <summary>A wait whose <paramref name="Check"/> is evaluated every <paramref name="Interval"/> and when a delivery names one of <paramref name="Keys"/>.
/// A null <paramref name="Interval"/> is the host's recheck interval.</summary>
[Experimental("RWMACHINE001")]
public sealed record WorkflowWaitRecheck(
    TimeSpan? Interval, WorkflowWaitCheck Check, IReadOnlyCollection<string>? Keys = null, TimeSpan? Timeout = null, string? HostJson = null) : WorkflowWait(HostJson);

/// <summary>The node's <c>Expression&lt;Boolean&gt;</c> input a wait evaluates.</summary>
[Experimental("RWMACHINE001")]
public sealed record WorkflowWaitCheck(string Input);
