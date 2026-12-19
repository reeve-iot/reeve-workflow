using System.Diagnostics.CodeAnalysis;
using ReeveWorkflow.Core.Compilation;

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
public enum MachineLinkPhase
{
    Start,
    Resume,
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

[Experimental("RWMACHINE001")]
public sealed record MachineLinkRequest(
    WorkflowProgram Program, CompilationVerdict Verdict, Guid WorkflowId, Guid OwnerId, MachineCalleeRunPolicy RunPolicy,
    IReadOnlyDictionary<Guid, Guid> PinnedVersions, IMachineCalleeSource Callees, MachineLinkPhase Phase, ILinkGate? Gate = null);
