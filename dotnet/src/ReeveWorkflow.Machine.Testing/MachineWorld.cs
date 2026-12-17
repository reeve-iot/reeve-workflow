using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting.Defaults;

namespace ReeveWorkflow.Machine.Testing;

/// <summary>What one process of a driver holds: a program it lowered, the policy and runner built from its blocks, and a service provider. Nothing in it survives a crash.</summary>
[Experimental("RWMACHINE001")]
public sealed record MachineProcess(MachineProgram Program, MachineBlockPolicy Policy, MachineLeafRunner Runner, IServiceProvider Services);

/// <summary>One experiment: a compiled workflow, the blocks that run it, the run's start, a fake clock, and the effects the blocks have in the world
/// outside the process. Booting it again gives a fresh process over the same clock and the same effects, which is what a crash and a resume are.</summary>
[Experimental("RWMACHINE001")]
public sealed class MachineWorld
{
    private readonly Func<IServiceProvider> services;

    /// <summary>Creates a world.</summary>
    /// <param name="compiled">The workflow.</param>
    /// <param name="blocks">The block registry the processes and the 1.x executor use.</param>
    /// <param name="clock">The clock every part of the world reads; only the driver advances it.</param>
    /// <param name="start">How the run starts.</param>
    /// <param name="options">Builds the executor options from the time provider the world hands out; defaults to options with that time provider.</param>
    /// <param name="helpers">The resolver of host helper namespaces.</param>
    /// <param name="services">Creates the service provider of one process; defaults to a provider that holds no service.</param>
    /// <param name="ledger">The effects of the recording blocks, when the world uses them.</param>
    /// <param name="stall">Answers, once a leaf has begun to run, whether it will not finish until the clock passes its timeout; defaults to the ledger's hanging nodes.</param>
    /// <param name="sandbox">The sandbox the leaf runner hands to blocks.</param>
    public MachineWorld(
        MachineCompiledWorkflow compiled, IWorkflowBlocks blocks, FakeTimeProvider clock, MachineRunStart start,
        Func<TimeProvider, WorkflowGraphExecutorOptions>? options = null, IHelperResolver? helpers = null, Func<IServiceProvider>? services = null,
        RecordingLedger? ledger = null, Func<InvokeLeaf, Task<bool>>? stall = null, IWorkflowBlockSandbox? sandbox = null)
    {
        ArgumentNullException.ThrowIfNull(compiled);
        ArgumentNullException.ThrowIfNull(blocks);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(start);
        Compiled = compiled;
        Blocks = blocks;
        Clock = clock;
        Start = start;
        Tracking = new TrackingTimeProvider(clock);
        Options = options?.Invoke(Tracking) ?? new WorkflowGraphExecutorOptions { TimeProvider = Tracking };
        if (!ReferenceEquals(Options.TimeProvider, Tracking))
            throw new ArgumentException("The executor options must read the time provider the world hands out.", nameof(options));
        Helpers = helpers ?? NullHelperResolver.Instance;
        this.services = services ?? (() => new NoServices());
        Ledger = ledger;
        Sandbox = sandbox;
        Stall = stall ?? (ledger is null ? null : ledger.Stalls);
    }

    private MachineWorld(MachineWorld source, MachineRunStart start)
    {
        Compiled = source.Compiled;
        Blocks = source.Blocks;
        Clock = source.Clock;
        Tracking = source.Tracking;
        Options = source.Options;
        Helpers = source.Helpers;
        services = source.services;
        Ledger = source.Ledger;
        Sandbox = source.Sandbox;
        Stall = source.Stall;
        Start = start;
    }

    /// <summary>The workflow.</summary>
    public MachineCompiledWorkflow Compiled { get; }

    /// <summary>The block registry.</summary>
    public IWorkflowBlocks Blocks { get; }

    /// <summary>The fake clock.</summary>
    public FakeTimeProvider Clock { get; }

    /// <summary>How the run starts.</summary>
    public MachineRunStart Start { get; }

    /// <summary>The executor options, reading <see cref="Time"/>.</summary>
    public WorkflowGraphExecutorOptions Options { get; }

    /// <summary>The host helper resolver.</summary>
    public IHelperResolver Helpers { get; }

    /// <summary>The effects of the recording blocks, when the world uses them.</summary>
    public RecordingLedger? Ledger { get; }

    /// <summary>The sandbox handed to blocks.</summary>
    public IWorkflowBlockSandbox? Sandbox { get; }

    /// <summary>Whether a leaf that has begun to run will not finish by itself.</summary>
    public Func<InvokeLeaf, Task<bool>>? Stall { get; }

    /// <summary>The time provider the processes and the 1.x executor read; it follows <see cref="Clock"/>.</summary>
    public TimeProvider Time => Tracking;

    internal TrackingTimeProvider Tracking { get; }

    /// <summary>The same world with another start.</summary>
    public MachineWorld WithStart(MachineRunStart start)
    {
        ArgumentNullException.ThrowIfNull(start);
        return new MachineWorld(this, start);
    }

    /// <summary>A fresh process: the program lowered again, a new runner and policy, and a new service provider.</summary>
    public MachineProcess Boot()
    {
        var program = Compiled.Lower();
        var runner = new MachineLeafRunner(Blocks, NullLoggerFactory.Instance, Helpers, Options, Sandbox);
        return new MachineProcess(program, runner.PolicyFor(program), runner, services());
    }

    private sealed class NoServices : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }
}
