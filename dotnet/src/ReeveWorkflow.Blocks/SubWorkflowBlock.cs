using Microsoft.Extensions.DependencyInjection;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Blocks;

/// <summary>The block of a node that calls another workflow. The machine links the callee into the run and drives the call itself,
/// so this block is never executed; which workflows a run may call is what
/// <see cref="IWorkflowAuthorization.MayReferenceWorkflowAsync"/> answers when the run's versions are chosen.</summary>
public class SubWorkflowBlock : IWorkflowBlockPlugin
{
    /// <summary>A permission question about one callee, which the library does not ask: it is for a host that runs it itself. Throws to refuse.</summary>
    /// <remarks>The default asks <see cref="IWorkflowAuthorization.MayReferenceWorkflowAsync"/> of the run scope's authorization for the user
    /// (<see cref="WorkflowBlockContext.UserId"/>) and refuses a callee that may not be referenced with the same message as a callee that does not
    /// exist. Where the container has no <see cref="IWorkflowRunScopeFactory"/> it permits.</remarks>
    protected virtual async Task AuthorizeAsync(
        Guid workflowId, WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        if (context.Services.GetService<IWorkflowRunScopeFactory>() is not { } scopes)
            return;

        using var scope = scopes.CreateScope();
        var callee = await scope.Store.LoadAsync(workflowId, cancellationToken).ConfigureAwait(false);
        if (callee is null)
            return;

        if (!await scope.Authorization.MayReferenceWorkflowAsync(context.UserId, callee, cancellationToken).ConfigureAwait(false))
            throw new WorkflowNotFoundException(workflowId);
    }

    /// <summary>Refuses: the machine lowers a call into the program and never executes this block.</summary>
    /// <exception cref="WorkflowBlockNotExecutableException">Always.</exception>
    public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs,
        WorkflowBlockContext context,
        CancellationToken cancellationToken) =>
        throw new WorkflowBlockNotExecutableException(WorkflowGraphHelpers.SubWorkflowBlockTypeId);
}

/// <summary>Registers the standard <c>SubWorkflow</c> block. Derive and override <see cref="Create"/> to put a
/// subclass of <see cref="SubWorkflowBlock"/> behind the same id. The machine never executes the block, so which workflows
/// a run may call is what <see cref="IWorkflowAuthorization.MayReferenceWorkflowAsync"/> answers, not a check in a subclass.</summary>
public class SubWorkflowBlockFactory : IWorkflowBlockFactory
{
    public string BlockTypeId => "SubWorkflow";
    public string DisplayName => "Run Sub-Workflow";
    public string Description => "Executes another workflow as a block.";
    public string Category => "Workflow";
    /// <summary>Runs another workflow whole; whatever its blocks send or spend would be sent or spent again.</summary>
    public bool IsIdempotent => false;

    /// <summary>A child that parks parks its parent, so this block may park the run it is in.</summary>
    public bool CanSuspend => true;

    /// <summary>Its ports are the child workflow's parameters, not <see cref="Outputs"/> below (empty) or
    /// the single input <see cref="Inputs"/> declares — a compiler with no resolver for this must refuse it.</summary>
    public bool PortsAreResolvedElsewhere => true;

    /// <summary>Mirrors the config field of the same name below: the node's <c>WorkflowId</c> value chooses
    /// the child, so a wire feeding it — deciding the child at run time — is refused rather than resolved
    /// against whichever workflow's parameters happened to be filed for this node at compile time.</summary>
    public string? RunsWorkflowFrom => "WorkflowId";

    public IReadOnlyCollection<BlockPortDefinition> Inputs => new[]
    {
        new BlockPortDefinition("WorkflowId", "Workflow ID", PortValueType.String, true)
    };

    public IReadOnlyCollection<BlockPortDefinition> Outputs => [];

    public IReadOnlyCollection<BlockConfigFieldDefinition> ConfigurationSchema => new[]
    {
        new BlockConfigFieldDefinition(
            "WorkflowId", "Workflow", ConfigFieldType.String, Required: false,
            Description: "The workflow this block runs."),
    };

    public virtual IWorkflowBlockPlugin Create() => new SubWorkflowBlock();
}
