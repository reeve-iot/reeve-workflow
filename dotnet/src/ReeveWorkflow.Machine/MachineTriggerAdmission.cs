using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine;

internal static class MachineTriggerAdmission
{
    private const string StartUnanswered = "Whether this workflow may start could not be answered.";

    internal static TriggerEnvelope? Admit(MachineProgram program, MachineBlockPolicy policy, MachineRunStart start, DateTimeOffset now)
    {
        var envelope = Shaped(start, now);
        var payload = envelope?.Payload ?? TriggerEnvelope.EmptyPayload;
        if (policy.Compilation is not { } compilation)
            return payload.Count == 0 ? envelope : throw new RunImageException(RunImageRules.ConstantNotCanonical,
                $"Trigger payload '{payload.Keys.Order(StringComparer.Ordinal).First()}' cannot be read: its term comes from the trigger namespace of the host's compilation options, "
                + "which this leaf runner was built without. Build the leaf runner with the CompilationOptions the host compiles with.");

        var root = program.Versions[0];
        var findings = new List<WorkflowValidationFinding>();
        if (program.ParameterSignature is { } signature)
            findings.AddRange(WorkflowStartArguments.Check(signature, start.Parameters, compilation.Vocabulary).Findings);
        var terms = new Dictionary<string, ClosedPortType>(StringComparer.Ordinal);
        var read = payload;
        if (payload.Count > 0)
        {
            try
            {
                read = WorkflowStartArguments.ReadPayload(
                    payload, WorkflowStartArguments.TriggerNamespace(compilation), compilation.Vocabulary, findings, terms);
            }
            catch (Exception fault) when (fault is not OperationCanceledException)
            {
                throw new WorkflowStartRefusedException(root.WorkflowId, WorkflowStartRefusalCodes.AdmissionFaulted, StartUnanswered, fault);
            }
        }

        if (findings.Count > 0)
            throw new WorkflowStartFindingsException(root.WorkflowId, root.VersionId, WorkflowFailureReasons.StartArgumentsInvalid, findings);
        return envelope is null || (read.Count == 0 && !start.TriggerId.HasValue) ? null : new TriggerEnvelope(envelope.FiredAtUtc, read.Count > 0 ? read : TriggerEnvelope.EmptyPayload) { Terms = terms };
    }

    private static TriggerEnvelope? Shaped(MachineRunStart start, DateTimeOffset now)
    {
        var hasPayload = start.Envelope is { Payload.Count: > 0 };
        if (!start.TriggerId.HasValue && !hasPayload)
            return null;
        return hasPayload ? start.Envelope : start.Envelope is { } empty ? new TriggerEnvelope(empty.FiredAtUtc, TriggerEnvelope.EmptyPayload) : new TriggerEnvelope(now, TriggerEnvelope.EmptyPayload);
    }
}
