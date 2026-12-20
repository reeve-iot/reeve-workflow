using System.Diagnostics.CodeAnalysis;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;

namespace ReeveWorkflow.Machine;

[Experimental("RWMACHINE001")]
public static class MachineLinkRules
{
    public const string CalleeRunPolicy = "subworkflow-callee-run-policy";

    public const string GateRefused = "machine-link-gate-refused";

    public const string GateUnanswered = "machine-link-gate-unanswered";

    public const string CalleeUnavailable = "machine-link-callee-unavailable";
}

[Experimental("RWMACHINE001")]
public sealed class MachineLinkException(string code, string message, MachineNodePath? node = null, Guid? callee = null) : Exception(message)
{
    public string Code { get; } = code;

    public MachineNodePath? Node { get; } = node;

    public Guid? Callee { get; } = callee;
}

[Experimental("RWMACHINE001")]
public sealed record MachineCalleeRunPolicy(int? ExecutionTimeoutSeconds, string? RetryPolicyJson);

[Experimental("RWMACHINE001")]
public sealed record MachineCallee(WorkflowProgram Program, CompilationVerdict Verdict, Guid OwnerId, MachineCalleeRunPolicy RunPolicy);

[Experimental("RWMACHINE001")]
public interface IMachineCalleeSource
{
    ValueTask<MachineCallee?> LoadAsync(Guid workflowId, Guid versionId, CancellationToken cancellationToken);
}

[Experimental("RWMACHINE001")]
public sealed record MachineLinkCaller(Guid WorkflowId, Guid OwnerId, MachineNodePath Site);

[Experimental("RWMACHINE001")]
public sealed record MachineLinkGateRequest(
    Guid RootWorkflowId, Guid RootVersionId, Guid RootOwnerId, Guid CalleeWorkflowId, Guid CalleeVersionId, Guid CalleeOwnerId,
    WorkflowProgram CalleeProgram, IReadOnlyList<MachineLinkCaller> Callers);

[Experimental("RWMACHINE001")]
public abstract record MachineLinkVerdict
{
    private MachineLinkVerdict()
    {
    }

    public static MachineLinkVerdict Allowed { get; } = new AllowedVerdict();

    public static MachineLinkVerdict Refused(string reason) => new RefusedVerdict(reason);

    [Experimental("RWMACHINE001")]
    public sealed record AllowedVerdict : MachineLinkVerdict;

    [Experimental("RWMACHINE001")]
    public sealed record RefusedVerdict(string Reason) : MachineLinkVerdict;
}

[Experimental("RWMACHINE001")]
public interface ILinkGate
{
    ValueTask<MachineLinkVerdict> DecideAsync(MachineLinkGateRequest request, CancellationToken cancellationToken);
}

/// <summary>What the start refusals of <see cref="MachineCore.Start"/> need, so that <see cref="MachineLinker"/> can apply them to the linked program before it asks the gate: the host's block registry, its executor options, and the instant the run starts at.</summary>
[Experimental("RWMACHINE001")]
public sealed record MachineLinkStartChecks(IWorkflowBlocks Blocks, WorkflowGraphExecutorOptions Options, DateTimeOffset Now);

/// <summary>The root workflow a link starts from: its compiled program and verdict, its identity and owner, its own run policy, the versions the run pins and where the callees come from.</summary>
[Experimental("RWMACHINE001")]
public sealed record MachineLinkRoot(
    WorkflowProgram Program, CompilationVerdict Verdict, Guid WorkflowId, Guid OwnerId, MachineCalleeRunPolicy RunPolicy,
    IReadOnlyDictionary<Guid, Guid> PinnedVersions, IMachineCalleeSource Callees);

/// <summary>A program that passed the start refusals and every callee's link gate, which is all <see cref="MachineCore.Start"/> takes. Only <see cref="MachineLinker.LinkStartAsync"/> makes one. It is good for exactly one run start: the link gate and the start refusals were answered for that start, so a later start links again.</summary>
[Experimental("RWMACHINE001")]
public sealed class MachineLinkedStart
{
    internal MachineLinkedStart(MachineProgram program) => Program = program;

    public MachineProgram Program { get; }
}

internal sealed record MachineLinkStartGate(ILinkGate Gate, MachineLinkStartChecks Checks);
