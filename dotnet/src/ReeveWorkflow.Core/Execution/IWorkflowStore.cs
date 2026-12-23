using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Core.Execution;

/// <summary>The reads a run needs before it can start. Three, and none of them writes: what to run, which
/// version of it, and which versions its children were on when the root started.</summary>
public interface IWorkflowStore
{
    /// <summary>The workflow and the version it currently publishes, or null when nothing is stored under
    /// that id. A workflow with no published version comes back with a null <see cref="Workflow.CurrentVersion"/>.</summary>
    Task<Workflow?> LoadAsync(Guid workflowId, CancellationToken cancellationToken);

    /// <summary>One specific version, for a run that was pinned to it. Null means the pin cannot be
    /// honoured, which fails the run rather than falling back to current.</summary>
    Task<WorkflowVersion?> LoadVersionAsync(Guid versionId, CancellationToken cancellationToken);

    /// <summary>A child workflow's current version id and definition, for the pin manifest. Null when the
    /// child has no published version — the manifest then simply does not pin it.</summary>
    Task<(Guid VersionId, string DefinitionJson)?> LoadCurrentVersionOfAsync(Guid workflowId, CancellationToken cancellationToken);
}
