#pragma warning disable RWMACHINE001

using Microsoft.EntityFrameworkCore;

namespace ReeveWorkflow.EntityFrameworkCore;

internal static class MachineRunLocks
{
    public static async Task LockBudgetAsync(WorkflowDbContext db, Guid workflowId, CancellationToken cancellationToken)
    {
        var budgets = PostgresStatements.Table<MachineRunBudgetEntity>(db.Model);
        await db.Database.ExecuteSqlRawAsync(EnsureBudgetStatement(budgets), [workflowId], cancellationToken).ConfigureAwait(false);
        await db.Set<MachineRunBudgetEntity>()
            .FromSqlRaw(LockBudgetStatement(budgets), workflowId)
            .AsNoTracking()
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public static async Task<MachineRunEntity?> LockRunAsync(WorkflowDbContext db, Guid executionId, CancellationToken cancellationToken)
    {
        var runs = PostgresStatements.Table<MachineRunEntity>(db.Model);
        var locked = await db.Set<MachineRunEntity>()
            .FromSqlRaw(LockRunStatement(runs), executionId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return locked.SingleOrDefault();
    }

    public static async Task<List<MachineRunEntity>> LockRunsAsync(WorkflowDbContext db, IReadOnlyCollection<Guid> executionIds, CancellationToken cancellationToken)
    {
        if (executionIds.Count == 0)
            return [];
        var runs = PostgresStatements.Table<MachineRunEntity>(db.Model);
        var locked = await db.Set<MachineRunEntity>()
            .FromSqlRaw(LockRunsStatement(runs), executionIds.ToArray())
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return [.. locked.OrderBy(run => run.AdmissionOrder)];
    }

    public static async Task<List<MachineRunEntity>> LockPendingAsync(WorkflowDbContext db, Guid workflowId, CancellationToken cancellationToken)
    {
        var runs = PostgresStatements.Table<MachineRunEntity>(db.Model);
        var locked = await db.Set<MachineRunEntity>()
            .FromSqlRaw(LockPendingStatement(runs), workflowId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return [.. locked.OrderBy(run => run.AdmissionOrder)];
    }

    private static string EnsureBudgetStatement(PostgresStatements.MappedTable budgets) =>
        $"INSERT INTO {budgets.Name} ({budgets.Column(nameof(MachineRunBudgetEntity.WorkflowId))}) VALUES ({{0}}) ON CONFLICT DO NOTHING";

    private static string LockBudgetStatement(PostgresStatements.MappedTable budgets) =>
        $"SELECT * FROM {budgets.Name} WHERE {budgets.Column(nameof(MachineRunBudgetEntity.WorkflowId))} = {{0}} FOR UPDATE";

    private static string LockRunStatement(PostgresStatements.MappedTable runs) =>
        $"SELECT * FROM {runs.Name} WHERE {runs.Column(nameof(MachineRunEntity.ExecutionId))} = {{0}} FOR UPDATE";

    private static string LockRunsStatement(PostgresStatements.MappedTable runs) =>
        $"SELECT * FROM {runs.Name} WHERE {runs.Column(nameof(MachineRunEntity.ExecutionId))} = ANY({{0}}) FOR UPDATE";

    private static string LockPendingStatement(PostgresStatements.MappedTable runs) =>
        $"SELECT * FROM {runs.Name} WHERE {runs.Column(nameof(MachineRunEntity.WorkflowId))} = {{0}} "
        + $"AND {runs.Column(nameof(MachineRunEntity.State))} IN ('Queued', 'RestartPending') FOR UPDATE";
}
