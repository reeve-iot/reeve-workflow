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

    /// <summary>The 1.x executor stopped with no timer left to advance to.</summary>
    public const string OneXStuck = "machine_driver_one_x_stuck";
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

    /// <summary>Delivers the wake of a leaf wait held in memory: the input to apply, or null when nothing happens before the wait's wake time.</summary>
    public Func<Wait, RunImage, Task<MachineInput?>>? Waker { get; init; }
}

/// <summary>One applied input and the image it persisted.</summary>
/// <param name="Index">The position in the run; the start is 0.</param>
/// <param name="Input">The input applied, or null for the start.</param>
/// <param name="Image">The image after it.</param>
/// <param name="Events">What the transition emitted.</param>
[Experimental("RWMACHINE001")]
public sealed record MachineDriveStep(int Index, MachineInput? Input, RunImage Image, IReadOnlyList<MachineEvent> Events);

/// <summary>A run driven to its end.</summary>
/// <param name="Outcome">How the run ended.</param>
/// <param name="Events">Every event, in order.</param>
/// <param name="Image">The last image.</param>
/// <param name="Steps">Every persist point, in order.</param>
[Experimental("RWMACHINE001")]
public sealed record MachineDriveResult(MachineOutcome Outcome, IReadOnlyList<MachineEvent> Events, RunImage Image, IReadOnlyList<MachineDriveStep> Steps);

/// <summary>The in-memory reference driver: Decide, run the leaf, Apply, over a fake clock. Waits are held in memory and the clock moves to
/// their wake time. It persists nothing, owns nothing and wakes nothing but what its options deliver; it is for tests and must stay that way.</summary>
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

    internal sealed class DriverRun
    {
        private readonly MachineWorld world;
        private readonly MachineDriverOptions options;
        private readonly Func<IMachineCore> coreFactory;
        private readonly List<MachineEvent> events = [];
        private readonly List<MachineDriveStep> steps = [];
        private IMachineCore core;
        private MachineProcess process;
        private int stepIndex;

        public DriverRun(MachineWorld world, MachineDriverOptions options, Func<IMachineCore> coreFactory, RunImage? image, int firstIndex)
        {
            this.world = world;
            this.options = options;
            this.coreFactory = coreFactory;
            core = coreFactory();
            process = world.Boot();
            Image = image!;
            stepIndex = firstIndex;
        }

        public RunImage Image { get; private set; }

        public IReadOnlyList<MachineEvent> Events => events;

        public IReadOnlyList<MachineDriveStep> Steps => steps;

        public MachineProcess Process => process;

        public void Start(MachineRunStart start) =>
            Persist(null, core.Start(process.Program, process.Policy, start, world.Clock.GetUtcNow()));

        public async Task<MachineDriveResult?> ContinueAsync(int? stopAfterStep, CancellationToken cancellationToken)
        {
            if (stopAfterStep is { } first && stepIndex - 1 >= first)
                return null;
            for (var decisions = 0; decisions < options.MaxSteps; decisions++)
            {
                var now = world.Clock.GetUtcNow();
                switch (core.Decide(process.Program, process.Policy, Image, now))
                {
                    case Finished finished:
                        return new MachineDriveResult(finished.Outcome, events, Image, steps);
                    case Advance advance:
                        Persist(advance.Input, core.Apply(process.Program, process.Policy, Image, advance.Input, now));
                        break;
                    case Wait wait:
                        await HoldAsync(wait, now).ConfigureAwait(false);
                        break;
                    case InvokeLeaf invoke:
                        var started = new LeafStarted(invoke.Node);
                        Persist(started, core.Apply(process.Program, process.Policy, Image, started, now));
                        if (stopAfterStep is { } stop && stepIndex - 1 >= stop)
                            return null;
                        var result = await RunLeafAsync(invoke, cancellationToken).ConfigureAwait(false);
                        Persist(result, core.Apply(process.Program, process.Policy, Image, result, world.Clock.GetUtcNow()));
                        break;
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
            steps.Add(new MachineDriveStep(stepIndex++, input, step.Image, step.Events));
            Image = step.Image;
            if (!options.RebootEveryStep)
                return;
            process = world.Boot();
            core = coreFactory();
            Image = RunImageSerializer.Deserialize(RunImageSerializer.Serialize(step.Image).Utf8Json);
        }

        private async Task HoldAsync(Wait wait, DateTimeOffset now)
        {
            if (wait.Kind == MachineWaitKind.Leaf && options.Waker is { } waker && await waker(wait, Image).ConfigureAwait(false) is { } wake)
            {
                Persist(wake, core.Apply(process.Program, process.Policy, Image, wake, now));
                return;
            }

            var wakeAt = wait.WakeAt ?? throw new MachineDriverException(
                MachineDriverRules.WaitNeverEnds,
                $"The run waits for {wait.Spec} with no wake time, and nothing in memory delivers it. Give MachineDriverOptions.Waker an answer for it.");
            world.Clock.SetUtcNow(wakeAt);
        }

        private Task<MachineInput> RunLeafAsync(InvokeLeaf invoke, CancellationToken cancellationToken) =>
            MachineReferenceDriver.RunLeafAsync(world, process, Image, invoke, cancellationToken);
    }

    /// <summary>Runs one leaf through the process's runner. A leaf the world says will not finish by itself is run past its timeout by moving the clock.</summary>
    public static async Task<MachineInput> RunLeafAsync(
        MachineWorld world, MachineProcess process, RunImage image, InvokeLeaf invoke, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(process);
        var running = process.Runner.RunAsync(process.Program, image, invoke, process.Services, cancellationToken);
        if (world.Stall is { } stall && await stall(invoke).ConfigureAwait(false))
            world.Clock.Advance(invoke.Timeout);
        return await running.ConfigureAwait(false);
    }
}
