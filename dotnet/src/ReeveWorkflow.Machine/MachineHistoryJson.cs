using System.Buffers;
using System.Text;
using System.Text.Json;

namespace ReeveWorkflow.Machine;

internal static class MachineHistoryJson
{
    public static string Chain(IReadOnlyList<Guid> startChain)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (var id in startChain)
                writer.WriteStringValue(id);
            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static string? Map(IReadOnlyDictionary<string, JsonElement>? values)
    {
        if (values is null or { Count: 0 })
            return null;
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var (name, value) in values)
            {
                writer.WritePropertyName(name);
                value.WriteTo(writer);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
