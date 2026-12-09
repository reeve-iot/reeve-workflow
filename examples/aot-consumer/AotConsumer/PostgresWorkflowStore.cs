using System.Collections.Concurrent;
using Npgsql;
using NpgsqlTypes;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace AotConsumer;

public sealed record StoredWorkflow(
    Guid Id, Guid VersionId, Guid OwnerId, string Name, string DefinitionJson, string InputParametersJson,
    string OutputParametersJson, DateTimeOffset CreatedAtUtc);

public sealed record StoredRun(Guid Id, Guid WorkflowId, string Status, string? OutputsJson);

public sealed class PostgresWorkflowStore(NpgsqlDataSource dataSource) : IWorkflowStore
{
    public const string Schema = "aot_fixture";

    private readonly ConcurrentDictionary<Guid, WorkflowExecutionLog> runs = new();

    public WorkflowExecutionLog? OpenRun(Guid executionLogId) => runs.GetValueOrDefault(executionLogId);

    public async Task CreateSchemaAsync(CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            $"""
            CREATE SCHEMA IF NOT EXISTS {Schema};
            CREATE TABLE IF NOT EXISTS {Schema}.workflows (
                id uuid PRIMARY KEY, version_id uuid NOT NULL UNIQUE, owner_id uuid NOT NULL, name text NOT NULL,
                definition jsonb NOT NULL, input_parameters jsonb NOT NULL, output_parameters jsonb NOT NULL,
                created_at timestamptz NOT NULL);
            CREATE TABLE IF NOT EXISTS {Schema}.runs (
                id uuid PRIMARY KEY, workflow_id uuid NOT NULL REFERENCES {Schema}.workflows (id), status text NOT NULL,
                outputs jsonb);
            """);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task SaveAsync(StoredWorkflow workflow, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            $"""
            INSERT INTO {Schema}.workflows (id, version_id, owner_id, name, definition, input_parameters, output_parameters, created_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8)
            """);
        command.Parameters.Add(new NpgsqlParameter { Value = workflow.Id });
        command.Parameters.Add(new NpgsqlParameter { Value = workflow.VersionId });
        command.Parameters.Add(new NpgsqlParameter { Value = workflow.OwnerId });
        command.Parameters.Add(new NpgsqlParameter { Value = workflow.Name });
        command.Parameters.Add(new NpgsqlParameter { Value = workflow.DefinitionJson, NpgsqlDbType = NpgsqlDbType.Jsonb });
        command.Parameters.Add(new NpgsqlParameter { Value = workflow.InputParametersJson, NpgsqlDbType = NpgsqlDbType.Jsonb });
        command.Parameters.Add(new NpgsqlParameter { Value = workflow.OutputParametersJson, NpgsqlDbType = NpgsqlDbType.Jsonb });
        command.Parameters.Add(new NpgsqlParameter { Value = workflow.CreatedAtUtc });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<StoredWorkflow?> FindAsync(string where, Guid key, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            $"""
            SELECT id, version_id, owner_id, name, definition::text, input_parameters::text, output_parameters::text, created_at
            FROM {Schema}.workflows WHERE {where} = $1
            """);
        command.Parameters.Add(new NpgsqlParameter { Value = key });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;
        return new StoredWorkflow(
            reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetString(3), reader.GetString(4),
            reader.GetString(5), reader.GetString(6), reader.GetFieldValue<DateTimeOffset>(7));
    }

    public async Task<StoredRun?> FindRunAsync(Guid workflowId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            $"SELECT id, workflow_id, status, outputs::text FROM {Schema}.runs WHERE workflow_id = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = workflowId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;
        var run = new StoredRun(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3));
        return await reader.ReadAsync(cancellationToken)
            ? throw new InvalidOperationException($"Workflow {workflowId} has more than one run.")
            : run;
    }

    public async Task<Workflow?> LoadAsync(Guid workflowId, CancellationToken cancellationToken) =>
        await FindAsync("id", workflowId, cancellationToken) is { } stored ? Published(stored).Workflow : null;

    public async Task<WorkflowVersion?> LoadVersionAsync(Guid versionId, CancellationToken cancellationToken) =>
        await FindAsync("version_id", versionId, cancellationToken) is { } stored ? Published(stored).Version : null;

    public async Task<(Guid VersionId, string DefinitionJson)?> LoadCurrentVersionOfAsync(
        Guid workflowId, CancellationToken cancellationToken) =>
        await FindAsync("id", workflowId, cancellationToken) is { } stored ? (stored.VersionId, stored.DefinitionJson) : null;

    public async Task<WorkflowVersion?> LoadVersionNumberedAsync(Guid workflowId, int versionNumber, CancellationToken cancellationToken) =>
        versionNumber == 1 ? (await LoadAsync(workflowId, cancellationToken))?.CurrentVersion : null;

    public async Task OpenRunAsync(WorkflowExecutionLog log, CancellationToken cancellationToken)
    {
        runs[log.Id] = log;
        await using var command = dataSource.CreateCommand(
            $"INSERT INTO {Schema}.runs (id, workflow_id, status) VALUES ($1, $2, $3)");
        command.Parameters.Add(new NpgsqlParameter { Value = log.Id });
        command.Parameters.Add(new NpgsqlParameter { Value = log.WorkflowId });
        command.Parameters.Add(new NpgsqlParameter { Value = log.Status.ToString() });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task SaveRunAsync(WorkflowExecutionLog log, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            $"UPDATE {Schema}.runs SET status = $2, outputs = $3 WHERE id = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = log.Id });
        command.Parameters.Add(new NpgsqlParameter { Value = log.Status.ToString() });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)log.OutputsJson ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Jsonb });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static (Workflow Workflow, WorkflowVersion Version) Published(StoredWorkflow stored)
    {
        var workflow = new Workflow(stored.Id, stored.Name, null, stored.OwnerId, stored.CreatedAtUtc);
        var version = new WorkflowVersion(
            stored.VersionId, stored.Id, 1, stored.DefinitionJson, stored.InputParametersJson, stored.OutputParametersJson,
            stored.OwnerId, stored.CreatedAtUtc, isPublished: true, publishedAtUtc: stored.CreatedAtUtc);
        workflow.SetCurrentVersion(version, stored.CreatedAtUtc);
        return (workflow, version);
    }
}

public sealed class PostgresRunJournal(PostgresWorkflowStore store) : IWorkflowRunJournal
{
    private readonly List<WorkflowExecutionLog> tracked = [];

    public async Task OpenRunAsync(WorkflowExecutionLog log, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(log);
        await store.OpenRunAsync(log, cancellationToken);
        tracked.Add(log);
    }

    public Task<WorkflowExecutionLog?> LoadRunAsync(Guid executionLogId, CancellationToken cancellationToken)
    {
        var log = store.OpenRun(executionLogId);
        if (log is not null && !tracked.Contains(log))
            tracked.Add(log);
        return Task.FromResult(log);
    }

    public async Task SaveRunAsync(CancellationToken cancellationToken)
    {
        foreach (var log in tracked)
            await store.SaveRunAsync(log, cancellationToken);
    }

    public Task SaveRunDetailsAsync(
        Guid? executionId, bool recordLogEntries, IReadOnlyList<WorkflowExecutionLogEntry> logEntries,
        IReadOnlyList<WorkflowExecutionStep> executionSteps, CancellationToken cancellationToken) => SaveRunAsync(cancellationToken);
}
