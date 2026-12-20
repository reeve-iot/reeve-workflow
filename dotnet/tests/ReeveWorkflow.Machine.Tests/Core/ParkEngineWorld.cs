using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Hosting.Defaults;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.Machine.Tests.Core;

internal sealed class ParkEngineWorld : IWorkflowBlocks, IWorkflowRunScopeFactory
{
    private static readonly DateTimeOffset T0 = new(2026, 9, 24, 12, 0, 0, TimeSpan.Zero);

    private readonly IWorkflowBlocks blocks;
    private readonly ConcurrentDictionary<Guid, Workflow> workflows = new();
    private readonly ConcurrentDictionary<Guid, WorkflowVersion> versions = new();
    private readonly Store store;

    private ParkEngineWorld(IWorkflowBlocks blocks, FakeTimeProvider fake)
    {
        this.blocks = blocks;
        Fake = fake;
        Clock = new ParkingClock(fake);
        Suspensions = new ParkSuspensions(Journal, () => fake.GetUtcNow());
        store = new Store(workflows, versions);
    }

    public CapturingLogger Logs { get; } = new();

    public FakeTimeProvider Fake { get; }

    public ParkingClock Clock { get; }

    public ParkJournal Journal { get; } = new();

    public ParkRunState RunState { get; } = new();

    public ParkSuspensions Suspensions { get; }

    public WorkflowEngine Engine { get; private set; } = null!;

    public WorkflowRunResumer Resumer { get; private set; } = null!;

    public WorkflowSuspensionWaker Waker { get; private set; } = null!;

    public Guid WorkflowId { get; private set; }

    public static ParkEngineWorld Create(
        MachineCompiledWorkflow root, IWorkflowBlocks blocks, FakeTimeProvider fake, IReadOnlyCollection<string>? durableSleeps = null,
        IHelperResolver? helpers = null, CompilationOptions? compilation = null, int? runTimeoutSeconds = null, string? runRetryJson = null)
    {
        var world = new ParkEngineWorld(blocks, fake) { WorkflowId = root.WorkflowId };
        foreach (var callee in root.Callees.Values)
            world.Publish(callee, null, null);
        world.Publish(root, runTimeoutSeconds, runRetryJson);
        var settings = new WorkflowEngineSettings
        {
            ReplicaId = "replica-1", TraceMode = WorkflowTraceMode.Full, TimeProvider = world.Clock,
            DurableSleepBlockTypeIds = durableSleeps ?? [], SleepPollInterval = TimeSpan.FromHours(1),
        };
        var compiler = new WorkflowCompilationService(world, world, compilation);
        var walkOptions = WorkflowGraphExecutorOptions.For(settings).WithRetryRandomizer(() => MachineOneXRunner.JitterRandomizer);
        world.Engine = new WorkflowEngine(
            new WorkflowEngineSeams
            {
                RunScopes = world, Blocks = world, Compiler = compiler, ExecutionGate = new Gate(), Metrics = NullWorkflowMetrics.Instance,
                NodeObserver = NullWorkflowNodeObserver.Instance, RunStateStore = world.RunState, SuspensionStore = world.Suspensions,
            },
            settings, NullLoggerFactory.Instance, walkOptions: walkOptions);
        var walk = new WorkflowGraphExecutor(
            world, NullLoggerFactory.Instance, NullWorkflowMetrics.Instance, NullWorkflowNodeObserver.Instance, helpers ?? NullHelperResolver.Instance, walkOptions,
            transitions: new WorkflowTransitionRecorder(world.RunState, NullLogger.Instance, new WorkflowTransitionOptions { ReplicaId = "replica-1" }),
            sleepRunner: new WorkflowSleepRunner(world.RunState, NullLogger.Instance, new WorkflowSleepOptions
            {
                CancellationPollInterval = TimeSpan.FromHours(1), ReplicaId = "replica-1", TimeProvider = world.Clock,
            }));
        world.Resumer = new WorkflowRunResumer(
            world, walk, AlwaysRunningExecutionGate.Instance, NullWorkflowMetrics.Instance, world.Logs,
            new WorkflowResumeOptions { ReplicaId = "replica-1", TraceMode = WorkflowTraceMode.Full, TimeProvider = world.Clock },
            compiler, world.RunState, world.Suspensions, world.Engine.Coordinators);
        world.Waker = new WorkflowSuspensionWaker(
            world.Suspensions, world.Resumer, world.Logs, compiler, new WorkflowSuspensionWakeOptions { SettleFor = TimeSpan.Zero },
            helpers, world, timeProvider: world.Clock);
        return world;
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

    public async Task StartAsync(IReadOnlyDictionary<string, object?> parameters, CancellationToken cancellationToken = default)
    {
        try
        {
            await Engine.ExecuteAsync(WorkflowId, null, parameters, cancellationToken: cancellationToken).ConfigureAwait(false);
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
        await Waker.WaitForResumesAsync().WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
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
        while (!running.IsCompleted)
        {
            var changed = Clock.Changed;
            var pending = Clock.Pending();
            if (pending is { WaitPending: true, Earliest: { } due })
            {
                Clock.AdvanceTo(due);
                continue;
            }

            using var give = new CancellationTokenSource();
            var guard = Task.Delay(TimeSpan.FromSeconds(30), give.Token);
            var woken = await Task.WhenAny(running, changed, guard).ConfigureAwait(false);
            if (ReferenceEquals(woken, guard))
                throw new InvalidOperationException("The engine neither finished nor waits on a timer of the clock.");
            await give.CancelAsync().ConfigureAwait(false);
        }
    }

    public IWorkflowBlockFactory? Find(string blockTypeId) => blocks.Find(blockTypeId);

    public bool ContainsPrivilegedBlock(string? definitionJson) => false;

    public IReadOnlyCollection<IWorkflowBlockFactory> GetAll() => blocks.GetAll();

    public string Generation => blocks.Generation;

    public IWorkflowRunScope CreateScope() => new Scope(this);

    private sealed class Gate : IWorkflowExecutionGate
    {
        public bool IsExecutionSuspended => false;
    }

    private sealed class Scope(ParkEngineWorld world) : IWorkflowRunScope, IServiceProvider
    {
        public IServiceProvider Services => this;

        public IWorkflowStore Store => world.store;

        public IWorkflowRunJournal Journal => world.Journal;

        public IWorkflowAuditSink Audit { get; } = new NoAudit();

        public IWorkflowAuthorization Authorization { get; } = new Everyone();

        public object? GetService(Type serviceType) => serviceType == typeof(IWorkflowEngine) ? world.Engine : null;

        public void Dispose()
        {
        }
    }

    private sealed class NoAudit : IWorkflowAuditSink
    {
        public Task WriteAsync(WorkflowAuditEvent auditEvent, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class Everyone : IWorkflowAuthorization
    {
        public Task<bool> HasCapabilityAsync(Guid principalId, string capability, CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private sealed class Store(ConcurrentDictionary<Guid, Workflow> workflows, ConcurrentDictionary<Guid, WorkflowVersion> versions) : IWorkflowStore
    {
        public Task<Workflow?> LoadAsync(Guid workflowId, CancellationToken cancellationToken) => Task.FromResult(workflows.GetValueOrDefault(workflowId));

        public Task<WorkflowVersion?> LoadVersionAsync(Guid versionId, CancellationToken cancellationToken) => Task.FromResult(versions.GetValueOrDefault(versionId));

        public Task<(Guid VersionId, string DefinitionJson)?> LoadCurrentVersionOfAsync(Guid workflowId, CancellationToken cancellationToken) =>
            Task.FromResult(workflows.GetValueOrDefault(workflowId)?.CurrentVersion is { } current ? ((Guid, string)?)(current.Id, current.DefinitionJson) : null);
    }
}
