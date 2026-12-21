using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Hosting.Defaults;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine.Testing;

internal sealed record MachineOneXEngineOptions
{
    public required TrackingTimeProvider Clock { get; init; }

    public CompilationOptions? Compilation { get; init; }

    public IWorkflowStartArgumentValidator? Validator { get; init; }

    public Action<MachineOneXEngine>? Setup { get; init; }

    public RecordingLedger? Ledger { get; init; }
}

internal sealed record MachineOneXEngineRuns(
    IReadOnlyDictionary<string, object?>? Outputs, Exception? Failure, IReadOnlyList<MachineOneXAttempt> Runs, IReadOnlyList<TimeSpan> Advances);

internal sealed record MachineOneXWiring
{
    public Func<IServiceProvider>? Services { get; init; }

    public IWorkflowBlockSandbox? Sandbox { get; init; }

    public Func<TimeProvider, WorkflowGraphExecutorOptions>? Options { get; init; }

    public IWorkflowStartArgumentValidator? Validator { get; init; }

    public RecordingLedger? Ledger { get; init; }

    public bool Awaited { get; init; }

    public TimeSpan Watchdog { get; init; } = TimeSpan.FromSeconds(30);
}

internal sealed class MachineOneXEngine : IWorkflowBlocks, IWorkflowRunScopeFactory
{
    private const string LocalReplica = "replica-1";

    private static readonly DateTimeOffset T0 = new(2026, 9, 24, 12, 0, 0, TimeSpan.Zero);

    private readonly IWorkflowBlocks blocks;
    private readonly ConcurrentDictionary<Guid, Workflow> workflows = new();
    private readonly ConcurrentDictionary<Guid, WorkflowVersion> versions = new();
    private readonly Store store;
    private readonly ToggleGate gate = new();
    private readonly MachineOneXWiring wiring;

    private MachineOneXEngine(IWorkflowBlocks blocks, TrackingTimeProvider tracking, MachineOneXWiring wiring)
    {
        this.blocks = blocks;
        this.wiring = wiring;
        Tracking = tracking;
        Clock = new ParkingClock(tracking);
        Journal = new MachineOneXJournal();
        RunState = new MachineOneXRunState(() => tracking.Fake.GetUtcNow());
        Suspensions = new MachineOneXSuspensions(Journal, () => tracking.Fake.GetUtcNow());
        store = new Store(workflows, versions);
    }

    public CapturingLogger Logs { get; } = new();

    public TrackingTimeProvider Tracking { get; }

    public ParkingClock Clock { get; }

    public MachineOneXJournal Journal { get; }

    public MachineOneXRunState RunState { get; }

    public MachineOneXSuspensions Suspensions { get; }

    public WorkflowEngine Engine { get; private set; } = null!;

    public WorkflowRunResumer Resumer { get; private set; } = null!;

    public WorkflowSuspensionWaker Waker { get; private set; } = null!;

    public Guid WorkflowId { get; private set; }

    public static async Task<MachineOneXEngineRuns> RunAsync(
        MachineCompiledWorkflow root, IWorkflowBlocks blocks, IReadOnlyDictionary<string, object?> parameters, MachineOneXEngineOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var engine = Create(
            root, blocks, options.Clock, compilation: options.Compilation,
            wiring: new MachineOneXWiring { Validator = options.Validator, Ledger = options.Ledger });
        options.Setup?.Invoke(engine);
        var running = engine.Engine.ExecuteAsync(root.WorkflowId, null, parameters);
        await engine.PumpAsync(running).ConfigureAwait(false);
        var advances = engine.Clock.Advances;
        try
        {
            var outputs = await running.ConfigureAwait(false);
            return new MachineOneXEngineRuns(outputs, null, engine.Journal.Attempts(), advances);
        }
        catch (Exception ex)
        {
            return new MachineOneXEngineRuns(null, ex, engine.Journal.Attempts(), advances);
        }
    }

    public static string? RetryJsonOf(WorkflowRetryPolicy? retry)
    {
        if (retry is null)
            return null;
        var node = System.Text.Json.JsonSerializer.SerializeToNode(retry, CoreJson.Info<WorkflowRetryPolicy>(WorkflowGraphHelpers.JsonOptions))!.AsObject();
        if (retry.InitialDelayMs == 0)
            node.Remove("initialDelayMs");
        return node.ToJsonString();
    }

    public static MachineOneXEngine Create(
        MachineCompiledWorkflow root, IWorkflowBlocks blocks, TrackingTimeProvider clock, IReadOnlyCollection<string>? durableSleeps = null,
        IHelperResolver? helpers = null, CompilationOptions? compilation = null, int? runTimeoutSeconds = null, string? runRetryJson = null,
        MachineOneXWiring? wiring = null)
    {
        wiring ??= new MachineOneXWiring();
        var world = new MachineOneXEngine(blocks, clock, wiring) { WorkflowId = root.WorkflowId };
        foreach (var callee in root.Callees.Values)
            world.Publish(callee, null, null);
        world.Publish(root, runTimeoutSeconds, runRetryJson);
        var supplied = wiring.Options?.Invoke(world.Clock);
        var cap = supplied?.MaxPayloadValueBytes ?? 8 * 1024;
        var settings = new WorkflowEngineSettings
        {
            ReplicaId = LocalReplica, TraceMode = WorkflowTraceMode.Full, TimeProvider = world.Clock,
            DurableSleepBlockTypeIds = durableSleeps ?? supplied?.DurableSleepBlockTypeIds ?? [], SleepPollInterval = TimeSpan.FromHours(1),
            MaxPayloadValueBytes = cap,
        };
        var compiler = new WorkflowCompilationService(world, world, compilation);
        var walkOptions = (supplied ?? WorkflowGraphExecutorOptions.For(settings)).WithRetryRandomizer(() => MachineOneXRunner.JitterRandomizer);
        var resolver = helpers ?? NullHelperResolver.Instance;
        world.Engine = new WorkflowEngine(
            new WorkflowEngineSeams
            {
                RunScopes = world, Blocks = world, Compiler = compiler, ExecutionGate = world.gate, Metrics = NullWorkflowMetrics.Instance,
                NodeObserver = NullWorkflowNodeObserver.Instance, RunStateStore = world.RunState, SuspensionStore = world.Suspensions,
                StartArgumentValidator = wiring.Validator, HelperResolver = resolver, BlockSandbox = wiring.Sandbox,
            },
            settings, NullLoggerFactory.Instance, walkOptions: walkOptions);
        var walk = new WorkflowGraphExecutor(
            world, NullLoggerFactory.Instance, NullWorkflowMetrics.Instance, NullWorkflowNodeObserver.Instance, resolver, walkOptions,
            sandbox: wiring.Sandbox,
            transitions: new WorkflowTransitionRecorder(world.RunState, NullLogger.Instance, new WorkflowTransitionOptions { ReplicaId = LocalReplica }),
            sleepRunner: new WorkflowSleepRunner(world.RunState, NullLogger.Instance, new WorkflowSleepOptions
            {
                CancellationPollInterval = TimeSpan.FromHours(1), ReplicaId = LocalReplica, TimeProvider = new DriftingClock(world.Clock),
            }));
        world.Resumer = new WorkflowRunResumer(
            world, walk, AlwaysRunningExecutionGate.Instance, NullWorkflowMetrics.Instance, world.Logs,
            new WorkflowResumeOptions { ReplicaId = LocalReplica, TraceMode = WorkflowTraceMode.Full, TimeProvider = world.Clock, MaxPayloadValueBytes = cap },
            compiler, world.RunState, world.Suspensions, world.Engine.Coordinators);
        world.Waker = new WorkflowSuspensionWaker(
            world.Suspensions, world.Resumer, world.Logs, compiler, new WorkflowSuspensionWakeOptions
            {
                SettleFor = TimeSpan.Zero,
                ExpressionNamespaces = supplied?.ExpressionNamespaces ?? [],
                NamespaceScopeFactory = wiring.Services is { } services ? new MachineOneXScopeFactory(services) : null,
            },
            helpers, world, timeProvider: world.Clock);
        return world;
    }

    public bool SafeMode
    {
        set => gate.Suspended = value;
    }

    public void Delete(Guid workflowId) => workflows.TryRemove(workflowId, out _);

    public void ImportWarnings(Guid workflowId)
    {
        if (workflows.TryGetValue(workflowId, out var workflow))
            workflow.SetImportWarnings("[]");
    }

    public void Unpublish(Guid workflowId)
    {
        if (workflows.TryGetValue(workflowId, out var workflow))
            workflows[workflowId] = new Workflow(workflowId, "wf", null, workflow.CreatedByUserId, T0);
    }

    public void Republish(MachineCompiledWorkflow workflow) => Publish(workflow, null, null);

    private void Publish(MachineCompiledWorkflow workflow, int? runTimeoutSeconds, string? runRetryJson)
    {
        var owner = workflow.OwnerId;
        var stored = new Workflow(workflow.WorkflowId, "wf", null, owner, T0, executionTimeoutSeconds: runTimeoutSeconds, retryPolicyJson: runRetryJson);
        stored.ConfigureConcurrency(WorkflowMode.Parallel, 4, 10, WorkflowOverflowBehavior.Drop, T0);
        var version = new WorkflowVersion(
            workflow.Verdict.WorkflowVersionId, workflow.WorkflowId, 1, workflow.Definition!.ToJson(),
            Parameters(workflow.Signature.Inputs), Parameters(workflow.Signature.Outputs), owner, T0, isPublished: true);
        stored.SetCurrentVersion(version, T0);
        workflows[workflow.WorkflowId] = stored;
        versions[version.Id] = version;
    }

    private static string Parameters(IReadOnlyList<PortShape> ports) =>
        System.Text.Json.JsonSerializer.Serialize(ports.Select(port => new { name = port.Name, type = port.Type.Name, isRequired = port.IsRequired }));

    public async Task StartAsync(IReadOnlyDictionary<string, object?> parameters, CancellationToken cancellationToken = default, WorkflowFire? fire = null)
    {
        try
        {
            await Engine.ExecuteAsync(WorkflowId, fire, parameters, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Failure = ex;
        }
    }

    public Exception? Failure { get; private set; }

    public string Describe()
    {
        var lines = new List<string>(Logs.Lines);
        foreach (var run in Journal.Opened)
        {
            lines.Add($"run {run.Status}: {run.ErrorMessage}");
            foreach (var (log, steps) in Journal.DetailsOf(run.Id))
            {
                lines.AddRange(steps.Select(step => $"step {step.NodeId} {step.Status} {step.ErrorMessage}"));
                lines.AddRange(log.Select(entry => $"log {entry.NodeId} {entry.Level} {entry.Message}"));
            }
        }

        return string.Join("\n", lines);
    }

    public async Task<int> WakeAsync(WorkflowSuspensionWake wake, CancellationToken cancellationToken = default)
    {
        var taken = await Waker.WakeNowAsync(wake, cancellationToken).ConfigureAwait(false) ? 1 : 0;
        await Waker.WaitForResumesAsync().WaitAsync(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        return taken;
    }

    public async Task<int> PassAsync()
    {
        var moved = await Waker.WakeOnceAsync(CancellationToken.None).ConfigureAwait(false);
        await Waker.WaitForResumesAsync().WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        return moved;
    }

    public async Task PumpAsync(Task running)
    {
        var ledger = wiring.Ledger;
        while (!running.IsCompleted)
        {
            var timersChanged = Clock.Changed;
            var hangingChanged = ledger?.HangingChanged ?? Task.Delay(Timeout.Infinite);
            var hanging = ledger?.Hanging ?? 0;
            if (hanging > 1)
                throw new MachineDriverException(
                    MachineDriverRules.OneXMoreThanOneHang,
                    $"{hanging} blocks hang at once. The driver reads a hanging block as the engine parked on it, which holds only while one block hangs: with more, one may hang while the engine still runs another step. Hang one block per program.");
            var pending = Clock.Pending();
            if (pending.BlockTimersLive > 1)
                throw new MachineDriverException(
                    MachineDriverRules.OneXSecondWorldTimer,
                    $"{pending.BlockTimersLive} timers of the world's clock created by blocks are live at once. On the 1.x engine a block creates one world-time timer per await and awaits it at once, so a second live timer, from a parallel branch or from a deadline put on a world-time delay, cannot be told apart from the first.");
            var moves = pending.EngineWaitPending || !wiring.Awaited && (pending.BlockWaitPending || hanging > 0);
            if (moves && pending.Earliest is { } due)
            {
                if (wiring.Awaited)
                {
                    if (pending.EarliestKind == TimerKind.Deadline)
                        throw new MachineDriverException(
                            MachineDriverRules.AwaitedTimeoutNeeded,
                            $"The 1.x engine waits until {due:O}, which reaches a timeout. Awaited leaf mode never fires a timeout; run this program in pumped mode.");
                    MachineAwaited.RefuseToFireOtherTimers(Tracking, "The 1.x engine", due);
                }

                Clock.AdvanceTo(due);
                continue;
            }

            using var give = new CancellationTokenSource();
            var guard = Task.Delay(wiring.Watchdog, give.Token);
            var woken = await Task.WhenAny(running, timersChanged, hangingChanged, guard).ConfigureAwait(false);
            if (ReferenceEquals(woken, guard))
                throw new MachineDriverException(
                    MachineDriverRules.OneXStuck,
                    $"The 1.x engine neither finished nor changed a timer for {wiring.Watchdog.TotalSeconds:0.###} s of real time: no block hangs and no wait is due, so no move of the clock can be made without the risk of firing a deadline while the engine runs. A block that waits on its own cancellation token needs the world's Ledger, because without one the harness cannot see it hang.");
            await give.CancelAsync().ConfigureAwait(false);
        }
    }

    public void MoveTo(DateTimeOffset instant)
    {
        if (wiring.Awaited)
            MachineAwaited.RefuseToFireOtherTimers(Tracking, "The 1.x engine", instant);
        Clock.AdvanceTo(instant);
    }

    public IWorkflowBlockFactory? Find(string blockTypeId) => blocks.Find(blockTypeId);

    public bool ContainsPrivilegedBlock(string? definitionJson) => false;

    public IReadOnlyCollection<IWorkflowBlockFactory> GetAll() => blocks.GetAll();

    public string Generation => blocks.Generation;

    public IWorkflowRunScope CreateScope() => new Scope(this);

    private sealed class ToggleGate : IWorkflowExecutionGate
    {
        public bool Suspended { get; set; }

        public bool IsExecutionSuspended => Suspended;
    }

    private sealed class Scope(MachineOneXEngine world) : IWorkflowRunScope, IServiceProvider
    {
        private readonly IServiceProvider? inner = world.wiring.Services?.Invoke();

        public IServiceProvider Services => this;

        public IWorkflowStore Store => world.store;

        public IWorkflowRunJournal Journal { get; } = world.Journal.CreateScope();

        public IWorkflowAuditSink Audit { get; } = new NoAudit();

        public IWorkflowAuthorization Authorization { get; } = new Everyone();

        public object? GetService(Type serviceType) => serviceType == typeof(IWorkflowEngine) ? world.Engine : inner?.GetService(serviceType);

        public void Dispose()
        {
        }
    }

    private sealed class MachineOneXScopeFactory(Func<IServiceProvider> services) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new WorldScope(services());

        private sealed class WorldScope(IServiceProvider provider) : IServiceScope
        {
            public IServiceProvider ServiceProvider => provider;

            public void Dispose()
            {
            }
        }
    }

    private sealed class NoAudit : IWorkflowAuditSink
    {
        public Task WriteAsync(WorkflowAuditEvent auditEvent, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class Everyone : IWorkflowAuthorization
    {
        public Task<bool> HasCapabilityAsync(Guid principalId, string capability, CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    private sealed class Store(ConcurrentDictionary<Guid, Workflow> workflows, ConcurrentDictionary<Guid, WorkflowVersion> versions) : IWorkflowStore
    {
        public Task<Workflow?> LoadAsync(Guid workflowId, CancellationToken cancellationToken) => Task.FromResult(workflows.GetValueOrDefault(workflowId));

        public Task<WorkflowVersion?> LoadVersionAsync(Guid versionId, CancellationToken cancellationToken) => Task.FromResult(versions.GetValueOrDefault(versionId));

        public Task<(Guid VersionId, string DefinitionJson)?> LoadCurrentVersionOfAsync(Guid workflowId, CancellationToken cancellationToken) =>
            Task.FromResult(workflows.GetValueOrDefault(workflowId)?.CurrentVersion is { } current ? ((Guid, string)?)(current.Id, current.DefinitionJson) : null);
    }
}
