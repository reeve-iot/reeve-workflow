using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine;

/// <summary>A SubWorkflow call whose callee sets a run policy that does not apply when another workflow calls it; the refusal <see cref="MachineLinkRules.CalleeRunPolicy"/> without linking.</summary>
/// <param name="CallerWorkflowId">The workflow whose definition holds the call.</param>
/// <param name="Site">The call node, named as <see cref="MachineLinker"/> names it.</param>
/// <param name="CalleeWorkflowId">The workflow the call node names.</param>
/// <param name="Message">What is set, and what the operator can do about it.</param>
[Experimental("RWMACHINE001")]
public sealed record MachineCalleeRunPolicyRefusal(Guid CallerWorkflowId, MachineNodePath Site, Guid CalleeWorkflowId, string Message)
{
    /// <summary>Always <see cref="MachineLinkRules.CalleeRunPolicy"/>.</summary>
    public string Code => MachineLinkRules.CalleeRunPolicy;
}

/// <summary>Finds, in a stored definition and without linking, the SubWorkflow calls whose callee sets a run policy of its own: an execution timeout, or a run retry policy of more than one attempt. A host calls <see cref="Find"/> at save, as a finding, and <see cref="Refuse"/> at admission over the root definition and each pinned callee definition, before <see cref="MachineLinker.LinkStartAsync"/>, which refuses the same calls with the same message.</summary>
[Experimental("RWMACHINE001")]
public static class MachineCalleeRunPolicies
{
    /// <summary>The refusals of the SubWorkflow nodes of <paramref name="definition"/>, at every sub-canvas depth, in definition order. A node whose configured <c>WorkflowId</c> is not a workflow id, or whose callee is not a key of <paramref name="callees"/>, is skipped: the compiler refuses an unreadable reference, and the host chooses which callees to pass.</summary>
    /// <param name="callerWorkflowId">The workflow that <paramref name="definition"/> belongs to.</param>
    /// <param name="definition">The stored definition of the calling workflow.</param>
    /// <param name="callees">The run policy of each callee workflow, by workflow id. The policy lives on the workflow, not on a version.</param>
    public static IReadOnlyList<MachineCalleeRunPolicyRefusal> Find(
        Guid callerWorkflowId, WorkflowDefinition definition, IReadOnlyDictionary<Guid, MachineCalleeRunPolicy> callees)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(callees);
        var refusals = new List<MachineCalleeRunPolicyRefusal>();
        Walk(callerWorkflowId, definition, [], null, callees, refusals);
        return refusals;
    }

    /// <summary>Throws for the first refusal <see cref="Find"/> gives, which is the first in definition order. When several calls refuse, that can be a different node from the one <see cref="MachineLinker.LinkStartAsync"/> names; the message for each call is the same.</summary>
    /// <param name="callerWorkflowId">The workflow that <paramref name="definition"/> belongs to.</param>
    /// <param name="definition">The stored definition of the calling workflow.</param>
    /// <param name="callees">The run policy of each callee workflow, by workflow id.</param>
    /// <exception cref="MachineLinkException"><see cref="MachineLinkException.Code"/> is <see cref="MachineLinkRules.CalleeRunPolicy"/>, <see cref="MachineLinkException.Node"/> the call node and <see cref="MachineLinkException.Callee"/> the callee.</exception>
    public static void Refuse(Guid callerWorkflowId, WorkflowDefinition definition, IReadOnlyDictionary<Guid, MachineCalleeRunPolicy> callees)
    {
        if (Find(callerWorkflowId, definition, callees) is [{ } first, ..])
            throw new MachineLinkException(first.Code, first.Message, first.Site, first.CalleeWorkflowId);
    }

    internal static string? MessageFor(
        Guid calleeId, Guid? calleeVersionId, MachineCalleeRunPolicy policy, MachineNodePath site, Guid callerWorkflowId)
    {
        var facts = new List<string>();
        if (policy.ExecutionTimeoutSeconds is > 0 and var seconds)
            facts.Add($"an execution timeout of {seconds} seconds");
        var attempts = WorkflowRunAttempt.AttemptsAllowed(
            WorkflowRunAttempt.ParseRetryPolicy(policy.RetryPolicyJson, WorkflowGraphHelpers.JsonOptions, NullLogger.Instance));
        if (attempts > 1)
            facts.Add($"a run retry policy of {attempts} attempts");
        if (facts.Count == 0)
            return null;
        var version = calleeVersionId is { } id ? $" (version {id})" : "";
        return $"Workflow {calleeId}{version} sets {string.Join(" and ", facts)}, which does not apply when another workflow calls it. "
            + $"Remove the setting from the callee, or set 'timeoutSeconds', 'retryCount' and 'retryEnabled' on the call node '{site}' of workflow {callerWorkflowId} instead.";
    }

    private static void Walk(
        Guid callerWorkflowId, WorkflowDefinition canvas, IReadOnlyList<MachineNodeSegment> ancestors, string? branch,
        IReadOnlyDictionary<Guid, MachineCalleeRunPolicy> callees, List<MachineCalleeRunPolicyRefusal> refusals)
    {
        foreach (var node in canvas.Nodes)
        {
            var segment = new MachineNodeSegment(node.Id, branch);
            var site = MachineNodePath.Of([.. ancestors, segment]);
            if (CalleeOf(node) is { } calleeId && callees.TryGetValue(calleeId, out var policy)
                && MessageFor(calleeId, null, policy, site, callerWorkflowId) is { } message)
                refusals.Add(new MachineCalleeRunPolicyRefusal(callerWorkflowId, site, calleeId, message));
            foreach (var (name, sub) in node.SubCanvases ?? [])
                Walk(callerWorkflowId, sub, [.. ancestors, segment], name, callees, refusals);
        }
    }

    private static Guid? CalleeOf(WorkflowNodeDefinition node) =>
        string.Equals(node.BlockTypeId, WorkflowGraphHelpers.SubWorkflowBlockTypeId, StringComparison.OrdinalIgnoreCase)
        && node.Config is { } config && config.TryGetValue("WorkflowId", out var value)
        && value.ValueKind == JsonValueKind.String && Guid.TryParse(value.GetString(), out var id)
            ? id
            : null;
}
