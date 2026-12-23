using System.Text.Json;
using System.Text.Json.Nodes;

namespace ReeveWorkflow.Machine;

internal static class RunImageWaitRules
{
    public static TimeSpan? TimeoutOf(RunImageWaitSpec spec) => spec switch
    {
        RunImageWaitTrigger trigger => trigger.Timeout,
        RunImageWaitRecheck recheck => recheck.Timeout,
        _ => null,
    };

    public static DateTimeOffset? DueAt(RunImageWaiting waiting, MachineDue due) => (due, waiting.Spec) switch
    {
        (MachineDue.TimedOut, var spec) => TimeoutOf(spec) is { } timeout ? waiting.Since + timeout : null,
        (MachineDue.RecheckDue, RunImageWaitRecheck) => waiting.NextCheck,
        (MachineDue.UntilReached, RunImageWaitUntil until) => until.Time,
        _ => null,
    };

    public static bool IsParked(RunImagePending pending) => pending is RunImageWaiting { Spec: not RunImageWaitSleep };

    public static bool HoldsDeadlines(RunImagePending pending) => IsParked(pending) || pending is RunImageRestarting;

    public static bool IsWakeFault(MachineLeafError error) => !error.Retryable && error.EscapesPolicy != error.RunRetryable;

    public static bool IsReplayedFault(MachineLeafError error) => !error.Retryable && !error.EscapesPolicy && error.RunRetryable;

    public static IReadOnlyDictionary<string, JsonElement> SleepOutputs(RunImageWaitSleep sleep) => ObjectOf(sleep.OutputsJson);

    public static Dictionary<string, JsonElement> ObjectOf(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.EnumerateObject().ToDictionary(property => property.Name, property => property.Value.Clone());
    }

    public static string CanonicalObject(IReadOnlyDictionary<string, JsonElement> values)
    {
        var map = new JsonObject();
        foreach (var entry in values.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            map[entry.Key] = JsonNode.Parse(entry.Value.GetRawText());
        return Canonical(map.ToJsonString());
    }

    public static string Canonical(string json) => Sorted(JsonNode.Parse(json))?.ToJsonString() ?? "null";

    public static string? Check(RunImageWaitSpec spec)
    {
        switch (spec)
        {
            case RunImageWaitTrigger trigger:
                return Keys(trigger.Keys, nonEmpty: true) ?? Timeout(trigger.Timeout) ?? CheckInput(trigger.Check) ?? Host(trigger.HostJson);
            case RunImageWaitUntil until:
                return until.DurationMs < 0 ? "an Until wait holds a negative duration" : Host(until.HostJson);
            case RunImageWaitRecheck recheck:
                if (recheck.Interval <= TimeSpan.Zero)
                    return "a recheck wait holds an interval that is not positive";
                return Keys(recheck.Keys, nonEmpty: false) ?? Timeout(recheck.Timeout) ?? CheckInput(recheck.Check) ?? Host(recheck.HostJson);
            case RunImageWaitSleep sleep:
                return sleep.DurationMs < 0 ? "a sleep wait holds a negative duration" : ObjectJson(sleep.OutputsJson, "the sleep's outputs");
            default:
                return "the wait is of a kind the machine does not know";
        }
    }

    public static string? CheckWaiting(RunImageWaiting waiting)
    {
        if (Check(waiting.Spec) is { } problem)
            return problem;
        if (waiting.Spec is RunImageWaitRecheck ? waiting.NextCheck is null || waiting.NextCheck < waiting.Since : waiting.NextCheck is not null)
            return "the wait holds a next check that does not fit its kind";
        return ObjectJson(waiting.ObservedJson, "the observed inputs");
    }

    private static string? Keys(IReadOnlyList<string>? keys, bool nonEmpty)
    {
        if (keys is null || keys.Any(string.IsNullOrWhiteSpace))
            return "a wait holds a blank key";
        if (nonEmpty && keys.Count == 0)
            return "a trigger wait holds no key";
        if (keys.Distinct(StringComparer.Ordinal).Count() != keys.Count)
            return "a wait holds a key twice";
        return keys.SequenceEqual(keys.Order(StringComparer.Ordinal)) ? null : "a wait's keys are not sorted";
    }

    private static string? Timeout(TimeSpan? timeout) => timeout is { } value && value <= TimeSpan.Zero ? "a wait holds a timeout that is not positive" : null;

    private static string? CheckInput(RunImageWaitCheck? check) =>
        check is not null && string.IsNullOrWhiteSpace(check.Input) ? "a wait names no input to check" : null;

    private static string? Host(string? hostJson)
    {
        if (hostJson is null)
            return null;
        try
        {
            return Canonical(hostJson) == hostJson ? null : "a wait's host data is not canonical JSON";
        }
        catch (JsonException)
        {
            return "a wait's host data is not JSON";
        }
        catch (ArgumentException)
        {
            return "a wait's host data repeats a member name";
        }
    }

    internal static string? ObjectJson(string? json, string what)
    {
        if (json is null)
            return $"{what} are missing";
        try
        {
            return JsonNode.Parse(json) is JsonObject && Canonical(json) == json ? null : $"{what} are not a canonical JSON object";
        }
        catch (JsonException)
        {
            return $"{what} are not JSON";
        }
        catch (ArgumentException)
        {
            return $"{what} repeat a member name";
        }
    }

    private static JsonNode? Sorted(JsonNode? node) => node switch
    {
        JsonObject map => new JsonObject(map.OrderBy(entry => entry.Key, StringComparer.Ordinal).Select(entry => KeyValuePair.Create(entry.Key, Sorted(entry.Value?.DeepClone())))),
        JsonArray list => new JsonArray([.. list.Select(item => Sorted(item?.DeepClone()))]),
        _ => node?.DeepClone(),
    };
}
