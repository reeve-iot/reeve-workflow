using System.Buffers;
using System.Text;
using System.Text.Json;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine;

internal sealed class PersistedPayloadException(string path, string? nodeId, string? port, string reason, Exception? inner = null)
    : Exception($"{path}{(nodeId is null ? "" : $", node '{nodeId}'")}{(port is null ? "" : $", port '{port}'")}: {reason}", inner)
{
    public string PayloadPath { get; } = path;

    public string? NodeId { get; } = nodeId;

    public string? Port { get; } = port;
}

internal static class PersistedValueCodec
{
    internal static string WriteAnswer(
        IReadOnlyDictionary<string, object?> outputs, IReadOnlyDictionary<string, ClosedPortType?> outputTypes)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var (port, value) in outputs)
            {
                writer.WritePropertyName(port);
                WriteValue(writer, outputTypes.GetValueOrDefault(port), value);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    internal static Dictionary<string, JsonElement> WriteVariables(
        IReadOnlyDictionary<string, object?> values, IReadOnlyDictionary<string, ClosedPortType> types)
    {
        var written = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (name, value) in values)
        {
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
                types[name].WriteTo(writer, value);
            using var document = JsonDocument.Parse(buffer.WrittenMemory);
            written[name] = document.RootElement.Clone();
        }

        return written;
    }

    internal static string WriteTriggerEnvelope(Guid? triggerId, TriggerEnvelope? envelope)
    {
        if (!triggerId.HasValue && envelope is null)
            return "{}";
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            if (triggerId.HasValue)
            {
                writer.WritePropertyName(TriggerEnvelope.TriggerIdKey);
                JsonSerializer.Serialize(writer, triggerId.Value, CoreJson.Info<Guid>());
            }

            if (envelope is not null)
            {
                writer.WritePropertyName(TriggerEnvelope.FiredAtKey);
                JsonSerializer.Serialize(writer, envelope.FiredAtUtc, CoreJson.Info<DateTimeOffset>());
                if (envelope.Payload.Count > 0)
                {
                    writer.WritePropertyName(TriggerEnvelope.PayloadKey);
                    writer.WriteStartObject();
                    foreach (var (key, value) in envelope.Payload)
                    {
                        var type = envelope.Terms?.GetValueOrDefault(key)
                            ?? throw new InvalidOperationException($"The trigger payload key '{key}' holds no term to be written by.");
                        writer.WritePropertyName(key);
                        type.WriteTo(writer, value);
                    }

                    writer.WriteEndObject();
                }
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteValue(Utf8JsonWriter writer, ClosedPortType? type, object? value)
    {
        if (type is not null && (value is null || !type.IsJsonSerializable || type.ClrType.IsInstanceOfType(type.Normalised(value))))
            type.WriteTo(writer, value);
        else
            JsonSerializer.Serialize(writer, value, CoreJson.Any);
    }

    internal static IReadOnlyDictionary<string, object?> ReadAnswer(
        string? json, IReadOnlyDictionary<string, ClosedPortType?> outputTypes, string path, string? nodeId)
    {
        var read = new Dictionary<string, object?>(StringComparer.Ordinal);
        using var document = Parse(json, path, nodeId);
        if (document is null)
            return read;

        foreach (var entry in document.RootElement.EnumerateObject())
        {
            if (!outputTypes.TryGetValue(entry.Name, out var type))
                continue;
            read[entry.Name] = type is null ? UntypedAny(entry.Value) : Read(type, entry.Value, path, nodeId, entry.Name);
        }

        return read;
    }

    internal static IReadOnlyDictionary<string, ClosedPortType?> CallTypes(CompiledNode container, string subCanvas, CompiledCanvas called)
    {
        var types = new Dictionary<string, ClosedPortType?>(called.OutputTypes, StringComparer.Ordinal);
        foreach (var port in container.OutputPorts)
        {
            if (port.Sources.TryGetValue(subCanvas, out var rawKey) && called.OutputTypes.TryGetValue(rawKey, out var type))
                types.TryAdd(port.Name, type);
        }

        return types;
    }

    internal static (Guid? TriggerId, TriggerEnvelope? Envelope) ReadTriggerEnvelope(
        string? json, Func<string, ClosedPortType?> termOf)
    {
        const string path = "trigger";
        using var document = Parse(json, path);
        if (document is null)
            return (null, null);

        var root = document.RootElement;
        var hasId = root.TryGetProperty(TriggerEnvelope.TriggerIdKey, out var idElement);
        var hasFiredAt = root.TryGetProperty(TriggerEnvelope.FiredAtKey, out var firedAtElement);
        var hasPayload = root.TryGetProperty(TriggerEnvelope.PayloadKey, out var payloadElement);
        if (!hasId && !hasFiredAt && !hasPayload)
            return (null, null);

        var triggerId = hasId ? ReadTriggerId(idElement, path) : (Guid?)null;

        if (!hasFiredAt && !hasPayload)
            return (triggerId, null);
        if (!hasFiredAt || firedAtElement.ValueKind != JsonValueKind.String
            || !WorkflowDateTimeText.TryRead(firedAtElement, out var firedAt))
            throw new PersistedPayloadException(path, null, TriggerEnvelope.FiredAtKey, "not the time of a fire");

        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        var terms = new Dictionary<string, ClosedPortType>(StringComparer.Ordinal);
        if (hasPayload)
            ReadTriggerPayload(payloadElement, path, termOf, values, terms);

        return (triggerId, new TriggerEnvelope(firedAt, values) { Terms = terms });
    }

    private static Guid ReadTriggerId(JsonElement idElement, string path) =>
        idElement.ValueKind == JsonValueKind.String && idElement.TryGetGuid(out var id)
            ? id
            : throw new PersistedPayloadException(path, null, TriggerEnvelope.TriggerIdKey, "not a trigger id");

    private static void ReadTriggerPayload(
        JsonElement payloadElement, string path, Func<string, ClosedPortType?> termOf,
        Dictionary<string, object?> values, Dictionary<string, ClosedPortType> terms)
    {
        if (payloadElement.ValueKind != JsonValueKind.Object)
            throw new PersistedPayloadException(path, null, TriggerEnvelope.PayloadKey, "not a JSON object");
        foreach (var property in payloadElement.EnumerateObject())
        {
            if (termOf(property.Name) is not { } type)
                continue;
            values[property.Name] = Read(type, property.Value, path, null, property.Name);
            terms[property.Name] = type;
        }
    }

    internal static object? Read(ClosedPortType type, JsonElement value, string path, string? nodeId, string? port)
    {
        try
        {
            return type.FromJson(value);
        }
        catch (PersistedValueReadException ex)
        {
            throw new PersistedPayloadException(path, nodeId, port, ex.Reason, ex);
        }
    }

    private static JsonDocument? Parse(string? json, string path, string? nodeId = null)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new PersistedPayloadException(path, nodeId, null, "the payload is not JSON", ex);
        }

        if (document.RootElement.ValueKind == JsonValueKind.Object)
            return document;
        document.Dispose();
        throw new PersistedPayloadException(path, nodeId, null, "the payload is not a JSON object");
    }

    internal static object? UntypedAny(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Number when element.TryGetInt64(out var whole) => whole,
        JsonValueKind.Number => element.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null => null,
        JsonValueKind.Object => element.EnumerateObject().ToDictionary(p => p.Name, p => UntypedAny(p.Value)),
        JsonValueKind.Array => element.EnumerateArray().Select(UntypedAny).ToList(),
        _ => element.GetRawText(),
    };
}
