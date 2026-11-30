using System.Buffers;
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

/// <summary>Measures a node's outputs against the per-node cap without copying them: strings, collections and JSON
/// values are walked and counted, and anything else is written as JSON into a counter that stops at the limit.</summary>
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
            case JsonNode node:
                return Serialized(node, budget);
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
                return Serialized(value, budget);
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

    private static bool Serialized(object value, Budget budget)
    {
        var counter = new CountingWriter(budget.Left);
        try
        {
            using var writer = new Utf8JsonWriter(counter);
            JsonSerializer.Serialize(writer, value, value.GetType(), JsonSerializerOptions.Web);
            writer.Flush();
        }
        catch (LimitReachedException)
        {
            return budget.Take(budget.Left + 1);
        }
        catch (Exception ex) when (ex is NotSupportedException or JsonException or InvalidOperationException)
        {
            return budget.Take(ScalarBytes);
        }

        return budget.Take(counter.Written);
    }

    private sealed class LimitReachedException : Exception;

    /// <summary>An <see cref="IBufferWriter{T}"/> that keeps nothing: it counts what is written into one reused
    /// buffer and throws once the count passes the budget.</summary>
    private sealed class CountingWriter(long limit) : IBufferWriter<byte>
    {
        private byte[] buffer = new byte[1024];

        public long Written { get; private set; }

        public void Advance(int count)
        {
            Written += count;
            if (Written > limit)
                throw new LimitReachedException();
        }

        public Memory<byte> GetMemory(int sizeHint = 0) => Ensure(sizeHint);

        public Span<byte> GetSpan(int sizeHint = 0) => Ensure(sizeHint).Span;

        private Memory<byte> Ensure(int sizeHint)
        {
            if (sizeHint > buffer.Length)
                buffer = new byte[Math.Max(sizeHint, buffer.Length * 2)];
            return buffer;
        }
    }
}
