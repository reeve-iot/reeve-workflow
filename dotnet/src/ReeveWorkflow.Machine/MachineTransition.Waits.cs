using System.Text.Json;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine;

internal sealed partial class MachineTransition
{
    private void EnterWait(MachineLeaf leaf, LeafWaits waits)
    {
        if (DeadlineReached)
        {
            TimedOut();
            return;
        }

        if (OutermostDueRegion() is { } due)
        {
            FailRegion(due, null);
            return;
        }

        var facts = policy.Blocks.GetValueOrDefault(leaf.BlockTypeId);
        var canWait = waits.Spec is RunImageWaitSleep ? facts is { IsDurableSleep: true } : facts is { WaitsByContract: true };
        if (!canWait)
            throw new MachineStepException(MachineRules.BlockCannotWait,
                $"The leaf '{leaf.Node}' asked to wait, and block '{leaf.BlockTypeId}' is neither a durable sleep of the host nor a block that implements IWorkflowLeafWaits.");
        if (RunImageWaitRules.Check(waits.Spec) is { } problem)
            throw new MachineStepException(MachineRules.WaitSpecInvalid, $"The wait the leaf '{leaf.Node}' asked for is not canonical: {problem}.");

        var path = RunImageNodePath.Of(leaf.Node);
        if (StateOf(leaf.Node) is { } state)
            SetState(state with { Deadline = null });
        var nextCheck = waits.Spec is RunImageWaitRecheck ? now : (DateTimeOffset?)null;
        Image = Image with { Pending = new RunImageWaiting(path, waits.Spec, now, nextCheck, ObservedJsonOf(waits.ObservedInputs)) };
        if (waits.Spec is not RunImageWaitSleep)
            Log(leaf, LogEntryLevel.Info, $"Block '{DisplayName(leaf)}' requested suspension.");
        events.Add(new NodeWaiting(now, Attempt, Dyn(leaf.Node), waits.Spec));
    }

    private void Wake(MachineLeaf leaf, Woken woken)
    {
        if (Image.Pending is not RunImageWaiting waiting)
            throw NotExpected(woken);
        if (waiting.Spec is RunImageWaitSleep && woken.AskedAt > now)
            throw new MachineStepException(MachineRules.WakeAskedOutsideTheWait,
                $"Decide found the durable sleep at '{leaf.Node}' over at {woken.AskedAt:O}, and the core applies its wake at {now:O}, which is earlier: the clock went back. Apply what Decide answers at the instant Decide was asked or later.");
        RefuseLate(leaf, waiting, woken.AskedAt);
        switch (woken.Cause, waiting.Spec)
        {
            case (MachineWakeCause.Trigger, RunImageWaitTrigger { Check: null }):
            case (MachineWakeCause.Poll, RunImageWaitTrigger { Check: not null }):
            case (MachineWakeCause.HelperChange, RunImageWaitRecheck):
                break;
            case (MachineWakeCause.Poll, RunImageWaitRecheck):
                if (waiting.NextCheck is not { } check || woken.AskedAt < check)
                    throw NotDue(waiting);
                break;
            case (MachineWakeCause.Until, RunImageWaitUntil until):
                if (woken.AskedAt < until.Time)
                    throw NotDue(waiting);
                break;
            case (MachineWakeCause.Until, RunImageWaitSleep sleep):
                if (policy.Blocks.GetValueOrDefault(leaf.BlockTypeId) is not { IsDurableSleep: true })
                    throw new MachineStepException(MachineRules.WaitBlockChanged,
                        $"The run waits at '{leaf.Node}' on a durable sleep, and block '{leaf.BlockTypeId}' is no longer one of the host's durable sleeps.");
                if (woken.AskedAt < sleep.Time)
                    throw NotDue(waiting);
                break;
            default:
                throw NotExpected(woken);
        }

        Woke(leaf, waiting, woken.Outputs, woken.Cause);
    }

    private void RefuseLate(MachineLeaf leaf, RunImageWaiting waiting, DateTimeOffset? askedAt)
    {
        var asked = AskedWithin(waiting, askedAt);
        if (TimeoutDue(waiting, asked))
            throw new MachineStepException(MachineRules.WaitAlreadyTimedOut,
                $"The wait at '{leaf.Node}' ran out at {waiting.Since + RunImageWaitRules.TimeoutOf(waiting.Spec)!.Value:O}, so an answer asked at {asked:O} is too late. Apply its timeout.");
    }

    private DateTimeOffset AskedWithin(RunImageWaiting waiting, DateTimeOffset? askedAt)
    {
        if (askedAt is not { } asked)
            throw new MachineStepException(MachineRules.WakeAskedOutsideTheWait,
                $"The failure that answers the wait that began at {waiting.Since:O} does not say when the call that built it began. Pass the instant the call began.");
        if (asked < waiting.Since || asked > now)
            throw new MachineStepException(MachineRules.WakeAskedOutsideTheWait,
                $"The answer to the wait that began at {waiting.Since:O} says it was asked at {asked:O}, and the core applies it at {now:O}. Pass the instant the call that built it began.");
        return asked;
    }

    private void WaitTimeOut(MachineLeaf leaf, WaitTimedOut timedOut)
    {
        if (Image.Pending is not RunImageWaiting waiting)
            throw NotExpected(timedOut);
        RequireTimeoutDue(waiting, timedOut);
        Woke(leaf, waiting, timedOut.Outputs, MachineWakeCause.Timeout);
    }

    private void RequireDue(RunImageWaiting waiting, MachineDue answers, DateTimeOffset asked, MachineInput input)
    {
        if (RunImageWaitRules.DueAt(waiting, answers) is not { } dueAt)
            throw NotExpected(input);
        if (asked < dueAt)
            throw NotDue(waiting);
    }

    private void RequireTimeoutDue(RunImageWaiting waiting, MachineInput input)
    {
        if (RunImageWaitRules.TimeoutOf(waiting.Spec) is not { } timeout)
            throw NotExpected(input);
        if (now < waiting.Since + timeout)
            throw new MachineStepException(MachineRules.WaitNotDue, $"The wait has until {waiting.Since + timeout:O}. Apply its timeout then.");
    }

    private void FaultWake(MachineLeaf leaf, RunImageWaiting waiting, LeafFailed failed)
    {
        if (waiting.Spec is RunImageWaitSleep)
            throw NotExpected(failed);
        if (!RunImageWaitRules.IsWakeFault(failed.Error))
            throw new MachineStepException(MachineRules.InputNotExpected,
                $"The wake of '{leaf.Node}' failed with an error the node would retry or that escapes its policy while the run may retry, which a wake's fault never is. Apply what the leaf runner answers.");
        var asked = AskedWithin(waiting, failed.AskedAt);
        if (failed.Answers is { } answers)
            RequireDue(waiting, answers, asked, failed);
        if (failed.Answers != MachineDue.TimedOut)
            RefuseLate(leaf, waiting, asked);
        EndWait(waiting);
        var observed = failed.ObservedInputs ?? ObservedOf(waiting.ObservedJson);
        if (RestartsAtWake(waiting) && RunImageWaitRules.IsReplayedFault(failed.Error))
            TakeRestartPoint(new RunImageRestartFault(failed.Error, ObservedJsonOf(observed)));
        NoteRetryCountIgnored(leaf);
        Fail(leaf, failed.Error, observed);
    }

    private void WaitRecheck(WaitRechecked rechecked)
    {
        if (Image.Pending is not RunImageWaiting { Spec: RunImageWaitRecheck recheck } waiting)
            throw NotExpected(rechecked);
        var asked = AskedWithin(waiting, rechecked.AskedAt);
        if (TimeoutDue(waiting, asked))
            throw new MachineStepException(MachineRules.WaitAlreadyTimedOut, $"The wait ran out, so a check asked at {asked:O} is too late. Apply its timeout.");
        if (waiting.NextCheck is not { } next || asked < next)
            throw NotDue(waiting);
        Image = Image with { Pending = waiting with { NextCheck = asked + recheck.Interval } };
    }

    private void Woke(MachineLeaf leaf, RunImageWaiting waiting, RunImageCanonicalValues outputs, MachineWakeCause cause)
    {
        var restartHere = RestartsAtWake(waiting);
        EndWait(waiting);
        events.Add(new NodeWoke(now, Attempt, Dyn(leaf.Node), cause));
        Complete(leaf, outputs, ObservedOf(waiting.ObservedJson), restartHere);
    }

    private void EndWait(RunImageWaiting waiting)
    {
        if (RunImageWaitRules.IsParked(waiting))
            Image = MachineWaitDeadlines.Rebase(program, policy, Image, now) with { Noted = [] };
    }

    private static bool TimeoutDue(RunImageWaiting waiting, DateTimeOffset at) =>
        RunImageWaitRules.TimeoutOf(waiting.Spec) is { } timeout && at >= waiting.Since + timeout;

    private static MachineStepException NotDue(RunImageWaiting waiting) => new(MachineRules.WaitNotDue,
        $"The wait that began at {waiting.Since:O} is not due yet.");

    private string ObservedJsonOf(IReadOnlyDictionary<string, object?>? observed) =>
        observed is { Count: > 0 } && PayloadSanitizer.SerializeAndSanitize(observed, (int)Math.Min(policy.MaxNodeOutputBytes, int.MaxValue)) is { } json
            ? RunImageWaitRules.Canonical(json)
            : "{}";

    private static IReadOnlyDictionary<string, object?>? ObservedOf(string observedJson) =>
        observedJson == "{}"
            ? null
            : RunImageWaitRules.ObjectOf(observedJson).ToDictionary(entry => entry.Key, entry => (object?)entry.Value);
}
