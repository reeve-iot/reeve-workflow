using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using ReeveWorkflow.Core.Execution;

namespace ReeveWorkflow.Machine.Testing;

internal static class MachineHistory
{
    private const int DefaultMaxPayloadValueBytes = 8 * 1024;

    public static IReadOnlyList<string> Steps(IEnumerable<MachineEvent> events, int attempt, int maxPayloadValueBytes = DefaultMaxPayloadValueBytes) =>
        [.. events.OfType<NodeFinished>().Where(step => step.Attempt == attempt).Select(step =>
            $"{step.Node.NodeId}|{step.BlockTypeId}|{step.Status}|{step.Error?.Message}|{NormalisedJson(step.Error?.ErrorJson)}"
            + $"|{Inputs(step.Inputs)}|{Payload(step.Outputs?.ToDictionary(entry => entry.Key, entry => (object?)entry.Value), maxPayloadValueBytes)}")];

    public static IReadOnlyList<string> Log(IEnumerable<MachineEvent> events, int attempt) =>
        [.. events.OfType<NodeLogged>().Where(entry => entry.Attempt == attempt).Select(entry => $"{entry.Node.NodeId}|{entry.Level}|{entry.Message}")];

    private static string Payload(IReadOnlyDictionary<string, object?>? values, int maxPayloadValueBytes) =>
        values is null ? "-" : NormalisedJson(PayloadSanitizer.SerializeAndSanitize(values, maxPayloadValueBytes));

    private static string Inputs(IReadOnlyDictionary<string, JsonElement>? values) =>
        values is null ? "-" : NormalisedJson(JsonSerializer.Serialize(values));

    private static string NormalisedJson(string? json) => json is null ? "-" : MachineCanonical.Sorted(JsonNode.Parse(json))?.ToJsonString() ?? "null";
}
