using System.Diagnostics.CodeAnalysis;

namespace ReeveWorkflow.Machine.Testing;

/// <summary>The codes of the refusals of the reference driver and the harness.</summary>
[Experimental("RWMACHINE001")]
public static class MachineDriverRules
{
    /// <summary>The run took more steps than the driver allows; the core probably loops.</summary>
    public const string StepLimit = "machine_driver_step_limit";

    /// <summary>The run waits for something that nothing in memory will deliver.</summary>
    public const string WaitNeverEnds = "machine_driver_wait_never_ends";

    /// <summary>A wait's wake time is earlier than the clock, which only moves forward.</summary>
    public const string WakeInThePast = "machine_driver_wake_in_the_past";

    /// <summary>The 1.x executor waits and no timer is due; or the 1.x engine is parked with nothing left to wake it, or has neither finished nor changed a timer for 30 s of real time. A block that waits on its own cancellation token needs the world's <see cref="RecordingLedger"/>, because without one the harness cannot see it hang.</summary>
    public const string OneXStuck = "machine_driver_one_x_stuck";

    /// <summary>More than one block hangs on its own cancellation token at once on the 1.x engine, which the harness can read as the engine parking on one block only.</summary>
    public const string OneXMoreThanOneHang = "machine_driver_one_x_more_than_one_hang";

    /// <summary>A block of the 1.x engine created a second live timer of the world's clock while one was live, which the harness cannot tell from the first.</summary>
    public const string OneXSecondWorldTimer = "machine_driver_one_x_second_world_timer";

    /// <summary>A leaf waits and no timer is due.</summary>
    public const string LeafStuck = "machine_driver_leaf_stuck";

    /// <summary>Something a run waits for completed on a thread other than the harness's, so no instant of the fake clock ends it.</summary>
    public const string LeftThePump = "machine_driver_left_the_pump";

    /// <summary>In awaited leaf mode a leaf, or anything the 1.x walk runs other than the executor itself, created a timer of the world's clock with a due time. The clock does not move while a leaf runs, so such a timer can never fire in time.</summary>
    public const string AwaitedLeafWaitsOnTheClock = "machine_driver_awaited_leaf_waits_on_the_clock";

    /// <summary>In awaited leaf mode a leaf moved the world's clock while it ran.</summary>
    public const string AwaitedClockMoved = "machine_driver_awaited_clock_moved";

    /// <summary>In awaited leaf mode the run would have to move the clock to a node or run timeout, which awaited leaf mode never fires.</summary>
    public const string AwaitedTimeoutNeeded = "machine_driver_awaited_timeout_needed";

    /// <summary>In awaited leaf mode the program has a block that can suspend the run.</summary>
    public const string AwaitedBlockCanSuspend = "machine_driver_awaited_block_can_suspend";

    /// <summary>In awaited leaf mode a timer of the world's clock with a due time was created while no leaf ran: after a leaf was accepted, between leaves, between 1.x attempts, or between a cut and a later resume.</summary>
    public const string AwaitedTimerOutsideALeaf = "machine_driver_awaited_timer_outside_a_leaf";

    /// <summary>In awaited leaf mode a wait would move the clock past a live timer that neither the leaf runner nor the 1.x executor created.</summary>
    public const string AwaitedAdvanceFiresATimer = "machine_driver_awaited_advance_fires_a_timer";

    /// <summary>In awaited leaf mode the 1.x walk waited on a delay of the executor, and the delay was cancelled from another thread before the harness moved the clock to it.</summary>
    public const string AwaitedWaitCancelled = "machine_driver_awaited_wait_cancelled";

    /// <summary>A leaf wait whose wake time has come, and which the core still answers with a wait: nothing wakes it.</summary>
    public const string WaitNotWoken = "machine_driver_wait_not_woken";

    /// <summary>The core answered an action the driver does not know.</summary>
    public const string ActionUnknown = "machine_driver_action_unknown";
}

/// <summary>A refusal of the reference driver; <see cref="Code"/> is one of <see cref="MachineDriverRules"/>.</summary>
[Experimental("RWMACHINE001")]
public sealed class MachineDriverException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>What the reference driver was given besides the world.</summary>
[Experimental("RWMACHINE001")]
public sealed class MachineDriverOptions
{
    /// <summary>The most decisions a run may take before the driver refuses it with <see cref="MachineDriverRules.StepLimit"/>.</summary>
    public int MaxSteps { get; init; } = 5000;

    /// <summary>After every applied input, write the image to JSON and read it into a fresh process, as a driver that persists after each step does.</summary>
    public bool RebootEveryStep { get; init; }
}

/// <summary>One applied input and the image it persisted.</summary>
/// <param name="Index">The position in the run; the start is 0.</param>
/// <param name="Input">The input applied, or null for the start.</param>
/// <param name="Image">The image after it.</param>
/// <param name="Events">What the transition emitted.</param>
/// <param name="At">The clock when the image was persisted.</param>
[Experimental("RWMACHINE001")]
public sealed record MachineDriveStep(int Index, MachineInput? Input, RunImage Image, IReadOnlyList<MachineEvent> Events, DateTimeOffset At);

/// <summary>A run driven to its end.</summary>
/// <param name="Outcome">How the run ended.</param>
/// <param name="Events">Every event, in order.</param>
/// <param name="Image">The last image.</param>
/// <param name="Steps">Every persist point, in order.</param>
[Experimental("RWMACHINE001")]
public sealed record MachineDriveResult(MachineOutcome Outcome, IReadOnlyList<MachineEvent> Events, RunImage Image, IReadOnlyList<MachineDriveStep> Steps);

/// <summary>The in-memory reference driver: Decide, run the leaf, Apply, over a fake clock. A backoff or attempt wait moves the clock to its wake time. It persists
/// nothing, owns nothing and wakes nothing: a leaf wait is held until its wake time and then refused, because leaf waits are not delivered here.
/// <para>Every leaf runs on the driver's thread. While the leaf starts, a <see cref="SynchronizationContext"/> that owns a queue is current; then the driver drains the queue and, while the leaf has not completed, moves
/// the clock to the next due timer of any kind (a node timeout, a retry delay) and drains again. Before the clock moves, the driver refuses the run with <see cref="MachineDriverRules.LeftThePump"/> if it has seen a
/// callback posted or sent from another thread, a world timer created, changed or disposed from another thread, the world's clock read from another thread, or the leaf's task complete on another thread after it started. Nothing else is detected.
/// After a block's first await there is no context, so a plain await of anything that is not a world timer or a token registration (<c>Task.Yield</c>, <c>Task.Run</c>, <c>WaitAsync</c>, a service that does I/O) continues on the
/// thread pool, which the driver cannot follow: the result is undefined, a refusal (<see cref="MachineDriverRules.LeafStuck"/> or <see cref="MachineDriverRules.LeftThePump"/>) or, if the block observes a token the clock has cancelled, a spurious timeout.
/// A block run under the driver must complete synchronously, wait on <see cref="MachineWorld.Time"/>, or wait on its own token through a registration on it. Real pooled plugin blocks and blocks that do I/O cannot run under it; use fakes.
/// A leaf that waits with no timer due is refused with <see cref="MachineDriverRules.LeafStuck"/>.</para>
/// <para>A world in <see cref="MachineLeafMode.Awaited"/> mode runs a leaf differently: the driver starts it on the calling thread with no synchronization context and awaits it normally, so the leaf may await real work on the thread pool. The clock does not move while the leaf runs and moves
/// only between steps, to the wake time of a wait. The driver refuses, by name:
/// a leaf run in which anything other than the runner's own node-timeout timer creates a timer of the world's clock with a due time, or gives one a due time (a timer the runner's view creates that is not a cancellation timer included), with <see cref="MachineDriverRules.AwaitedLeafWaitsOnTheClock"/>, even when the timer was disposed and the leaf completed;
/// a timer of the world's clock with a due time created after a leaf was accepted or while the run is between leaves, by work a leaf left running or by one of the world's factories while a process boots, with <see cref="MachineDriverRules.AwaitedTimerOutsideALeaf"/>, checked at every decision and before the driver returns;
/// a wait that would move the clock past a live timer the runner did not create, with <see cref="MachineDriverRules.AwaitedAdvanceFiresATimer"/>;
/// a wait that reaches the run's deadline, with <see cref="MachineDriverRules.AwaitedTimeoutNeeded"/>;
/// a leaf that moves the clock, with <see cref="MachineDriverRules.AwaitedClockMoved"/>;
/// and a program with a block that can suspend, at boot, with <see cref="MachineDriverRules.AwaitedBlockCanSuspend"/>.
/// The driver accepts a leaf only once it has completed and no operation on a world timer is in progress, so the verdict on what the leaf's own awaited work does never depends on thread timing; a timer that work the leaf left running creates is refused by when it is created.</para></summary>
[Experimental("RWMACHINE001")]
public sealed class MachineReferenceDriver(MachineWorld world, MachineDriverOptions? options = null)
{
    private readonly MachineDriverOptions options = options ?? new MachineDriverOptions();

    /// <summary>Drives the world's run, or the run <paramref name="start"/> names, to its end.</summary>
    public async Task<MachineDriveResult> RunAsync(MachineRunStart? start = null, CancellationToken cancellationToken = default)
    {
        var run = new DriverRun(world, options, MachineCoreAdapter.Factory, null, 0);
        run.Start(start ?? world.Start);
        return await run.ContinueAsync(null, cancellationToken).ConfigureAwait(false) ?? throw new InvalidOperationException("The run was not asked to stop.");
    }

    /// <summary>Resumes a run from a persisted image in a fresh process and drives it to its end.</summary>
    public async Task<MachineDriveResult> ResumeAsync(RunImage image, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        var run = new DriverRun(world, options, MachineCoreAdapter.Factory, image, 0);
        return await run.ContinueAsync(null, cancellationToken).ConfigureAwait(false) ?? throw new InvalidOperationException("The run was not asked to stop.");
    }

    internal static DriverRun Begin(MachineWorld world, MachineDriverOptions options, Func<IMachineCore> core, RunImage? image, int firstIndex) =>
        new(world, options, core, image, firstIndex);

    internal static Task<MachineInput> RunLeafAsync(
        MachineWorld world, MachineProcess process, RunImage image, InvokeLeaf invoke, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(process);
        return RunRunnerAsync(world, $"The leaf '{invoke.Node}'", () => process.Runner.RunAsync(process.Program, image, invoke, process.Services, cancellationToken));
    }

    internal static async Task<T> RunRunnerAsync<T>(MachineWorld world, string what, Func<Task<T>> start)
    {
        ArgumentNullException.ThrowIfNull(world);
        var running = world.LeafMode switch
        {
            MachineLeafMode.Awaited => MachineAwaited.RunAsync(world, what, start),
            _ => MachinePump.Run(world, start, MachineDriverRules.LeafStuck, what),
        };
        return await running.ConfigureAwait(false);
    }

    internal sealed class DriverRun
    {
        private readonly MachineWorld world;
        private readonly MachineDriverOptions options;
        private readonly Func<IMachineCore> coreFactory;
        private readonly List<MachineEvent> events = [];
        private readonly List<MachineDriveStep> steps = [];
        private readonly Dictionary<int, (DateTimeOffset Now, DateTimeOffset Wake)> waits = [];
        private readonly HashSet<MachineDelivery> consumed = [];
        private IMachineCore core;
        private MachineProcess process;
        private DateTimeOffset bootAt;
        private int stepIndex;

        public DriverRun(MachineWorld world, MachineDriverOptions options, Func<IMachineCore> coreFactory, RunImage? image, int firstIndex)
        {
            this.world = world;
            this.options = options;
            this.coreFactory = coreFactory;
            core = coreFactory();
            process = image is null ? world.BootForStart() : world.BootForResume();
            bootAt = world.Clock.GetUtcNow();
            Image = image!;
            stepIndex = firstIndex;
        }

        public RunImage Image { get; private set; }

        public IReadOnlyList<MachineEvent> Events => events;

        public IReadOnlyDictionary<int, (DateTimeOffset Now, DateTimeOffset Wake)> Waits => waits;

        public MachineProcess Process => process;

        public void Start(MachineRunStart start) =>
            Persist(null, core.Start(process.Linked!, process.Policy, start, world.Clock.GetUtcNow()));

        public async Task<MachineDriveResult?> ContinueAsync(int? stopAfterStep, CancellationToken cancellationToken)
        {
            if (stopAfterStep is { } first && stepIndex - 1 >= first)
                return null;
            using var scope = world.LeafMode == MachineLeafMode.Awaited ? world.Tracking.OpenRun() : null;
            var result = await DriveAsync(stopAfterStep, scope, cancellationToken).ConfigureAwait(false);
            if (scope is not null)
                await MachineAwaited.RefuseTimersOutsideALeafAsync(world, scope).ConfigureAwait(false);
            return result;
        }

        private async Task<MachineDriveResult?> DriveAsync(int? stopAfterStep, AwaitedWindow? scope, CancellationToken cancellationToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, world.Cancellation);
            var token = linked.Token;
            for (var decisions = 0; decisions < options.MaxSteps; decisions++)
            {
                if (scope is not null)
                    await MachineAwaited.RefuseTimersOutsideALeafAsync(world, scope).ConfigureAwait(false);
                var now = world.Clock.GetUtcNow();
                if (token.IsCancellationRequested && Image.Ending is null)
                {
                    var cancel = new Cancel();
                    Persist(cancel, core.Apply(process.Program, process.Policy, Image, cancel, now));
                    if (stopAfterStep is { } cancelled && stepIndex - 1 >= cancelled)
                        return null;
                    continue;
                }

                switch (core.Decide(process.Program, process.Policy, Image, now))
                {
                    case Finished finished:
                        return new MachineDriveResult(finished.Outcome, events, Image, steps);
                    case Advance advance:
                        Persist(advance.Input, core.Apply(process.Program, process.Policy, Image, advance.Input, now));
                        break;
                    case ResumeLeaf resume:
                    {
                        var resumed = await RunWakeAsync(
                            $"The wake of '{resume.Node}'", () => process.Runner.ResumeAsync(process.Program, Image, resume.Due, process.Services, token), token).ConfigureAwait(false);
                        if (resumed is null)
                            throw new MachineDriverException(MachineDriverRules.WaitNotWoken, $"The wait at '{resume.Node}' is due ({resume.Due}), and the leaf runner answered nothing to apply.");
                        Persist(resumed, core.Apply(process.Program, process.Policy, Image, resumed, world.Clock.GetUtcNow()));
                        break;
                    }

                    case Wait wait:
                        await HoldAsync(wait, now, token).ConfigureAwait(false);
                        break;
                    case InvokeLeaf invoke:
                        var started = new LeafStarted(invoke.Node);
                        Persist(started, core.Apply(process.Program, process.Policy, Image, started, now));
                        if (stopAfterStep is { } stop && stepIndex - 1 >= stop)
                            return null;
                        MachineInput result;
                        try
                        {
                            result = await MachineReferenceDriver.RunLeafAsync(world, process, Image, invoke, token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested)
                        {
                            result = new Cancel();
                        }

                        var answered = world.Clock.GetUtcNow();
                        var applied = core.Apply(process.Program, process.Policy, Image, result, answered);
                        if (token.IsCancellationRequested && (result is LeafTimedOut || result is LeafFailed && EndsOrRestartsTheRun(applied.Image)))
                        {
                            result = new Cancel();
                            applied = core.Apply(process.Program, process.Policy, Image, result, answered);
                        }

                        Persist(result, applied);
                        break;
                    case var unknown:
                        throw new MachineDriverException(
                            MachineDriverRules.ActionUnknown,
                            $"The core answered a {unknown.GetType().Name}, which the reference driver does not know how to carry out.");
                }

                if (stopAfterStep is { } last && stepIndex - 1 >= last)
                    return null;
            }

            throw new MachineDriverException(
                MachineDriverRules.StepLimit,
                $"The run took {options.MaxSteps} decisions without ending, and the core is probably looping at instruction {Image.Ip}. Raise MachineDriverOptions.MaxSteps only if the program is that long.");
        }

        private void Persist(MachineInput? input, MachineStep step)
        {
            events.AddRange(step.Events);
            steps.Add(new MachineDriveStep(stepIndex++, input, step.Image, step.Events, world.Clock.GetUtcNow()));
            Image = step.Image;
            if (!options.RebootEveryStep)
                return;
            process = world.BootForResume();
            bootAt = world.Clock.GetUtcNow();
            consumed.Clear();
            core = coreFactory();
            Image = RunImageSerializer.Deserialize(RunImageSerializer.Serialize(step.Image).Utf8Json);
        }

        private static bool EndsOrRestartsTheRun(RunImage image) =>
            image.Pending is RunImageRestarting || image.Ending is { Kind: not RunImageEndingKind.Completed };

        private async Task<MachineInput?> RunWakeAsync(string what, Func<Task<MachineInput?>> start, CancellationToken token)
        {
            try
            {
                return await RunRunnerAsync(world, what, start).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return new Cancel();
            }
        }

        private MachineDelivery? NextDelivery(RunImageWaiting waiting)
        {
            IReadOnlyList<string> keys = waiting.Spec switch
            {
                RunImageWaitTrigger trigger => trigger.Keys,
                RunImageWaitRecheck recheck => recheck.Keys,
                _ => [],
            };
            return world.Deliveries
                .Where(delivery => keys.Contains(delivery.Key, StringComparer.Ordinal) && delivery.At > waiting.Since && delivery.At >= bootAt && !consumed.Contains(delivery))
                .OrderBy(delivery => delivery.At).FirstOrDefault();
        }

        private async Task HoldAsync(Wait wait, DateTimeOffset now, CancellationToken token)
        {
            DateTimeOffset? target = null;
            if (wait.Kind == MachineWaitKind.Leaf)
            {
                if (wait.WakeAt is { } due && due <= now)
                    throw new MachineDriverException(
                        MachineDriverRules.WaitNotWoken, $"The core waits until {due:O} for {wait.Spec}, which has come at {now:O}, and answers no wake: nothing wakes it.");
                if (Image.Pending is RunImageWaiting waiting && NextDelivery(waiting) is { } delivery)
                {
                    if (delivery.At == now)
                    {
                        consumed.Add(delivery);
                        var wake = new MachineWakeDelivery(delivery.Key, delivery.Data, delivery.Variables);
                        var input = await RunWakeAsync(
                            $"The delivery of '{delivery.Key}'", () => process.Runner.DeliverAsync(process.Program, Image, wake, process.Services, token), token).ConfigureAwait(false);
                        if (input is not null)
                            Persist(input, core.Apply(process.Program, process.Policy, Image, input, world.Clock.GetUtcNow()));
                        return;
                    }

                    target = wait.WakeAt is { } earlier && earlier < delivery.At ? earlier : delivery.At;
                }
            }

            Hold(wait, now, target);
        }

        private void Hold(Wait wait, DateTimeOffset now, DateTimeOffset? target)
        {
            var wakeAt = target ?? wait.WakeAt ?? throw new MachineDriverException(
                MachineDriverRules.WaitNeverEnds,
                $"The run waits for {wait.Spec} with no wake time, and nothing in memory delivers it.");
            if (wakeAt < now)
                throw new MachineDriverException(
                    MachineDriverRules.WakeInThePast,
                    $"The core asked the driver to wait until {wakeAt:O}, and the clock is already at {now:O}.");
            if (world.LeafMode == MachineLeafMode.Awaited && !RunImageWaitRules.IsParked(Image.Pending)
                && Image.Frames.OfType<RunImageRegionFrame>().Select(frame => frame.Deadline).Append(Image.Clock.Deadline).Where(due => due is not null).Min() is { } deadline
                && wakeAt >= deadline)
                throw MachineAwaited.WaitReachesTheDeadline("The run", wakeAt, deadline);
            if (world.LeafMode == MachineLeafMode.Awaited)
                MachineAwaited.RefuseToFireOtherTimers(world, "The run", wakeAt);
            waits.TryAdd(stepIndex - 1, (now, wakeAt));
            world.Clock.SetUtcNow(wakeAt);
        }
    }
}
