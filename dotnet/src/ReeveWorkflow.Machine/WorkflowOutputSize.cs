using System.Collections;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using ReeveWorkflow.Core.Execution;

namespace ReeveWorkflow.Machine;

internal static class WorkflowOutputSize
{
    private const int MaxDepth = 64;
    private const long ScalarBytes = 16;

    public static void EnsureWithin(string nodeId, IReadOnlyDictionary<string, object?> outputs, long limitBytes)
    {
        var budget = new Budget(limitBytes);
        foreach (var (name, value) in outputs)
        {
            if (!budget.Take(name.Length + 4) || !Measure(value, budget, 0))
                throw new WorkflowNodeOutputTooLargeException(nodeId, limitBytes);
        }
    }

    internal static long Approximate(object? value, long limitBytes)
    {
        var budget = new Budget(limitBytes);
        Measure(value, budget, 0);
        return budget.Used;
    }

    private sealed class Budget(long limit)
    {
        public long Used { get; private set; }

        public bool Take(long bytes)
        {
            Used += bytes;
            return Used <= limit;
        }
    }

    private static bool Measure(object? value, Budget budget, int depth)
    {
        if (LeafBytes(value) is { } leaf)
            return budget.Take(leaf);

        if (depth >= MaxDepth)
            return budget.Take(ScalarBytes);

        return value switch
        {
            JsonValue jsonValue => budget.Take(jsonValue.TryGetValue<string>(out var jsonText) ? jsonText.Length + 2L : ScalarBytes),
            JsonObject jsonObject => MeasureObject(jsonObject, budget, depth),
            IDictionary map => MeasureMap(map, budget, depth),
            IEnumerable items => MeasureItems(items, budget, depth),
            _ => budget.Take(ScalarBytes)
        };
    }

    private static long? LeafBytes(object? value) => value switch
    {
        null => 4,
        string text => text.Length + 2L,
        byte[] bytes => (bytes.Length + 2L) / 3 * 4 + 2,
        bool or char or byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal
            or DateTime or DateTimeOffset or TimeSpan or Guid or Enum or DateOnly or TimeOnly => ScalarBytes,
        JsonElement element => RawLength(element),
        JsonDocument document => RawLength(document.RootElement),
        _ => null
    };

    private static bool MeasureObject(JsonObject jsonObject, Budget budget, int depth)
    {
        if (!budget.Take(2))
            return false;
        foreach (var (key, member) in jsonObject)
        {
            if (!budget.Take(key.Length + 4L) || !Measure(member, budget, depth + 1))
                return false;
        }

        return true;
    }

    private static bool MeasureMap(IDictionary map, Budget budget, int depth)
    {
        if (!budget.Take(2))
            return false;
        foreach (DictionaryEntry entry in map)
        {
            if (!budget.Take((entry.Key?.ToString()?.Length ?? 4) + 4) || !Measure(entry.Value, budget, depth + 1))
                return false;
        }

        return true;
    }

    private static bool MeasureItems(IEnumerable items, Budget budget, int depth)
    {
        if (!budget.Take(2))
            return false;
        foreach (var item in items)
        {
            if (!budget.Take(1) || !Measure(item, budget, depth + 1))
                return false;
        }

        return true;
    }

    private static long RawLength(JsonElement element)
    {
        try
        {
            return element.ValueKind is JsonValueKind.Undefined ? 4 : JsonMarshal.GetRawUtf8Value(element).Length;
        }
        catch (ObjectDisposedException)
        {
            return ScalarBytes;
        }
    }
}
