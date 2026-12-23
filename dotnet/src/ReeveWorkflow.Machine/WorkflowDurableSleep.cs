using System.Text.Json;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine;
internal sealed record WorkflowSleepConfig(long DurationMs, DateTimeOffset WakeAtUtc);

internal static class WorkflowDurableSleep
{
    public const string ResumeReason = WorkflowResumeDecisions.SleepReason;
    public const string DurationKey = "durationMs";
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
            return JsonSerializer.Deserialize(configJson, MachineNoteJsonContext.Default.WorkflowSleepConfig)?.DurationMs;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
