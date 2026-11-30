using System.Collections;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using ReeveWorkflow.Abstractions;

namespace ReeveWorkflow.Core.Execution;

/// <summary>A node's outputs were larger than <see cref="WorkflowGraphExecutorOptions.MaxNodeOutputBytes"/>.</summary>
public sealed class WorkflowNodeOutputTooLargeException(string nodeId, long limitBytes)
    : Exception($"{WorkflowErrorCodes.BlockOutputTooLarge}: the outputs of node '{nodeId}' are larger than the {limitBytes}-byte limit on one node's outputs."),
        IWorkflowCodedException
{
    /// <summary>Always <see cref="WorkflowErrorCodes.BlockOutputTooLarge"/>.</summary>
    public string Code => WorkflowErrorCodes.BlockOutputTooLarge;

    /// <summary>The node whose outputs were too large.</summary>
    public string NodeId { get; } = nodeId;

    /// <summary>The limit they broke, in bytes.</summary>
    public long LimitBytes { get; } = limitBytes;
}

/// <summary>Measures a node's outputs against the per-node cap without copying or serialising them: strings, byte
/// arrays, collections, maps and JSON values are walked and counted, stopping as soon as the limit is passed; a host
/// type of no known shape counts as one scalar.</summary>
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

        public long Left => Math.Max(0, limit - Used);
    }

    private static bool Measure(object? value, Budget budget, int depth)
    {
        switch (value)
        {
            case null:
                return budget.Take(4);
            case string text:
                return budget.Take(text.Length + 2L);
            case byte[] bytes:
                return budget.Take((bytes.Length + 2L) / 3 * 4 + 2);
            case bool or char or byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal
                or DateTime or DateTimeOffset or TimeSpan or Guid or Enum or DateOnly or TimeOnly:
                return budget.Take(ScalarBytes);
            case JsonElement element:
                return budget.Take(RawLength(element));
            case JsonDocument document:
                return budget.Take(RawLength(document.RootElement));
        }

        if (depth >= MaxDepth)
            return budget.Take(ScalarBytes);

        switch (value)
        {
            case JsonValue jsonValue:
                return jsonValue.TryGetValue<string>(out var jsonText) ? budget.Take(jsonText.Length + 2L) : budget.Take(ScalarBytes);
            case JsonObject jsonObject:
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
            case IDictionary map:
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
            case IEnumerable items:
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
            default:
                // A host type of no known shape is not written out here (that would run its getters and cost a
                // serialisation per node); it counts as one scalar. Strings, collections and JSON — what an expression
                // or a loop can grow — are counted in full.
                return budget.Take(ScalarBytes);
        }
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
