#pragma warning disable RWMACHINE001

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ReeveWorkflow.Core.Hosting;

namespace ReeveWorkflow.EntityFrameworkCore;

public sealed partial class EfMachineRunStore
{
    /// <inheritdoc />
    public async Task<MachineRunPage> ListAsync(MachineRunQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var offset = OffsetOf(query);
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
        var rows = await Matching(db.Set<MachineRunEntity>().AsNoTracking(), query)
            .OrderByDescending(run => run.AdmittedAt).ThenByDescending(run => run.ExecutionId)
            .Skip(offset)
            .Take(query.PageSize + 1)
            .Select(ToRow)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var hasMore = rows.Count > query.PageSize;
        if (hasMore)
            rows.RemoveAt(query.PageSize);
        return new MachineRunPage(rows, hasMore);
    }

    private static int OffsetOf(MachineRunQuery query)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(query.Page, 1, nameof(query));
        ArgumentOutOfRangeException.ThrowIfLessThan(query.PageSize, 1, nameof(query));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(query.PageSize, MachineRunQuery.MaxPageSize, nameof(query));
        var offset = (long)(query.Page - 1) * query.PageSize;
        ArgumentOutOfRangeException.ThrowIfGreaterThan(offset, int.MaxValue, nameof(query));
        return (int)offset;
    }

    private static IQueryable<MachineRunEntity> Matching(IQueryable<MachineRunEntity> runs, MachineRunQuery query)
    {
        if (query.WorkflowId is { } workflowId)
            runs = runs.Where(run => run.WorkflowId == workflowId);
        if (query.ExecutionIds is not null)
        {
            var ids = query.ExecutionIds.ToArray();
            runs = runs.Where(run => ids.Contains(run.ExecutionId));
        }

        if (query.Statuses is { } statuses)
            runs = InAnyOf(runs, statuses);
        return AdmittedWithin(runs, query.StartedFrom?.ToUniversalTime(), query.StartedUntil?.ToUniversalTime());
    }

    private static IQueryable<MachineRunEntity> InAnyOf(IQueryable<MachineRunEntity> runs, MachineRunStatuses statuses)
    {
        var states = statuses.States.ToArray();
        var kinds = statuses.ParkedKinds.Select(kind => (MachineRunParkedKind?)kind).ToArray();
        var outcomes = statuses.Outcomes.Select(outcome => (MachineRunOutcome?)outcome).ToArray();
        return runs.Where(run => states.Contains(run.State) || kinds.Contains(run.ParkedKind) || outcomes.Contains(run.Outcome));
    }

    private static IQueryable<MachineRunEntity> AdmittedWithin(IQueryable<MachineRunEntity> runs, DateTimeOffset? from, DateTimeOffset? until)
    {
        if (from is { } first)
            runs = runs.Where(run => run.AdmittedAt >= first);
        if (until is { } last)
            runs = runs.Where(run => run.AdmittedAt <= last);
        return runs;
    }
}
