using System.Text.Json;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Core.Execution;

/// <summary>What a parked sleep reads back when it wakes.</summary>
public static class WorkflowDurableSleep
{
    /// <summary>The <c>_resumeReason</c> a woken sleep carries.</summary>
    public const string ResumeReason = WorkflowResumeDecisions.SleepReason;

    /// <summary>The outcome key the sleep's length travels under, because a resume is not handed the row's config.</summary>
    public const string DurationKey = "durationMs";

    /// <summary>The outcome a due sleep wakes with. A config that cannot be read reports the length it was parked for.</summary>
    public static string OutcomeJson(string configJson, DateTimeOffset suspendedAtUtc, DateTimeOffset timeoutAtUtc)
    {
        var durationMs = ReadDurationMs(configJson)
            ?? (long)Math.Max(0, (timeoutAtUtc - suspendedAtUtc).TotalMilliseconds);

        return JsonSerializer.Serialize(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [WorkflowResumeDecisions.OutcomeKey] = WorkflowWaitOutcomes.Satisfied,
            [WorkflowResumeDecisions.ResumeReasonKey] = ResumeReason,
            [DurationKey] = durationMs
        }, CoreJson.Info<Dictionary<string, object?>>());
    }

    /// <summary>The outputs the woken sleep node reports.</summary>
    /// <exception cref="JsonException">The outcome does not parse or is not an object, or its duration is not an Int.</exception>
    public static IReadOnlyDictionary<string, object?> ResumedOutputs(string outcomeJson)
    {
        var durationMs = 0L;
        using (var outcome = JsonDocument.Parse(outcomeJson))
        {
            if (outcome.RootElement.ValueKind != JsonValueKind.Object)
                throw new JsonException($"The sleep's outcome is {outcome.RootElement.ValueKind}, not an object.");
            if (outcome.RootElement.TryGetProperty(DurationKey, out var value))
            {
                durationMs = value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var parsed)
                    ? parsed
                    : throw new JsonException($"The sleep's '{DurationKey}' is {value.ValueKind}, not an Int.");
            }
        }

        return new Dictionary<string, object?>
        {
            ["Completed"] = true,
            ["DurationMs"] = Math.Max(0L, durationMs)
        };
    }

    private static long? ReadDurationMs(string configJson)
    {
        try
        {
            return JsonSerializer.Deserialize(configJson, CoreJson.Info<WorkflowSleepConfig>())?.DurationMs;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
