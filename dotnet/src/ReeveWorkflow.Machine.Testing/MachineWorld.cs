using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting.Defaults;

namespace ReeveWorkflow.Machine.Testing;

internal sealed record MachineProcess(MachineProgram Program, MachineBlockPolicy Policy, MachineLeafRunner Runner, IServiceProvider Services);

/// <summary>One experiment: a compiled workflow, the blocks that run it, the run's start, a fake clock, and the effects the blocks have in the world
/// outside the process. The block registry, the helper resolver and the service provider are factories, called again for every process and for the
/// 1.x executor, so nothing a host's block holds can cross a crash. Booting again gives a fresh process over the same clock and the same effects.</summary>
[Experimental("RWMACHINE001")]
public sealed class MachineWorld
{
    private readonly Func<IWorkflowBlocks> blocks;
    private readonly Func<IHelperResolver> helpers;
    private readonly Func<IServiceProvider> services;

    /// <summary>Creates a world.</summary>
    /// <param name="compiled">The workflow.</param>
    /// <param name="blocks">Builds the block registry of one process.</param>
    /// <param name="clock">The clock every part of the world reads; only the driver advances it.</param>
    /// <param name="start">How the run starts.</param>
    /// <param name="options">Builds the executor options from the time provider the world hands out; defaults to options with that time provider.</param>
    /// <param name="helpers">Builds the resolver of host helper namespaces of one process.</param>
    /// <param name="services">Builds the service provider of one process; defaults to a provider that holds no service.</param>
    /// <param name="ledger">The effects of the recording blocks, when the world uses them.</param>
    /// <param name="sandbox">The sandbox the leaf runner hands to blocks.</param>
    /// <param name="cancellation">The token whose cancellation stands for the caller cancelling the run: the reference driver applies <see cref="Cancel"/> and the 1.x walk is cancelled by it. A block of the world cancels the source it came from. The scenario factory must create a fresh source on every <c>Create()</c>, because a cancelled source stays cancelled.</param>
    public MachineWorld(
        MachineCompiledWorkflow compiled, Func<IWorkflowBlocks> blocks, FakeTimeProvider clock, MachineRunStart start,
        Func<TimeProvider, WorkflowGraphExecutorOptions>? options = null, Func<IHelperResolver>? helpers = null, Func<IServiceProvider>? services = null,
        RecordingLedger? ledger = null, IWorkflowBlockSandbox? sandbox = null, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(compiled);
        ArgumentNullException.ThrowIfNull(blocks);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(start);
        Compiled = compiled;
        this.blocks = blocks;
        Clock = clock;
        Start = start;
        Tracking = new TrackingTimeProvider(clock);
        Options = options?.Invoke(Tracking) ?? new WorkflowGraphExecutorOptions { TimeProvider = Tracking };
        if (!ReferenceEquals(Options.TimeProvider, Tracking))
            throw new ArgumentException("The executor options must read the time provider the world hands out.", nameof(options));
        this.helpers = helpers ?? (() => NullHelperResolver.Instance);
        this.services = services ?? (() => new NoServices());
        Ledger = ledger;
        Sandbox = sandbox;
        Cancellation = cancellation;
    }

    private MachineWorld(MachineWorld source, MachineRunStart start)
    {
        Compiled = source.Compiled;
        blocks = source.blocks;
        Clock = source.Clock;
        Tracking = source.Tracking;
        Options = source.Options;
        helpers = source.helpers;
        services = source.services;
        Ledger = source.Ledger;
        Sandbox = source.Sandbox;
        Cancellation = source.Cancellation;
        Start = start;
    }

    /// <summary>The workflow.</summary>
    public MachineCompiledWorkflow Compiled { get; }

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

    /// <summary>The same world with another start.</summary>
    public MachineWorld WithStart(MachineRunStart start)
    {
        ArgumentNullException.ThrowIfNull(start);
        return new MachineWorld(this, start);
    }

    internal IWorkflowBlocks NewBlocks() => blocks();

    internal IHelperResolver NewHelpers() => helpers();

    internal IServiceProvider NewServices() => services();

    internal MachineProcess Boot()
    {
        var program = Compiled.Lower();
        var runner = new MachineLeafRunner(NewBlocks(), NullLoggerFactory.Instance, NewHelpers(), Options, Sandbox);
        return new MachineProcess(program, runner.PolicyFor(program), runner, NewServices());
    }

    private sealed class NoServices : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }
}
