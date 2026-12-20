using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting.Defaults;

namespace ReeveWorkflow.Machine.Testing;

internal sealed record MachineProcess(MachineProgram Program, MachineBlockPolicy Policy, MachineLeafRunner Runner, IServiceProvider Services, MachineLinkedStart? Linked = null);

/// <summary>An event from outside the run, at the instant <paramref name="At"/> of the world's clock: a trigger or a changed dependency naming <paramref name="Key"/>, with the data it carries and, for a predicate wait, the scope variables.</summary>
[Experimental("RWMACHINE001")]
public sealed record MachineDelivery(
    DateTimeOffset At, string Key, IReadOnlyDictionary<string, object?>? Data = null, IReadOnlyDictionary<string, object?>? Variables = null);

/// <summary>How the reference driver and the 1.x walk run the blocks of a world.</summary>
[Experimental("RWMACHINE001")]
public enum MachineLeafMode
{
    /// <summary>Every leaf and the whole 1.x walk run on the harness's thread, and the fake clock moves to the next due timer whenever a run waits. A block must complete synchronously, wait on the world's time or wait on its own token.</summary>
    Pumped,

    /// <summary>A leaf is awaited normally on the thread pool and may do real asynchronous work and I/O, and the 1.x walk is awaited the same way. The fake clock never moves while a leaf runs; it moves only between steps, to the wake time of a wait. A leaf that creates a timer of the world's clock with a due time is refused, and no node or run timeout is ever fired.</summary>
    Awaited,
}

/// <summary>One experiment: a compiled workflow, the blocks that run it, the run's start, a fake clock, and the effects the blocks have in the world
/// outside the process. The block registry, the helper resolver and the service provider are factories, called again for every process and for the
/// 1.x executor, so nothing a host's block holds can cross a crash. Booting again gives a fresh process over the same clock and the same effects.</summary>
[Experimental("RWMACHINE001")]
public sealed class MachineWorld
{
    private readonly Func<IWorkflowBlocks> blocks;
    private readonly Func<IHelperResolver> helpers;
    private readonly Func<IServiceProvider> services;
    private readonly Func<TimeProvider, WorkflowGraphExecutorOptions>? optionsFactory;

    /// <summary>Creates a world.</summary>
    /// <param name="compiled">The workflow.</param>
    /// <param name="blocks">Builds the block registry of one process.</param>
    /// <param name="clock">The clock every part of the world reads; only the driver advances it.</param>
    /// <param name="start">How the run starts.</param>
    /// <param name="options">Builds the executor options from the time provider the world hands out; defaults to options with that time provider. The factory may use that provider only as the options' <c>TimeProvider</c>: in <see cref="MachineLeafMode.Awaited"/> mode a resolver that waits on it is refused on the machine and not seen on 1.x.</param>
    /// <param name="helpers">Builds the resolver of host helper namespaces of one process.</param>
    /// <param name="services">Builds the service provider of one process; defaults to a provider that holds no service.</param>
    /// <param name="ledger">The effects of the recording blocks, when the world uses them.</param>
    /// <param name="sandbox">The sandbox the leaf runner hands to blocks.</param>
    /// <param name="leafMode">How leaves run; <see cref="MachineLeafMode.Pumped"/> unless the world opts in to <see cref="MachineLeafMode.Awaited"/>. The mode never changes by itself, and a leaf is never run the other way.</param>
    /// <param name="cancellation">The token whose cancellation stands for the caller cancelling the run: the reference driver applies <see cref="Cancel"/> and the 1.x walk is cancelled by it. A block of the world cancels the source it came from. The scenario factory must create a fresh source on every <c>Create()</c>, because a cancelled source stays cancelled. Cancelling it from outside a block while a <see cref="MachineLeafMode.Awaited"/> 1.x walk runs is outside this contract, and its outcome depends on timing.</param>
    public MachineWorld(
        MachineCompiledWorkflow compiled, Func<IWorkflowBlocks> blocks, FakeTimeProvider clock, MachineRunStart start,
        Func<TimeProvider, WorkflowGraphExecutorOptions>? options = null, Func<IHelperResolver>? helpers = null, Func<IServiceProvider>? services = null,
        RecordingLedger? ledger = null, IWorkflowBlockSandbox? sandbox = null, CancellationToken cancellation = default, MachineLeafMode leafMode = MachineLeafMode.Pumped)
    {
        ArgumentNullException.ThrowIfNull(compiled);
        ArgumentNullException.ThrowIfNull(blocks);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(start);
        RefuseUndefined(leafMode);
        Compiled = compiled;
        this.blocks = blocks;
        Clock = clock;
        Start = start;
        Tracking = new TrackingTimeProvider(clock);
        optionsFactory = options;
        LeafMode = leafMode;
        Options = options?.Invoke(Tracking) ?? new WorkflowGraphExecutorOptions { TimeProvider = Tracking };
        if (!ReferenceEquals(Options.TimeProvider, Tracking))
            throw new ArgumentException("The executor options must read the time provider the world hands out.", nameof(options));
        this.helpers = helpers ?? (() => NullHelperResolver.Instance);
        this.services = services ?? (() => new NoServices());
        Ledger = ledger;
        Sandbox = sandbox;
        Cancellation = cancellation;
    }

    private MachineWorld(MachineWorld source, MachineRunStart start, MachineLeafMode leafMode, MachineCompiledWorkflow? compiled = null)
    {
        RefuseUndefined(leafMode);
        optionsFactory = source.optionsFactory;
        LeafMode = leafMode;
        Compiled = compiled ?? source.Compiled;
        blocks = source.blocks;
        Clock = source.Clock;
        Tracking = source.Tracking;
        Options = source.Options;
        helpers = source.helpers;
        services = source.services;
        Ledger = source.Ledger;
        Sandbox = source.Sandbox;
        RecheckInterval = source.RecheckInterval;
        Gate = source.Gate;
        Cancellation = source.Cancellation;
        Deliveries = source.Deliveries;
        Start = start;
    }

    /// <summary>The workflow.</summary>
    public MachineCompiledWorkflow Compiled { get; }

    /// <summary>How leaves run.</summary>
    public MachineLeafMode LeafMode { get; }

    /// <summary>The interval a recheck wait without one of its own is checked at; five seconds unless set.</summary>
    public TimeSpan RecheckInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>The gate asked once per callee when a new run is linked at start, and never when a run is resumed; <see cref="MachineLinkGates.AllowAll"/> unless set.</summary>
    public ILinkGate Gate { get; init; } = MachineLinkGates.AllowAll;

    /// <summary>The fake clock.</summary>
    public FakeTimeProvider Clock { get; }

    /// <summary>How the run starts.</summary>
    public MachineRunStart Start { get; }

    /// <summary>The executor options, reading <see cref="Time"/>.</summary>
    public WorkflowGraphExecutorOptions Options { get; }

    /// <summary>The effects of the recording blocks, when the world uses them.</summary>
    public RecordingLedger? Ledger { get; }

    /// <summary>The sandbox handed to blocks.</summary>
    public IWorkflowBlockSandbox? Sandbox { get; }

    /// <summary>The token whose cancellation stands for the caller cancelling the run.</summary>
    public CancellationToken Cancellation { get; }

    /// <summary>The time provider the processes and the 1.x executor read; it follows <see cref="Clock"/>.</summary>
    public TimeProvider Time => Tracking;

    internal TrackingTimeProvider Tracking { get; }

    /// <summary>The events from outside the run that the world delivers.</summary>
    public IReadOnlyList<MachineDelivery> Deliveries { get; private init; } = [];

    /// <summary>The same world asking <paramref name="gate"/> when a new run is linked at start.</summary>
    public MachineWorld WithGate(ILinkGate gate)
    {
        ArgumentNullException.ThrowIfNull(gate);
        return new MachineWorld(this, Start, LeafMode) { Gate = gate, Deliveries = Deliveries };
    }

    /// <summary>The same world delivering <paramref name="deliveries"/>.</summary>
    public MachineWorld WithDeliveries(IReadOnlyList<MachineDelivery> deliveries)
    {
        ArgumentNullException.ThrowIfNull(deliveries);
        return new MachineWorld(this, Start, LeafMode) { Deliveries = deliveries };
    }

    /// <summary>The same world with another start.</summary>
    public MachineWorld WithStart(MachineRunStart start)
    {
        ArgumentNullException.ThrowIfNull(start);
        return new MachineWorld(this, start, LeafMode);
    }

    /// <summary>The same world running <paramref name="compiled"/>.</summary>
    public MachineWorld WithCompiled(MachineCompiledWorkflow compiled)
    {
        ArgumentNullException.ThrowIfNull(compiled);
        return new MachineWorld(this, Start, LeafMode, compiled);
    }

    /// <summary>The same world with another leaf mode.</summary>
    public MachineWorld WithLeafMode(MachineLeafMode leafMode) => new(this, Start, leafMode);

    internal IWorkflowBlocks NewBlocks() => blocks();

    internal IHelperResolver NewHelpers() => helpers();

    internal IServiceProvider NewServices() => services();

    internal MachineProcess BootForStart()
    {
        var blocks = NewBlocks();
        var checks = new MachineLinkStartChecks(blocks, RunnerOptions(), Clock.GetUtcNow());
        var linked = Compiled.LinkStartAsync(Gate, checks, CancellationToken.None).GetAwaiter().GetResult();
        return Boot(blocks, linked.Program, linked);
    }

    internal MachineProcess BootForResume() => Boot(NewBlocks(), Compiled.Lower(), null);

    private MachineProcess Boot(IWorkflowBlocks blocks, MachineProgram program, MachineLinkedStart? linked)
    {
        if (LeafMode == MachineLeafMode.Awaited)
            MachineAwaited.RefuseSuspendingBlocks(blocks, program, contractWaitsAllowed: true);
        var runner = new MachineLeafRunner(blocks, NullLoggerFactory.Instance, NewHelpers(), RunnerOptions(), RecheckInterval, Sandbox, Compiled.Compilation);
        return new MachineProcess(program, runner.PolicyFor(program), runner, NewServices(), linked);
    }

    internal WorkflowGraphExecutorOptions ExecutorOptions() => OptionsReading(Tracking.ExecutorView, "executor");

    private WorkflowGraphExecutorOptions RunnerOptions() => LeafMode switch
    {
        MachineLeafMode.Awaited => OptionsReading(Tracking.RunnerView, "leaf runner"),
        _ => Options,
    };

    internal WorkflowGraphExecutorOptions OptionsFor(TimeProvider provider, string user)
    {
        var built = optionsFactory?.Invoke(provider) ?? new WorkflowGraphExecutorOptions { TimeProvider = provider };
        return ReferenceEquals(built.TimeProvider, provider)
            ? built
            : throw new ArgumentException($"The options factory must build options that read the time provider it is given for the {user}; a factory that caches its first result or reads another provider does not.", "options");
    }

    private WorkflowGraphExecutorOptions OptionsReading(TimeProvider view, string user) =>
        LeafMode == MachineLeafMode.Awaited ? OptionsFor(view, user) : Options;

    private static void RefuseUndefined(MachineLeafMode leafMode)
    {
        if (!Enum.IsDefined(leafMode))
            throw new ArgumentOutOfRangeException(nameof(leafMode), leafMode, "The leaf mode must be Pumped or Awaited.");
    }

    private sealed class NoServices : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }
}
