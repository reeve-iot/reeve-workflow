using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.EntityFrameworkCore;

/// <summary>The machine run store over the workflow context's <c>machine_runs</c>, <c>machine_run_budgets</c>, <c>machine_run_waits</c> and <c>machine_run_pins</c> tables, which need PostgreSQL.</summary>
/// <remarks>Every operation is one transaction on a context of its own. A workflow's budget row is locked before any of its run rows, so the database serialises the places of a workflow
/// across processes and no two transactions wait for each other. A scope is opened per call.</remarks>
/// <param name="scopeFactory">Where each call's workflow context comes from.</param>
/// <param name="metrics">Receives the size of every image written; null records nothing.</param>
public sealed partial class EfMachineRunStore(IServiceScopeFactory scopeFactory, IWorkflowMetrics? metrics = null) : IMachineRunStore
{
    private static readonly Expression<Func<MachineRunEntity, MachineRunRow>> ToRow = run => new MachineRunRow(
        run.ExecutionId, run.WorkflowId, run.State, run.ParkedKind, run.Outcome, run.Revision, run.WaitSequence, run.AdmissionOrder,
        run.OwnerUserId, run.AutomationId, run.StartKind, run.TraceMode, run.RecordLogEntries, run.AdmittedAt, run.GrantedAt, run.FinishedAt)
    {
        UpdatedAt = run.UpdatedAt,
        RootVersionId = run.RootVersionId,
    };

    private readonly IServiceScopeFactory scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));

    /// <inheritdoc />
    public async Task AdmitAsync(MachineRunAdmission admission, CancellationToken cancellationToken = default)
    {
        await StoredAsync(admission, () => InTransactionAsync(async db =>
        {
            var run = Undecided(admission);
            Touch(run, admission.AdmittedAt);
            AddWithPins(db, run, admission);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return run.ToRow();
        }, cancellationToken), cancellationToken).ConfigureAwait(false);
        metrics?.RecordRunImageSize(admission.Image.LongLength);
    }

    /// <inheritdoc />
    public async Task<MachineRunSnapshot?> FindAsync(Guid executionId, CancellationToken cancellationToken = default)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
        var run = await db.Set<MachineRunEntity>().AsNoTracking()
            .SingleOrDefaultAsync(entity => entity.ExecutionId == executionId, cancellationToken).ConfigureAwait(false);
        return run?.ToSnapshot();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MachineRunRow>> ListUnfinishedAsync(Guid? workflowId, CancellationToken cancellationToken = default)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
        return await db.Set<MachineRunEntity>().AsNoTracking()
            .Where(run => run.State != MachineRunState.Finished && (workflowId == null || run.WorkflowId == workflowId))
            .OrderBy(run => run.AdmissionOrder)
            .Select(ToRow)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MachineRunPinned>> FindPinnedAsync(
        IReadOnlyCollection<Guid>? versionIds, IReadOnlyCollection<Guid>? workflowIds, CancellationToken cancellationToken = default)
    {
        var versions = versionIds?.ToArray() ?? [];
        var workflows = workflowIds?.ToArray() ?? [];
        if (versions.Length == 0 && workflows.Length == 0)
            return [];
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
        return await db.Set<MachineRunPinEntity>().AsNoTracking()
            .Where(pin => versions.Contains(pin.VersionId) || workflows.Contains(pin.WorkflowId))
            .Join(db.Set<MachineRunEntity>(), pin => pin.ExecutionId, run => run.ExecutionId, (pin, run) => new { pin, run })
            .OrderBy(pair => pair.run.AdmissionOrder).ThenBy(pair => pair.pin.WorkflowId).ThenBy(pair => pair.pin.VersionId)
            .Select(pair => new MachineRunPinned(pair.pin.ExecutionId, pair.pin.WorkflowId, pair.pin.VersionId))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MachineRunWaiter>> FindWaitersAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        if (keys.Count == 0)
            return [];
        var wanted = keys.ToArray();
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
        return await db.Set<MachineRunWaitEntity>().AsNoTracking()
            .Where(wait => wanted.Contains(wait.Key))
            .Join(db.Set<MachineRunEntity>(), wait => wait.ExecutionId, run => run.ExecutionId, (wait, run) => new { wait, run })
            .OrderBy(pair => pair.run.AdmissionOrder).ThenBy(pair => pair.wait.Key)
            .Select(pair => new MachineRunWaiter(pair.run.ExecutionId, pair.run.WorkflowId, pair.wait.Key, pair.wait.WaitSequence))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<MachineRunCancellation> CancelPendingAsync(Guid executionId, DateTimeOffset now, CancellationToken cancellationToken = default) =>
        await InTransactionAsync(async db =>
        {
            if (await MachineRunLocks.LockRunAsync(db, executionId, cancellationToken).ConfigureAwait(false) is not { } run)
                return new MachineRunCancellation.Missing();
            if (run.State is not (MachineRunState.Admitted or MachineRunState.Queued or MachineRunState.RestartPending))
                return new MachineRunCancellation.NotPending(run.ToRow());
            Finish(run, MachineRunOutcome.Cancelled, now);
            await DeletePinsAsync(db, run.ExecutionId, cancellationToken).ConfigureAwait(false);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return (MachineRunCancellation)new MachineRunCancellation.Cancelled(run.ToRow());
        }, cancellationToken).ConfigureAwait(false);

    private async Task<T> StoredAsync<T>(MachineRunAdmission admission, Func<Task<T>> store, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(admission);
        if (admission.PinnedVersions is not { Count: > 0 } pins || pins.Distinct().Count() != pins.Count)
            throw new MachineRunStoreException(MachineRunStoreRules.PinsInvalid,
                $"Run {admission.ExecutionId} is admitted with no pinned version or with the same workflow version twice. "
                + "Pass the versions the run image pins, each once: MachineWorkflowKernel.StartAsync fills them from the image.");
        try
        {
            return await store().ConfigureAwait(false);
        }
        catch (DbUpdateException)
        {
            if (await RefusalOfAsync(admission, cancellationToken).ConfigureAwait(false) is { } refusal)
                throw refusal;
            throw;
        }
    }

    private static void AddWithPins(WorkflowDbContext db, MachineRunEntity run, MachineRunAdmission admission)
    {
        db.Add(run);
        db.AddRange(admission.PinnedVersions.Select(pin => new MachineRunPinEntity
        {
            ExecutionId = admission.ExecutionId,
            WorkflowId = pin.WorkflowId,
            VersionId = pin.VersionId,
        }));
    }

    private async Task<T> InTransactionAsync<T>(
        Func<WorkflowDbContext, Task<T>> work, CancellationToken cancellationToken, Func<Exception, Exception>? unconfirmed = null)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
        db.Database.AutoSavepointsEnabled = false;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var result = await work(db).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception fault) when (unconfirmed is not null)
        {
            throw unconfirmed(fault);
        }

        return result;
    }

    private async Task<MachineRunStoreException?> RefusalOfAsync(MachineRunAdmission admission, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
        if (await IsStoredAsync(db, admission.ExecutionId, cancellationToken).ConfigureAwait(false))
            return RunExists(admission);
        return await db.Workflows.AnyAsync(workflow => workflow.Id == admission.WorkflowId, cancellationToken).ConfigureAwait(false)
            ? null
            : WorkflowMissing(admission);
    }

    private static Task<bool> IsStoredAsync(WorkflowDbContext db, Guid executionId, CancellationToken cancellationToken) =>
        db.Set<MachineRunEntity>().AnyAsync(run => run.ExecutionId == executionId, cancellationToken);

    private static MachineRunStoreException RunExists(MachineRunAdmission admission) =>
        new(MachineRunStoreRules.RunExists,
            $"Run {admission.ExecutionId} is stored already, and a run is admitted once. Look the run up with FindAsync instead of admitting it again.");

    private static MachineRunStoreException WorkflowMissing(MachineRunAdmission admission) =>
        new(MachineRunStoreRules.WorkflowMissing,
            $"Run {admission.ExecutionId} names workflow {admission.WorkflowId}, which does not exist. Admit runs of workflows that are stored.");

    private static MachineRunEntity Undecided(MachineRunAdmission admission) => new()
    {
        ExecutionId = admission.ExecutionId,
        WorkflowId = admission.WorkflowId,
        State = MachineRunState.Admitted,
        Revision = 0,
        WaitSequence = 0,
        Image = admission.Image,
        HistoryCursor = admission.HistoryCursorJson,
        OwnerUserId = admission.OwnerUserId,
        AutomationId = admission.AutomationId,
        StartKind = admission.StartKind,
        TraceMode = admission.TraceMode,
        RecordLogEntries = admission.RecordLogEntries,
        AdmittedAt = Stored(admission.AdmittedAt),
        UpdatedAt = Stored(admission.AdmittedAt),
        RootVersionId = admission.PinnedVersions.Where(pin => pin.WorkflowId == admission.WorkflowId).Select(pin => (Guid?)pin.VersionId).FirstOrDefault(),
    };

    private static async Task DeletePinsAsync(WorkflowDbContext db, Guid executionId, CancellationToken cancellationToken) =>
        await db.Set<MachineRunPinEntity>().Where(pin => pin.ExecutionId == executionId).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);

    private static void Finish(MachineRunEntity run, MachineRunOutcome outcome, DateTimeOffset now)
    {
        run.State = MachineRunState.Finished;
        run.ParkedKind = null;
        run.Outcome = outcome;
        run.FinishedAt = Stored(now);
        Touch(run, now);
    }

    private static void Touch(MachineRunEntity run, DateTimeOffset now)
    {
        run.Revision++;
        run.UpdatedAt = Stored(now);
    }

    private static DateTimeOffset Stored(DateTimeOffset instant) =>
        instant.ToUniversalTime().AddTicks(-(instant.Ticks % TimeSpan.TicksPerMicrosecond));

    private static async Task<List<MachineRunBudgetRow>> OthersAsync(WorkflowDbContext db, Guid workflowId, Guid except, CancellationToken cancellationToken) =>
        await db.Set<MachineRunEntity>().AsNoTracking()
            .Where(run => run.WorkflowId == workflowId && run.ExecutionId != except && run.State != MachineRunState.Finished)
            .Select(run => new MachineRunBudgetRow(run.ExecutionId, run.State, run.ParkedKind, run.AdmissionOrder))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
}
