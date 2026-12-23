using System.Text.Json;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine;

internal static class MachineRunValues
{
    internal static Dictionary<string, object?> BuildResultOutputs(
        Dictionary<string, IReadOnlyDictionary<string, object?>> allOutputs,
        CompiledWalk compiled) =>
        BuildResultOutputs(allOutputs, compiled.Canvas.OutputNodeOrder.Select(compiled.Required));

    internal static Dictionary<string, object?> BuildResultOutputs(
        Dictionary<string, IReadOnlyDictionary<string, object?>> allOutputs,
        IEnumerable<CompiledNode> outputNodes)
    {
        var resultOutputs = new Dictionary<string, object?>();

        foreach (var node in outputNodes)
        {
            IReadOnlyDictionary<string, object?> resolved;
            try
            {
                var inputs = new Dictionary<string, object?>();
                foreach (var edge in node.Incoming)
                    WorkflowExecutionHelpers.ApplyMappings(inputs, edge.SourceNodeId, edge.Mappings, allOutputs, node);
                resolved = inputs;
            }
            catch (Exception ex) when (ex is PortConversionException or JsonProjectionException)
            {
                var message = ex is JsonProjectionException projection ? $"{projection.Code} ({projection.Category}): {ex.Message}" : ex.Message;
                throw new WorkflowNodeExecutionException(message, node.NodeId, node.Shape.BlockTypeId, ex);
            }

            foreach (var kvp in resolved)
                resultOutputs[kvp.Key] = kvp.Value;
        }

        return resultOutputs;
    }
    internal static long ResolveSleepDurationMs(IReadOnlyDictionary<string, object?> inputs)
    {
        if (!inputs.TryGetValue("DurationMs", out var raw) || raw is null)
            throw new ArgumentException("DurationMs is required.");

        return RunTimeValueReading.TryInt(raw, out var milliseconds)
            ? milliseconds
            : throw new ArgumentException("DurationMs must be an integer.");
    }

    internal static long SleepDurationOrThrow(IReadOnlyDictionary<string, object?> inputs)
    {
        var durationMs = ResolveSleepDurationMs(inputs);
        if (durationMs < 0)
            throw new ArgumentException("DurationMs must be greater than or equal to 0.");
        return durationMs;
    }

    internal static DateTimeOffset SleepEnd(DateTimeOffset now, long durationMs) =>
        durationMs > (DateTimeOffset.MaxValue - now).TotalMilliseconds - 1
            ? throw new OverflowException($"DurationMs is {durationMs}, which is beyond the last time a clock can name (overflow).")
            : now.AddMilliseconds(durationMs);

    internal static IReadOnlyDictionary<string, object?>? ParameterScope(
        IReadOnlyDictionary<string, object?>? supplied, CanvasSignature? signature)
    {
        var missing = signature?.Inputs.Select(p => (p.Name, p.IsRequired))
            .Concat(signature.UntypedInputs.Select(p => (p.Name, p.IsRequired)))
            .Where(p => !p.IsRequired && supplied?.ContainsKey(p.Name) != true).Select(p => p.Name).Distinct().ToList();
        if (supplied is null && missing is not { Count: > 0 })
            return null;
        var read = supplied is null ? new Dictionary<string, object?>() : new Dictionary<string, object?>(supplied);
        foreach (var name in missing ?? [])
            read[name] = null;
        return read;
    }

    internal static void FillResumeOutputs(Dictionary<string, object?> outputs, string outcomeJson, WorkflowSuspensionKind kind)
    {
        using var doc = JsonDocument.Parse(outcomeJson);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new JsonException("The wait's outcome is not a JSON object.");

        string? outcome = null;
        if (root.TryGetProperty("outcome", out var outcomeEl))
        {
            outcome = outcomeEl.ValueKind == JsonValueKind.String
                ? outcomeEl.GetString()
                : throw new JsonException("The wait's outcome is not text.");
            EmitResumeOutput(outputs, "Outcome", "outcome", outcome);
        }

        if (outcome == WorkflowResumeDecisions.TimedOutOutcome)
        {
            EmitResumeOutput(outputs, "TriggerData", "triggerData", null);
            EmitResumeOutput(outputs, "LastEvaluation", WorkflowResumeDecisions.LastEvaluationKey, null);
        }
        else
        {
            EmitAnsweredWait(outputs, root, kind);
        }

        if (root.TryGetProperty(WorkflowResumeDecisions.ResumeReasonKey, out var rrEl) && rrEl.ValueKind == JsonValueKind.String)
            outputs[WorkflowResumeDecisions.ResumeReasonKey] = rrEl.GetString();
    }

    private static void EmitResumeOutput(Dictionary<string, object?> outputs, string declaredPortName, string camelCaseKey, object? value)
    {
        outputs[declaredPortName] = value;
        outputs[camelCaseKey] = value;
    }

    private static void EmitAnsweredWait(Dictionary<string, object?> outputs, JsonElement root, WorkflowSuspensionKind kind)
    {
        if (root.TryGetProperty("triggerData", out var tdEl))
            EmitResumeOutput(outputs, "TriggerData", "triggerData", tdEl.ValueKind is JsonValueKind.Null ? null : tdEl.Clone());

        if (kind is WorkflowSuspensionKind.WaitTemplate or WorkflowSuspensionKind.Predicate
            && root.TryGetProperty(WorkflowResumeDecisions.LastEvaluationKey, out var leEl))
        {
            EmitResumeOutput(outputs, "LastEvaluation", WorkflowResumeDecisions.LastEvaluationKey, leEl.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Null => null,
                _ => throw new JsonException("The wait's lastEvaluation is not a Boolean."),
            });
        }
    }
}
