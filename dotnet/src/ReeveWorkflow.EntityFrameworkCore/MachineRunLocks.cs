using Microsoft.EntityFrameworkCore;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.EntityFrameworkCore;

internal static class MachineRunLocks
{
    public static async Task<MachineRunBudgetSettings?> LockBudgetAsync(WorkflowDbContext db, Guid workflowId, CancellationToken cancellationToken)
    {
        var workflows = PostgresStatements.Table<Workflow>(db.Model);
        var budgets = PostgresStatements.Table<MachineRunBudgetEntity>(db.Model);
        if (await LockedAsync().ConfigureAwait(false) is { } settings)
            return settings;
        await db.Database.ExecuteSqlRawAsync(EnsureBudgetStatement(workflows, budgets), [workflowId], cancellationToken).ConfigureAwait(false);
        return await LockedAsync().ConfigureAwait(false);

        Task<MachineRunBudgetSettings?> LockedAsync() =>
            db.Workflows.FromSqlRaw(LockBudgetStatement(workflows, budgets), workflowId).AsNoTracking()
                .Select(workflow => new MachineRunBudgetSettings(workflow.Mode, workflow.MaxConcurrentRuns, workflow.MaxQueuedRuns, workflow.OverflowBehavior))
                .SingleOrDefaultAsync(cancellationToken);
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

    private static string EnsureBudgetStatement(PostgresStatements.MappedTable workflows, PostgresStatements.MappedTable budgets) =>
        $"INSERT INTO {budgets.Name} ({budgets.Column(nameof(MachineRunBudgetEntity.WorkflowId))}) "
        + $"SELECT {workflows.Column(nameof(Workflow.Id))} FROM {workflows.Name} WHERE {workflows.Column(nameof(Workflow.Id))} = {{0}} FOR KEY SHARE ON CONFLICT DO NOTHING";

    private static string LockBudgetStatement(PostgresStatements.MappedTable workflows, PostgresStatements.MappedTable budgets) =>
        $"SELECT w.* FROM {workflows.Name} AS w JOIN {budgets.Name} AS b ON b.{budgets.Column(nameof(MachineRunBudgetEntity.WorkflowId))} = w.{workflows.Column(nameof(Workflow.Id))} "
        + $"WHERE w.{workflows.Column(nameof(Workflow.Id))} = {{0}} FOR KEY SHARE OF w FOR UPDATE OF b";

    private static string LockRunStatement(PostgresStatements.MappedTable runs) =>
        $"SELECT * FROM {runs.Name} WHERE {runs.Column(nameof(MachineRunEntity.ExecutionId))} = {{0}} FOR UPDATE";

    private static string LockRunsStatement(PostgresStatements.MappedTable runs) =>
        $"SELECT * FROM {runs.Name} WHERE {runs.Column(nameof(MachineRunEntity.ExecutionId))} = ANY({{0}}) FOR UPDATE";

    private static string LockPendingStatement(PostgresStatements.MappedTable runs) =>
        $"SELECT * FROM {runs.Name} WHERE {runs.Column(nameof(MachineRunEntity.WorkflowId))} = {{0}} "
        + $"AND {runs.Column(nameof(MachineRunEntity.State))} IN ('Queued', 'RestartPending') FOR UPDATE";
}
