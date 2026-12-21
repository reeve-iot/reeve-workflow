#pragma warning disable RWMACHINE001

using Microsoft.EntityFrameworkCore;

namespace ReeveWorkflow.EntityFrameworkCore;

internal static class MachineRunLocks
{
    public static async Task LockBudgetAsync(WorkflowDbContext db, Guid workflowId, CancellationToken cancellationToken)
    {
        var budgets = PostgresStatements.Table<MachineRunBudgetEntity>(db.Model);
        var key = budgets.Column(nameof(MachineRunBudgetEntity.WorkflowId));
        var ensureRow = "INSERT INTO " + budgets.Name + " (" + key + ") VALUES ({0}) ON CONFLICT DO NOTHING";
        var lockRow = "SELECT * FROM " + budgets.Name + " WHERE " + key + " = {0} FOR UPDATE";
        await db.Database.ExecuteSqlRawAsync(ensureRow, [workflowId], cancellationToken).ConfigureAwait(false);
        await db.Set<MachineRunBudgetEntity>()
            .FromSqlRaw(lockRow, workflowId)
            .AsNoTracking()
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public static async Task<MachineRunEntity?> LockRunAsync(WorkflowDbContext db, Guid executionId, CancellationToken cancellationToken)
    {
        var runs = PostgresStatements.Table<MachineRunEntity>(db.Model);
        var lockRow = "SELECT * FROM " + runs.Name + " WHERE " + runs.Column(nameof(MachineRunEntity.ExecutionId)) + " = {0} FOR UPDATE";
        var locked = await db.Set<MachineRunEntity>()
            .FromSqlRaw(lockRow, executionId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return locked.SingleOrDefault();
    }

    public static async Task<List<MachineRunEntity>> LockRunsAsync(WorkflowDbContext db, IReadOnlyCollection<Guid> executionIds, CancellationToken cancellationToken)
    {
        if (executionIds.Count == 0)
            return [];
        var runs = PostgresStatements.Table<MachineRunEntity>(db.Model);
        var lockRows = "SELECT * FROM " + runs.Name + " WHERE " + runs.Column(nameof(MachineRunEntity.ExecutionId)) + " = ANY({0}) FOR UPDATE";
        var locked = await db.Set<MachineRunEntity>()
            .FromSqlRaw(lockRows, executionIds.ToArray())
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return [.. locked.OrderBy(run => run.AdmissionOrder)];
    }

    public static async Task<List<MachineRunEntity>> LockPendingAsync(WorkflowDbContext db, Guid workflowId, CancellationToken cancellationToken)
    {
        var runs = PostgresStatements.Table<MachineRunEntity>(db.Model);
        var workflow = runs.Column(nameof(MachineRunEntity.WorkflowId));
        var state = runs.Column(nameof(MachineRunEntity.State));
        var lockRows = "SELECT * FROM " + runs.Name + " WHERE " + workflow + " = {0} AND " + state + " IN ('Queued', 'RestartPending') FOR UPDATE";
        var locked = await db.Set<MachineRunEntity>()
            .FromSqlRaw(lockRows, workflowId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return [.. locked.OrderBy(run => run.AdmissionOrder)];
    }
}
