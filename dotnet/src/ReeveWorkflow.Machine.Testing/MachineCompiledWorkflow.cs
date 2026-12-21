using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine.Testing;

/// <summary>A workflow compiled once, from which every process of a test lowers its own program.</summary>
/// <param name="Program">The compiled canvases, which the 1.x executor walks and the machine lowers.</param>
/// <param name="Verdict">The compilation verdict the program is pinned to.</param>
/// <param name="WorkflowId">The workflow's id.</param>
/// <param name="Signature">The parameters and outputs the workflow declares.</param>
[Experimental("RWMACHINE001")]
public sealed record MachineCompiledWorkflow(WorkflowProgram Program, CompilationVerdict Verdict, Guid WorkflowId, CanvasSignature Signature)
{
    private static readonly Guid FixedWorkflowId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private static readonly Guid FixedVersionId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    /// <summary>The workflows this workflow calls, directly or not, by workflow id. Each has its own workflow id and version id.</summary>
    public IReadOnlyDictionary<Guid, MachineCompiledWorkflow> Callees { get; init; } = new Dictionary<Guid, MachineCompiledWorkflow>();

    /// <summary>The owner of the workflow, which a callee's leaves see as their user.</summary>
    public Guid OwnerId { get; init; } = Guid.Parse("55555555-5555-5555-5555-555555555555");

    /// <summary>The definition the workflow was compiled from, when it is known.</summary>
    public WorkflowDefinition? Definition { get; init; }

    /// <summary>The options the workflow was compiled with, which a host hands its leaf runner.</summary>
    public CompilationOptions? Compilation { get; init; }

    internal IReadOnlyDictionary<string, ClosedPortType?> OutputTypes =>
        Program.Canvases.First(canvas => canvas.CanvasPath == CanvasPath.Root).OutputTypes;

    /// <summary>Whether the workflow calls itself, which links it as a callee of itself.</summary>
    public bool CallsItself { get; init; }

    internal IReadOnlyList<Guid> AlsoCalls { get; init; } = [];

    internal bool Calls(Guid workflowId) =>
        (CallsItself && WorkflowId == workflowId) || AlsoCalls.Contains(workflowId) || Callees.ContainsKey(workflowId) || Callees.Values.Any(callee => callee.Calls(workflowId));

    /// <summary>The run policy the workflow sets for itself.</summary>
    public MachineCalleeRunPolicy RunPolicy { get; init; } = new(null, null);

    /// <summary>The same workflow with <paramref name="callees"/> as the workflows it can call.</summary>
    /// <exception cref="ArgumentException">A callee shares its workflow id or version id with this workflow or another callee.</exception>
    public MachineCompiledWorkflow WithCallees(params MachineCompiledWorkflow[] callees)
    {
        ArgumentNullException.ThrowIfNull(callees);
        var all = callees.Prepend(this).ToList();
        if (all.Select(entry => entry.WorkflowId).Distinct().Count() != all.Count || all.Select(entry => entry.Verdict.WorkflowVersionId).Distinct().Count() != all.Count)
            throw new ArgumentException("Every workflow of a link has its own workflow id and its own version id.", nameof(callees));
        return this with { Callees = callees.ToDictionary(entry => entry.WorkflowId) };
    }

    /// <summary>Links the workflow with its callees for a run that is resumed: no gate and no run-policy check, and the result cannot start a run. Each call returns a new, equal program.</summary>
    public MachineProgram Lower() => LinkResumeAsync(CancellationToken.None).GetAwaiter().GetResult();

    /// <summary>Links the workflow with its callees for a run that is resumed.</summary>
    public Task<MachineProgram> LinkResumeAsync(CancellationToken cancellationToken) => MachineLinker.LinkResumeAsync(Root(), cancellationToken);

    /// <summary>Links the workflow with its callees for a run that starts, applying the start refusals of <paramref name="checks"/> and asking <paramref name="gate"/> last.</summary>
    public Task<MachineLinkedStart> LinkStartAsync(ILinkGate gate, MachineLinkStartChecks checks, CancellationToken cancellationToken) =>
        MachineLinker.LinkStartAsync(Root(), gate, checks, cancellationToken);

    internal MachineLinkRoot Root() => new(
        Program, Verdict, WorkflowId, OwnerId, RunPolicy,
        Callees.Values.ToDictionary(entry => entry.WorkflowId, entry => entry.Verdict.WorkflowVersionId).Append(new KeyValuePair<Guid, Guid>(WorkflowId, Verdict.WorkflowVersionId)).ToDictionary(),
        new CalleeTable(Callees));

    private sealed class CalleeTable(IReadOnlyDictionary<Guid, MachineCompiledWorkflow> callees) : IMachineCalleeSource
    {
        public ValueTask<MachineCallee?> LoadAsync(Guid workflowId, Guid versionId, CancellationToken cancellationToken) =>
            ValueTask.FromResult(callees.TryGetValue(workflowId, out var callee) && callee.Verdict.WorkflowVersionId == versionId
                ? new MachineCallee(callee.Program, callee.Verdict, callee.OwnerId, callee.RunPolicy)
                : null);
    }

    /// <summary>Compiles <paramref name="graph"/>, whose SubWorkflow nodes call <paramref name="callees"/> by workflow id, against <paramref name="blocks"/>.</summary>
    /// <exception cref="InvalidOperationException">The graph does not compile.</exception>
    public static MachineCompiledWorkflow CompileCalling(
        WorkflowDefinition graph, IBlockShapeSource blocks, CanvasSignature signature, IReadOnlyList<MachineCompiledWorkflow> callees,
        CompilationOptions? options = null, string? digest = null, Guid? workflowId = null, Guid? versionId = null, bool callsItself = false,
        IReadOnlyList<Guid>? alsoCalls = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(callees);
        var environment = CallEnvironment(graph, signature, callees, workflowId, callsItself, alsoCalls);
        return Compile(graph, blocks, signature, options, digest, workflowId, versionId, environment).WithCallees([.. callees]) with { CallsItself = callsItself, AlsoCalls = alsoCalls ?? [] };
    }

    /// <summary>Compiles <paramref name="graph"/>, whose SubWorkflow nodes call <paramref name="callees"/> by workflow id, against <paramref name="blocks"/>, and checks its helper paths with <see cref="CompilationOptions.HelperResolver"/> as <see cref="CompileAsync"/> does.</summary>
    /// <exception cref="InvalidOperationException">The graph does not compile.</exception>
    /// <exception cref="CompilationFaultException">The helper resolver failed while checking the paths of the graph.</exception>
    public static async Task<MachineCompiledWorkflow> CompileCallingAsync(
        WorkflowDefinition graph, IBlockShapeSource blocks, CanvasSignature signature, IReadOnlyList<MachineCompiledWorkflow> callees,
        CompilationOptions? options = null, string? digest = null, Guid? workflowId = null, Guid? versionId = null, bool callsItself = false,
        IReadOnlyList<Guid>? alsoCalls = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(callees);
        var environment = CallEnvironment(graph, signature, callees, workflowId, callsItself, alsoCalls);
        var compiled = await CompileAsync(graph, blocks, signature, options, digest, workflowId, versionId, environment, cancellationToken).ConfigureAwait(false);
        return compiled.WithCallees([.. callees]) with { CallsItself = callsItself, AlsoCalls = alsoCalls ?? [] };
    }

    private static NodePortEnvironment CallEnvironment(
        WorkflowDefinition graph, CanvasSignature signature, IReadOnlyList<MachineCompiledWorkflow> callees, Guid? workflowId, bool callsItself, IReadOnlyList<Guid>? alsoCalls)
    {
        var builder = new NodePortEnvironmentBuilder();
        foreach (var frame in CanvasWalk.Frames(graph))
        {
            foreach (var node in frame.Canvas.Nodes.Where(node => string.Equals(node.BlockTypeId, WorkflowGraphHelpers.SubWorkflowBlockTypeId, StringComparison.OrdinalIgnoreCase)))
            {
                var reference = node.Config is not null && node.Config.TryGetValue("WorkflowId", out var value) ? value.GetString() : null;
                if (!Guid.TryParse(reference, out var id))
                    continue;
                if (callsItself && id == (workflowId ?? FixedWorkflowId))
                    builder.Add(frame.Path, node.Id, NodePortResolution.Resolved(reference, signature));
                else if (alsoCalls?.Contains(id) == true)
                    builder.Add(frame.Path, node.Id, NodePortResolution.Resolved(reference, signature));
                else if (callees.FirstOrDefault(callee => callee.WorkflowId == id) is { } callee)
                    builder.Add(frame.Path, node.Id, NodePortResolution.Resolved(reference, callee.Signature));
            }
        }

        return builder.Build();
    }

    /// <summary>Compiles <paramref name="graph"/> against <paramref name="blocks"/> and pins it to a verdict.</summary>
    /// <exception cref="InvalidOperationException">The graph does not compile.</exception>
    public static MachineCompiledWorkflow Compile(
        WorkflowDefinition graph, IBlockShapeSource blocks, CanvasSignature signature, CompilationOptions? options = null, string? digest = null,
        Guid? workflowId = null, Guid? versionId = null, NodePortEnvironment? environment = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(blocks);
        ArgumentNullException.ThrowIfNull(signature);
        options ??= new CompilationOptions();
        var result = WorkflowCompiler.Compile(graph, blocks, signature, options, environment);
        return Pinned(graph, signature, options, options, result, digest, workflowId, versionId, environment);
    }

    /// <summary>Compiles <paramref name="graph"/> against <paramref name="blocks"/>, checks its helper paths with <see cref="CompilationOptions.HelperResolver"/>, and pins it to a verdict.
    /// <see cref="Compile"/> never checks helper paths, so a graph that reads a helper compiles only here. <see cref="Compilation"/> holds the options as given, and the verdict's fingerprint is computed over the options with the resolver's answers, as the 1.x compiler does.</summary>
    /// <exception cref="InvalidOperationException">The graph does not compile.</exception>
    /// <exception cref="CompilationFaultException">The helper resolver failed while checking the paths of the graph.</exception>
    public static async Task<MachineCompiledWorkflow> CompileAsync(
        WorkflowDefinition graph, IBlockShapeSource blocks, CanvasSignature signature, CompilationOptions? options = null, string? digest = null,
        Guid? workflowId = null, Guid? versionId = null, NodePortEnvironment? environment = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(blocks);
        ArgumentNullException.ThrowIfNull(signature);
        options ??= new CompilationOptions();
        var (result, effective) = await WorkflowCompiler.CompileCheckedAsync(graph, blocks, signature, options, environment, cancellationToken).ConfigureAwait(false);
        return Pinned(graph, signature, options, effective, result, digest, workflowId, versionId, environment);
    }

    private static MachineCompiledWorkflow Pinned(
        WorkflowDefinition graph, CanvasSignature signature, CompilationOptions given, CompilationOptions effective, CompilationResult result,
        string? digest, Guid? workflowId, Guid? versionId, NodePortEnvironment? environment)
    {
        if (!result.Succeeded)
            throw new InvalidOperationException(
                "The workflow does not compile: " + string.Join("; ", result.Diagnostics.Select(d => $"{d.RuleId} {d.Message}")));

        var verdict = new CompilationVerdict(
            versionId ?? FixedVersionId,
            digest ?? Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(graph.ToJson()))),
            DependencyFingerprint.Compute(result.BoundShapes.Values, effective, environment ?? NodePortEnvironment.Empty),
            true, [], [], DependencyFingerprint.CompilerVersion, DateTimeOffset.UnixEpoch);
        return new MachineCompiledWorkflow(result.Program, verdict, workflowId ?? FixedWorkflowId, signature) { Definition = graph, Compilation = given };
    }
}
