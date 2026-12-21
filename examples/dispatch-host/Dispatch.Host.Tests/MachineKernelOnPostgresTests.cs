#pragma warning disable RWMACHINE001

using AwesomeAssertions;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Blocks;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Hosting.Defaults;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Kernel;
using ReeveWorkflow.Machine.Testing;

namespace Dispatch.Host.Tests;

[Collection(TwoInstanceCollection.Name), DropTestDatabases]
[Trait("Category", "Docker")]
public sealed class MachineKernelOnPostgresTests(ClusterBackends backends)
{
    private static readonly DateTimeOffset Start = new(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);

    private static readonly Guid Owner = Guid.Parse("55555555-5555-5555-5555-555555555555");

    [Fact]
    public async Task A_run_is_admitted_granted_and_driven_to_its_end_with_its_history_in_the_tables()
    {
        var world = await WorldAsync("dispatch_kernel_to_end", WorkflowMode.Parallel, waits: false);
        var id = await world.AdmitAsync();

        var actions = await world.Workflow.ReconcileAsync(CancellationToken.None);
        using var kernel = world.NewKernel(id);
        await kernel.ActivateAsync(CancellationToken.None);
        var last = await SettleAsync(kernel);

        actions.Run.Select(row => row.ExecutionId).Should().Equal(id);
        last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Completed);
        var log = await world.LogAsync(id);
        log.Status.Should().Be(WorkflowExecutionStatus.Succeeded);
        (await world.StepNodesAsync(id)).Should().Equal("a", "b", "c");
        (await world.Store.FindAsync(id))!.Row.State.Should().Be(MachineRunState.Finished);
    }

    [Fact]
    public async Task In_single_mode_a_parked_run_that_is_woken_while_another_run_holds_the_place_waits_and_then_goes_on()
    {
        var world = await WorldAsync("dispatch_kernel_single", WorkflowMode.Single, waits: true);
        var parked = await world.AdmitAsync();
        await world.Workflow.ReconcileAsync(CancellationToken.None);
        using var first = world.NewKernel(parked);
        await first.ActivateAsync(CancellationToken.None);
        (await SettleAsync(first)).Should().BeOfType<MachineRunStep.Idle>();
        var other = await world.AdmitAsync();
        await world.Workflow.ReconcileAsync(CancellationToken.None);
        using var second = world.NewKernel(other);
        await second.ActivateAsync(CancellationToken.None);
        var row = (await world.Store.FindAsync(parked))!.Row;

        first.Deliver(new MachineRunDelivery("k", row.WaitSequence)).Should().Be(MachineRunSignal.StartStepping);
        var blocked = await SettleAsync(first);

        blocked.Should().BeOfType<MachineRunStep.Idle>();
        (await world.Store.FindAsync(parked))!.Row.State.Should().Be(MachineRunState.Parked);
        var ending = await SettleAsync(second);
        ending.Should().BeOfType<MachineRunStep.Idle>("the second run parks at its own wait, which gives the place back");
        world.Clock.Advance(TimeSpan.FromMinutes(1));
        first.Wake().Should().Be(MachineRunSignal.StartStepping);

        var woken = await SettleAsync(first);

        woken.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Completed);
        (await world.LogAsync(parked)).Status.Should().Be(WorkflowExecutionStatus.Succeeded);
    }

    [Fact]
    public async Task A_kernel_dropped_after_a_commit_is_replaced_by_one_that_finishes_the_run_and_every_step_is_recorded_once()
    {
        var world = await WorldAsync("dispatch_kernel_crash", WorkflowMode.Parallel, waits: false);
        var id = await world.AdmitAsync();
        await world.Workflow.ReconcileAsync(CancellationToken.None);
        world.Observer.CrashInLeafAfterStarts = 2;
        using var dropped = world.NewKernel(id);
        await dropped.ActivateAsync(CancellationToken.None);

        var crash = () => SettleAsync(dropped);

        await crash.Should().ThrowAsync<CrashedException>();
        world.Observer.CrashInLeafAfterStarts = null;
        using var next = world.NewKernel(id);
        await next.ActivateAsync(CancellationToken.None);
        var last = await SettleAsync(next);

        last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Completed);
        (await world.StepNodesAsync(id)).Should().Equal("a", "b", "c");
        (await world.LogAsync(id)).Status.Should().Be(WorkflowExecutionStatus.Succeeded);
        world.Observer.Started.Count(started => started.Recovered).Should().Be(1);
    }

    [Fact]
    public async Task Two_kernels_that_drive_one_run_leave_it_to_the_one_that_commits_first_and_the_other_loses_it()
    {
        var world = await WorldAsync("dispatch_kernel_two", WorkflowMode.Parallel, waits: false);
        var id = await world.AdmitAsync();
        await world.Workflow.ReconcileAsync(CancellationToken.None);
        using var first = world.NewKernel(id);
        using var second = world.NewKernel(id);
        await first.ActivateAsync(CancellationToken.None);
        await second.ActivateAsync(CancellationToken.None);

        var winner = await first.StepAsync(CancellationToken.None);
        var loser = await second.StepAsync(CancellationToken.None);

        winner.Should().BeOfType<MachineRunStep.Continue>();
        loser.Should().BeOfType<MachineRunStep.Lost>().Which.Current!.Revision.Should().Be((await world.Store.FindAsync(id))!.Row.Revision);
        (await SettleAsync(first)).Should().BeOfType<MachineRunStep.Ended>();
        (await world.StepNodesAsync(id)).Should().Equal("a", "b", "c");
    }

    [Fact]
    public async Task A_run_ended_by_name_with_a_message_longer_than_the_history_holds_finishes_failed_with_the_message_cut()
    {
        var world = await WorldAsync("dispatch_kernel_long_refusal", WorkflowMode.Parallel, waits: true);
        var id = await world.AdmitAsync();
        await world.Workflow.ReconcileAsync(CancellationToken.None);
        var refusal = new string('x', 3000);
        world.DeliveryFault = new MachineStepException("machine_wait_block_changed", refusal);
        using var kernel = world.NewKernel(id);
        await kernel.ActivateAsync(CancellationToken.None);
        (await SettleAsync(kernel)).Should().BeOfType<MachineRunStep.Idle>();
        var row = (await world.Store.FindAsync(id))!.Row;
        kernel.Deliver(new MachineRunDelivery("k", row.WaitSequence)).Should().Be(MachineRunSignal.StartStepping);

        var last = await SettleAsync(kernel);

        last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Failed);
        var log = await world.LogAsync(id);
        log.Status.Should().Be(WorkflowExecutionStatus.Failed);
        log.ErrorMessage.Should().Be(refusal[..2000]);
    }

    private static async Task<MachineRunStep> SettleAsync(MachineRunKernel kernel)
    {
        for (var turn = 0; turn < 200; turn++)
        {
            var step = await kernel.StepAsync(CancellationToken.None);
            if (step is not MachineRunStep.Continue)
                return step;
        }

        throw new InvalidOperationException("The kernel kept answering Continue.");
    }

    private async Task<KernelWorld> WorldAsync(string database, WorkflowMode mode, bool waits)
    {
        var connectionString = await backends.CreateDatabaseAsync(database);
        var workflowId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var services = new ServiceCollection()
            .AddDbContext<WorkflowDbContext>(options => options.UseNpgsql(connectionString).UseWorkflowPostgreSqlSchema())
            .BuildServiceProvider();
        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
            await db.Database.MigrateAsync();
            db.Workflows.Add(new Workflow(workflowId, "kernel", null, Guid.NewGuid(), Start));
            await db.SaveChangesAsync();
            db.WorkflowVersions.Add(new WorkflowVersion(versionId, workflowId, 1, "{}", null, null, Guid.NewGuid(), Start, isPublished: true));
            await db.SaveChangesAsync();
        }

        await ExecuteAsync(connectionString, $"UPDATE automation.workflows SET mode = {(int)mode}, max_concurrent_runs = 1, max_queued_runs = 10 WHERE id = '{workflowId}'");
        await ExecuteAsync(connectionString, $"INSERT INTO automation.machine_run_budgets (workflow_id) VALUES ('{workflowId}')");
        var store = new EfMachineRunStore(services.GetRequiredService<IServiceScopeFactory>(), new NoMetrics());
        return new KernelWorld(connectionString, services, workflowId, versionId, store, waits);
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static WorkflowNodeDefinition Node(string id, string blockTypeId) =>
        new() { Id = id, BlockTypeId = blockTypeId, Config = [] };

    private static WorkflowNodeDefinition StartNode() => Node("start", WorkflowGraphHelpers.WorkflowInputBlockTypeId);

    private static WorkflowConnectionDefinition Edge(string id, string source, string target, params (string SourceOutput, string TargetInput)[] mappings) =>
        new()
        {
            Id = id,
            SourceNodeId = source,
            TargetNodeId = target,
            Mappings = JsonSerializer.SerializeToElement(mappings.ToDictionary(
                mapping => mapping.TargetInput, mapping => new { type = "direct", sourceOutputName = mapping.SourceOutput })),
        };

    private static WorkflowDefinition Graph(IEnumerable<WorkflowNodeDefinition> nodes, IEnumerable<WorkflowConnectionDefinition> edges) =>
        new() { Nodes = [.. nodes], Edges = [.. edges] };

    private static CanvasSignature Signature() =>
        new([new PortShape("Name", PortValueType.String, false)], [new PortShape("Result", PortValueType.String, false)]);

    private sealed class CrashedException : Exception;

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset now = start;

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan by) => now += by;
    }

    private sealed class NoCallees : IMachineCalleeSource
    {
        public ValueTask<MachineCallee?> LoadAsync(Guid workflowId, Guid versionId, CancellationToken cancellationToken) => ValueTask.FromResult<MachineCallee?>(null);
    }

    private sealed class Observer : IMachineRunObserver
    {
        private readonly List<NodeStarted> started = [];

        public int? CrashInLeafAfterStarts { get; set; }

        public IReadOnlyList<NodeStarted> Started => started;

        public ValueTask CommittedAsync(MachineRunCommitted committed, CancellationToken cancellationToken)
        {
            started.AddRange(committed.Events.OfType<NodeStarted>());
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Scheduler : IMachineWakeScheduler
    {
        public ValueTask SetBackstopAsync(bool armed, CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask SetWakeAsync(MachineWake? wake, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    private sealed class Eligible : IMachineRunEligibility
    {
        public ValueTask<MachineEligibility> CheckAsync(string blockTypeId, CancellationToken cancellationToken) =>
            ValueTask.FromResult<MachineEligibility>(new MachineEligibility.Eligible());
    }

    private sealed class Programs(MachineCompiledWorkflow compiled) : IMachineProgramSource
    {
        public Task<MachineLinkRoot> RootForResumeAsync(RunImage image, CancellationToken cancellationToken) =>
            Task.FromResult(new MachineLinkRoot(
                compiled.Program, compiled.Verdict, compiled.WorkflowId, compiled.OwnerId, compiled.RunPolicy,
                new Dictionary<Guid, Guid> { [compiled.WorkflowId] = compiled.Verdict.WorkflowVersionId }, new NoCallees()));
    }

    private sealed class Leaves(MachineLeafRunner runner, IServiceProvider services, Observer observer, Exception? deliveryFault) : IMachineLeafHost
    {
        public Task<MachineInput> RunAsync(MachineProgram program, RunImage image, InvokeLeaf invoke, CancellationToken cancellationToken) =>
            observer.Started.Count == observer.CrashInLeafAfterStarts ? throw new CrashedException() : runner.RunAsync(program, image, invoke, services, cancellationToken);

        public Task<MachineInput?> ResumeAsync(MachineProgram program, RunImage image, MachineDue due, CancellationToken cancellationToken) =>
            runner.ResumeAsync(program, image, due, services, cancellationToken);

        public Task<MachineInput?> DeliverAsync(MachineProgram program, RunImage image, MachineWakeDelivery delivery, CancellationToken cancellationToken) =>
            deliveryFault is { } fault ? throw fault : runner.DeliverAsync(program, image, delivery, services, cancellationToken);

        public ValueTask ReleaseAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    private sealed class KernelWorld
    {
        private readonly string connectionString;
        private readonly ServiceProvider services;
        private readonly RecordingLedger ledger = new();
        private readonly WaitPlan plan = new();
        private readonly MachineCompiledWorkflow compiled;
        private readonly RegisteredWorkflowBlocks blocks;
        private readonly WorkflowGraphExecutorOptions options;

        public KernelWorld(string connectionString, ServiceProvider services, Guid workflowId, Guid versionId, EfMachineRunStore store, bool waits)
        {
            this.connectionString = connectionString;
            this.services = services;
            Store = store;
            Clock = new ManualClock(Start);
            options = new WorkflowGraphExecutorOptions { TimeProvider = Clock };
            var standard = new ServiceCollection().AddStandardWorkflowBlocks().BuildServiceProvider().GetServices<IWorkflowBlockFactory>();
            var wait = new WaitBlock(ledger, plan, Clock);
            plan.Trigger("w", ["k"]);
            blocks = new RegisteredWorkflowBlocks(standard.Append(new RecordingBlock(ledger, true, false, "script", "Script")).Append(wait));
            var nodes = waits ? new[] { "a", "w", "b" } : ["a", "b", "c"];
            var definitions = nodes.Select(id => Node(id, id == "w" ? WaitBlock.DefaultTypeId : "script")).ToList();
            var graph = Graph(
                [StartNode(), .. definitions, Node("out", WorkflowGraphHelpers.WorkflowOutputBlockTypeId)],
                [
                    Edge("e0", "start", nodes[0], ("Name", "In")),
                    .. nodes.Skip(1).Select((id, index) => Edge($"e{index + 1}", nodes[index], id, ("Out", "In"))),
                    Edge("eo", nodes[^1], "out", ("Out", "Result")),
                ]);
            var signature = Signature();
            compiled = MachineCompiledWorkflow.Compile(graph, new CatalogueBlockShapeSource(blocks), signature, null, null, workflowId, versionId);
            WorkflowId = workflowId;
            Workflow = new MachineWorkflowKernel(workflowId, new MachineWorkflowKernelServices(store, Clock));
        }

        public EfMachineRunStore Store { get; }

        public ManualClock Clock { get; }

        public Guid WorkflowId { get; }

        public MachineWorkflowKernel Workflow { get; }

        public Observer Observer { get; } = new();

        public Exception? DeliveryFault { get; set; }

        public async Task<Guid> AdmitAsync()
        {
            var id = Guid.NewGuid();
            var linked = await compiled.LinkStartAsync(MachineLinkGates.AllowAll, new MachineLinkStartChecks(blocks, options, Clock.GetUtcNow()), CancellationToken.None);
            var runner = NewRunner();
            var begin = new MachineRunStart(id, Owner, new Dictionary<string, object?> { ["Name"] = "n" }, null, null, [], null, null);
            var started = MachineCore.Start(linked, runner.PolicyFor(linked.Program), begin, Clock.GetUtcNow());
            await MachineRunAdmissions.AdmitAsync(
                Store, started, new MachineRunColumns(Owner, null, WorkflowStartKind.Manual, WorkflowTraceMode.Full, true), CancellationToken.None);
            return id;
        }

        public MachineRunKernel NewKernel(Guid id)
        {
            var runner = NewRunner();
            return new MachineRunKernel(
                id, new MachineRunKernelServices(
                    Store, runner, new Leaves(runner, new ServiceCollection().BuildServiceProvider(), Observer, DeliveryFault), new Scheduler(), new Eligible(), new Programs(compiled), Observer));
        }

        public async Task<WorkflowExecutionLog> LogAsync(Guid id)
        {
            await using var scope = services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<WorkflowDbContext>().WorkflowExecutionLogs.AsNoTracking().SingleAsync(log => log.Id == id);
        }

        public async Task<IReadOnlyList<string>> StepNodesAsync(Guid id)
        {
            await using var scope = services.CreateAsyncScope();
            var steps = await scope.ServiceProvider.GetRequiredService<WorkflowDbContext>().WorkflowExecutionSteps.AsNoTracking()
                .Where(step => step.ExecutionLogId == id).OrderBy(step => step.SortOrder).ToListAsync();
            return [.. steps.Select(step => step.NodeId)];
        }

        private MachineLeafRunner NewRunner() => new(blocks, NullLoggerFactory.Instance, NullHelperResolver.Instance, options, TimeSpan.FromSeconds(5), null, compiled.Compilation);
    }

    private sealed class NoMetrics : IWorkflowMetrics
    {
        public void RecordRunImageSize(long bytes)
        {
        }

        public void RecordExecutionStarted()
        {
        }

        public void RecordExecutionCompleted(string status, double durationSeconds, string? triggerType = null)
        {
        }

        public void RecordNodeError(string blockType, string policy, bool caught, string exceptionType)
        {
        }

        public void RecordSupersession(Guid workflowId, string mode, string outcome)
        {
        }

        public void RecordDebugSession(string outcome)
        {
        }

        public void RecordDebugPauseDuration(double durationSeconds)
        {
        }

        public void RecordSuspensionStarted(string kind)
        {
        }

        public void RecordSuspensionResolved(string kind, string outcome, double durationSeconds)
        {
        }
    }
}
