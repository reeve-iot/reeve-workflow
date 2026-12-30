using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Kernel;
using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.Machine.Tests.Kernel;

internal sealed class RecordingScheduler(List<string> journal) : IMachineWakeScheduler
{
    public bool Backstop { get; private set; }

    public MachineWake? Wake { get; private set; }

    public DateTimeOffset? Due { get; private set; }

    public TimeSpan Period { get; set; } = TimeSpan.FromMinutes(1);

    public int BackstopCalls { get; private set; }

    public int WakeCalls { get; private set; }

    public Action<MachineWake?>? OnSetWake { get; set; }

    public Func<bool, Exception?>? BackstopFault { get; set; }

    public ValueTask SetBackstopAsync(bool armed, CancellationToken cancellationToken)
    {
        if (BackstopFault?.Invoke(armed) is { } fault)
            throw fault;
        Backstop = armed;
        BackstopCalls++;
        journal.Add($"backstop:{armed}");
        return ValueTask.CompletedTask;
    }

    public ValueTask SetWakeAsync(MachineWake? wake, CancellationToken cancellationToken)
    {
        Wake = wake;
        Due = wake?.At;
        WakeCalls++;
        OnSetWake?.Invoke(wake);
        journal.Add(wake is null ? "wake:none" : $"wake:{wake.At:HH:mm:ss}:{(wake.Durable ? "durable" : "volatile")}");
        return ValueTask.CompletedTask;
    }

    public void Fired() => Due += Period;
}

internal sealed class ScriptedEligibility : IMachineRunEligibility
{
    public Func<string, MachineEligibility> Answer { get; set; } = _ => new MachineEligibility.Eligible();

    public ValueTask<MachineEligibility> CheckAsync(string blockTypeId, CancellationToken cancellationToken) => ValueTask.FromResult(Answer(blockTypeId));
}

internal sealed class RecordingObserver : IMachineRunObserver
{
    public List<MachineRunCommitted> Commits { get; } = [];

    public IEnumerable<MachineEvent> Events => Commits.SelectMany(commit => commit.Events);

    public KernelCrashSwitch? Switch { get; set; }

    private int? crashAfterCommits;

    public int? CrashAfterCommits
    {
        get => crashAfterCommits;
        set
        {
            crashAfterCommits = value;
            if (value is null && Switch is { } crash)
                crash.Armed = false;
        }
    }

    public int? FailAtCommit { get; set; }

    public Exception Failure { get; set; } = new KernelCrash();

    public ValueTask CommittedAsync(MachineRunCommitted committed, CancellationToken cancellationToken)
    {
        Commits.Add(committed);
        if (CrashAfterCommits == Commits.Count && Switch is { } crash)
            crash.Armed = true;
        return FailAtCommit == Commits.Count ? throw Failure : ValueTask.CompletedTask;
    }
}

internal sealed class KernelCrash : Exception;

internal sealed class KernelCrashSwitch
{
    public bool Armed { get; set; }

    public void Check()
    {
        if (Armed)
            throw new KernelCrash();
    }
}

internal sealed class WorldPrograms(MachineWorld world) : IMachineProgramSource
{
    public Func<RunImage, MachineLinkRoot>? Root { get; set; }

    public Task<MachineLinkRoot> RootForResumeAsync(RunImage image, CancellationToken cancellationToken) =>
        Task.FromResult(Root?.Invoke(image) ?? world.Compiled.Root());
}

internal sealed class WorldLeaves(MachineWorld world, MachineProcess process, List<string> journal, KernelCrashSwitch crash) : IMachineLeafHost
{
    public int Released { get; private set; }

    public Func<InvokeLeaf, CancellationToken, Task>? BeforeLeaf { get; set; }

    public Func<InvokeLeaf, MachineInput, Task>? AfterLeaf { get; set; }

    public Func<MachineWakeDelivery, CancellationToken, Task>? BeforeDeliver { get; set; }

    public Func<MachineDue, CancellationToken, Task>? BeforeResume { get; set; }

    public Func<RunImage, CancellationToken, Task>? BeforeSleepEnds { get; set; }

    public int Runs { get; private set; }

    public async Task<MachineInput> RunAsync(MachineProgram program, RunImage image, InvokeLeaf invoke, CancellationToken cancellationToken)
    {
        crash.Check();
        Runs++;
        journal.Add($"leaf:{invoke.Node}");
        if (BeforeLeaf is { } before)
            await before(invoke, cancellationToken).ConfigureAwait(false);
        var result = await MachineReferenceDriver.RunRunnerAsync(
            world, $"The leaf '{invoke.Node}'", () => process.Runner.RunAsync(program, image, invoke, process.Services, cancellationToken)).ConfigureAwait(false);
        if (AfterLeaf is { } after)
            await after(invoke, result).ConfigureAwait(false);
        return result;
    }

    public async Task<MachineInput?> ResumeAsync(MachineProgram program, RunImage image, MachineDue due, CancellationToken cancellationToken)
    {
        crash.Check();
        journal.Add($"resume:{due}");
        if (BeforeResume is { } before)
            await before(due, cancellationToken).ConfigureAwait(false);
        return await MachineReferenceDriver.RunRunnerAsync(
            world, "The wake", () => process.Runner.ResumeAsync(program, image, due, process.Services, cancellationToken)).ConfigureAwait(false);
    }

    public async Task<MachineInput?> DeliverAsync(MachineProgram program, RunImage image, MachineWakeDelivery delivery, CancellationToken cancellationToken)
    {
        crash.Check();
        journal.Add($"deliver:{delivery.Key}");
        if (BeforeDeliver is { } before)
            await before(delivery, cancellationToken).ConfigureAwait(false);
        return await MachineReferenceDriver.RunRunnerAsync(
            world, $"The delivery of '{delivery.Key}'", () => process.Runner.DeliverAsync(program, image, delivery, process.Services, cancellationToken)).ConfigureAwait(false);
    }

    public async Task BeforeSleepEndsAsync(MachineProgram program, RunImage image, CancellationToken cancellationToken)
    {
        crash.Check();
        journal.Add("sleep-ends");
        if (BeforeSleepEnds is { } before)
            await before(image, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask ReleaseAsync(CancellationToken cancellationToken)
    {
        Released++;
        journal.Add("release");
        return ValueTask.CompletedTask;
    }
}

internal enum KernelEnd
{
    Ended,
    Migrated,
    Lost,
    Stopped,
    Stuck,
    Missing,
    NotGranted,
    Crashed,
}

internal sealed record KernelRun(KernelEnd End, MachineRunRow? Row);

internal sealed class KernelRig : IDisposable
{
    private readonly HashSet<MachineDelivery> consumed = [];
    private readonly List<MachineRunKernel> kernels = [];
    private MachineProcess? booted;

    private KernelRig(MachineWorld world)
    {
        World = world;
        Store = new FakeRunStore(Journal);
        Scheduler = new RecordingScheduler(Journal);
        Crash = new KernelCrashSwitch();
        Observer.Switch = Crash;
        Store.Crash = Crash;
        Programs = new WorldPrograms(world);
    }

    public MachineWorld World { get; }

    public List<string> Journal { get; } = [];

    public FakeRunStore Store { get; }

    public RecordingScheduler Scheduler { get; }

    public ScriptedEligibility Eligibility { get; } = new();

    public RecordingObserver Observer { get; } = new();

    public KernelCrashSwitch Crash { get; }

    public WorldPrograms Programs { get; }

    public Guid ExecutionId => World.Start.ExecutionId;

    public MachineKernelOptions Options { get; set; } = new();

    public MachineWorkflowKernel Workflow => new(World.Compiled.WorkflowId, WorkflowServices());

    public MachineStep Started { get; private set; } = null!;

    public MachineRunSnapshot? Granted { get; set; }

    public WorldLeaves? Leaves { get; private set; }

    public Func<WorldLeaves, IMachineLeafHost>? WrapLeaves { get; set; }

    public MachineProcess? Process { get; private set; }

    public static async Task<KernelRig> AdmittedAsync(MachineWorld world)
    {
        var rig = Began(world);
        await MachineRunAdmissions.AdmitAsync(
            rig.Store, rig.Started, rig.Columns, CancellationToken.None);
        return rig;
    }

    public static KernelRig Began(MachineWorld world)
    {
        var rig = new KernelRig(world);
        var booted = world.BootForStart();
        rig.booted = booted;
        rig.Started = MachineCore.Start(booted.Linked!, booted.Policy, world.Start, world.Clock.GetUtcNow());
        return rig;
    }

    public static async Task<KernelRig> HandedAsync(MachineWorld world)
    {
        var rig = Began(world);
        rig.Granted = (await rig.Workflow.StartAsync(rig.AdmissionWithItsFirstLeaf(), CancellationToken.None)).Snapshots.Single();
        return rig;
    }

    public MachineRunAdmission AdmissionWithItsFirstLeaf() => MachineRunAdmissions.Of(Started, booted!.Program, booted.Policy, Columns);

    public MachineRunColumns Columns => new(World.Start.UserId, null, WorkflowStartKind.Manual, WorkflowTraceMode.Full, true);

    public Task<MachineWorkflowActions> StartAsync() => Workflow.StartAsync(MachineRunAdmissions.Of(Started, Columns), CancellationToken.None);

    public static async Task<KernelRig> GrantedAsync(MachineWorld world)
    {
        var rig = await AdmittedAsync(world);
        await rig.GrantAsync();
        return rig;
    }

    public async Task GrantAsync() => await Workflow.ReconcileAsync(CancellationToken.None);

    public MachineWorkflowKernelServices WorkflowServices() => new(Store, World.Clock);

    public MachineRunKernel NewKernel()
    {
        var kernel = new MachineRunKernel(ExecutionId, NewKernelServices());
        kernels.Add(kernel);
        return kernel;
    }

    public void Dispose() => kernels.ForEach(kernel => kernel.Dispose());

    public MachineRunKernelServices NewKernelServices()
    {
        Process = World.BootForResume();
        Leaves = new WorldLeaves(World, Process, Journal, Crash);
        IMachineLeafHost leaves = WrapLeaves?.Invoke(Leaves) ?? Leaves;
        return new MachineRunKernelServices(Store, Process.Runner, leaves, Scheduler, Eligibility, Programs, Observer, Options);
    }

    public async Task<KernelRun> RunToEndAsync(CancellationToken hostStop = default)
    {
        var kernel = NewKernel();
        return await DriveAsync(kernel, hostStop).ConfigureAwait(false);
    }

    public async Task<KernelRun> DriveAsync(MachineRunKernel kernel, CancellationToken hostStop = default)
    {
        try
        {
            return await DriveCoreAsync(kernel, hostStop).ConfigureAwait(false);
        }
        catch (KernelCrash)
        {
            return new KernelRun(KernelEnd.Crashed, Store.Row(ExecutionId));
        }
    }

    private async Task<KernelRun> DriveCoreAsync(MachineRunKernel kernel, CancellationToken hostStop)
    {
        var granted = Granted;
        Granted = null;
        var activation = await (granted is null ? kernel.ActivateAsync(hostStop) : kernel.ActivateAsync(granted, hostStop)).ConfigureAwait(false);
        switch (activation)
        {
            case MachineRunActivation.Missing:
                return new KernelRun(KernelEnd.Missing, null);
            case MachineRunActivation.Ended ended:
                return new KernelRun(KernelEnd.Ended, ended.Row);
            case MachineRunActivation.NotGranted notGranted:
                return new KernelRun(KernelEnd.NotGranted, notGranted.Row);
            case MachineRunActivation.Lost lost:
                return new KernelRun(KernelEnd.Lost, lost.Current);
        }

        using var registration = World.Cancellation.Register(() => kernel.Cancel());
        var bootAt = World.Clock.GetUtcNow();
        var stepping = activation is MachineRunActivation.Step;
        for (var guard = 0; guard < 20000; guard++)
        {
            Crash.Check();
            if (stepping)
            {
                var step = await kernel.StepAsync(hostStop).ConfigureAwait(false);
                switch (step)
                {
                    case MachineRunStep.Continue:
                        continue;
                    case MachineRunStep.Ended ended:
                        return new KernelRun(KernelEnd.Ended, ended.Row);
                    case MachineRunStep.Migrate:
                        return new KernelRun(KernelEnd.Migrated, Store.Row(ExecutionId));
                    case MachineRunStep.Lost lost:
                        return new KernelRun(KernelEnd.Lost, lost.Current);
                    case MachineRunStep.Stopped:
                        return new KernelRun(KernelEnd.Stopped, Store.Row(ExecutionId));
                }

                stepping = false;
            }

            stepping = await SignalNextAsync(kernel, bootAt).ConfigureAwait(false);
            if (!stepping && !Advanced)
                return new KernelRun(KernelEnd.Stuck, Store.Row(ExecutionId));
        }

        throw new InvalidOperationException("The run did not end in 20000 turns of the loop.");
    }

    public bool Advanced { get; private set; }

    private async Task<bool> SignalNextAsync(MachineRunKernel kernel, DateTimeOffset bootAt)
    {
        Advanced = false;
        var now = World.Clock.GetUtcNow();
        var wake = Scheduler.Due;
        var delivery = await NextDeliveryAsync(bootAt).ConfigureAwait(false);
        if (wake is null && delivery is null)
            return false;
        Advanced = true;
        if (wake is { } due && (delivery is null || due <= delivery.Value.Delivery.At))
        {
            if (due > now)
                World.Clock.SetUtcNow(due);
            Scheduler.Fired();
            return kernel.Wake() == MachineRunSignal.StartStepping;
        }

        var (next, waiter) = delivery!.Value;
        if (next.At > now)
            World.Clock.SetUtcNow(next.At);
        consumed.Add(next);
        return kernel.Deliver(new MachineRunDelivery(next.Key, waiter.WaitSequence, next.Data, next.Variables)) == MachineRunSignal.StartStepping;
    }

    private async Task<(MachineDelivery Delivery, MachineRunWaiter Waiter)?> NextDeliveryAsync(DateTimeOffset bootAt)
    {
        var image = Store.ImageOf(ExecutionId);
        if (image.Pending is not RunImageWaiting waiting)
            return null;
        foreach (var delivery in World.Deliveries.Where(d => !consumed.Contains(d) && d.At > waiting.Since && d.At >= bootAt).OrderBy(d => d.At))
        {
            var waiters = await Store.FindWaitersAsync([delivery.Key]).ConfigureAwait(false);
            if (waiters.FirstOrDefault(w => w.ExecutionId == ExecutionId) is { } waiter)
                return (delivery, waiter);
        }

        return null;
    }
}
