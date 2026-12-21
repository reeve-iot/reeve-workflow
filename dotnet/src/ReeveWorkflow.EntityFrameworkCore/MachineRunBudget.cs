#pragma warning disable RWMACHINE001

using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.EntityFrameworkCore;

internal sealed record MachineRunBudgetSettings(WorkflowMode Mode, int MaxConcurrentRuns, int MaxQueuedRuns, WorkflowOverflowBehavior OverflowBehavior);

internal sealed record MachineRunBudgetRow(Guid ExecutionId, MachineRunState State, MachineRunParkedKind? ParkedKind, long AdmissionOrder)
{
    public bool HoldsPlace => State == MachineRunState.Running || (State == MachineRunState.Parked && ParkedKind == MachineRunParkedKind.Sleep);

    public bool IsPending => State is MachineRunState.Queued or MachineRunState.RestartPending;
}

internal abstract record MachineRunBudgetDecision
{
    private MachineRunBudgetDecision()
    {
    }

    public sealed record Grant(IReadOnlyList<Guid> StandAside) : MachineRunBudgetDecision;

    public sealed record Queue : MachineRunBudgetDecision;

    public sealed record PendRestart(IReadOnlyList<Guid> Superseding, IReadOnlyList<Guid> StandAside) : MachineRunBudgetDecision;

    public sealed record Refuse(MachineRunRefusal Refusal, string Reason) : MachineRunBudgetDecision;
}

internal sealed record MachineRunPromotionDecision(IReadOnlyList<Guid> Grant, IReadOnlyList<Guid> StandAside);

internal static class MachineRunBudget
{
    public const string SingleParkedSleep = "single_mode_parked_sleep";
    public const string SingleAlreadyRunning = "single_mode_already_running";
    public const string RestartSuperseded = "restart_mode_superseded_by_a_newer_trigger";
    public const string ConcurrencyLimitReached = "concurrency_limit_reached";
    public const string QueueDisabled = "queue_disabled";
    public const string QueueFull = "queue_full";

    public static int Capacity(MachineRunBudgetSettings settings) => settings.Mode switch
    {
        WorkflowMode.Single or WorkflowMode.Restart => 1,
        WorkflowMode.Parallel or WorkflowMode.Queued => settings.MaxConcurrentRuns,
        _ => throw new ArgumentOutOfRangeException(nameof(settings), settings.Mode, "The workflow's mode is not one the budget knows."),
    };

    public static MachineRunBudgetDecision Decide(
        MachineRunBudgetSettings settings, MachineRunBudgetRow row, IReadOnlyCollection<MachineRunBudgetRow> others) => settings.Mode switch
    {
        WorkflowMode.Single => DecideSingle(others),
        WorkflowMode.Restart => DecideRestart(row, others),
        WorkflowMode.Parallel => others.Count(other => other.HoldsPlace) < settings.MaxConcurrentRuns
            ? new MachineRunBudgetDecision.Grant([])
            : Overflow(settings, ConcurrencyLimitReached),
        WorkflowMode.Queued => DecideQueued(settings, others),
        _ => throw new ArgumentOutOfRangeException(nameof(settings), settings.Mode, "The workflow's mode is not one the budget knows."),
    };

    public static MachineRunPromotionDecision Promote(MachineRunBudgetSettings settings, IReadOnlyCollection<MachineRunBudgetRow> rows)
    {
        var candidates = rows.Where(row => row.IsPending).OrderBy(row => row.AdmissionOrder).ToList();
        var standAside = settings.Mode == WorkflowMode.Restart ? candidates.SkipLast(1).ToList() : [];
        var kept = candidates.Except(standAside).ToList();
        var free = Capacity(settings) - rows.Count(row => row.HoldsPlace);
        return new MachineRunPromotionDecision(
            kept.Take(Math.Max(free, 0)).Select(row => row.ExecutionId).ToList(),
            standAside.Select(row => row.ExecutionId).ToList());
    }

    public static bool WakeMayTakeAPlace(MachineRunBudgetSettings settings, IReadOnlyCollection<MachineRunBudgetRow> others) => settings.Mode switch
    {
        WorkflowMode.Single => !others.Any(other => other.HoldsPlace || other.IsPending),
        WorkflowMode.Restart => !others.Any(other => other.HoldsPlace || other.State is MachineRunState.Admitted or MachineRunState.RestartPending),
        WorkflowMode.Parallel or WorkflowMode.Queued => true,
        _ => throw new ArgumentOutOfRangeException(nameof(settings), settings.Mode, "The workflow's mode is not one the budget knows."),
    };

    public static bool WakeTakesTheBudgetLock(WorkflowMode mode) => mode is WorkflowMode.Single or WorkflowMode.Restart;

    private static MachineRunBudgetDecision DecideSingle(IReadOnlyCollection<MachineRunBudgetRow> others)
    {
        var holders = others.Where(other => other.HoldsPlace).ToList();
        if (holders.Count == 0 && !others.Any(other => other.IsPending))
            return new MachineRunBudgetDecision.Grant([]);
        var onlySleepers = holders.Count > 0 && holders.All(holder => holder.State == MachineRunState.Parked);
        return new MachineRunBudgetDecision.Refuse(MachineRunRefusal.Skipped, onlySleepers ? SingleParkedSleep : SingleAlreadyRunning);
    }

    private static MachineRunBudgetDecision DecideRestart(MachineRunBudgetRow row, IReadOnlyCollection<MachineRunBudgetRow> others)
    {
        if (others.Any(other => other.AdmissionOrder > row.AdmissionOrder && (other.HoldsPlace || other.State == MachineRunState.RestartPending)))
            return new MachineRunBudgetDecision.Refuse(MachineRunRefusal.Skipped, RestartSuperseded);
        var standAside = others.Where(other => other.State == MachineRunState.RestartPending).Select(other => other.ExecutionId).ToList();
        var holders = others.Where(other => other.HoldsPlace).Select(other => other.ExecutionId).ToList();
        return holders.Count == 0
            ? new MachineRunBudgetDecision.Grant(standAside)
            : new MachineRunBudgetDecision.PendRestart(holders, standAside);
    }

    private static MachineRunBudgetDecision DecideQueued(MachineRunBudgetSettings settings, IReadOnlyCollection<MachineRunBudgetRow> others)
    {
        var queued = others.Count(other => other.State == MachineRunState.Queued);
        if (others.Count(other => other.HoldsPlace) < settings.MaxConcurrentRuns && queued == 0)
            return new MachineRunBudgetDecision.Grant([]);
        if (queued < settings.MaxQueuedRuns)
            return new MachineRunBudgetDecision.Queue();
        return Overflow(settings, settings.MaxQueuedRuns == 0 ? QueueDisabled : QueueFull);
    }

    private static MachineRunBudgetDecision Overflow(MachineRunBudgetSettings settings, string reason) =>
        new MachineRunBudgetDecision.Refuse(
            settings.OverflowBehavior == WorkflowOverflowBehavior.Error ? MachineRunRefusal.Errored : MachineRunRefusal.Dropped, reason);
}
