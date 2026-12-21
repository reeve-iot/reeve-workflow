using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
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
        if (policy.Compilation is not { } compilation)
        {
            RefuseWithoutCompilation(start, program.ParameterSignature);
            return new Admitted(start.Parameters, envelope);
        }

        var root = program.Versions[0];
        var read = Read(root.WorkflowId, program.ParameterSignature, compilation, start);
        if (read.Findings.Count > 0)
            throw new WorkflowStartFindingsException(root.WorkflowId, root.VersionId, WorkflowFailureReasons.StartArgumentsInvalid, read.Findings);
        return new Admitted(read.Parameters, envelope is null || (read.Payload.Count == 0 && !start.TriggerId.HasValue)
            ? null
            : new TriggerEnvelope(envelope.FiredAtUtc, read.Payload.Count > 0 ? read.Payload : TriggerEnvelope.EmptyPayload) { Terms = read.Terms });
    }

    internal static void RefuseWithoutCompilation(MachineRunStart start, CanvasSignature? signature)
    {
        if (start.Parameters.Count > 0 || signature is { Inputs.Count: > 0 })
            throw new RunImageException(RunImageRules.ConstantNotCanonical,
                "The start's parameters cannot be checked: the workflow declares parameters or the start carries arguments, and their types come from the host's compilation options, "
                + "which this leaf runner was built without. Build the leaf runner with the CompilationOptions the host compiles with.");
        var payload = PayloadOf(start);
        if (payload.Count > 0)
            throw new RunImageException(RunImageRules.ConstantNotCanonical,
                $"Trigger payload '{payload.Keys.Order(StringComparer.Ordinal).First()}' cannot be read: its term comes from the trigger namespace of the host's compilation options, "
                + "which this leaf runner was built without. Build the leaf runner with the CompilationOptions the host compiles with.");
    }

    internal sealed record StartRead(
        IReadOnlyList<WorkflowValidationFinding> Findings, IReadOnlyDictionary<string, object?> Parameters, IReadOnlyList<WorkflowStartArgument> HostArguments,
        IReadOnlyDictionary<string, object?> Payload, IReadOnlyDictionary<string, ClosedPortType> Terms);

    internal static StartRead Read(Guid workflowId, CanvasSignature? signature, CompilationOptions compilation, MachineRunStart start)
    {
        var findings = new List<WorkflowValidationFinding>();
        var hostArguments = new List<WorkflowStartArgument>();
        IReadOnlyDictionary<string, object?> parameters = start.Parameters;
        if (signature is not null)
        {
            var checkedArguments = WorkflowStartArguments.Check(signature, start.Parameters, compilation.Vocabulary);
            findings.AddRange(checkedArguments.Findings);
            hostArguments.AddRange(checkedArguments.HostArguments);
            parameters = checkedArguments.Values;
        }

        var terms = new Dictionary<string, ClosedPortType>(StringComparer.Ordinal);
        var payload = PayloadOf(start);
        if (payload.Count > 0)
        {
            try
            {
                payload = WorkflowStartArguments.ReadPayload(
                    payload, WorkflowStartArguments.TriggerNamespace(compilation), compilation.Vocabulary, findings, terms);
            }
            catch (Exception fault) when (fault is not OperationCanceledException)
            {
                throw new WorkflowStartRefusedException(workflowId, WorkflowStartRefusalCodes.AdmissionFaulted, StartUnanswered, fault);
            }
        }

        return new StartRead(findings, parameters, hostArguments, payload, terms);
    }

    private static IReadOnlyDictionary<string, object?> PayloadOf(MachineRunStart start) =>
        start.Envelope is { Payload.Count: > 0 } envelope ? envelope.Payload : TriggerEnvelope.EmptyPayload;

    private static TriggerEnvelope? Shaped(MachineRunStart start, DateTimeOffset now)
    {
        var hasPayload = start.Envelope is { Payload.Count: > 0 };
        if (!start.TriggerId.HasValue && !hasPayload)
            return null;
        return hasPayload ? start.Envelope : start.Envelope is { } empty ? new TriggerEnvelope(empty.FiredAtUtc, TriggerEnvelope.EmptyPayload) : new TriggerEnvelope(now, TriggerEnvelope.EmptyPayload);
    }
}
