using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine;

internal static class MachineTriggerAdmission
{
    private const string StartUnanswered = "Whether this workflow may start could not be answered.";

    internal static TriggerEnvelope? Admit(MachineProgram program, MachineBlockPolicy policy, MachineRunStart start)
    {
        var envelope = start.Envelope;
        if (envelope is not { Payload.Count: > 0, Terms: null } || policy.Compilation is not { } compilation)
            return envelope;

        var root = program.Versions[0];
        var findings = new List<WorkflowValidationFinding>();
        var terms = new Dictionary<string, ClosedPortType>(StringComparer.Ordinal);
        IReadOnlyDictionary<string, object?> payload;
        try
        {
            payload = WorkflowStartArguments.ReadPayload(
                envelope.Payload, WorkflowStartArguments.TriggerNamespace(compilation), compilation.Vocabulary, findings, terms);
        }
        catch (Exception fault) when (fault is not OperationCanceledException)
        {
            throw new WorkflowStartRefusedException(root.WorkflowId, WorkflowStartRefusalCodes.AdmissionFaulted, StartUnanswered, fault);
        }

        if (findings.Count > 0)
            throw new WorkflowStartFindingsException(root.WorkflowId, root.VersionId, WorkflowFailureReasons.StartArgumentsInvalid, findings);
        if (payload.Count == 0 && !start.TriggerId.HasValue)
            return null;
        return new TriggerEnvelope(envelope.FiredAtUtc, payload.Count > 0 ? payload : TriggerEnvelope.EmptyPayload) { Terms = terms };
    }
}
