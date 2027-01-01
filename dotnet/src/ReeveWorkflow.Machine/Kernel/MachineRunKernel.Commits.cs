using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine.Kernel;

public sealed partial class MachineRunKernel
{
    private enum CommitKind
    {
        Committed,
        PlaceTaken,
        Lost,
    }

    private readonly record struct CommitResult(CommitKind Kind, MachineRunRow? Row);

    private async Task<CommitResult> CommitInputAsync(MachineInput input, CancellationToken stop)
    {
        var now = Now();
        var step = MachineCore.Apply(program, policy, image!, input, now);
        return await CommitStepAsync(step, now, stop).ConfigureAwait(false);
    }

    private async Task<CommitResult> CommitStepAsync(MachineStep step, DateTimeOffset now, CancellationToken stop)
    {
        MachineRunHistory history;
        MachineHistoryCursor next;
        try
        {
            (history, next) = HistoryOf(step);
        }
        catch (MachineHistoryException ex)
        {
            return await EndByNameAsync(MachineRunEndings.Named(ex.Code, ex.Message), stop).ConfigureAwait(false);
        }

        var bytes = RunImageSerializer.Serialize(step.Image).Utf8Json;
        return await CommitCoreAsync(step.Image, bytes, MachineRunTargets.Of(step.Image), history, next, step.Events, now, stop).ConfigureAwait(false);
    }

    private (MachineRunHistory History, MachineHistoryCursor Cursor) HistoryOf(MachineStep step)
    {
        var projected = MachineHistoryProjection.Project(step.Events, cursor!, historyOptions!);
        if (step.Image.Ending is null || projected.Cursor.Ended)
            return (new MachineRunHistory(projected.Batch, projected.Cursor.ToJson()), projected.Cursor);
        var closed = MachineHistoryProjection.CloseAfterCancel(projected.Cursor, historyOptions!);
        return (new MachineRunHistory(projected.Batch with { Ending = closed.Batch.Ending }, closed.Cursor.ToJson()), closed.Cursor);
    }

    private async Task<CommitResult> EndByNameAsync(MachineFailure failure, CancellationToken stop)
    {
        var now = Now();
        var ended = image is null ? null : MachineRunEndings.FailedBy(image, failure);
        var bytes = ended is null ? imageBytes : RunImageSerializer.Serialize(ended).Utf8Json;
        MachineRunHistory? history = null;
        var next = cursor;
        if (cursor is { Ended: false } current)
        {
            var closed = MachineHistoryProjection.CloseWithFailure(current, historyOptions!, failure, now);
            history = new MachineRunHistory(closed.Batch, closed.Cursor.ToJson());
            next = closed.Cursor;
        }
        else if (cursor is null)
        {
            var ending = new WorkflowHistoryEnding(WorkflowExecutionStatus.Failed, now, WorkflowNodeFailureRules.CutMessage(failure.Message), null);
            next = MachineHistoryCursor.Initial with { ExecutionId = executionId, Attempt = 1, Ended = true };
            history = new MachineRunHistory(new WorkflowHistoryBatch(executionId, null, null, ending, [], []), next.ToJson());
        }

        return await CommitCoreAsync(ended, bytes, new MachineRunTarget.Finished(MachineRunOutcome.Failed), history, next, [], now, stop).ConfigureAwait(false);
    }

    private async Task<CommitResult> CommitCoreAsync(
        RunImage? next, byte[] bytes, MachineRunTarget target, MachineRunHistory? history, MachineHistoryCursor? nextCursor, IReadOnlyList<MachineEvent> events,
        DateTimeOffset now, CancellationToken stop)
    {
        var wake = WakeFor(target, next, now);
        await schedule.ArmAsync(NeedsBackstop(target), wake, stop).ConfigureAwait(false);
        var commit = new MachineRunCommit(row!, bytes, target, history, now);
        MachineRunCommitResult result;
        try
        {
            result = await services.Store.CommitAsync(commit, stop).ConfigureAwait(false);
        }
        catch
        {
            commitUnanswered = true;
            throw;
        }

        switch (result)
        {
            case MachineRunCommitResult.Committed committed:
                Remember(committed, next, bytes, nextCursor, events, target);
                await HoldAsync(async () => await services.Observer.CommittedAsync(
                    new MachineRunCommitted(committed.Row, events, bytes.Length, committed.PlaceReleased), stop).ConfigureAwait(false), stop).ConfigureAwait(false);
                if (target is not MachineRunTarget.Running)
                    await HoldAsync(async () => await services.Leaves.ReleaseAsync(stop).ConfigureAwait(false), stop).ConfigureAwait(false);
                await HoldAsync(async () => await schedule.DisarmAsync(NeedsBackstop(target), wake, stop).ConfigureAwait(false), stop).ConfigureAwait(false);
                return new CommitResult(CommitKind.Committed, committed.Row);
            case MachineRunCommitResult.PlaceTaken taken:
                lock (gate)
                    row = taken.Current;
                retryNotBefore = now + options.RetryInterval;
                return new CommitResult(CommitKind.PlaceTaken, taken.Current);
            case MachineRunCommitResult.Conflict conflict:
                Close();
                return new CommitResult(CommitKind.Lost, conflict.Current);
            default:
                Close();
                return new CommitResult(CommitKind.Lost, null);
        }
    }

    private void Remember(
        MachineRunCommitResult.Committed committed, RunImage? next, byte[] bytes, MachineHistoryCursor? nextCursor, IReadOnlyList<MachineEvent> events, MachineRunTarget target)
    {
        lock (gate)
        {
            row = committed.Row;
            image = next ?? image;
            imageBytes = bytes;
            cursor = nextCursor;
            retryNotBefore = null;
            checkedAt = null;
            firstLeafIsStored = false;
            if (committed.PlaceReleased)
                releasedRevision = committed.Row.Revision;
            Observe(events);
            if (target is MachineRunTarget.Finished)
            {
                MoveTo(Phase.Closed);
                chainActive = false;
            }
        }
    }

    private void Observe(IReadOnlyList<MachineEvent> events)
    {
        if (debug is { } state && events.Count > 0)
            debug = MachineDebugger.Observe(state, program, events);
    }

    private MachineWake? WakeFor(MachineRunTarget target, RunImage? next, DateTimeOffset now) =>
        target is not MachineRunTarget.Finished && next is not null && DecidedWake(next, target, now, true, null) is { } at ? new MachineWake(at, MachineRunTargets.IsDurable(target)) : null;

    private DateTimeOffset? DecidedWake(RunImage settled, MachineRunTarget target, DateTimeOffset now, bool dueNow, DateTimeOffset? asked)
    {
        try
        {
            return WakeOf(MachineCore.Decide(program, policy, settled, now, asked), target, now, dueNow);
        }
        catch (MachineStepException ex) when (ex.Code == MachineRules.BlockNotRegistered)
        {
            return null;
        }
    }

    private static DateTimeOffset? WakeOf(MachineAction action, MachineRunTarget target, DateTimeOffset now, bool dueNow) => action switch
    {
        Wait { WakeAt: { } at } => at,
        ResumeLeaf when dueNow && target is MachineRunTarget.Parked => now,
        _ => null,
    };

    private async ValueTask ArmCurrentAsync(MachineRunTarget target, DateTimeOffset? decided, DateTimeOffset? pauseWake, DateTimeOffset now, CancellationToken stop)
    {
        var at = Earliest(Earliest(decided, retryNotBefore), pauseWake);
        var wake = at is { } when && target is not MachineRunTarget.Finished ? new MachineWake(when, MachineRunTargets.IsDurable(target)) : null;
        var backstop = NeedsBackstop(target);
        var early = TakeWakeFired() && wake is { } armed && armed.At > now;
        await schedule.ArmAsync(backstop, wake, stop, early).ConfigureAwait(false);
        await schedule.DisarmAsync(backstop || retryNotBefore is not null, wake, stop).ConfigureAwait(false);
    }

    private static DateTimeOffset? Earliest(DateTimeOffset? first, DateTimeOffset? second) =>
        first is null ? second : second is null ? first : first < second ? first : second;
}
