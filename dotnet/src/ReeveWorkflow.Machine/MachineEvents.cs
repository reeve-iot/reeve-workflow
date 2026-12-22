using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine;

/// <summary>One thing that happened to a run, in the vocabulary of the 1.x history: what the execution log, its steps and its log entries
/// record. The driver persists them; log messages are cut to 4,000 characters as 1.x cuts its entries, and nothing else here is filtered by trace mode or recording limits.</summary>
/// <param name="At">The instant the transition was applied at.</param>
/// <param name="Attempt">The run attempt it belongs to, from 1.</param>
[Experimental("RWMACHINE001")]
public abstract record MachineEvent(DateTimeOffset At, int Attempt);

/// <summary>An attempt began, at <paramref name="At"/>. <paramref name="NotBefore"/> is the time it might begin at, when it follows a failed attempt.</summary>
[Experimental("RWMACHINE001")]
public sealed record RunStarted(
    DateTimeOffset At, int Attempt, Guid ExecutionId, Guid WorkflowId, Guid VersionId, Guid? TriggerId, IReadOnlyList<Guid> StartChain,
    DateTimeOffset StartedAt, DateTimeOffset? Deadline, DateTimeOffset? NotBefore) : MachineEvent(At, Attempt)
{
    public bool Equals(RunStarted? other) =>
        other is not null && At == other.At && Attempt == other.Attempt && ExecutionId == other.ExecutionId && WorkflowId == other.WorkflowId
        && VersionId == other.VersionId && TriggerId == other.TriggerId && MachineEquality.Same(StartChain, other.StartChain)
        && StartedAt == other.StartedAt && Deadline == other.Deadline && NotBefore == other.NotBefore;

    public override int GetHashCode() => HashCode.Combine(At, Attempt, ExecutionId, WorkflowId, VersionId, TriggerId, MachineEquality.Count(StartChain), StartedAt);
}

/// <summary>A leaf started; <paramref name="Recovered"/> when its run was resumed and the leaf ran again.</summary>
[Experimental("RWMACHINE001")]
public sealed record NodeStarted(
    DateTimeOffset At, int Attempt, MachineNodePath Node, string BlockTypeId, string DisplayName, int RetryAttempt, bool Recovered)
    : MachineEvent(At, Attempt)
{
    /// <summary>The calls the node sits in, as <see cref="NodeLogged.CallStackJson"/> gives them; null for a node of the root workflow.</summary>
    public string? CallStackJson { get; init; }
}

/// <summary>A node log entry. <paramref name="IterationIndex"/> is the iteration of the innermost loop the node sits in, null outside every loop.</summary>
[Experimental("RWMACHINE001")]
public sealed record NodeLogged(
    DateTimeOffset At, int Attempt, MachineNodePath Node, string BlockTypeId, LogEntryLevel Level, string Message, int? IterationIndex,
    string? CallStackJson = null) : MachineEvent(At, Attempt);

/// <summary>A call began: <paramref name="Node"/> is the call node (as the chain of call sites down to it), and everything the callee does until the call node's own
/// <see cref="NodeFinished"/> or the next <see cref="CallEntered"/> of the same node belongs to this call. <paramref name="RetryAttempt"/> is the call region's retry attempt.</summary>
[Experimental("RWMACHINE001")]
public sealed record CallEntered(
    DateTimeOffset At, int Attempt, MachineNodePath Node, Guid WorkflowId, Guid VersionId, int RetryAttempt) : MachineEvent(At, Attempt);

[Experimental("RWMACHINE001")]
public sealed record NodeWaiting(DateTimeOffset At, int Attempt, MachineNodePath Node, RunImageWaitSpec Spec) : MachineEvent(At, Attempt);

[Experimental("RWMACHINE001")]
public sealed record NodeWoke(DateTimeOffset At, int Attempt, MachineNodePath Node, MachineWakeCause Cause) : MachineEvent(At, Attempt);

/// <summary>What a failed node's step records: the message and stack cut as 1.x cuts them, and the error note as JSON.</summary>
[Experimental("RWMACHINE001")]
public sealed record MachineNodeError(string? Message, string? StackTrace, string ErrorJson);

/// <summary>A node ended; this is a <see cref="WorkflowExecutionStep"/>. Its sort order is the order of these events within an attempt. <paramref name="Inputs"/> are the inputs the step records, masked and cut per value at the
/// host's <see cref="MachineBlockPolicy.MaxPayloadValueBytes"/> once, null when the node had none; a driver writes them as they are and never sanitizes them again. <paramref name="Outputs"/> are canonical JSON and uncut: a driver that
/// writes a step row cuts them with <see cref="ReeveWorkflow.Core.Execution.PayloadSanitizer.SerializeAndSanitize"/>, as 1.x does.</summary>
[Experimental("RWMACHINE001")]
public sealed record NodeFinished(
    DateTimeOffset At, int Attempt, MachineNodePath Node, string BlockTypeId, WorkflowExecutionStepStatus Status,
    DateTimeOffset StartedAt, DateTimeOffset EndedAt, long DurationMs, IReadOnlyDictionary<string, JsonElement>? Inputs,
    IReadOnlyDictionary<string, JsonElement>? Outputs, MachineNodeError? Error) : MachineEvent(At, Attempt)
{
    /// <summary>The calls the node sits in, as <see cref="NodeLogged.CallStackJson"/> gives them; null for a node of the root workflow.</summary>
    public string? CallStackJson { get; init; }

    public bool Equals(NodeFinished? other) =>
        other is not null && At == other.At && Attempt == other.Attempt && Equals(Node, other.Node) && BlockTypeId == other.BlockTypeId
        && Status == other.Status && StartedAt == other.StartedAt && EndedAt == other.EndedAt && DurationMs == other.DurationMs
        && MachineEquality.Same(Inputs, other.Inputs) && MachineEquality.Same(Outputs, other.Outputs) && Equals(Error, other.Error)
        && CallStackJson == other.CallStackJson;

    public override int GetHashCode() => HashCode.Combine(At, Attempt, Node, BlockTypeId, Status, StartedAt, EndedAt, DurationMs);
}

/// <summary>An attempt ended; <paramref name="Outputs"/> are the run's result outputs as canonical JSON, the same as <see cref="MachineOutcome.Completed.Outputs"/>; the last event of a run when <paramref name="WillRetry"/> is false. A cancel before the next attempt of a run that never parked
/// begins ends the run as this attempt ended, with no further event.</summary>
[Experimental("RWMACHINE001")]
public sealed record RunFinished(
    DateTimeOffset At, int Attempt, WorkflowExecutionStatus Status, string? Message, MachineFailure? Failure,
    IReadOnlyDictionary<string, JsonElement>? Outputs, bool WillRetry, DateTimeOffset? NextAttemptNotBefore) : MachineEvent(At, Attempt)
{
    public bool Equals(RunFinished? other) =>
        other is not null && At == other.At && Attempt == other.Attempt && Status == other.Status && Message == other.Message
        && Equals(Failure, other.Failure) && MachineEquality.Same(Outputs, other.Outputs) && WillRetry == other.WillRetry
        && NextAttemptNotBefore == other.NextAttemptNotBefore;

    public override int GetHashCode() => HashCode.Combine(At, Attempt, Status, Message, Failure, WillRetry, NextAttemptNotBefore);
}
