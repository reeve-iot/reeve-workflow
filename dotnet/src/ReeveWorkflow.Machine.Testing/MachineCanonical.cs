using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine.Testing;

internal static class MachineCanonical
{
    private const string StackTraceName = "StackTrace";

    public static string Json(object? value) => Node(value)?.ToJsonString() ?? "null";

    public static IReadOnlyList<string> Events(IEnumerable<MachineEvent> events) => [.. events.Select(Json)];

    public static string Image(RunImage image) =>
        WithoutStackTraces(JsonNode.Parse(System.Text.Encoding.UTF8.GetString(RunImageSerializer.Serialize(image).Utf8Json)))!.ToJsonString();

    public static string Outcome(MachineOutcome outcome, bool withNode = true) => outcome switch
    {
        MachineOutcome.Completed completed => "completed:" + Json(completed.Outputs),
        MachineOutcome.Failed failed => $"failed:{failed.Failure.Code}|{(withNode ? failed.Failure.NodeId ?? "-" : "*")}|{failed.Failure.Message}",
        MachineOutcome.TimedOut => "timed_out",
        MachineOutcome.Cancelled => "cancelled",
        _ => Json(outcome),
    };

    public static (string Text, bool NamesNode) OneXOutcome(MachineOneXRun run, MachineCompiledWorkflow compiled)
    {
        var last = run.Last;
        return last.Failure switch
        {
            null => ("completed:" + OneXOutputs(run.Outputs!, compiled), true),
            SuspendedWorkflowException suspended => ($"suspended:{suspended.SuspendResult.Kind}", true),
            _ when last.Ending?.Outcome == WorkflowAttemptOutcome.TimedOut => ("timed_out", true),
            _ when last.Ending?.Outcome == WorkflowAttemptOutcome.Cancelled => ("cancelled", true),
            WorkflowNodeExecutionException node => ($"failed:{WorkflowFailureCoding.OfNode(node).Code}|{node.NodeId}|{node.Message}", true),
            var other => ($"failed:{WorkflowFailureCoding.Of(other).Code}|*|{other.Message}", false),
        };
    }

    private static string OneXOutputs(IReadOnlyDictionary<string, object?> outputs, MachineCompiledWorkflow compiled)
    {
        try
        {
            return Json(RunImageValues.WriteRunOutputs(outputs, compiled.OutputTypes));
        }
        catch (Exception ex) when (ExpressionJsonValue.Unwritable(ex))
        {
            return Json(outputs);
        }
    }

    private static JsonNode? Node(object? value)
    {
        switch (value)
        {
            case null:
                return null;
            case string text:
                return JsonValue.Create(text);
            case bool flag:
                return JsonValue.Create(flag);
            case JsonElement element:
                return Sorted(JsonNode.Parse(element.GetRawText()));
            case JsonNode node:
                return Sorted(JsonNode.Parse(node.ToJsonString()));
            case DateTimeOffset moment:
                return JsonValue.Create(moment.ToString("O", CultureInfo.InvariantCulture));
            case Guid id:
                return JsonValue.Create(id.ToString());
            case TimeSpan span:
                return JsonValue.Create(span.ToString("c", CultureInfo.InvariantCulture));
            case Enum choice:
                return JsonValue.Create(choice.ToString());
            case MachineNodePath path:
                return JsonValue.Create(path.ToString());
            case double or float when !double.IsFinite(Convert.ToDouble(value, CultureInfo.InvariantCulture)):
                return JsonValue.Create(Convert.ToDouble(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture));
            case var number when number.GetType().IsPrimitive || number is decimal:
                return JsonSerializer.SerializeToNode(number, number.GetType());
        }

        var type = value.GetType();
        if (value is IEnumerable sequence && TryEntries(type, sequence, out var entries))
        {
            var map = new JsonObject();
            foreach (var (key, entry) in entries.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                map[key] = Node(entry);
            return map;
        }

        if (value is IEnumerable items)
        {
            var array = new JsonArray();
            foreach (var item in items)
                array.Add(Node(item));
            return array;
        }

        var shape = new JsonObject { ["$"] = type.Name };
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                     .Where(candidate => candidate.GetIndexParameters().Length == 0 && candidate.Name is not ("EqualityContract" or StackTraceName))
                     .OrderBy(candidate => candidate.Name, StringComparer.Ordinal))
            shape[property.Name] = Node(property.GetValue(value));
        return shape;
    }

    private static JsonNode? WithoutStackTraces(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject map:
                foreach (var key in map.Select(pair => pair.Key).Where(key => key.Equals(StackTraceName, StringComparison.OrdinalIgnoreCase)).ToList())
                    map.Remove(key);
                foreach (var child in map.Select(pair => pair.Value).ToList())
                    WithoutStackTraces(child);
                break;
            case JsonArray array:
                foreach (var item in array)
                    WithoutStackTraces(item);
                break;
        }

        return node;
    }

    private static bool TryEntries(Type type, IEnumerable sequence, out List<(string Key, object? Value)> entries)
    {
        entries = [];
        var pair = type.GetInterfaces().Append(type)
            .FirstOrDefault(candidate => candidate.IsGenericType && candidate.GetGenericTypeDefinition() == typeof(IEnumerable<>)
                && candidate.GetGenericArguments()[0] is { IsGenericType: true } element
                && element.GetGenericTypeDefinition() == typeof(KeyValuePair<,>) && element.GetGenericArguments()[0] == typeof(string));
        if (pair is null)
            return false;
        foreach (var item in sequence)
        {
            var itemType = item.GetType();
            entries.Add(((string)itemType.GetProperty("Key")!.GetValue(item)!, itemType.GetProperty("Value")!.GetValue(item)));
        }

        return true;
    }

    internal static JsonNode? Sorted(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject map:
                var ordered = new JsonObject();
                foreach (var key in map.Select(pair => pair.Key).Order(StringComparer.Ordinal).ToList())
                {
                    var child = map[key];
                    map.Remove(key);
                    ordered[key] = Sorted(child);
                }

                return ordered;
            case JsonArray array:
                var items = array.ToList();
                array.Clear();
                foreach (var item in items)
                    array.Add(Sorted(item));
                return array;
            default:
                return node;
        }
    }
}
