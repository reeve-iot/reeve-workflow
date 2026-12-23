using System.Diagnostics.CodeAnalysis;
using System.Text;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using static ReeveWorkflow.Machine.Testing.MachineReferenceDriver;

namespace ReeveWorkflow.Machine.Testing;

/// <summary>The checks every program shape of the machine core has to pass. They take no test framework: a check returns a report or throws <see cref="MachineHarnessException"/>
/// whose message names the scenario, the cut and the step and shows the first difference.
/// <para>Contract for the blocks a scenario runs: everything runs on the calling thread, and the world's fake clock moves to the next due timer whenever the run waits (see <see cref="MachineReferenceDriver"/>).
/// A block must complete synchronously, wait on the world's <see cref="MachineWorld.Time"/>, or wait on its own token through a registration on it. The harness detects, before it moves the clock, a callback posted or sent from another
/// thread, a world timer created, changed or disposed from another thread, the world's clock read from another thread, and a run that completes on another thread after it started; it refuses these with <see cref="MachineDriverRules.LeftThePump"/>.
/// A run that waits with no timer due is refused with <see cref="MachineDriverRules.LeafStuck"/>. Any other hop to the thread pool gives an undefined result, possibly a spurious timeout:
/// after a block's first await there is no context, so a plain await of anything that is not a world timer or a token registration runs on the pool, and a <c>Task.Delay</c> with a token completes on the pool when the token is cancelled.
/// Real pooled plugin blocks and I/O-backed services cannot run under the harness in this mode; use fakes, or put the world in <see cref="MachineLeafMode.Awaited"/> mode, where leaves are awaited on the thread pool, the clock does not move while a leaf runs,
/// a leaf that creates a timer of the world's clock with a due time is refused with <see cref="MachineDriverRules.AwaitedLeafWaitsOnTheClock"/>, no node or run timeout is fired, and the clock never moves past a live timer that the leaf runner did not create (<see cref="MachineDriverRules.AwaitedAdvanceFiresATimer"/>), including when the harness resumes a run later than its cut.</para></summary>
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
    /// It depends only on the world the scenario builds, and every instant in it comes from the world's clock.
    /// The record holds no event instants: an instant appears only as part of a value, such as the <c>timestampUtc</c> of an <c>_error</c>.</summary>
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
        foreach (var number in attempts)
        {
            var finished = machine.Events.OfType<RunFinished>().FirstOrDefault(ending => ending.Attempt == number);
            messages.Add($"attempt {number}: {finished?.Message ?? NoMessage}");
            var (root, entered) = MachineCallHistory.Project(machine.Events, number);
            var label = $"attempt {number}: ";
            steps.AddRange(MachineHistory.Steps(root, number, maxPayloadValueBytes).Select(line => label + line));
            log.AddRange(MachineHistory.Log(root, number).Select(line => label + line));
            foreach (var call in entered)
            {
                var callee = $"attempt {number}, call {call.Number}: ";
                callSteps.AddRange(MachineHistory.Steps(call.Events, number, maxPayloadValueBytes).Select(line => callee + line));
                callLog.AddRange(MachineHistory.Log(call.Events, number).Select(line => callee + line));
            }
        }

        return new MachineRunRecord(scenario, attempts.Count, MachineCanonical.Outcome(machine.Outcome), messages, [.. steps, .. callSteps], [.. log, .. callLog]);
    }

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

    private static string Diff(IReadOnlyList<string> expected, IReadOnlyList<string> actual)
    {
        var common = 0;
        while (common < expected.Count && common < actual.Count && expected[common] == actual[common])
            common++;
        var text = new StringBuilder();
        text.Append($"first difference at line {common} (continuous has {expected.Count} lines, resumed has {actual.Count}):");
        text.Append($"\n  continuous: {(common < expected.Count ? expected[common] : "<end>")}");
        text.Append($"\n  resumed: {(common < actual.Count ? actual[common] : "<end>")}");
        return text.ToString();
    }
}
