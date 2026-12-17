using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine.Testing;

/// <summary>The node-level history of a run as comparable lines, for the machine's events and for what the 1.x executor recorded. A step line is
/// node, block type, status, error message, error JSON without its time, inputs and outputs; a log line is node, level and message.</summary>
[Experimental("RWMACHINE001")]
public static class MachineHistory
{
    private const int DefaultMaxPayloadValueBytes = 8 * 1024;

    /// <summary>The steps the machine's events record for <paramref name="attempt"/>, in order.</summary>
    public static IReadOnlyList<string> Steps(IEnumerable<MachineEvent> events, int attempt, int maxPayloadValueBytes = DefaultMaxPayloadValueBytes) =>
        [.. StepLines(events, attempt, maxPayloadValueBytes).Select(line => line.Text)];

    /// <summary>The steps the 1.x executor recorded in <paramref name="attempt"/>, in order.</summary>
    public static IReadOnlyList<string> Steps(MachineOneXAttempt attempt) => [.. StepLines(attempt).Select(line => line.Text)];

    /// <summary>The log entries the machine's events record for <paramref name="attempt"/>, in order.</summary>
    public static IReadOnlyList<string> Log(IEnumerable<MachineEvent> events, int attempt) => [.. LogLines(events, attempt).Select(line => line.Text)];

    /// <summary>The log entries the 1.x executor recorded in <paramref name="attempt"/>, in order.</summary>
    public static IReadOnlyList<string> Log(MachineOneXAttempt attempt) => [.. LogLines(attempt).Select(line => line.Text)];

    internal static IReadOnlyList<HistoryLine> StepLines(IEnumerable<MachineEvent> events, int attempt, int maxPayloadValueBytes) =>
        [.. events.OfType<NodeFinished>().Where(step => step.Attempt == attempt).Select(step => new HistoryLine(
            step.Node.NodeId,
            $"{step.Node.NodeId}|{step.BlockTypeId}|{step.Status}|{step.Error?.Message}|{NormalisedError(step.Error?.ErrorJson)}"
            + $"|{Payload(step.Inputs, maxPayloadValueBytes)}|{Outputs(Payload(step.Outputs?.ToDictionary(entry => entry.Key, entry => (object?)entry.Value), maxPayloadValueBytes))}"))];

    internal static IReadOnlyList<HistoryLine> StepLines(MachineOneXAttempt attempt) =>
        [.. attempt.Steps.Select(step => new HistoryLine(
            step.NodeId,
            $"{step.NodeId}|{step.NodeType}|{step.Status}|{step.ErrorMessage}|{NormalisedError(step.ErrorJson)}|{NormalisedJson(step.InputsJson)}|{Outputs(NormalisedJson(step.OutputsJson))}"))];

    internal static IReadOnlyList<HistoryLine> LogLines(IEnumerable<MachineEvent> events, int attempt) =>
        [.. events.OfType<NodeLogged>().Where(entry => entry.Attempt == attempt)
            .Select(entry => new HistoryLine(entry.Node.NodeId, $"{entry.Node.NodeId}|{entry.Level}|{entry.Message}"))];

    internal static IReadOnlyList<HistoryLine> LogLines(MachineOneXAttempt attempt) =>
        [.. attempt.Log.Select(entry => new HistoryLine(entry.NodeId, $"{entry.NodeId}|{entry.Level}|{entry.Message}"))];

    private static string Payload(IReadOnlyDictionary<string, object?>? values, int maxPayloadValueBytes) =>
        values is null ? "-" : NormalisedJson(PayloadSanitizer.SerializeAndSanitize(values, maxPayloadValueBytes));

    private static string Outputs(string json)
    {
        if (json == "-")
            return json;
        var node = JsonNode.Parse(json);
        if (node is JsonObject { } map && map["_error"] is JsonObject error)
            error.Remove("timestampUtc");
        return node?.ToJsonString() ?? "null";
    }

    private static string NormalisedJson(string? json) => json is null ? "-" : MachineCanonical.Sorted(JsonNode.Parse(json))?.ToJsonString() ?? "null";

    private static string NormalisedError(string? errorJson)
    {
        if (errorJson is null)
            return "-";
        var node = JsonNode.Parse(errorJson)!.AsObject();
        node.Remove("timestampUtc");
        return MachineCanonical.Sorted(node)!.ToJsonString();
    }

    internal sealed record HistoryLine(string Node, string Text);
}
