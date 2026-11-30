namespace ReeveWorkflow.Core.Hosting;

/// <summary>The one question the engine asks about a principal: may it do this. Roles, grants, inheritance
/// and their storage stay the host's; the principal is an opaque id the library never interprets.</summary>
public interface IWorkflowAuthorization
{
    /// <summary>False denies. A host that cannot answer must throw rather than return false, so a broken
    /// lookup is never mistaken for a decision to deny.</summary>
    Task<bool> HasCapabilityAsync(Guid principalId, string capability, CancellationToken cancellationToken = default);

    /// <summary>Whether a workflow owned by <paramref name="principalId"/> may reference <paramref name="workflow"/> as a
    /// sub-workflow: read its parameters when a draft is analysed or a version compiled, pin it into a run's manifest, and
    /// run it from a <c>SubWorkflow</c> node. A workflow it may not reference is treated as one that does not exist, so
    /// neither its parameters nor its existence reach a user who only knows its id.</summary>
    /// <remarks>The default permits only a workflow the principal owns (<see cref="Model.Workflow.CreatedByUserId"/>).
    /// A host where workflows are shared — an administrator calling anyone's, a team library — overrides this.
    /// Like <see cref="HasCapabilityAsync"/>, a host that cannot answer must throw rather than return false.</remarks>
    Task<bool> MayReferenceWorkflowAsync(
        Guid principalId, Model.Workflow workflow, CancellationToken cancellationToken = default) =>
        Task.FromResult(workflow.CreatedByUserId == principalId);
}

/// <summary>Capabilities the engine checks. The names are the library's; a host maps them onto whatever its
/// own permission vocabulary calls the same thing.</summary>
public static class WorkflowCapabilities
{
    /// <summary>Demanded of a workflow's owner before a version containing a scripting block may run.</summary>
    public const string Scripting = "workflow.scripting";
}
