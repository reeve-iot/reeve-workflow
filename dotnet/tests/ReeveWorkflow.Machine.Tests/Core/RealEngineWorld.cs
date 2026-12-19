using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Hosting.Defaults;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.Machine.Tests.Core;

internal sealed record RealEngineOptions
{
    public FakeTimeProvider? Clock { get; init; }

    public CompilationOptions? Compilation { get; init; }

    public IWorkflowStartArgumentValidator? Validator { get; init; }

    public Action<RealEngineWorld>? Setup { get; init; }
}

internal sealed record RealEngineRuns(IReadOnlyDictionary<string, object?>? Outputs, Exception? Failure, IReadOnlyList<MachineOneXAttempt> Runs);

internal sealed class RealEngineWorld : IWorkflowBlocks, IWorkflowRunScopeFactory
{
    private static readonly DateTimeOffset T0 = new(2026, 9, 24, 12, 0, 0, TimeSpan.Zero);

    private readonly IWorkflowBlocks blocks;
    private readonly ToggleGate gate = new();
    private readonly Store store = new();
    private readonly Journal journal = new();
    private IWorkflowEngine? engine;

    private RealEngineWorld(IWorkflowBlocks blocks) => this.blocks = blocks;

    public static async Task<RealEngineRuns> RunAsync(
        MachineCompiledWorkflow root, IWorkflowBlocks blocks, IReadOnlyDictionary<string, object?> parameters, RealEngineOptions? options = null)
    {
        options ??= new RealEngineOptions();
        var world = new RealEngineWorld(blocks);
        options.Setup?.Invoke(world);
        foreach (var workflow in root.Callees.Values.Prepend(root))
            world.Publish(workflow);
        var built = new WorkflowEngine(
            new WorkflowEngineSeams
            {
                RunScopes = world,
                Blocks = world,
                Compiler = new WorkflowCompilationService(world, world, options.Compilation),
                ExecutionGate = world.gate,
                StartArgumentValidator = options.Validator,
                Metrics = NullWorkflowMetrics.Instance,
                NodeObserver = NullWorkflowNodeObserver.Instance,
            },
            new WorkflowEngineSettings { ReplicaId = "replica-1", TraceMode = WorkflowTraceMode.Full, TimeProvider = options.Clock },
            NullLoggerFactory.Instance);
        world.engine = built;
        try
        {
            var running = built.ExecuteAsync(root.WorkflowId, null, parameters);
            for (var step = 0; options.Clock is { } clock && step < 4000 && !running.IsCompleted; step++)
            {
                clock.Advance(TimeSpan.FromMilliseconds(250));
                await Task.Yield();
            }

            var outputs = await running.ConfigureAwait(false);
            return new RealEngineRuns(outputs, null, world.journal.Attempts());
        }
        catch (Exception ex)
        {
            return new RealEngineRuns(null, ex, world.journal.Attempts());
        }
    }

    public bool SafeMode
    {
        set => gate.Suspended = value;
    }

    public void Delete(Guid workflowId) => store.Workflows.TryRemove(workflowId, out _);

    public void Unpublish(Guid workflowId)
    {
        if (store.Workflows.TryGetValue(workflowId, out var workflow))
            store.Workflows[workflowId] = new Workflow(workflowId, "wf", null, workflow.CreatedByUserId, T0);
    }

    private sealed class ToggleGate : IWorkflowExecutionGate
    {
        public bool Suspended { get; set; }

        public bool IsExecutionSuspended => Suspended;
    }

    private void Publish(MachineCompiledWorkflow workflow)
    {
        var owner = workflow.OwnerId;
        var stored = new Workflow(workflow.WorkflowId, "wf", null, owner, T0);
        stored.ConfigureConcurrency(WorkflowMode.Parallel, 4, 10, WorkflowOverflowBehavior.Drop, T0);
        var version = new WorkflowVersion(
            workflow.Verdict.WorkflowVersionId, workflow.WorkflowId, 1, workflow.Definition!.ToJson(),
            Parameters(workflow.Signature.Inputs), Parameters(workflow.Signature.Outputs), owner, T0, isPublished: true);
        stored.SetCurrentVersion(version, T0);
        store.Workflows[workflow.WorkflowId] = stored;
        store.Versions[version.Id] = version;
    }

    private static string Parameters(IReadOnlyList<PortShape> ports) =>
        JsonSerializer.Serialize(ports.Select(port => new { name = port.Name, type = port.Type.Name, isRequired = port.IsRequired }));

    public IWorkflowBlockFactory? Find(string blockTypeId) => blocks.Find(blockTypeId);

    public bool ContainsPrivilegedBlock(string? definitionJson) => false;

    public IReadOnlyCollection<IWorkflowBlockFactory> GetAll() => blocks.GetAll();

    public string Generation => blocks.Generation;

    public IWorkflowRunScope CreateScope() => new Scope(this);

    private sealed class Scope(RealEngineWorld world) : IWorkflowRunScope, IServiceProvider
    {
        public IServiceProvider Services => this;

        public IWorkflowStore Store => world.store;

        public IWorkflowRunJournal Journal => world.journal;

        public IWorkflowAuditSink Audit { get; } = new NoAudit();

        public IWorkflowAuthorization Authorization { get; } = new Everyone();

        public object? GetService(Type serviceType) => serviceType == typeof(IWorkflowEngine) ? world.engine : null;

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

    private sealed class Store : IWorkflowStore
    {
        public ConcurrentDictionary<Guid, Workflow> Workflows { get; } = new();

        public ConcurrentDictionary<Guid, WorkflowVersion> Versions { get; } = new();

        public Task<Workflow?> LoadAsync(Guid workflowId, CancellationToken cancellationToken) => Task.FromResult(Workflows.GetValueOrDefault(workflowId));

        public Task<WorkflowVersion?> LoadVersionAsync(Guid versionId, CancellationToken cancellationToken) => Task.FromResult(Versions.GetValueOrDefault(versionId));

        public Task<(Guid VersionId, string DefinitionJson)?> LoadCurrentVersionOfAsync(Guid workflowId, CancellationToken cancellationToken) =>
            Task.FromResult(Workflows.GetValueOrDefault(workflowId)?.CurrentVersion is { } current ? ((Guid, string)?)(current.Id, current.DefinitionJson) : null);
    }

    private sealed class Journal : IWorkflowRunJournal
    {
        private readonly object gate = new();
        private readonly List<WorkflowExecutionLog> opened = [];
        private readonly Dictionary<Guid, (IReadOnlyList<WorkflowExecutionLogEntry> Log, IReadOnlyList<WorkflowExecutionStep> Steps)> details = [];

        public Task OpenRunAsync(WorkflowExecutionLog log, CancellationToken cancellationToken)
        {
            lock (gate)
                opened.Add(log);
            return Task.CompletedTask;
        }

        public Task<WorkflowExecutionLog?> LoadRunAsync(Guid executionLogId, CancellationToken cancellationToken)
        {
            lock (gate)
                return Task.FromResult(opened.FirstOrDefault(log => log.Id == executionLogId));
        }

        public Task SaveRunAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SaveRunDetailsAsync(
            Guid? executionId, bool recordLogEntries, IReadOnlyList<WorkflowExecutionLogEntry> logEntries,
            IReadOnlyList<WorkflowExecutionStep> executionSteps, CancellationToken cancellationToken)
        {
            if (executionId is { } id)
            {
                lock (gate)
                    details[id] = ([.. logEntries], [.. executionSteps]);
            }

            return Task.CompletedTask;
        }

        public IReadOnlyList<MachineOneXAttempt> Attempts()
        {
            lock (gate)
            {
                return [.. opened.Where(log => log.Status != WorkflowExecutionStatus.Failed || details.ContainsKey(log.Id)).Select((log, index) =>
                    new MachineOneXAttempt(index + 1, details.TryGetValue(log.Id, out var found) ? [.. found.Steps] : [], details.TryGetValue(log.Id, out var kept) ? kept.Log : [], null, null))];
            }
        }
    }
}
