using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine;

internal sealed record MachinePlanCallee(Guid WorkflowId, WorkflowProgram Program, MachineProgramVersion Version, Guid OwnerId);

internal sealed record MachineLinkPlan(IReadOnlyList<MachinePlanCallee> Callees);

/// <summary>Links the workflows a root workflow calls into one <see cref="MachineProgram"/>: each distinct workflow reachable from the root is lowered once, at the version the run's manifest pins, and a
/// SubWorkflow node becomes a region around a call to the callee's entry. Linking reads no store and compiles nothing; the host's <see cref="IMachineCalleeSource"/> answers compiled versions.</summary>
[Experimental("RWMACHINE001")]
public static class MachineLinker
{
    private sealed record Discovered(
        Guid WorkflowId, WorkflowProgram Program, CompilationVerdict Verdict, Guid OwnerId, MachineCalleeRunPolicy RunPolicy, List<MachineLinkCaller> Callers);

    /// <summary>Links the root program and everything it calls for a run that starts. The refusals, in the order they apply: a callee that is not available, a callee that sets a run policy of its own (<see cref="MachineLinkRules.CalleeRunPolicy"/>),
    /// what lowering refuses, the start refusals of <paramref name="checks"/>, and <paramref name="gate"/>, which is asked last, once per distinct callee. The result is the only thing <see cref="MachineCore.Start"/> takes.</summary>
    /// <exception cref="MachineLinkException">A link refusal; <see cref="MachineLinkException.Code"/> is one of <see cref="MachineLinkRules"/>.</exception>
    /// <exception cref="MachineLoweringException">A workflow holds a node the machine does not lower.</exception>
    /// <exception cref="MachineStepException">A start refusal of <paramref name="checks"/>.</exception>
    public static async Task<MachineLinkedStart> LinkStartAsync(
        MachineLinkRoot root, ILinkGate gate, MachineLinkStartChecks checks, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(checks);
        return new MachineLinkedStart(await LinkAsync(root, new MachineLinkStartGate(gate, checks), cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Links the root program and everything it calls for a run that is resumed from its image: no run-policy refusal, no start refusals and no gate. The result cannot start a run.</summary>
    /// <exception cref="MachineLinkException">A callee that is not available (<see cref="MachineLinkRules.CalleeUnavailable"/>).</exception>
    /// <exception cref="MachineLoweringException">A workflow holds a node the machine does not lower.</exception>
    public static Task<MachineProgram> LinkResumeAsync(MachineLinkRoot root, CancellationToken cancellationToken) =>
        LinkAsync(root, null, cancellationToken);

    private static async Task<MachineProgram> LinkAsync(MachineLinkRoot request, MachineLinkStartGate? start, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Program);
        ArgumentNullException.ThrowIfNull(request.Verdict);
        ArgumentNullException.ThrowIfNull(request.PinnedVersions);
        ArgumentNullException.ThrowIfNull(request.Callees);
        var rootVersion = new MachineProgramVersion(request.WorkflowId, request.Verdict.WorkflowVersionId, request.Verdict.DefinitionDigest, request.Verdict.DependencyHash);
        var found = new Dictionary<Guid, Discovered>();
        var order = new List<Guid>();
        var pending = new Queue<(Guid WorkflowId, WorkflowProgram Program, Guid OwnerId)>();
        pending.Enqueue((request.WorkflowId, request.Program, request.OwnerId));
        var visited = new HashSet<Guid> { request.WorkflowId };
        while (pending.Count > 0)
        {
            var (callerId, program, callerOwner) = pending.Dequeue();
            foreach (var canvas in program.Canvases)
            {
                foreach (var nodeId in canvas.NodeOrder)
                {
                    var node = canvas.Nodes.First(candidate => candidate.NodeId == nodeId);
                    if (!string.Equals(node.Shape.BlockTypeId, WorkflowGraphHelpers.SubWorkflowBlockTypeId, StringComparison.OrdinalIgnoreCase))
                        continue;
                    var site = SiteOf(canvas, node);
                    var calleeId = CalleeIdOf(node, site);
                    var caller = new MachineLinkCaller(callerId, callerOwner, site);
                    if (found.TryGetValue(calleeId, out var known))
                    {
                        RefuseChangedPorts(node, site, calleeId, known.Program, known.Verdict.WorkflowVersionId);
                        if (known.Callers.All(existing => existing.WorkflowId != callerId))
                            known.Callers.Add(caller);
                        continue;
                    }

                    if (calleeId == request.WorkflowId)
                    {
                        RefuseChangedPorts(node, site, calleeId, request.Program, request.Verdict.WorkflowVersionId);
                        found[calleeId] = new Discovered(calleeId, request.Program, request.Verdict, request.OwnerId, request.RunPolicy, [caller]);
                        order.Add(calleeId);
                        continue;
                    }

                    if (!request.PinnedVersions.TryGetValue(calleeId, out var versionId))
                        throw new MachineLinkException(MachineLinkRules.CalleeUnavailable,
                            $"Node '{site}' calls workflow {calleeId}, which the run's pinned versions do not hold. Start the run again, so that the versions are pinned.", site, calleeId);
                    var callee = await request.Callees.LoadAsync(calleeId, versionId, cancellationToken).ConfigureAwait(false)
                        ?? throw new MachineLinkException(MachineLinkRules.CalleeUnavailable,
                            $"The callee source holds no version {versionId} of workflow {calleeId}, which node '{site}' calls. Restore the version, or start the run again.", site, calleeId);
                    if (callee.Verdict.WorkflowVersionId != versionId)
                        throw new MachineLinkException(MachineLinkRules.CalleeUnavailable,
                            $"The callee source answered version {callee.Verdict.WorkflowVersionId} of workflow {calleeId}, and the run pinned {versionId}. Fix the callee source.", site, calleeId);
                    if (!callee.Verdict.IsValid || callee.Program is null)
                        throw new MachineLinkException(MachineLinkRules.CalleeUnavailable,
                            $"The callee source answered workflow {calleeId} version {versionId} as not compiling. Fix the callee, or start the run again.", site, calleeId);
                    RefuseChangedPorts(node, site, calleeId, callee.Program, versionId);
                    found[calleeId] = new Discovered(calleeId, callee.Program, callee.Verdict, callee.OwnerId, callee.RunPolicy, [caller]);
                    order.Add(calleeId);
                    if (visited.Add(calleeId))
                        pending.Enqueue((calleeId, callee.Program, callee.OwnerId));
                }
            }
        }

        if (start is not null)
        {
            foreach (var id in order)
                RefuseRunPolicy(found[id]);
        }

        var callees = order.OrderBy(id => id.ToString("N"), StringComparer.Ordinal).Select(id =>
        {
            var entry = found[id];
            return new MachinePlanCallee(
                id, entry.Program, new MachineProgramVersion(id, entry.Verdict.WorkflowVersionId, entry.Verdict.DefinitionDigest, entry.Verdict.DependencyHash), entry.OwnerId);
        }).ToList();
        var linked = MachineLowering.Lower(request.Program, rootVersion, new MachineLinkPlan(callees), request.OwnerId);

        if (start is not null)
        {
            var policy = MachineBlockPolicy.For(linked, start.Checks.Blocks, start.Checks.Options);
            foreach (var leaf in linked.Instructions.OfType<MachineLeaf>())
                MachineResilience.Refuse(leaf, policy, start.Checks.Now);
            foreach (var id in order)
                await AskGateAsync(start.Gate, request, rootVersion, found[id], cancellationToken).ConfigureAwait(false);
        }

        return linked;
    }

    internal static Guid CalleeIdOf(CompiledNode node, MachineNodePath site)
    {
        var reference = node.Inputs.TryGetValue("WorkflowId", out var value) ? value as string : null;
        return Guid.TryParse(reference, out var id)
            ? id
            : throw new MachineLinkException(MachineLinkRules.CalleeUnavailable,
                $"Node '{site}' calls '{reference}', which is not a workflow id. Recompile the workflow; a compiled workflow always names its callee by id.", site);
    }

    private static void RefuseChangedPorts(CompiledNode node, MachineNodePath site, Guid calleeId, WorkflowProgram program, Guid versionId)
    {
        var declared = program.Canvases.First(canvas => canvas.CanvasPath == CanvasPath.Root).OutputTypes;
        foreach (var (name, called) in node.OutputTypes)
        {
            var calleeDeclares = declared.TryGetValue(name, out var type);
            if (AddedByTheCompiler(node, name, calleeDeclares))
                continue;
            if (!calleeDeclares)
                throw new MachineLinkException(MachineLinkRules.CalleeUnavailable,
                    $"Node '{site}' was compiled against output '{name}' of workflow {calleeId}, and the callee version {versionId} declares no such output. Recompile the workflow.", site, calleeId);
            if (!string.Equals(called.Term.ToString(), type?.Term.ToString(), StringComparison.Ordinal))
                throw new MachineLinkException(MachineLinkRules.CalleeUnavailable,
                    $"Node '{site}' was compiled against output '{name}' of type {called.Term} of workflow {calleeId}, and the callee version {versionId} declares {type?.Term}. Recompile the workflow.", site, calleeId);
        }
    }

    private static bool AddedByTheCompiler(CompiledNode node, string name, bool calleeDeclares) =>
        name == EffectivePorts.ErrorOutputName || (!calleeDeclares && node.Passthrough.Contains(name, StringComparer.Ordinal));

    private static MachineNodePath SiteOf(CompiledCanvas canvas, CompiledNode node)
    {
        var canvasSegments = canvas.CanvasPath.Segments;
        var segments = new List<MachineNodeSegment>();
        for (var index = 0; index < canvasSegments.Count; index++)
            segments.Add(new MachineNodeSegment(canvasSegments[index].NodeId, index == 0 ? null : canvasSegments[index - 1].BranchName));
        segments.Add(new MachineNodeSegment(node.NodeId, canvasSegments.Count == 0 ? null : canvasSegments[^1].BranchName));
        return MachineNodePath.Of([.. segments]);
    }

    private static void RefuseRunPolicy(Discovered callee)
    {
        var facts = new List<string>();
        if (callee.RunPolicy.ExecutionTimeoutSeconds is > 0 and var seconds)
            facts.Add($"an execution timeout of {seconds} seconds");
        var attempts = WorkflowRunAttempt.AttemptsAllowed(
            WorkflowRunAttempt.ParseRetryPolicy(callee.RunPolicy.RetryPolicyJson, WorkflowGraphHelpers.JsonOptions, NullLogger.Instance));
        if (attempts > 1)
            facts.Add($"a run retry policy of {attempts} attempts");
        if (facts.Count == 0)
            return;
        var caller = callee.Callers[0];
        throw new MachineLinkException(MachineLinkRules.CalleeRunPolicy,
            $"Workflow {callee.WorkflowId} (version {callee.Verdict.WorkflowVersionId}) sets {string.Join(" and ", facts)}, which does not apply when another workflow calls it. "
            + $"Remove the setting from the callee, or set 'timeoutSeconds', 'retryCount' and 'retryEnabled' on the call node '{caller.Site}' of workflow {caller.WorkflowId} instead.",
            caller.Site, callee.WorkflowId);
    }

    private static async Task AskGateAsync(
        ILinkGate gate, MachineLinkRoot request, MachineProgramVersion rootVersion, Discovered callee, CancellationToken cancellationToken)
    {
        MachineLinkVerdict? verdict;
        string? why = null;
        try
        {
            verdict = await gate.DecideAsync(
                new MachineLinkGateRequest(
                    rootVersion.WorkflowId, rootVersion.VersionId, request.OwnerId, callee.WorkflowId, callee.Verdict.WorkflowVersionId, callee.OwnerId, callee.Program,
                    callee.Callers), cancellationToken).ConfigureAwait(false);
            if (verdict is null)
                why = "it returned nothing";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception fault)
        {
            verdict = null;
            why = $"it threw {fault.GetType().Name}";
        }

        switch (verdict)
        {
            case MachineLinkVerdict.AllowedVerdict:
                return;
            case MachineLinkVerdict.RefusedVerdict refused:
                throw new MachineLinkException(MachineLinkRules.GateRefused, refused.Reason, callee: callee.WorkflowId);
            default:
                throw new MachineLinkException(MachineLinkRules.GateUnanswered,
                    $"The link gate gave no answer for workflow {callee.WorkflowId} ({why ?? "it answered a verdict this library does not know"}), so it is not known whether that workflow may be called. Try again, or check the host's link gate.",
                    callee: callee.WorkflowId);
        }
    }
}
