using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ReeveWorkflow.Machine;

/// <summary>The whole state of a run between two instructions, as plain data. It holds no reference to a process object, so it
/// serializes to JSON, is read back by another process, and a run resumed from it continues as the original would. Resolved
/// leaf inputs have no place in it: a leaf's inputs are bound again from the values below when the leaf runs; the only inputs it keeps are the masked and cut copy a waiting leaf and a replayed fault hold for the step of the wake. Every value is
/// the canonical JSON the persisted-value codec writes for its port term. The image imposes no size cap.</summary>
[Experimental("RWMACHINE001")]
public sealed record RunImage
{
    /// <summary>The format tag of this image layout, which is the first member of its JSON.</summary>
    public const string FormatTag = "reeve.run-image/1";

    /// <summary>Always <see cref="FormatTag"/> for an image this library writes; a reader refuses any other tag.</summary>
    public string Format { get; init; } = FormatTag;

    public required Guid ExecutionId { get; init; }

    /// <summary>The user the run belongs to, whom a leaf's context names.</summary>
    public required Guid UserId { get; init; }

    public required Guid WorkflowId { get; init; }

    public required Guid RootVersionId { get; init; }

    /// <summary>The workflow versions the run was started with, which a later change of a workflow does not move.</summary>
    public required IReadOnlyList<RunImagePinnedVersion> PinnedVersions { get; init; }

    /// <summary>The fingerprint of the <see cref="MachineProgram"/> the image belongs to.</summary>
    public required string ProgramFingerprint { get; init; }

    /// <summary>The run's parameters by name, written through the root canvas's input node.</summary>
    public required IReadOnlyDictionary<string, JsonElement> Parameters { get; init; }

    /// <summary>The trigger that started the run, or null for a run no trigger started.</summary>
    public RunImageTrigger? Trigger { get; init; }

    /// <summary>The ids of the workflows whose starts led to this run, oldest first, as the host gave them to <see cref="MachineRunStart"/>.</summary>
    public required IReadOnlyList<Guid> StartChain { get; init; }

    public required RunImageClock Clock { get; init; }

    /// <summary>The index of the instruction the run is at.</summary>
    public required int Ip { get; init; }

    /// <summary>The frames of the loops and regions the instruction pointer is inside, outermost first.</summary>
    public required IReadOnlyList<RunImageFrame> Frames { get; init; }

    /// <summary>The Try handlers that are active, outermost first.</summary>
    public required IReadOnlyList<RunImageHandler> Handlers { get; init; }

    /// <summary>The values the run holds; see <see cref="RunImageValues.Trim"/> for what an image keeps.</summary>
    public required IReadOnlyList<RunImageLiveValue> LiveValues { get; init; }

    /// <summary>The nodes whose branch did not run.</summary>
    public required IReadOnlyList<RunImageNodePath> Skipped { get; init; }

    public required RunImagePending Pending { get; init; }

    /// <summary>The micro state of the leaves that carry any.</summary>
    public required IReadOnlyList<RunImageLeafState> LeafStates { get; init; }

    /// <summary>The run's own timeout and retry policy, which a retried attempt and a resumed run read again.</summary>
    public required RunImageRunPolicy Run { get; init; }

    /// <summary>The log lines written once per run attempt, each as the facts its message is made of and the node and callee scope it belongs to.</summary>
    public required IReadOnlyList<RunImageNote> Noted { get; init; }

    /// <summary>How the run ended, or null while it runs.</summary>
    public RunImageEnding? Ending { get; init; }

    public RunImageRestartPoint? Restart { get; init; }

    /// <summary>Two images are equal when they serialize to the same JSON; an image that cannot be written is equal only to itself.</summary>
    public bool Equals(RunImage? other)
    {
        if (ReferenceEquals(this, other))
            return true;
        if (other is null)
            return false;
        try
        {
            return RunImageSerializer.Serialize(this).Utf8Json.AsSpan().SequenceEqual(RunImageSerializer.Serialize(other).Utf8Json);
        }
        catch (RunImageException)
        {
            return false;
        }
    }

    public override int GetHashCode() => HashCode.Combine(ExecutionId, Ip, Clock?.Attempt);
}

/// <summary>What the run was started with: the seconds an attempt may take, and how often and how long apart a failed attempt is
/// made again.</summary>
[Experimental("RWMACHINE001")]
public sealed record RunImageRunPolicy(int? TimeoutSeconds, int MaxAttempts, int InitialDelayMs, RunImageBackoff Backoff)
{
    /// <summary>No timeout and one attempt.</summary>
    public static RunImageRunPolicy Once { get; } = new(null, 1, 0, RunImageBackoff.Fixed);
}

/// <summary>How the delay before a run's next attempt grows.</summary>
[Experimental("RWMACHINE001")]
[JsonConverter(typeof(RunImageBackoffConverter))]
public enum RunImageBackoff
{
    Fixed,
    Exponential,
}

/// <summary>The kinds of line a run notes once per attempt.</summary>
[Experimental("RWMACHINE001")]
[JsonConverter(typeof(RunImageNoteRuleConverter))]
public enum RunImageNoteRule
{
    RetryCountIgnored,
}

/// <summary>A line the run wrote once and does not write again in the attempt, or in the callee scope <paramref name="Callee"/> (null for the root workflow). It keeps what the line's
/// message is made of, <paramref name="BlockTypeId"/> and <paramref name="Count"/>, and not its text, so rewording the line does not change the image.</summary>
[Experimental("RWMACHINE001")]
public sealed record RunImageNote(Guid? Callee, string NodeId, RunImageNoteRule Rule, string BlockTypeId, int Count);

[Experimental("RWMACHINE001")]
[JsonConverter(typeof(RunImageEndingKindConverter))]
public enum RunImageEndingKind
{
    Completed,
    Failed,
    Cancelled,
    TimedOut,
}

/// <summary>How a failed run failed.</summary>
[Experimental("RWMACHINE001")]
public sealed record RunImageFailure(string Code, string? Category, string Message, string? NodeId, string? BlockTypeId, string? ExceptionType);

/// <summary>The end of a run. A completed run's outputs are built again from its live values; a failed run carries its failure.</summary>
[Experimental("RWMACHINE001")]
public sealed record RunImageEnding(RunImageEndingKind Kind, RunImageFailure? Failure = null);

/// <summary>The trigger envelope as the persisted-value codec writes it, with the canonical spelling of the port term each payload
/// key was written by, which a reader resolves through a <see cref="ReeveWorkflow.Core.Compilation.WorkflowTypeVocabulary"/>.</summary>
[Experimental("RWMACHINE001")]
public sealed record RunImageTrigger(JsonElement Envelope, IReadOnlyDictionary<string, string> Terms);

/// <summary>One workflow version a run is pinned to.</summary>
[Experimental("RWMACHINE001")]
public sealed record RunImagePinnedVersion(Guid WorkflowId, Guid VersionId);

/// <summary>The times a run keeps: when it started, the absolute time it must end by, its run attempt and the first attempt of the segment since its last wake.</summary>
[Experimental("RWMACHINE001")]
public sealed record RunImageClock(DateTimeOffset StartedAt, DateTimeOffset? Deadline, int Attempt, int SegmentFirstAttempt);

/// <summary>One step of a node path: a node id and the sub-canvas it sits in, null for the root canvas.</summary>
[Experimental("RWMACHINE001")]
public sealed record RunImageSegment(string Node, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Branch = null);

/// <summary>The data form of a <see cref="MachineNodePath"/>: a JSON array of segments, outermost first.</summary>
[Experimental("RWMACHINE001")]
[JsonConverter(typeof(RunImageNodePathConverter))]
public sealed record RunImageNodePath(IReadOnlyList<RunImageSegment> Segments)
{
    /// <summary>The data form of <paramref name="path"/>.</summary>
    public static RunImageNodePath Of(MachineNodePath path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return new RunImageNodePath([.. path.Segments.Select(segment => new RunImageSegment(segment.NodeId, segment.Branch))]);
    }

    /// <summary>The machine's path.</summary>
    /// <exception cref="RunImageException">The path holds no segment or an empty id, which no run writes
    /// (<see cref="RunImageRules.FormatUnknown"/>).</exception>
    public MachineNodePath ToMachine()
    {
        try
        {
            MachineNodeSegment[] segments = [.. Segments.Select(segment => new MachineNodeSegment(segment.Node, segment.Branch))];
            return MachineNodePath.Of(segments);
        }
        catch (ArgumentException ex)
        {
            throw new RunImageException(RunImageRules.FormatUnknown,
                "The run image holds a node path with no node or an empty node id. Discard the image and start the run again.", ex);
        }
    }

    public bool Equals(RunImageNodePath? other) => other is not null && Segments.SequenceEqual(other.Segments);

    public override int GetHashCode() => Segments.Aggregate(0, (hash, segment) => HashCode.Combine(hash, segment));
}

/// <summary>One value of the run state: the output <paramref name="Output"/> of the node at <paramref name="Node"/>, as the
/// canonical JSON of its port term.</summary>
[Experimental("RWMACHINE001")]
public sealed record RunImageLiveValue(RunImageNodePath Node, string Output, JsonElement Value)
{
    /// <summary>The live value of the output of <paramref name="node"/>.</summary>
    public static RunImageLiveValue Of(MachineNodePath node, string output, JsonElement value) =>
        new(RunImageNodePath.Of(node), output, value);

    internal MachineValueKey Key => new(Node.ToMachine(), Output);
}

/// <summary>The data a loop or region keeps while the instruction pointer is inside it.</summary>
[Experimental("RWMACHINE001")]
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(RunImageLoopFrame), "loop")]
[JsonDerivedType(typeof(RunImageRegionFrame), "region")]
[JsonDerivedType(typeof(RunImageCallFrame), "call")]
public abstract record RunImageFrame
{
    private protected RunImageFrame(RunImageNodePath node) => Node = node;

    public RunImageNodePath Node { get; }
}

/// <summary>A loop in progress: the iteration it is at, the running value of a ForLoop, and what its finished iterations collected, by output name.</summary>
[Experimental("RWMACHINE001")]
public sealed record RunImageLoopFrame(
    RunImageNodePath Node, int Index, JsonElement? Current, IReadOnlyDictionary<string, IReadOnlyList<JsonElement>> Collected)
    : RunImageFrame(Node);

/// <summary>A region in progress: when it began, the time it must end by (null for no timeout and during a retry backoff), its retry attempt and the end of its retry backoff.</summary>
[Experimental("RWMACHINE001")]
public sealed record RunImageRegionFrame(
    RunImageNodePath Node, DateTimeOffset StartedAt, DateTimeOffset? Deadline, int RetryAttempt, DateTimeOffset? NotBefore) : RunImageFrame(Node);

/// <summary>A call in progress: the call node <paramref name="Node"/>, the workflow it called and the instruction to continue at when the callee returns. The frame sits directly above the call node's region frame.</summary>
[Experimental("RWMACHINE001")]
public sealed record RunImageCallFrame(RunImageNodePath Node, Guid Callee, int Return) : RunImageFrame(Node);

[Experimental("RWMACHINE001")]
[JsonConverter(typeof(RunImageHandlerPhaseConverter))]
public enum RunImageHandlerPhase
{
    Body,
    Catch,
    Finally,
}

/// <summary>The error a Try part ended with, as Catch reads it: the six fields of the Catch body's input node.</summary>
[Experimental("RWMACHINE001")]
public sealed record RunImageCaughtError(
    string Code, string? Category, string Message, string ExceptionType, string? FailedNodeId, string? FailedBlockTypeId);

/// <summary>How Catch ended: it completed, it failed, or it rethrew (a Rethrow raised there, with the node that raised it).</summary>
[Experimental("RWMACHINE001")]
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(RunImageCatchCompleted), "completed")]
[JsonDerivedType(typeof(RunImageCatchFailed), "failed")]
[JsonDerivedType(typeof(RunImageCatchRethrew), "rethrew")]
public abstract record RunImageCatchResult
{
    private protected RunImageCatchResult()
    {
    }
}

/// <summary>Catch ran and completed.</summary>
[Experimental("RWMACHINE001")]
public sealed record RunImageCatchCompleted : RunImageCatchResult;

/// <summary>Catch failed with <paramref name="Error"/>.</summary>
[Experimental("RWMACHINE001")]
public sealed record RunImageCatchFailed(RunImageCaughtError Error) : RunImageCatchResult;

/// <summary>A Rethrow raised in Catch, or leaving a nested TryCatch there, with its message and the node that raised it.</summary>
[Experimental("RWMACHINE001")]
public sealed record RunImageCatchRethrew(string Message, string? NodeId, string? BlockTypeId) : RunImageCatchResult;

/// <summary>An active Try handler: the node it belongs to, the part of it that is running, the error its Try part ended with (null while Try runs and when it
/// completed), and how Catch ended (null until Catch ends, and when Catch did not run). What leaves the handler after Finally is decided from these and Finally's own outcome.</summary>
[Experimental("RWMACHINE001")]
public sealed record RunImageHandler(RunImageNodePath Node, RunImageHandlerPhase Phase, RunImageCaughtError? Caught, RunImageCatchResult? CatchResult);

/// <summary>What the instruction at the instruction pointer has begun.</summary>
[Experimental("RWMACHINE001")]
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(RunImageNotPending), "none")]
[JsonDerivedType(typeof(RunImageStarted), "started")]
[JsonDerivedType(typeof(RunImageWaiting), "waiting")]
[JsonDerivedType(typeof(RunImageRestarting), "restarting")]
public abstract record RunImagePending
{
    private protected RunImagePending()
    {
    }
}

/// <summary>Nothing begun: the instruction has not started.</summary>
[Experimental("RWMACHINE001")]
public sealed record RunImageNotPending : RunImagePending;

/// <summary>The attempt in <see cref="RunImage.Clock"/> failed with <paramref name="Failure"/>, and the next one may not begin before <paramref name="NotBefore"/>.
/// Nothing of it has run: the instruction pointer, the frames, the handlers and the live values are where it begins, and it has no deadline yet.
/// A cancel before it begins ends a run that never parked as the failed attempt ended, and a resumed segment as cancelled in that next attempt.</summary>
[Experimental("RWMACHINE001")]
public sealed record RunImageRestarting(RunImageFailure Failure, DateTimeOffset NotBefore) : RunImagePending;

/// <summary>The leaf at <see cref="Node"/> has started at <see cref="At"/> and has not reported an outcome.</summary>
[Experimental("RWMACHINE001")]
public sealed record RunImageStarted(RunImageNodePath Node, DateTimeOffset At) : RunImagePending;

/// <summary>The run waits at the leaf <paramref name="Node"/> for <paramref name="Spec"/>, which began at <paramref name="Since"/>. <paramref name="NextCheck"/> is when a recheck wait is next asked, null for every other kind.
/// <paramref name="ObservedJson"/> is the leaf's inputs for the history as a canonical JSON object, "{}" when it had none: masked and cut per value at the host's <see cref="MachineBlockPolicy.MaxPayloadValueBytes"/> by the runner, which is what the step of the wake records.</summary>
[Experimental("RWMACHINE001")]
public sealed record RunImageWaiting(
    RunImageNodePath Node, RunImageWaitSpec Spec, DateTimeOffset Since, DateTimeOffset? NextCheck, string ObservedJson) : RunImagePending;

/// <summary>What a run waits for. <see cref="HostJson"/> is the block's own data for the driver, canonical JSON text or null.</summary>
[Experimental("RWMACHINE001")]
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(RunImageWaitTrigger), "trigger")]
[JsonDerivedType(typeof(RunImageWaitUntil), "until")]
[JsonDerivedType(typeof(RunImageWaitRecheck), "recheck")]
[JsonDerivedType(typeof(RunImageWaitSleep), "sleep")]
public abstract record RunImageWaitSpec
{
    private protected RunImageWaitSpec(string? hostJson) => HostJson = hostJson;

    public string? HostJson { get; }
}

/// <summary>A wait for a delivery that names one of <paramref name="Keys"/>: ordinal-sorted, distinct, not blank. With a <paramref name="Check"/> it is a predicate wait, which stays parked while the check is false.</summary>
[Experimental("RWMACHINE001")]
public sealed record RunImageWaitTrigger(
    IReadOnlyList<string> Keys, RunImageWaitCheck? Check, TimeSpan? Timeout, string? HostJson = null) : RunImageWaitSpec(HostJson)
{
    public bool Equals(RunImageWaitTrigger? other) =>
        other is not null && MachineEquality.Same(Keys, other.Keys) && Equals(Check, other.Check) && Timeout == other.Timeout && HostJson == other.HostJson;

    public override int GetHashCode() => HashCode.Combine(MachineEquality.Count(Keys), Check, Timeout, HostJson);
}

/// <summary>A wait for the time <paramref name="Time"/> that a block asked for (the 1.x Sleep kind); <paramref name="DurationMs"/> is the length it asked for. It has no timeout.</summary>
[Experimental("RWMACHINE001")]
public sealed record RunImageWaitUntil(DateTimeOffset Time, long DurationMs, string? HostJson = null) : RunImageWaitSpec(HostJson);

/// <summary>A wait that evaluates <paramref name="Check"/> every <paramref name="Interval"/>, and when a delivery names one of <paramref name="Keys"/>, until it holds or <paramref name="Timeout"/> passes.</summary>
[Experimental("RWMACHINE001")]
public sealed record RunImageWaitRecheck(
    TimeSpan Interval, RunImageWaitCheck Check, IReadOnlyList<string> Keys, TimeSpan? Timeout, string? HostJson = null) : RunImageWaitSpec(HostJson)
{
    public bool Equals(RunImageWaitRecheck? other) =>
        other is not null && Interval == other.Interval && Equals(Check, other.Check) && MachineEquality.Same(Keys, other.Keys)
        && Timeout == other.Timeout && HostJson == other.HostJson;

    public override int GetHashCode() => HashCode.Combine(Interval, Check, MachineEquality.Count(Keys), Timeout, HostJson);
}

/// <summary>A durable sleep. Its final outputs, canonical, are known when it parks, so nothing but the clock wakes it. Every deadline of the run stays live while it waits.</summary>
[Experimental("RWMACHINE001")]
public sealed record RunImageWaitSleep(DateTimeOffset Time, long DurationMs, string OutputsJson) : RunImageWaitSpec((string?)null);

/// <summary>The node's <c>Expression&lt;Boolean&gt;</c> input a wait evaluates.</summary>
[Experimental("RWMACHINE001")]
public sealed record RunImageWaitCheck(string Input);

/// <summary>Where a run retry restarts after a wake: the position right after the woken node completed, before anything after it ran, or, when the wake
/// faulted, at the woken node with <see cref="Fault"/> to be applied again under the node's error policy.</summary>
[Experimental("RWMACHINE001")]
public sealed record RunImageRestartPoint(
    int Ip, IReadOnlyList<RunImageFrame> Frames, IReadOnlyList<RunImageHandler> Handlers, IReadOnlyList<RunImageLiveValue> LiveValues,
    IReadOnlyList<RunImageNodePath> Skipped, RunImageRestartFault? Fault);

/// <summary>The fault a wake built once, and the leaf's inputs for the history as a canonical JSON object ("{}" when it had none), masked and cut per value at <see cref="MachineBlockPolicy.MaxPayloadValueBytes"/>. Every attempt of the segment applies it
/// again under the node's error policy and records the node's step with those inputs; the block does not run and the wait does not park again. It holds no error flags: a replayed fault
/// is never retried by the node, never escapes its policy and may be attempted again by the run.</summary>
[Experimental("RWMACHINE001")]
public sealed record RunImageRestartFault(string Code, string? Category, string Message, string ExceptionType, string? StackTrace, string ObservedJson)
{
    /// <summary>The fault of <paramref name="error"/> with the inputs the wake observed.</summary>
    public static RunImageRestartFault Of(MachineLeafError error, string observedJson)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new RunImageRestartFault(error.Code, error.Category, error.Message, error.ExceptionType, error.StackTrace, observedJson);
    }

    internal MachineLeafError ToError() => new(Code, Category, Message, ExceptionType, StackTrace, false, false, true);
}

/// <summary>What one leaf carries between its attempts: its retry attempt, the time it may not start before, its deadline, and when it first started.</summary>
[Experimental("RWMACHINE001")]
public sealed record RunImageLeafState(
    RunImageNodePath Node, int RetryAttempt, DateTimeOffset? NotBefore, DateTimeOffset? Deadline, DateTimeOffset? StartedAt);

internal sealed class RunImageHandlerPhaseConverter() : JsonStringEnumConverter<RunImageHandlerPhase>(null, false);

internal sealed class RunImageEndingKindConverter() : JsonStringEnumConverter<RunImageEndingKind>(null, false);

internal sealed class RunImageBackoffConverter() : JsonStringEnumConverter<RunImageBackoff>(null, false);

internal sealed class RunImageNoteRuleConverter() : JsonStringEnumConverter<RunImageNoteRule>(null, false);

internal sealed class RunImageNodePathConverter : JsonConverter<RunImageNodePath>
{
    public override RunImageNodePath Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var segments = JsonSerializer.Deserialize(ref reader, options.GetTypeInfo<RunImageSegment[]>())
            ?? throw new JsonException("A node path is not null.");
        return new RunImageNodePath(segments);
    }

    public override void Write(Utf8JsonWriter writer, RunImageNodePath value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, [.. value.Segments], options.GetTypeInfo<RunImageSegment[]>());
}

internal sealed class MachineNodePathConverter : JsonConverter<MachineNodePath>
{
    public override MachineNodePath Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var segments = JsonSerializer.Deserialize(ref reader, RunImageJsonContext.Default.RunImageSegmentArray)
            ?? throw new JsonException("A node path is not null.");
        try
        {
            return new RunImageNodePath(segments).ToMachine();
        }
        catch (RunImageException ex)
        {
            throw new JsonException(ex.Message, ex);
        }
    }

    public override void Write(Utf8JsonWriter writer, MachineNodePath value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, [.. RunImageNodePath.Of(value).Segments], RunImageJsonContext.Default.RunImageSegmentArray);
}

[JsonSerializable(typeof(RunImage))]
[JsonSerializable(typeof(RunImageSegment[]))]
internal sealed partial class RunImageJsonContext : JsonSerializerContext;
