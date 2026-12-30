using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.EntityFrameworkCore;

internal static class MachineRunBooks
{
    private const int FirstValue = 6;

    public static async Task<MachineWorkflowBook?> ClaimAsync(WorkflowDbContext db, Guid workflowId, CancellationToken cancellationToken)
    {
        var claimed = await db.Database.SqlQueryRaw<Guid>(ClaimStatement(db.Model), workflowId).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (claimed.Count == 0)
            return null;
        var stored = await db.Workflows.AsNoTracking().Where(workflow => workflow.Id == workflowId)
            .Select(workflow => new
            {
                Settings = new MachineRunBudgetSettings(workflow.Mode, workflow.MaxConcurrentRuns, workflow.MaxQueuedRuns, workflow.OverflowBehavior),
                Runs = db.Set<MachineRunEntity>()
                    .Where(run => run.WorkflowId == workflow.Id && run.State != MachineRunState.Finished
                        && (run.State != MachineRunState.Parked || run.ParkedKind == MachineRunParkedKind.Sleep))
                    .OrderBy(run => run.AdmissionOrder).Select(EfMachineRunStore.ToRow).ToList(),
            })
            .SingleAsync(cancellationToken).ConfigureAwait(false);
        return new MachineWorkflowBook(claimed[0], stored.Settings, stored.Runs);
    }

    public static async Task<bool> InsertUnderAsync(WorkflowDbContext db, MachineWorkflowBook book, MachineRunEntity run, CancellationToken cancellationToken)
    {
        var written = db.Model.FindEntityType(typeof(MachineRunEntity))!.GetProperties()
            .Where(property => property.Name != nameof(MachineRunEntity.AdmissionOrder)).ToList();
        object[] fence =
        [
            run.WorkflowId, book.Id, (int)book.Settings.Mode, book.Settings.MaxConcurrentRuns, book.Settings.MaxQueuedRuns, (int)book.Settings.OverflowBehavior,
        ];
        var orders = await db.Database.SqlQueryRaw<long>(InsertStatement(db.Model, written), [.. fence, .. written.Select(property => Stored(property, run))])
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        if (orders.Count == 0)
            return false;
        run.AdmissionOrder = orders[0];
        return true;
    }

    private static object Stored(IProperty property, MachineRunEntity run)
    {
        var value = property.PropertyInfo!.GetValue(run);
        return (property.GetTypeMapping().Converter is { } converter ? converter.ConvertToProvider(value) : value) ?? DBNull.Value;
    }

    private static string ClaimStatement(IModel model)
    {
        var workflows = PostgresStatements.Table<Workflow>(model);
        var budgets = PostgresStatements.Table<MachineRunBudgetEntity>(model);
        var id = workflows.Column(nameof(Workflow.Id));
        var key = budgets.Column(nameof(MachineRunBudgetEntity.WorkflowId));
        var book = budgets.Column(nameof(MachineRunBudgetEntity.Book));
        return $"INSERT INTO {budgets.Name} ({key}, {book}) SELECT {id}, gen_random_uuid() FROM {workflows.Name} WHERE {id} = {{0}} FOR KEY SHARE "
            + $"ON CONFLICT ({key}) DO UPDATE SET {book} = EXCLUDED.{book} RETURNING {book} AS \"Value\"";
    }

    private static string InsertStatement(IModel model, IReadOnlyList<IProperty> written)
    {
        var runs = PostgresStatements.Table<MachineRunEntity>(model);
        var workflows = PostgresStatements.Table<Workflow>(model);
        var budgets = PostgresStatements.Table<MachineRunBudgetEntity>(model);
        var columns = string.Join(", ", written.Select(property => runs.Column(property.Name)));
        var values = string.Join(", ", written.Select((property, index) => $"{{{index + FirstValue}}}::{runs.StoreType(property.Name)}"));
        return $"INSERT INTO {runs.Name} ({columns}) SELECT {values} "
            + $"FROM {workflows.Name} AS w JOIN {budgets.Name} AS b ON b.{budgets.Column(nameof(MachineRunBudgetEntity.WorkflowId))} = w.{workflows.Column(nameof(Workflow.Id))} "
            + $"WHERE w.{workflows.Column(nameof(Workflow.Id))} = {{0}} AND b.{budgets.Column(nameof(MachineRunBudgetEntity.Book))} = {{1}} "
            + $"AND w.{workflows.Column(nameof(Workflow.Mode))} = {{2}} AND w.{workflows.Column(nameof(Workflow.MaxConcurrentRuns))} = {{3}} "
            + $"AND w.{workflows.Column(nameof(Workflow.MaxQueuedRuns))} = {{4}} AND w.{workflows.Column(nameof(Workflow.OverflowBehavior))} = {{5}} "
            + $"FOR KEY SHARE OF w FOR NO KEY UPDATE OF b RETURNING {runs.Column(nameof(MachineRunEntity.AdmissionOrder))} AS \"Value\"";
    }
}
