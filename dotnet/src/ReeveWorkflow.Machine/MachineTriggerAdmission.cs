using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine;

internal static class MachineTriggerAdmission
{
    private const string StartUnanswered = "Whether this workflow may start could not be answered.";

    internal sealed record Admitted(IReadOnlyDictionary<string, object?> Parameters, TriggerEnvelope? Envelope);

    internal static Admitted Admit(MachineProgram program, MachineBlockPolicy policy, MachineRunStart start, DateTimeOffset now)
    {
        var envelope = Shaped(start, now);
        var payload = envelope?.Payload ?? TriggerEnvelope.EmptyPayload;
        if (policy.Compilation is not { } compilation)
        {
            if (start.Parameters.Count > 0 || program.ParameterSignature is { Inputs.Count: > 0 })
                throw new RunImageException(RunImageRules.ConstantNotCanonical,
                    "The start's parameters cannot be checked: the workflow declares parameters or the start carries arguments, and their types come from the host's compilation options, "
                    + "which this leaf runner was built without. Build the leaf runner with the CompilationOptions the host compiles with.");
            return payload.Count == 0 ? new Admitted(start.Parameters, envelope) : throw new RunImageException(RunImageRules.ConstantNotCanonical,
                $"Trigger payload '{payload.Keys.Order(StringComparer.Ordinal).First()}' cannot be read: its term comes from the trigger namespace of the host's compilation options, "
                + "which this leaf runner was built without. Build the leaf runner with the CompilationOptions the host compiles with.");
        }

        var root = program.Versions[0];
        var findings = new List<WorkflowValidationFinding>();
        IReadOnlyDictionary<string, object?> parameters = start.Parameters;
        if (program.ParameterSignature is { } signature)
        {
            var checkedArguments = WorkflowStartArguments.Check(signature, start.Parameters, compilation.Vocabulary);
            findings.AddRange(checkedArguments.Findings);
            parameters = checkedArguments.Values;
        }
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
        return new Admitted(parameters, envelope is null || (read.Count == 0 && !start.TriggerId.HasValue)
            ? null
            : new TriggerEnvelope(envelope.FiredAtUtc, read.Count > 0 ? read : TriggerEnvelope.EmptyPayload) { Terms = terms });
    }

    private static TriggerEnvelope? Shaped(MachineRunStart start, DateTimeOffset now)
    {
        var hasPayload = start.Envelope is { Payload.Count: > 0 };
        if (!start.TriggerId.HasValue && !hasPayload)
            return null;
        return hasPayload ? start.Envelope : start.Envelope is { } empty ? new TriggerEnvelope(empty.FiredAtUtc, TriggerEnvelope.EmptyPayload) : new TriggerEnvelope(now, TriggerEnvelope.EmptyPayload);
    }
}
