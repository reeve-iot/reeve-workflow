using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine;

/// <summary>How an attempt of a run ended while the run goes on to another attempt: what the run's row says if a cancel ends it before that attempt begins.</summary>
/// <param name="Status">The status the attempt ended with.</param>
/// <param name="Message">The attempt's message, or null.</param>
/// <param name="At">The instant the attempt ended.</param>
[Experimental("RWMACHINE001")]
public sealed record MachineHistoryEnding(WorkflowExecutionStatus Status, string? Message, DateTimeOffset At);

/// <summary>What the history of a run remembers between two commits: where the next step sorts, how many steps and entries the current segment recorded, the current attempt, and the ending of an attempt that a retry follows. The caller stores it
/// with the run, hands it to <see cref="MachineHistoryProjection.Project"/> with the events of the next commit, and stores the cursor it returns. It reads and writes as JSON with <see cref="ToJson"/> and <see cref="FromJson"/>.</summary>
/// <param name="ExecutionId">The run's execution id, empty before the first attempt begins.</param>
/// <param name="Attempt">The current attempt, 0 before the first begins.</param>
/// <param name="NextSortOrder">The sort order of the next step, which counts across every attempt of the run.</param>
/// <param name="SegmentSteps">The steps the current segment recorded.</param>
/// <param name="SegmentEntries">The log entries the current segment recorded.</param>
/// <param name="Waiting">A node waits, a durable sleep included.</param>
/// <param name="Resuming">A node waits on something other than a durable sleep, so the next event begins a new segment.</param>
/// <param name="Parked">The run has waited on something other than a durable sleep at least once; no log entry of it is recorded from then on, as 1.x records none in a resumed run. A durable sleep is not a park: 1.x sleeps in process when it records log entries.</param>
/// <param name="RetryEnding">The ending of the last attempt while the next one has not begun, or null.</param>
/// <param name="Ended">The run's row has been ended.</param>
[Experimental("RWMACHINE001")]
public sealed record MachineHistoryCursor(
    Guid ExecutionId, int Attempt, int NextSortOrder, int SegmentSteps, int SegmentEntries, bool Waiting, bool Resuming, bool Parked,
    MachineHistoryEnding? RetryEnding, bool Ended)
{
    /// <summary>The cursor of a run whose first attempt has not begun.</summary>
    public static MachineHistoryCursor Initial { get; } = new(Guid.Empty, 0, 0, 0, 0, false, false, false, null, false);

    /// <summary>Writes the cursor as JSON.</summary>
    public string ToJson() => JsonSerializer.Serialize(this, MachineHistoryJsonContext.Default.MachineHistoryCursor);

    /// <summary>Reads a cursor written by <see cref="ToJson"/>.</summary>
    /// <exception cref="MachineHistoryException"><see cref="MachineHistoryRules.CursorMalformed"/>: the text is not JSON, misses a member, names one the cursor does not have, or describes a cursor no run has.</exception>
    public static MachineHistoryCursor FromJson(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        MachineHistoryCursor? cursor;
        try
        {
            cursor = JsonSerializer.Deserialize(json, MachineHistoryJsonContext.Default.MachineHistoryCursor);
        }
        catch (JsonException ex)
        {
            throw Malformed("The history cursor does not read. It was cut short or is not a history cursor; the run's history cannot continue from it.", ex);
        }

        return cursor is not null && cursor.Problem() is null
            ? cursor
            : throw Malformed($"The history cursor says something no run's cursor says ({cursor?.Problem() ?? "it is null"}); the run's history cannot continue from it.");
    }

    private string? Problem()
    {
        if (Attempt < 0 || NextSortOrder < 0 || SegmentSteps < 0 || SegmentEntries < 0)
            return "a negative count";
        if (Attempt == 0)
            return this == Initial ? null : "a run that has not begun, with a history";
        if (ExecutionId == Guid.Empty)
            return "a run that has begun, with no execution id";
        if (RetryEnding is { Status: not WorkflowExecutionStatus.Failed })
            return "an attempt that a retry follows but that did not end failed";
        if (Resuming && !Waiting)
            return "a run that resumes with no node waiting";
        return Ended && (RetryEnding is not null || Waiting) || RetryEnding is not null && Waiting
            ? "a run that is ended, retrying and waiting at once"
            : null;
    }

    private static MachineHistoryException Malformed(string message, Exception? inner = null) =>
        new(MachineHistoryRules.CursorMalformed, message, inner);
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true, RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false)]
[JsonSerializable(typeof(MachineHistoryCursor))]
internal sealed partial class MachineHistoryJsonContext : JsonSerializerContext;
