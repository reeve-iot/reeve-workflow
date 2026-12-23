using System.Text.Json.Serialization;

namespace ReeveWorkflow.Machine;

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(WorkflowSleepConfig))]
[JsonSerializable(typeof(WorkflowNodeErrorNote))]
internal sealed partial class MachineNoteJsonContext : JsonSerializerContext;

internal sealed record WorkflowNodeErrorNote(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("blockTypeId")] string BlockTypeId,
    [property: JsonPropertyName("nodeId")] string NodeId,
    [property: JsonPropertyName("caughtBy")] string? CaughtBy,
    [property: JsonPropertyName("policy")] string Policy,
    [property: JsonPropertyName("timestampUtc")] DateTimeOffset TimestampUtc);
