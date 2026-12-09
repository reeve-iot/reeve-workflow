using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Catalog;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Hosting.Defaults;

namespace AotConsumer;

public sealed class FixtureRunScopes(PostgresWorkflowStore store, IServiceProvider services) : IWorkflowRunScopeFactory
{
    public IWorkflowRunScope CreateScope() => new Scope(store, services);

    private sealed class Scope(PostgresWorkflowStore store, IServiceProvider services) : IWorkflowRunScope
    {
        public IServiceProvider Services { get; } = services;

        public IWorkflowStore Store { get; } = store;

        public IWorkflowRunJournal Journal { get; } = new PostgresRunJournal(store);

        public IWorkflowAuditSink Audit { get; } = new LoggingWorkflowAuditSink(NullLogger<LoggingWorkflowAuditSink>.Instance);

        public IWorkflowAuthorization Authorization { get; } = new OwnerMayRunAnything();

        public void Dispose()
        {
        }
    }

    private sealed class OwnerMayRunAnything : IWorkflowAuthorization
    {
        public Task<bool> HasCapabilityAsync(Guid principalId, string capability, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }
}

public sealed class FixtureCatalog(PostgresWorkflowStore store) : IWorkflowCatalog
{
    public async Task<WorkflowResponse> GetWorkflowAsync(Guid userId, Guid workflowId, CancellationToken cancellationToken = default)
    {
        var stored = await store.FindAsync("id", workflowId, cancellationToken);
        if (stored is null || stored.OwnerId != userId)
            throw new WorkflowNotFoundException(workflowId);
        return new WorkflowResponse(
            stored.Id, stored.Name, null, null, stored.DefinitionJson, stored.InputParametersJson, stored.OutputParametersJson,
            false, null, null, null, stored.OwnerId, stored.CreatedAtUtc, stored.CreatedAtUtc, stored.VersionId, null, 1);
    }

    public Task<IReadOnlyCollection<WorkflowSummaryResponse>> GetWorkflowsAsync(Guid userId, CancellationToken cancellationToken = default) =>
        throw Unused();

    public Task<WorkflowImportValidationResult> ValidateWorkflowImportAsync(
        string? definitionJson, string? inputParametersJson, string? outputParametersJson, CancellationToken cancellationToken = default) =>
        throw Unused();

    public Task<IReadOnlyCollection<WorkflowExecutionResponse>> GetExecutionsAsync(
        Guid userId, Guid workflowId, bool? hasErrors = null, string? status = null, CancellationToken cancellationToken = default) =>
        throw Unused();

    public Task<PagedWorkflowExecutionsResponse> GetExecutionsPagedAsync(
        Guid userId, Guid workflowId, int skip = 0, int take = 50, bool? hasErrors = null, string? status = null,
        CancellationToken cancellationToken = default) =>
        throw Unused();

    public Task<WorkflowExecutionDetailResponse> GetExecutionAsync(
        Guid userId, Guid workflowId, Guid executionId, CancellationToken cancellationToken = default) =>
        throw Unused();

    public Task<IReadOnlyCollection<WorkflowExecutionStepResponse>> GetExecutionReplayAsync(
        Guid userId, Guid workflowId, Guid executionId, CancellationToken cancellationToken = default) =>
        throw Unused();

    public Task<IReadOnlyCollection<WorkflowVersionSummaryResponse>> GetWorkflowVersionsAsync(
        Guid userId, Guid workflowId, int page = 1, int pageSize = 20, CancellationToken cancellationToken = default) =>
        throw Unused();

    public Task<WorkflowVersionResponse> GetWorkflowVersionAsync(
        Guid userId, Guid workflowId, int versionNumber, CancellationToken cancellationToken = default) =>
        throw Unused();

    public Task<WorkflowDiffResponse> DiffVersionsAsync(
        Guid userId, Guid workflowId, int versionA, int versionB, CancellationToken cancellationToken = default) =>
        throw Unused();

    private static NotSupportedException Unused() => new("The AOT fixture serves only the reads its checks make.");
}
