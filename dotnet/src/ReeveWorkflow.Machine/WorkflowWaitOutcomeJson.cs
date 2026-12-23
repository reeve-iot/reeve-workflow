using System.Text.Json;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine;

internal static class WorkflowWaitOutcomeJson
{
    public static string Build(
        string outcome, string? wakeReason, IReadOnlyDictionary<string, object?>? data, bool? lastEvaluation, Dictionary<string, object?>? extra)
    {
        var payload = data is { } sent
            ? new Dictionary<string, object?>(sent, StringComparer.Ordinal)
            : new Dictionary<string, object?>(StringComparer.Ordinal);

        payload[WorkflowResumeDecisions.OutcomeKey] = outcome;
        payload[WorkflowResumeDecisions.ResumeReasonKey] = outcome == WorkflowWaitOutcomes.TimedOut
            ? WorkflowResumeDecisions.TimeoutReason
            : wakeReason ?? WorkflowResumeDecisions.PollReason;

        if (lastEvaluation is { } evaluated)
            payload[WorkflowResumeDecisions.LastEvaluationKey] = evaluated;
        foreach (var (key, value) in extra ?? [])
            payload[key] = value;

        return JsonSerializer.Serialize(payload, CoreJson.Info<Dictionary<string, object?>>());
    }
}
