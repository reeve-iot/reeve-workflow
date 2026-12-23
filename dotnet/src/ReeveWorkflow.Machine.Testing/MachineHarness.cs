using System.Diagnostics.CodeAnalysis;
using System.Text;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using static ReeveWorkflow.Machine.Testing.MachineReferenceDriver;

namespace ReeveWorkflow.Machine.Testing;

/// <summary>The checks every program shape of the machine core has to pass. They take no test framework: a check returns a report or throws <see cref="MachineHarnessException"/>
/// whose message names the scenario, the cut and the step and shows the first difference.
/// <para>Contract for the blocks a scenario runs, on the machine and on 1.x alike: everything runs on the calling thread, and the world's fake clock moves to the next due timer whenever the run waits (see <see cref="MachineReferenceDriver"/>).
/// A block must complete synchronously, wait on the world's <see cref="MachineWorld.Time"/>, or wait on its own token through a registration on it. The harness detects, before it moves the clock, a callback posted or sent from another
/// thread, a world timer created, changed or disposed from another thread, the world's clock read from another thread, and a run that completes on another thread after it started; it refuses these with <see cref="MachineDriverRules.LeftThePump"/>.
/// A run that waits with no timer due is refused with <see cref="MachineDriverRules.LeafStuck"/> or <see cref="MachineDriverRules.OneXStuck"/>. Any other hop to the thread pool gives an undefined result, possibly a spurious timeout:
/// after a block's first await there is no context, so a plain await of anything that is not a world timer or a token registration runs on the pool, and a <c>Task.Delay</c> with a token completes on the pool when the token is cancelled.
/// Real pooled plugin blocks and I/O-backed services cannot run under the harness in this mode; use fakes, or put the world in <see cref="MachineLeafMode.Awaited"/> mode, where leaves and the 1.x walk are awaited on the thread pool, the clock does not move while a leaf runs,
/// a leaf that creates a timer of the world's clock with a due time is refused with <see cref="MachineDriverRules.AwaitedLeafWaitsOnTheClock"/>, no node or run timeout is fired, and the clock never moves past a live timer that neither the runner nor the executor created (<see cref="MachineDriverRules.AwaitedAdvanceFiresATimer"/>), including when the harness resumes a run later than its cut and when the 1.x walk waits out a run-attempt backoff; a 1.x delay that another thread cancels before the clock reaches it is refused with <see cref="MachineDriverRules.AwaitedWaitCancelled"/>.</para></summary>
[Experimental("RWMACHINE001")]
public static class MachineHarness
{
    private const string NoMessage = "<none>";

    private enum ResumeAt
    {
        Cut,
        InsideWait,
        Later,
    }

    private sealed record Baseline(
        MachineDriveResult Drive, IReadOnlyList<string> Events, string Outcome, string FinalImage, string EffectsAtEnd);

    /// <summary>Runs the scenario once without a break, and then again for every persist point of that run: after every applied input, which includes the point after a leaf is
    /// started and before its block runs, where a process can crash in the middle of a leaf. Each time the run is driven to the cut, its image written to JSON, everything else
    /// dropped, a fresh process booted (the program lowered again, a new block registry, helper resolver, runner, policy, service provider and core) and the run driven to its end from the image alone.
    /// <para>Every cut is resumed at the instant it was cut. A cut that the continuous run follows with a wait is also resumed at an instant strictly inside that wait, and a crash in the middle
    /// of a leaf, when the rest of the run moves the clock no further, is also resumed one second later (or half the time left to the run's deadline when that is less), so state that depends on
    /// the time of the cut and lives outside the image is found.</para>
    /// <para>A resumed run must end as the continuous run did: the same outcome, the same events as canonical JSON, the same final image, and every block's effects counted as often.
    /// At a crash in the middle of an idempotent leaf the events differ in exactly two ways: one NodeStarted with Recovered set follows the one the crashed process emitted, and the
    /// NodeFinished of that visit starts at the resume instant, with its duration taken from it, because recovery restarts the leaf's step clock; when the resume is later, every later
    /// event moves by the same time. A leaf that is not idempotent must not run again: the resumed events must be exactly what the reference core emits for that image, the run must end
    /// Failed with block_not_idempotent_during_recovery, the final image must equal the reference core's, and the effects must stay what they were at the cut.</para></summary>
    /// <exception cref="MachineHarnessException">A resumed run differs from the continuous one.</exception>
    /// <exception cref="MachineDriverException">The run does not end within <see cref="MachineDriverOptions.MaxSteps"/> decisions.</exception>
    public static Task<MachineCutReport> CutAnywhereAsync(MachineScenario scenario, MachineDriverOptions? options = null) =>
        CutAnywhereAsync(scenario, MachineCoreAdapter.Factory, options);

    /// <summary>Runs the scenario on the machine once, without a break, and answers what it showed, so a test can compare it with a record it keeps.
    /// The record holds how the run ended, one run-ending message per attempt, and the steps and log entries of every attempt in the order of <see cref="MachineRunRecord"/>.
    /// It depends only on the world the scenario builds: time stamps inside an <c>_error</c> value are left out, and every other instant comes from the world's clock.</summary>
    /// <exception cref="MachineDriverException">The reference driver refuses the run, see <see cref="MachineDriverRules"/>.</exception>
    public static async Task<MachineRunRecord> RecordAsync(MachineScenario scenario)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        var world = scenario.Create();
        var run = Begin(world, new MachineDriverOptions(), MachineCoreAdapter.Factory, null, 0);
        run.Start(world.Start);
        var machine = await run.ContinueAsync(null, CancellationToken.None).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The machine run was not asked to stop.");
        return Record(scenario.Name, machine, world.Options.MaxPayloadValueBytes);
    }

    private static MachineRunRecord Record(string scenario, MachineDriveResult machine, int maxPayloadValueBytes)
    {
        var attempts = machine.Events.Select(machineEvent => machineEvent.Attempt).Distinct().Order().ToList();
        var messages = new List<string>();
        var steps = new List<string>();
        var log = new List<string>();
        var callSteps = new List<string>();
        var callLog = new List<string>();
        var calls = 0;
        foreach (var number in attempts)
        {
            var finished = machine.Events.OfType<RunFinished>().FirstOrDefault(ending => ending.Attempt == number);
            messages.Add($"attempt {number}: {finished?.Message ?? NoMessage}");
            var (root, entered) = MachineCallHistory.Project(machine.Events, number);
            var label = $"attempt {number}: ";
            steps.AddRange(MachineHistory.StepLines(root, number, maxPayloadValueBytes).Select(line => label + line.Text));
            log.AddRange(MachineHistory.LogLines(root, number).Select(line => label + line.Text));
            foreach (var call in entered)
            {
                var callee = $"attempt {number}, call {calls++}: ";
                callSteps.AddRange(MachineHistory.StepLines(call.Events, number, maxPayloadValueBytes).Select(line => callee + line.Text));
                callLog.AddRange(MachineHistory.LogLines(call.Events, number).Select(line => callee + line.Text));
            }
        }

        return new MachineRunRecord(scenario, attempts.Count, MachineCanonical.Outcome(machine.Outcome), messages, [.. steps, .. callSteps], [.. log, .. callLog]);
    }

    /// <summary>Runs the scenario on the machine and on 1.x and compares how the run ended, its result outputs, and its node-level history: the steps
    /// (node, block type, status, inputs, outputs, error message, error JSON) and the log entries, in order. A difference the caller knows to be intended is named in
    /// <paramref name="intended"/> with what each side must show; one the machine does not show, one 1.x does not show, and one that shows no difference are all refused.
    /// <para>Which 1.x side runs. The engine path runs when the world has deliveries, the program has a call, or a leaf's block can park (the block's plugin implements <see cref="Abstractions.IWorkflowLeafWaits"/>, or the block can suspend):
    /// the whole 1.x engine, with its run scope, stores, waker and resumer, on the world's clock, so a wait is parked and woken the way a host does it, and a call starts a child run. Every other scenario runs on the 1.x walk, which compares each
    /// attempt, labelled <c>attempt N:</c>, and ends a parked run with an exception. <see cref="MachineDifferentialReport.OneXCalls"/> and <see cref="MachineDifferentialReport.OneXParks"/> show that the engine ran, a child run opened and a row resolved; both are 0 on the walk.</para>
    /// <para>1.x runs with Polly's retry randomizer fixed at 0.5, so its jittered retry delays are repeatable; the machine applies the un-jittered delay. A program whose run deadline falls between the
    /// jittered and the un-jittered schedule therefore differs from 1.x and must name that difference. A program in which the run's deadline cancels a 1.x retry delay, or a 1.x durable sleep
    /// (<c>WorkflowSleepRunner</c> waits with <c>Task.Delay</c> and a token), has an undefined 1.x result under the harness, because that cancellation completes on the thread pool; such a program is left out of the differential.</para>
    /// <para>The engine path refuses with an <see cref="ArgumentException"/>, before either side runs: a world whose cancellation token can be cancelled; a start as a user other than the compiled workflow's owner (1.x runs as the owner, so a scenario starts as
    /// <see cref="MachineCompiledWorkflow.OwnerId"/>); an envelope with an empty payload and no trigger id; a trigger id with no envelope; executor options with <c>ParkSleepWhenAtLeast</c> set, because a parked 1.x sleep reads the wall clock; a run timeout or retry policy the stored
    /// workflow would refuse; and a run retry that waits between attempts, because the 1.x backoff is a real delay during which the world clock stands still. A delivery is refused, when it is due, if more than one non-sub-workflow wait is parked,
    /// if its key is not a key of the parked wait, if it carries variables to a wait that is not a predicate wait or none to one that is, or if the run is asleep. A start chain is refused on both paths.</para>
    /// <para>Instants, deliveries and passes come from the rows 1.x itself parked. The harness starts where the first segment left the clock and handles each instant in turn: it delivers what is due, then runs waker passes until a pass moves nothing. A delivery reaches 1.x only when the parked
    /// row was written before it and it is not later than now; any other delivery is dropped, as the reference driver drops one outside the wait. It goes to the one parked wait that is not a sub-workflow wait, with the reason of the wait's kind: a trigger for a trigger wait, a poll with the variables for a predicate wait, a helper change for a template wait.
    /// The next instant is the earliest of the next delivery, a parked wait's timeout, and, for a template wait, the next multiple of the world's <see cref="MachineWorld.RecheckInterval"/> after it parked: 1.x reads no interval of the block's own, so a recheck wait whose interval differs from the world's shows a difference. A row due at the instant and still parked after the passes,
    /// or a parked run with no next instant, is refused with <see cref="MachineDriverRules.OneXStuck"/>.</para>
    /// <para>The engine path compares what 1.x records, and the same projection of the machine's events. It cannot compare the attempt in which a line was written or the number of attempts, the message of any attempt but the last, the failure code and node of a run that ended in a resumed segment, an output whose types differ but whose sanitized JSON is the same, and, for a run that ended in a resumed
    /// segment, an output over the payload cap or under a sensitive name. Lines run over the root workflow's logs in the order they were opened, and over each call's log, which an intended difference names by <see cref="MachineIntendedDifference.Call"/>. A park step stands for the step written at its wake and is masked; the park step of a wait whose wake faulted is dropped; the first record
    /// of a parked call and its <c>requested suspension</c> line are dropped; and the two debug lines a child run forces are dropped. A run ended in a resumed segment exactly when its last root log has a suspension row; it is compared by the status and the sanitized outputs of that log, a run ended in the first segment by what 1.x returned or threw.</para>
    /// <para>Contract for the blocks of the 1.x engine path. The engine runs on the thread pool, so the thread contract of <see cref="MachineHarness"/> binds the machine side only. The harness moves the clock to the earliest timer of the world's clock when an engine wait, a block's wait on <see cref="MachineWorld.Time"/> or a hanging block is pending, and the engine's periodic timers never count.
    /// A timer created on the world's clock wakes the harness at once, so a block creates one timer per await, awaits it at once and reads no clock in between; a second live timer created by a block ends the run with <see cref="MachineDriverRules.OneXSecondWorldTimer"/>, which also refuses two parallel waits on world time. A block that waits on its own cancellation token needs the world's <see cref="MachineWorld.Ledger"/>, or the run ends in <see cref="MachineDriverRules.OneXStuck"/>, and at most one may hang at once
    /// (<see cref="MachineDriverRules.OneXMoreThanOneHang"/>). The one wall-clock bound of the harness is a watchdog of 30 s: the run ends in <see cref="MachineDriverRules.OneXStuck"/> when the 1.x engine has neither finished nor changed a timer for that long. In <see cref="MachineLeafMode.Awaited"/> mode the clock moves only between instants and never past a live timer of a block
    /// (<see cref="MachineDriverRules.AwaitedAdvanceFiresATimer"/>), a move that would fire a timeout is refused (<see cref="MachineDriverRules.AwaitedTimeoutNeeded"/>), and the guards of the leaf windows apply to the machine side only.</para></summary>
    /// <exception cref="MachineHarnessException">The machine differs from 1.x in a way no intended difference states exactly.</exception>
    /// <exception cref="ArgumentException">The scenario starts its run with a start chain, which 1.x does not have, a scenario of the engine path is refused, or an intended difference of the outcome or the message names a call.</exception>
    public static Task<MachineDifferentialReport> DifferentialAsync(MachineScenario scenario, IReadOnlyList<MachineIntendedDifference>? intended = null) =>
        DifferentialAsync(scenario, MachineCoreAdapter.Factory, intended);

    internal static async Task<MachineCutReport> CutAnywhereAsync(MachineScenario scenario, Func<IMachineCore> core, MachineDriverOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        options ??= new MachineDriverOptions();
        var world = scenario.Create();
        var first = Begin(world, options, core, null, 0);
        first.Start(world.Start);
        var continuous = await first.ContinueAsync(null, CancellationToken.None).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The continuous run was not asked to stop.");
        var baseline = new Baseline(
            continuous, MachineCanonical.Events(continuous.Events), MachineCanonical.Outcome(continuous.Outcome), MachineCanonical.Image(continuous.Image), Effects(world));
        var crashCuts = 0;
        var resumes = 0;
        var skipped = 0;

        for (var cut = 0; cut < continuous.Steps.Count; cut++)
        {
            var step = continuous.Steps[cut];
            var crashed = step.Image.Pending is RunImageStarted;
            var variants = new List<(ResumeAt Kind, DateTimeOffset At)> { (ResumeAt.Cut, step.At) };
            if (!crashed && first.Waits.TryGetValue(cut, out var wait) && wait.Wake - wait.Now >= TimeSpan.FromTicks(2))
                variants.Add((ResumeAt.InsideWait, wait.Now + (wait.Wake - wait.Now) / 2));
            if (crashed)
            {
                crashCuts++;
                if (world.Deliveries.Count == 0 && LaterBy(step, continuous) is { } later)
                    variants.Add((ResumeAt.Later, step.At + later));
                else
                    skipped++;
            }

            foreach (var (kind, at) in variants)
            {
                await CheckAsync(scenario, options, core, baseline, cut, kind, at).ConfigureAwait(false);
                resumes++;
            }
        }

        return new MachineCutReport(scenario.Name, continuous.Steps.Count, crashCuts, continuous.Events.Count, resumes, skipped);
    }

    private static TimeSpan? LaterBy(MachineDriveStep step, MachineDriveResult continuous)
    {
        if (continuous.Outcome is MachineOutcome.TimedOut)
            return null;
        var later = TimeSpan.FromSeconds(1);
        foreach (var frame in step.Image.Frames.OfType<RunImageRegionFrame>())
        {
            if (frame.Deadline is not { } due)
                continue;
            var left = continuous.Events.OfType<NodeFinished>().FirstOrDefault(finished => finished.Node == MachineInstancePaths.Of(step.Image.Frames, frame.Node.ToMachine()) && finished.At >= step.At);
            if (left is null || left.At >= due)
                return null;
            later = TimeSpan.FromTicks(Math.Min(later.Ticks, (due - left.At).Ticks / 2));
        }

        if (step.Image.Clock.Deadline is { } deadline)
            later = TimeSpan.FromTicks(Math.Min(later.Ticks, (deadline - continuous.Steps[^1].At).Ticks / 2));
        return later > TimeSpan.Zero ? later : null;
    }

    private static async Task CheckAsync(
        MachineScenario scenario, MachineDriverOptions options, Func<IMachineCore> core, Baseline baseline, int cut, ResumeAt kind, DateTimeOffset resumeAt)
    {
        var continuous = baseline.Drive;
        var step = continuous.Steps[cut];
        var how = kind switch
        {
            ResumeAt.Cut => "at the cut instant",
            ResumeAt.InsideWait => $"at {resumeAt:O}, inside the wait that follows the cut",
            _ => $"at {resumeAt:O}, after the cut",
        };
        var where = $"scenario '{scenario.Name}', cut {cut} of {continuous.Steps.Count - 1}, after {Describe(step)}, resumed {how}";
        var cutWorld = scenario.Create();
        var prefix = Begin(cutWorld, options, core, null, 0);
        prefix.Start(cutWorld.Start);
        MachineDriveResult? early;
        try
        {
            early = await prefix.ContinueAsync(cut, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not MachineHarnessException)
        {
            throw Fail(scenario, cut, $"{where}: running to the cut threw {ex.GetType().Name}: {ex.Message}", ex);
        }

        if (early is not null)
            throw Fail(scenario, cut, $"{where}: the run ended before this cut, which the continuous run reached.", null);
        var cumulative = continuous.Steps.Take(cut + 1).Sum(applied => applied.Events.Count);
        var prefixEvents = MachineCanonical.Events(prefix.Events);
        if (!prefixEvents.SequenceEqual(baseline.Events.Take(cumulative)))
            throw Fail(scenario, cut, $"{where}: the events up to the cut differ from the continuous run's.\n{Diff(baseline.Events.Take(cumulative).ToList(), prefixEvents)}", null);

        var json = RunImageSerializer.Serialize(prefix.Image).Utf8Json;
        var image = RunImageSerializer.Deserialize(json);
        if (!RunImageSerializer.Serialize(image).Utf8Json.AsSpan().SequenceEqual(json))
            throw Fail(scenario, cut, $"{where}: the image does not write the same JSON after it is read back.", null);

        var effectsAtCut = Effects(cutWorld);
        var cutAt = cutWorld.Clock.GetUtcNow();
        using (var gap = cutWorld.LeafMode == MachineLeafMode.Awaited ? cutWorld.Tracking.OpenRun() : null)
        {
            if (resumeAt > cutAt)
            {
                if (gap is not null)
                    await MachineAwaited.BeforeMovingTheClockAsync(cutWorld, gap, "The resumed run", resumeAt).ConfigureAwait(false);
                cutWorld.Clock.SetUtcNow(resumeAt);
            }
        }

        var resumed = Begin(cutWorld, options, core, image, cut + 1);
        MachineDriveResult? result;
        try
        {
            result = await resumed.ContinueAsync(null, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not MachineHarnessException and not MachineDriverException)
        {
            throw Fail(scenario, cut, $"{where}: resuming threw {ex.GetType().Name}: {ex.Message}", ex);
        }

        IReadOnlyList<string> actualEvents = MachineCanonical.Events(prefix.Events.Concat(resumed.Events));
        var actualEffects = Effects(cutWorld);
        var actualOutcome = MachineCanonical.Outcome(result!.Outcome);
        var actualImage = MachineCanonical.Image(result.Image);
        if (image.Pending is not RunImageStarted pendingStart)
        {
            Same(scenario, cut, where, "outcome", [baseline.Outcome], [actualOutcome]);
            Same(scenario, cut, where, "events", baseline.Events, actualEvents);
            Same(scenario, cut, where, "final image", [baseline.FinalImage], [actualImage]);
            Same(scenario, cut, where, "effects", [baseline.EffectsAtEnd], [actualEffects]);
            return;
        }

        var pending = pendingStart.Node.ToMachine();
        var leaf = resumed.Process.Program.LeafOf(pending)
            ?? throw Fail(scenario, cut, $"{where}: the image says '{pending}' is running, and the program has no such leaf.", null);
        var idempotent = resumed.Process.Policy.IsIdempotent(leaf);
        var delta = resumeAt - cutAt;
        if (idempotent)
        {
            var crash = where + $" (crash in the middle of idempotent leaf '{pending}')";
            var started = step.Events.OfType<NodeStarted>().Last();
            var pendingEvent = MachineInstancePaths.Of(step.Image.Frames, pending);
            var firstVisit = continuous.Events.Skip(cumulative).FirstOrDefault(
                later => later is NodeStarted { RetryAttempt: 0, Recovered: false } startedAgain && startedAgain.Node == pendingEvent || later is NodeFinished finishedAgain && finishedAgain.Node == pendingEvent);
            var adjusted = firstVisit is not NodeFinished;
            var reopened = new HashSet<MachineNodePath>();
            var tail = continuous.Events.Skip(cumulative).Select(later =>
            {
                var moved = Shift(later, delta);
                if (moved is NodeFinished opened && later is NodeFinished raw && opened.Node != pendingEvent
                    && continuous.Steps[cut].Image.Frames.OfType<RunImageRegionFrame>().FirstOrDefault(frame => MachineInstancePaths.Of(continuous.Steps[cut].Image.Frames, frame.Node.ToMachine()) == opened.Node && frame.StartedAt == raw.StartedAt) is { } open
                    && reopened.Add(opened.Node))
                    return opened with { StartedAt = open.StartedAt, DurationMs = (long)(opened.EndedAt - open.StartedAt).TotalMilliseconds };
                if (adjusted || moved is not NodeFinished finished || finished.Node != pendingEvent)
                    return moved;
                adjusted = true;
                return finished with { StartedAt = resumeAt, DurationMs = (long)(finished.EndedAt - resumeAt).TotalMilliseconds };
            });
            var expectedTyped = continuous.Events.Take(cumulative).Append(Shift(started, delta) with { Recovered = true }).Concat(tail).ToList();
            var expected = MachineCanonical.Events(expectedTyped);
            Same(scenario, cut, crash, "outcome", [baseline.Outcome], [actualOutcome]);
            Same(scenario, cut, crash, "events", expected, actualEvents);
            var failedAt = continuous.Events.Skip(cumulative).OfType<NodeFinished>().GroupBy(finished => finished.Node.NodeId).ToDictionary(group => group.Key, group => group.Last().At);
            Same(scenario, cut, crash, "final image", [MachineCanonical.Image(ShiftedImage(continuous.Image, image, delta, failedAt))], [actualImage]);
            Same(scenario, cut, crash, "effects", [baseline.EffectsAtEnd], [actualEffects]);
            return;
        }

        var refused = where + $" (crash in the middle of leaf '{pending}', which is not idempotent)";
        if (result.Outcome is not MachineOutcome.Failed { Failure: { } failure } || failure.Code != WorkflowRunRecoverySweep.NotIdempotentReason || failure.NodeId != pending.NodeId)
            throw Fail(scenario, cut, $"{refused}: the run must end Failed with {WorkflowRunRecoverySweep.NotIdempotentReason} at '{pending.NodeId}', and it ended {actualOutcome}.", null);
        if (resumed.Events.OfType<NodeStarted>().Any() || resumed.Events.OfType<NodeFinished>().Any())
            throw Fail(scenario, cut, $"{refused}: the resumed run started or finished a leaf, and a block that is not idempotent must not run again.", null);
        var message = $"{WorkflowRunRecoverySweep.NotIdempotentReason}: {pending.NodeId}";
        var expectedEnd = new RunFinished(
            resumeAt, image.Clock.Attempt, WorkflowExecutionStatus.Failed, message,
            new MachineFailure(WorkflowRunRecoverySweep.NotIdempotentReason, null, message, pending.NodeId, leaf.BlockTypeId, "NotIdempotentRecovery"), null, false, null);
        var expectedImage = image with
        {
            LiveValues = [],
            Skipped = [],
            LeafStates = [],
            Frames = [],
            Handlers = [],
            Noted = [],
            Pending = new RunImageNotPending(),
            Ending = new RunImageEnding(
                RunImageEndingKind.Failed,
                new RunImageFailure(WorkflowRunRecoverySweep.NotIdempotentReason, null, message, pending.NodeId, leaf.BlockTypeId, "NotIdempotentRecovery")),
        };
        Same(scenario, cut, refused, "events", baseline.Events.Take(cumulative).Append(MachineCanonical.Json(expectedEnd)).ToList(), actualEvents);
        Same(scenario, cut, refused, "final image", [MachineCanonical.Image(expectedImage)], [actualImage]);
        Same(scenario, cut, refused, "effects", [effectsAtCut], [actualEffects]);
    }

    private static RunImage ShiftedImage(RunImage final, RunImage atCut, TimeSpan by, IReadOnlyDictionary<string, DateTimeOffset> failedAt)
    {
        if (by == TimeSpan.Zero)
            return final;
        var clock = final.Clock.Attempt == atCut.Clock.Attempt
            ? final.Clock
            : final.Clock with { Deadline = final.Clock.Deadline + by };
        var values = final.LiveValues.Select(value => value.Output == "_error" && failedAt.TryGetValue(value.Node.ToMachine().NodeId, out var at)
            ? value with { Value = Element(MovedClock(value.Value.GetRawText(), at, by)) }
            : value).ToList();
        return final with { Clock = clock, LiveValues = values };
    }

    private static System.Text.Json.JsonElement Element(string json)
    {
        using var document = System.Text.Json.JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static string MovedClock(string text, DateTimeOffset at, TimeSpan by)
    {
        var before = System.Text.Json.JsonSerializer.Serialize(at).Trim('"');
        var after = System.Text.Json.JsonSerializer.Serialize(at + by).Trim('"');
        const string Escaped = "\\u002B";
        return text.Replace(before.Replace("+", Escaped, StringComparison.Ordinal), after.Replace("+", Escaped, StringComparison.Ordinal), StringComparison.Ordinal)
            .Replace(before, after, StringComparison.Ordinal);
    }

    private static T Shift<T>(T machineEvent, TimeSpan by) where T : MachineEvent => (T)MoveInTime(machineEvent, by);

    private static MachineEvent MoveInTime(MachineEvent machineEvent, TimeSpan by) => by == TimeSpan.Zero ? machineEvent : machineEvent switch
    {
        RunStarted started => started with { At = started.At + by, Deadline = started.Deadline + by, NotBefore = started.NotBefore + by },
        NodeStarted started => started with { At = started.At + by },
        NodeLogged logged => logged with { At = logged.At + by },
        CallEntered entered => entered with { At = entered.At + by },
        NodeWaiting waiting => waiting with
        {
            At = waiting.At + by,
            Spec = waiting.Spec switch
            {
                RunImageWaitSleep sleep => sleep with { Time = sleep.Time + by },
                RunImageWaitUntil until => until with { Time = until.Time + by },
                var other => other,
            },
        },
        NodeWoke woke => woke with { At = woke.At + by },
        NodeFinished finished => finished with
        {
            At = finished.At + by,
            StartedAt = finished.StartedAt + by,
            EndedAt = finished.EndedAt + by,
            Error = finished.Error is { } note ? note with { ErrorJson = MovedClock(note.ErrorJson, finished.At, by) } : null,
            Outputs = finished.Outputs?.ToDictionary(
                entry => entry.Key, entry => entry.Key == "_error" ? Element(MovedClock(entry.Value.GetRawText(), finished.At, by)) : entry.Value),
        },
        RunFinished finished => finished with { At = finished.At + by, NextAttemptNotBefore = finished.NextAttemptNotBefore + by },
        _ => throw new InvalidOperationException($"The harness does not know how to move a {machineEvent.GetType().Name} in time."),
    };

    internal static async Task<MachineDifferentialReport> DifferentialAsync(
        MachineScenario scenario, Func<IMachineCore> core, IReadOnlyList<MachineIntendedDifference>? intended, bool forceTheEngine = false)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        intended ??= [];
        foreach (var difference in intended)
        {
            var wholeRun = difference.Facet is MachineDifferenceFacet.Outcome or MachineDifferenceFacet.Message;
            if (wholeRun != (difference.Node is null))
                throw new ArgumentException($"The intended difference '{difference.Name}' must name a node for steps and log, and none for the outcome and the message.", nameof(intended));
            if (wholeRun && difference.Call is not null)
                throw new ArgumentException($"The intended difference '{difference.Name}' names a call, and the outcome and the message belong to the whole run, not to a call.", nameof(intended));
        }

        var machineWorld = scenario.Create();
        if (machineWorld.Start.StartChain is { Count: > 0 })
            throw new ArgumentException(
                $"The scenario '{scenario.Name}' starts its run with a start chain. 1.x has no start chain, so every output a block derives from it would differ; compare such a run with the cut harness instead.", nameof(scenario));
        var viaEngine = forceTheEngine || MachineOneXEngineRunner.Applies(machineWorld);
        if (viaEngine)
            MachineOneXEngineRunner.Refuse(machineWorld, scenario.Name);
        var run = Begin(machineWorld, new MachineDriverOptions(), core, null, 0);
        run.Start(machineWorld.Start);
        var machine = await run.ContinueAsync(null, CancellationToken.None).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The machine run was not asked to stop.");
        return viaEngine
            ? await EngineDifferentialAsync(scenario, machineWorld, machine, intended).ConfigureAwait(false)
            : await WalkDifferentialAsync(scenario, machineWorld, machine, intended).ConfigureAwait(false);
    }

    private static async Task<MachineDifferentialReport> EngineDifferentialAsync(
        MachineScenario scenario, MachineWorld machineWorld, MachineDriveResult machine, IReadOnlyList<MachineIntendedDifference> intended)
    {
        var oneX = await MachineOneXEngineRunner.RunAsync(scenario.Create()).ConfigureAwait(false);
        var maxBytes = machineWorld.Options.MaxPayloadValueBytes;
        var attemptNumbers = machine.Events.Select(machineEvent => machineEvent.Attempt).Distinct().Order().ToList();
        var applied = new List<string>();

        var oneXOutcome = EngineOutcome(oneX, machineWorld);
        var machineOutcome = EngineOutcome(machine, machineWorld, maxBytes, oneX.EndedInAResumedSegment, oneXOutcome.NamesNode);
        Facet(scenario, MachineDifferenceFacet.Outcome, intended, applied, [new MachineHistory.HistoryLine("", oneXOutcome.Text)], [new MachineHistory.HistoryLine("", machineOutcome)]);

        var machineSteps = new List<MachineHistory.HistoryLine>();
        var machineLog = new List<MachineHistory.HistoryLine>();
        var callSteps = new List<List<MachineHistory.HistoryLine>>();
        var callLog = new List<List<MachineHistory.HistoryLine>>();
        foreach (var number in attemptNumbers)
        {
            var (root, calls) = MachineCallHistory.Project(machine.Events, number);
            machineSteps.AddRange(MachineHistory.StepLines(root, number, maxBytes));
            machineLog.AddRange(MachineHistory.LogLines(root, number));
            foreach (var call in calls)
            {
                callSteps.Add([.. MachineHistory.StepLines(call.Events, number, maxBytes)]);
                callLog.Add([.. MachineHistory.LogLines(call.Events, number)]);
            }
        }

        var (oneXRootSteps, oneXRootLog) = oneX.Root();
        var expectedSteps = new List<MachineHistory.HistoryLine>(oneXRootSteps);
        var expectedLog = new List<MachineHistory.HistoryLine>(oneXRootLog);
        var actualSteps = new List<MachineHistory.HistoryLine>(MachineOneXEngineRun.Masked(machineSteps, oneX.RootNodesWithRows));
        var actualLog = new List<MachineHistory.HistoryLine>(machineLog);
        for (var index = 0; index < Math.Max(callSteps.Count, oneX.CallLogs.Count); index++)
        {
            if (index < oneX.CallLogs.Count)
            {
                var (steps, log) = oneX.Call(index);
                expectedSteps.AddRange(steps);
                expectedLog.AddRange(log);
            }

            if (index < callSteps.Count)
            {
                actualSteps.AddRange(MachineOneXEngineRun.Masked([.. callSteps[index].Select(line => line with { Call = index })], index < oneX.CallLogs.Count ? oneX.CallNodesWithRows(index) : []));
                actualLog.AddRange(callLog[index].Select(line => line with { Call = index }));
            }
        }

        var oneXMessage = oneX.RootLogs.Count == 0 ? null : oneX.RootLogs[^1].ErrorMessage;
        var machineMessage = machine.Events.OfType<RunFinished>().LastOrDefault()?.Message;
        Facet(scenario, MachineDifferenceFacet.Message, intended, applied,
            [new MachineHistory.HistoryLine("", oneXMessage ?? NoMessage)], [new MachineHistory.HistoryLine("", machineMessage ?? NoMessage)]);
        Facet(scenario, MachineDifferenceFacet.Steps, intended, applied, expectedSteps, actualSteps);
        Facet(scenario, MachineDifferenceFacet.Log, intended, applied, expectedLog, actualLog);
        return new MachineDifferentialReport(scenario.Name, attemptNumbers.Count, actualSteps.Count, applied, oneX.CallLogs.Count, oneX.Parks);
    }

    internal static (string Text, bool NamesNode) EngineOutcome(MachineOneXEngineRun oneX, MachineWorld world)
    {
        var last = oneX.RootLogs.Count == 0 ? null : oneX.RootLogs[^1];
        if (oneX.EndedInAResumedSegment)
        {
            return (last!.Status switch
            {
                WorkflowExecutionStatus.Succeeded => "succeeded:" + NormalisedOutputs(last.OutputsJson),
                WorkflowExecutionStatus.TimedOut => "timed_out",
                WorkflowExecutionStatus.Cancelled => "cancelled",
                _ => "failed",
            }, false);
        }

        return last?.Status switch
        {
            WorkflowExecutionStatus.TimedOut => ("timed_out", true),
            WorkflowExecutionStatus.Cancelled => ("cancelled", true),
            _ => MachineCanonical.OneXOutcome(new MachineOneXRun([new MachineOneXAttempt(1, [], [], oneX.Failure, null)], oneX.Outputs), world.Compiled),
        };
    }

    private static string EngineOutcome(MachineDriveResult machine, MachineWorld world, int maxBytes, bool endedInAResumedSegment, bool namesNode)
    {
        if (!endedInAResumedSegment)
            return MachineCanonical.Outcome(machine.Outcome, namesNode);
        return machine.Outcome switch
        {
            MachineOutcome.Completed completed => "succeeded:" + NormalisedOutputs(
                PayloadSanitizer.SerializeAndSanitize(RunImageValues.ReadRunOutputs(world.Compiled.Lower(), completed.Outputs), maxBytes)),
            MachineOutcome.TimedOut => "timed_out",
            MachineOutcome.Cancelled => "cancelled",
            _ => "failed",
        };
    }

    private static string NormalisedOutputs(string? json) =>
        json is null ? "-" : MachineCanonical.Sorted(System.Text.Json.Nodes.JsonNode.Parse(json))?.ToJsonString() ?? "null";

    private static async Task<MachineDifferentialReport> WalkDifferentialAsync(
        MachineScenario scenario, MachineWorld machineWorld, MachineDriveResult machine, IReadOnlyList<MachineIntendedDifference> intended)
    {
        var oneX = await MachineOneXRunner.RunAsync(scenario.Create()).ConfigureAwait(false);
        var maxBytes = machineWorld.Options.MaxPayloadValueBytes;
        var machineAttempts = machine.Events.Select(machineEvent => machineEvent.Attempt).Distinct().Count();
        var attempts = Math.Max(machineAttempts, oneX.Attempts.Count);
        var applied = new List<string>();

        var oneXOutcome = MachineCanonical.OneXOutcome(oneX, machineWorld.Compiled);
        Facet(scenario, MachineDifferenceFacet.Outcome, intended, applied,
            [new MachineHistory.HistoryLine("", $"{oneXOutcome.Text} in {oneX.Attempts.Count} attempt(s)")],
            [new MachineHistory.HistoryLine("", $"{MachineCanonical.Outcome(machine.Outcome, oneXOutcome.NamesNode)} in {machineAttempts} attempt(s)")]);

        var expectedSteps = new List<MachineHistory.HistoryLine>();
        var actualSteps = new List<MachineHistory.HistoryLine>();
        var expectedLog = new List<MachineHistory.HistoryLine>();
        var actualLog = new List<MachineHistory.HistoryLine>();
        for (var number = 1; number <= attempts; number++)
        {
            var label = $"attempt {number}: ";
            var attempt = oneX.Attempts.FirstOrDefault(candidate => candidate.Number == number);
            if (attempt is not null)
            {
                expectedSteps.AddRange(MachineHistory.StepLines(attempt).Select(line => line with { Text = label + line.Text }));
                expectedLog.AddRange(MachineHistory.LogLines(attempt).Select(line => line with { Text = label + line.Text }));
            }

            actualSteps.AddRange(MachineHistory.StepLines(machine.Events, number, maxBytes).Select(line => line with { Text = label + line.Text }));
            actualLog.AddRange(MachineHistory.LogLines(machine.Events, number).Select(line => line with { Text = label + line.Text }));
        }

        var expectedMessages = new List<MachineHistory.HistoryLine>();
        var actualMessages = new List<MachineHistory.HistoryLine>();
        for (var number = 1; number <= attempts; number++)
        {
            var journalled = oneX.Attempts.FirstOrDefault(candidate => candidate.Number == number)?.Ending?.JournalMessage;
            var finished = machine.Events.OfType<RunFinished>().FirstOrDefault(ending => ending.Attempt == number);
            expectedMessages.Add(new MachineHistory.HistoryLine("", $"attempt {number}: {journalled ?? NoMessage}"));
            actualMessages.Add(new MachineHistory.HistoryLine("", $"attempt {number}: {finished?.Message ?? NoMessage}"));
        }

        Facet(scenario, MachineDifferenceFacet.Message, intended, applied, expectedMessages, actualMessages);
        Facet(scenario, MachineDifferenceFacet.Steps, intended, applied, expectedSteps, actualSteps);
        Facet(scenario, MachineDifferenceFacet.Log, intended, applied, expectedLog, actualLog);
        return new MachineDifferentialReport(scenario.Name, attempts, actualSteps.Count, applied, 0, 0);
    }

    private static void Facet(
        MachineScenario scenario, MachineDifferenceFacet facet, IReadOnlyList<MachineIntendedDifference> intended, List<string> applied,
        IReadOnlyList<MachineHistory.HistoryLine> oneX, IReadOnlyList<MachineHistory.HistoryLine> machine)
    {
        var named = intended.Where(difference => difference.Facet == facet).ToList();
        foreach (var difference in named)
        {
            var node = difference.Node ?? "";
            var where = difference.Call is { } call ? $"'{node}' of call {call}" : $"'{node}'";
            var shownByMachine = machine.Where(line => line.Node == node && line.Call == difference.Call).Select(line => line.Text).ToList();
            var shownByOneX = oneX.Where(line => line.Node == node && line.Call == difference.Call).Select(line => line.Text).ToList();
            if (shownByMachine.SequenceEqual(shownByOneX))
                throw new MachineHarnessException(
                    MachineHarnessFailure.StaleIntendedDifference, scenario.Name, null,
                    $"scenario '{scenario.Name}': the intended difference '{difference.Name}' says the {facet} of {where} differ from 1.x, and they do not. Remove it.");
            if (!shownByMachine.SequenceEqual(difference.MachineShows))
                throw new MachineHarnessException(
                    MachineHarnessFailure.IntendedDifferenceNotShown, scenario.Name, null,
                    $"scenario '{scenario.Name}': the machine does not show what '{difference.Name}' says for the {facet} of {where}.\n{Diff(difference.MachineShows, shownByMachine, "intended", "machine")}");
            if (!shownByOneX.SequenceEqual(difference.OneXShows))
                throw new MachineHarnessException(
                    MachineHarnessFailure.IntendedDifferenceNotShown, scenario.Name, null,
                    $"scenario '{scenario.Name}': 1.x does not show what '{difference.Name}' says for the {facet} of {where}.\n{Diff(difference.OneXShows, shownByOneX, "intended", "1.x")}");
            applied.Add(difference.Name);
        }

        var nodes = named.Select(difference => (difference.Node ?? "", difference.Call)).ToHashSet();
        var left = oneX.Where(line => !nodes.Contains((line.Node, line.Call))).Select(line => line.Text).ToList();
        var right = machine.Where(line => !nodes.Contains((line.Node, line.Call))).Select(line => line.Text).ToList();
        if (!left.SequenceEqual(right))
            throw new MachineHarnessException(
                MachineHarnessFailure.DifferentialMismatch, scenario.Name, null,
                $"scenario '{scenario.Name}': the {facet} of the machine differ from 1.x{(named.Count == 0 ? ". If the difference is intended, name it in MachineIntendedDifference." : $" beyond what {string.Join(", ", named.Select(difference => $"'{difference.Name}'").Distinct())} state.")}\n{Diff(left, right, "1.x", "machine")}");
    }

    private static string Effects(MachineWorld world) => world.Ledger is null ? "-" : MachineCanonical.Json(world.Ledger.EffectCounts());

    private static string Describe(MachineDriveStep step) => step.Input switch
    {
        null => "the start",
        LeafStarted started => $"LeafStarted({started.Node})",
        var input => input.GetType().Name,
    };

    private static void Same(MachineScenario scenario, int cut, string where, string what, IReadOnlyList<string> expected, IReadOnlyList<string> actual)
    {
        if (!expected.SequenceEqual(actual))
            throw Fail(scenario, cut, $"{where}: the resumed run's {what} differ from the continuous run's.\n{Diff(expected, actual)}", null);
    }

    private static MachineHarnessException Fail(MachineScenario scenario, int cut, string message, Exception? inner) =>
        new(MachineHarnessFailure.CutMismatch, scenario.Name, cut, message, inner);

    private static string Diff(IReadOnlyList<string> expected, IReadOnlyList<string> actual, string left = "continuous", string right = "resumed")
    {
        var common = 0;
        while (common < expected.Count && common < actual.Count && expected[common] == actual[common])
            common++;
        var text = new StringBuilder();
        text.Append($"first difference at line {common} ({left} has {expected.Count} lines, {right} has {actual.Count}):");
        text.Append($"\n  {left}: {(common < expected.Count ? expected[common] : "<end>")}");
        text.Append($"\n  {right}: {(common < actual.Count ? actual[common] : "<end>")}");
        return text.ToString();
    }
}
