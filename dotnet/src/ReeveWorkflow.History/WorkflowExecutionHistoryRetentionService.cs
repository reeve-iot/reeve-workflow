using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Machine;

namespace ReeveWorkflow.History;

/// <summary>Sweeps aged-out run history: deletes aged-out runs, then removes the values from the images of finished runs past
/// their value retention. Only
/// finished runs are eligible — an unfinished one is live engine state, not history.</summary>
public sealed class WorkflowExecutionHistoryRetentionService(
    IServiceScopeFactory scopeFactory,
    IOptions<WorkflowRetentionOptions> options,
    TimeProvider clock,
    IWorkflowLeaderGate leader,
    ILogger<WorkflowExecutionHistoryRetentionService> logger) : BackgroundService
{
    public const string LeaderLockKey = "WorkflowExecutionHistoryRetention_Leader";

    public static readonly IReadOnlyList<WorkflowExecutionStatus> TerminalLogStatuses =
    [
        WorkflowExecutionStatus.Succeeded,
        WorkflowExecutionStatus.Failed,
        WorkflowExecutionStatus.Cancelled,
        WorkflowExecutionStatus.TimedOut
    ];

    private readonly WorkflowExecutionHistoryRetentionOptions retention = options.Value.ExecutionHistory;

    private readonly TimeSpan sweepBudget = TimeSpan.FromSeconds(Math.Clamp(options.Value.ExecutionHistory.MaxSweepSeconds, 1, 3_600));

    private volatile bool backlogLeft;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromHours(Math.Clamp(retention.SweepIntervalHours, 1, 168));

        logger.ExecutionHistoryRetentionStarting(
            retention.RetentionDays,
            retention.ValueRetentionDays,
            interval.TotalHours,
            sweepBudget.TotalSeconds);

        await RunSweepTickAsync(stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            await Task.Delay(backlogLeft ? sweepBudget : interval, clock, stoppingToken);
            await RunSweepTickAsync(stoppingToken);
        }
    }

    /// <summary>Gate acquisition sits outside SweepAsync's try/catch; an escaping fault there would trip
    /// BackgroundServiceExceptionBehavior.StopHost and tear the host down.</summary>
    public async Task RunSweepTickAsync(CancellationToken cancellationToken)
    {
        backlogLeft = false;
        try
        {
            await SweepUnderLeaderAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Workflow execution history retention tick failed; will retry next interval.");
        }
    }

    public Task SweepUnderLeaderAsync(CancellationToken cancellationToken)
        => leader.RunUnderLeaderAsync(LeaderLockKey, SweepAsync, cancellationToken);

    private async Task SweepAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();

            var days = Math.Clamp(retention.RetentionDays, 1, 3650);
            var now = clock.GetUtcNow();
            var cutoff = now.AddDays(-days);
            var scrubCutoff = now.AddDays(-Math.Clamp(retention.ValueRetentionDays, 1, days));

            var (logsDeleted, logsLeft) = await DeleteExpiredExecutionLogsAsync(db, cutoff, cancellationToken);
            var (runsDeleted, runsLeft) = await DeleteExpiredMachineRunsAsync(db, cutoff, cancellationToken);
            backlogLeft = logsLeft || runsLeft;

            if (logsDeleted == 0 && runsDeleted == 0)
            {
                logger.ExecutionHistoryNothingExpired(cutoff);
            }
            else
            {
                logger.ExecutionHistoryDeleted(logsDeleted, runsDeleted, cutoff, logsLeft || runsLeft);
            }

            var (scrubbed, scrubLeft) = await ScrubFinishedRunImagesAsync(db, scrubCutoff, cancellationToken);
            backlogLeft = logsLeft || runsLeft || scrubLeft;

            if (scrubbed > 0)
            {
                logger.FinishedRunImagesScrubbed(scrubbed, scrubCutoff, scrubLeft);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Workflow execution history retention sweep failed.");
        }
    }

    /// <summary>Ids of finished runs that aged out. The coalesce keeps a terminal row whose completion stamp
    /// was never written from becoming immortal.</summary>
    public static Task<List<Guid>> SelectExpiredExecutionLogIdsAsync(
        WorkflowDbContext db, DateTimeOffset cutoff, int batchSize, CancellationToken cancellationToken)
        => db.WorkflowExecutionLogs
            .Where(log => TerminalLogStatuses.Contains(log.Status)
                && (log.CompletedAtUtc ?? log.StartedAtUtc) < cutoff)
            .OrderBy(log => log.CompletedAtUtc ?? log.StartedAtUtc)
            .Select(log => log.Id)
            .Take(batchSize)
            .ToListAsync(cancellationToken);

    internal static Task<List<Guid>> SelectExpiredMachineRunIdsAsync(
        WorkflowDbContext db, DateTimeOffset cutoff, int batchSize, CancellationToken cancellationToken)
        => db.Set<MachineRunEntity>()
            .Where(run => run.State == MachineRunState.Finished && run.FinishedAt < cutoff)
            .OrderBy(run => run.FinishedAt)
            .Select(run => run.ExecutionId)
            .Take(batchSize)
            .ToListAsync(cancellationToken);

    private static Task<List<Guid>> SelectUnscrubbedMachineRunIdsAsync(
        WorkflowDbContext db, DateTimeOffset cutoff, int batchSize, CancellationToken cancellationToken)
        => db.Set<MachineRunEntity>()
            .Where(run => run.State == MachineRunState.Finished && !run.ImageScrubbed && run.FinishedAt < cutoff)
            .OrderBy(run => run.FinishedAt)
            .Select(run => run.ExecutionId)
            .Take(batchSize)
            .ToListAsync(cancellationToken);

    private async Task<(int Scrubbed, bool Left)> ScrubFinishedRunImagesAsync(
        WorkflowDbContext db, DateTimeOffset cutoff, CancellationToken cancellationToken)
        => await InBatchesAsync(
            batchSize => SelectUnscrubbedMachineRunIdsAsync(db, cutoff, batchSize, cancellationToken),
            (ids, spent) => ScrubImagesAsync(db, ids, spent, cancellationToken),
            cancellationToken);

    private async Task<int> ScrubImagesAsync(
        WorkflowDbContext db, List<Guid> ids, Func<bool> spent, CancellationToken cancellationToken)
    {
        var scrubbed = 0;
        foreach (var id in ids)
        {
            scrubbed += await ScrubImageAsync(db, id, cancellationToken);
            if (spent() || cancellationToken.IsCancellationRequested)
            {
                break;
            }
        }

        return scrubbed;
    }

    private async Task<int> ScrubImageAsync(WorkflowDbContext db, Guid executionId, CancellationToken cancellationToken)
    {
        var unscrubbed = db.Set<MachineRunEntity>()
            .Where(run => run.ExecutionId == executionId && run.State == MachineRunState.Finished && !run.ImageScrubbed);
        var stored = await unscrubbed.AsNoTracking()
            .Select(run => new { run.Image, run.Revision })
            .SingleOrDefaultAsync(cancellationToken);
        if (stored is null)
        {
            return 0;
        }

        var unchanged = unscrubbed.Where(run => run.Revision == stored.Revision);
        byte[] image;
        try
        {
            image = RunImageScrubbing.WithoutValues(stored.Image);
        }
        catch (RunImageException ex)
        {
            logger.FinishedRunImageUnreadable(ex, executionId);
            return await unchanged.ExecuteUpdateAsync(set => set.SetProperty(run => run.ImageScrubbed, true), cancellationToken);
        }

        return await unchanged.ExecuteUpdateAsync(
            set => set.SetProperty(run => run.Image, image).SetProperty(run => run.ImageScrubbed, true),
            cancellationToken);
    }

    private async Task<(int Deleted, bool Left)> DeleteExpiredExecutionLogsAsync(
        WorkflowDbContext db, DateTimeOffset cutoff, CancellationToken cancellationToken)
        => await InBatchesAsync(
            batchSize => SelectExpiredExecutionLogIdsAsync(db, cutoff, batchSize, cancellationToken),
            (ids, _) => db.WorkflowExecutionLogs.Where(log => ids.Contains(log.Id)).ExecuteDeleteAsync(cancellationToken),
            cancellationToken);

    private async Task<(int Deleted, bool Left)> DeleteExpiredMachineRunsAsync(
        WorkflowDbContext db, DateTimeOffset cutoff, CancellationToken cancellationToken)
        => await InBatchesAsync(
            batchSize => SelectExpiredMachineRunIdsAsync(db, cutoff, batchSize, cancellationToken),
            (ids, _) => db.Set<MachineRunEntity>()
                .Where(run => ids.Contains(run.ExecutionId) && run.State == MachineRunState.Finished)
                .ExecuteDeleteAsync(cancellationToken),
            cancellationToken);

    private async Task<(int Done, bool Left)> InBatchesAsync(
        Func<int, Task<List<Guid>>> selectBatch,
        Func<List<Guid>, Func<bool>, Task<int>> processBatch,
        CancellationToken cancellationToken)
    {
        var batchSize = Math.Clamp(retention.DeleteBatchSize, 50, 50_000);
        var ceiling = Math.Max(batchSize, retention.MaxDeletesPerSweep);
        var started = clock.GetTimestamp();
        var total = 0;
        bool Spent() => clock.GetElapsedTime(started) >= sweepBudget;

        while (!cancellationToken.IsCancellationRequested)
        {
            if (total >= ceiling || Spent())
            {
                return (total, true);
            }

            var ids = await selectBatch(Math.Min(batchSize, ceiling - total));
            if (ids.Count == 0)
            {
                break;
            }

            var done = await processBatch(ids, Spent);
            if (done == 0)
            {
                break;
            }

            total += done;
        }

        return (total, false);
    }
}
