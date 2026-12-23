#pragma warning disable RWMACHINE001

using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Kernel;
using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.EntityFrameworkCore.PostgreSql.Tests;

[Collection(PostgresCollection.Name), DropTestDatabases]
[Trait("Category", "Docker")]
public sealed class MachineHostOnPostgresTests(PostgresServer server)
{
    private static readonly DateTimeOffset Start = new(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);

    private static readonly Guid Owner = Guid.Parse("66666666-6666-6666-6666-666666666666");

    private const string Definition = """
        {
          "nodes": [
            { "id": "start", "blockTypeId": "WorkflowInput", "position": { "x": 0, "y": 0 }, "configuration": {} },
            { "id": "a", "blockTypeId": "recording", "position": { "x": 240, "y": 0 }, "configuration": {} },
            { "id": "w", "blockTypeId": "wait", "position": { "x": 480, "y": 0 }, "configuration": {} },
            { "id": "b", "blockTypeId": "recording", "position": { "x": 720, "y": 0 }, "configuration": {} }
          ],
          "edges": [
            { "id": "e0", "sourceNodeId": "start", "targetNodeId": "a", "mappings": {} },
            { "id": "e1", "sourceNodeId": "a", "targetNodeId": "w", "mappings": {} },
            { "id": "e2", "sourceNodeId": "w", "targetNodeId": "b", "mappings": {} }
          ]
        }
        """;

    [Fact]
    public async Task A_host_admits_grants_parks_and_finishes_a_run_through_the_public_api()
    {
        await using var services = await HostAsync("machine_host");
        var (workflow, version) = await SeedAsync(services, Definition);
        var store = services.GetRequiredService<IMachineRunStore>();
        var compilation = services.GetRequiredService<WorkflowCompilationService>();
        var executor = services.GetWorkflowExecutorOptions();
        var clock = services.GetRequiredService<TimeProvider>();
        var runner = new MachineLeafRunner(
            services.GetRequiredService<IWorkflowBlocks>(), NullLoggerFactory.Instance, NullHelperResolver.Instance, executor,
            TimeSpan.FromSeconds(5), null, services.GetRequiredService<CompilationOptions>());
        var request = new WorkflowStartRequest(workflow.Id, version.Id, WorkflowStartKind.Manual);
        var pins = new Dictionary<Guid, Guid> { [workflow.Id] = version.Id };
        var executionId = Guid.NewGuid();

        (await MayScriptAsync(services, workflow, version, WorkflowScriptingGate.AtAdmission, workflow.Id)).Should().BeTrue();
        var compiled = await compilation.EnsureProgramAsync(version, pins, CancellationToken.None);
        var root = Root(workflow, compiled, pins);
        var start = new MachineRunStart(executionId, Owner, new Dictionary<string, object?>(), null, null, [], null, null);
        await MachineStartAdmission.AdmitArgumentsAsync(runner, root, start, request, services, CancellationToken.None);
        var validation = WorkflowNodeValidationRequest.For(version, compiled.Program!, WorkflowValidationPhase.Admission);
        var linked = await MachineLinker.LinkStartAsync(
            root, MachineLinkGates.AllowAll,
            new MachineLinkStartChecks(services.GetRequiredService<IWorkflowBlocks>(), executor, clock.GetUtcNow()),
            CancellationToken.None);
        var started = MachineCore.Start(linked, runner.PolicyFor(linked.Program), start, clock.GetUtcNow());
        await MachineRunAdmissions.AdmitAsync(
            store, started, new MachineRunColumns(Owner, null, WorkflowStartKind.Manual, WorkflowTraceMode.Full, true), CancellationToken.None);
        var actions = await new MachineWorkflowKernel(workflow.Id, new MachineWorkflowKernelServices(store, clock))
            .ReconcileAsync(CancellationToken.None);

        validation.Nodes.Select(node => node.NodeId).Should().Contain(["a", "w", "b"]);
        actions.Run.Select(row => row.ExecutionId).Should().Equal(executionId);
        actions.Audit.OfType<MachineWorkflowAudit.Granted>().Should().ContainSingle()
            .Which.From.Should().Be(MachineRunState.Admitted);

        using var first = NewKernel(services, runner, executionId);
        await first.ActivateAsync(CancellationToken.None);
        (await SettleAsync(first)).Should().BeOfType<MachineRunStep.Idle>();
        var parked = (await store.FindAsync(executionId))!.Row;
        parked.State.Should().Be(MachineRunState.Parked);

        using var second = NewKernel(services, runner, executionId);
        await second.ActivateAsync(CancellationToken.None);
        second.Deliver(new MachineRunDelivery("k", parked.WaitSequence)).Should().Be(MachineRunSignal.StartStepping);
        var last = await SettleAsync(second);

        last.Should().BeOfType<MachineRunStep.Ended>().Which.Row.Outcome.Should().Be(MachineRunOutcome.Completed);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
        (await db.WorkflowExecutionLogs.SingleAsync(log => log.Id == executionId)).Status
            .Should().Be(WorkflowExecutionStatus.Succeeded);
        (await db.WorkflowExecutionSteps.Where(step => step.ExecutionLogId == executionId)
            .OrderBy(step => step.SortOrder).Select(step => step.NodeId).ToListAsync()).Should().Equal("a", "w", "b");
    }

    [Fact]
    public async Task A_host_records_a_version_that_does_not_compile_with_the_entries_the_engine_writes()
    {
        await using var services = await HostAsync("machine_refusal");
        var (workflow, version) = await SeedAsync(services, Definition.Replace("\"recording\"", "\"nobody-has-this\""));
        var compiled = await services.GetRequiredService<WorkflowCompilationService>()
            .EnsureProgramAsync(version, null, CancellationToken.None);
        var executionId = Guid.NewGuid();
        var diagnostics = compiled.Verdict.Diagnostics.Where(found => found.RuleId == CompilationRules.BlockTypeUnknown).ToList();

        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
            var row = new WorkflowExecutionLog(executionId, null, workflow.Id, version.Id, Owner, WorkflowExecutionStatus.Running, Start);
            row.EndRefused(WorkflowFailureReasons.DidNotCompile, Start, new string('a', 3000));
            db.WorkflowExecutionLogs.Add(row);
            db.WorkflowExecutionLogEntries.AddRange(diagnostics.Select(found =>
                WorkflowStartRefusalEntries.For(executionId, found, workflow.Id, version.Id, Start)));
            await db.SaveChangesAsync();
        }

        compiled.Program.Should().BeNull();
        await using var read = services.CreateAsyncScope();
        var stored = read.ServiceProvider.GetRequiredService<WorkflowDbContext>();
        (await stored.WorkflowExecutionLogs.SingleAsync(log => log.Id == executionId)).ErrorMessage.Should().HaveLength(2000);
        (await stored.WorkflowExecutionLogEntries.Where(entry => entry.ExecutionLogId == executionId)
            .Select(entry => entry.NodeId).ToListAsync()).Should().BeEquivalentTo("a", "b");
    }

    private async Task<ServiceProvider> HostAsync(string database)
    {
        var connectionString = await server.CreateDatabaseAsync(database);
        var clock = new FixedClock(Start);
        var ledger = new RecordingLedger();
        var plan = new WaitPlan();
        plan.Trigger("w", ["k"]);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<IWorkflowBlockFactory>(new RecordingBlock(ledger, idempotent: true));
        services.AddSingleton<IWorkflowBlockFactory>(new WaitBlock(ledger, plan, clock, "wait"));
        services.AddWorkflows(workflows => workflows.ConfigureDbContext(context => context.UseNpgsql(connectionString)))
            .AddPostgreSqlSchema()
            .AddWorkflowEngine();
        var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<WorkflowDbContext>().Database.MigrateAsync();
        return provider;
    }

    private static async Task<(Workflow Workflow, WorkflowVersion Version)> SeedAsync(IServiceProvider services, string definition)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
        var workflow = new Workflow(Guid.NewGuid(), "hosted", null, Owner, Start);
        db.Workflows.Add(workflow);
        await db.SaveChangesAsync();
        var version = new WorkflowVersion(Guid.NewGuid(), workflow.Id, 1, definition, null, null, Owner, Start, isPublished: true);
        db.WorkflowVersions.Add(version);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return (workflow, await db.WorkflowVersions.AsNoTracking().SingleAsync(found => found.Id == version.Id));
    }

    private static async Task<bool> MayScriptAsync(
        IServiceProvider services, Workflow workflow, WorkflowVersion version, string reason, Guid subjectId) =>
        await WorkflowScriptingGate.PermitsAsync(
            services.GetRequiredService<IWorkflowBlocks>(), services.GetRequiredService<IWorkflowAuthorization>(),
            services.GetRequiredService<IWorkflowAuditSink>(), NullLogger.Instance, workflow, version, reason, subjectId,
            CancellationToken.None);

    private static MachineLinkRoot Root(Workflow workflow, CompiledWorkflowVersion compiled, IReadOnlyDictionary<Guid, Guid> pins) =>
        new(compiled.Program!, compiled.Verdict, workflow.Id, workflow.CreatedByUserId, new MachineCalleeRunPolicy(null, null), pins, new NoCallees());

    private static MachineRunKernel NewKernel(IServiceProvider services, MachineLeafRunner runner, Guid executionId) =>
        new(executionId, new MachineRunKernelServices(
            services.GetRequiredService<IMachineRunStore>(), runner, new Leaves(services, runner), new Scheduler(), new Eligible(),
            new Programs(services), new Observer()));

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

    private sealed class Programs(IServiceProvider services) : IMachineProgramSource
    {
        public async Task<MachineLinkRoot> RootForResumeAsync(RunImage image, CancellationToken cancellationToken)
        {
            await using var scope = services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
            var pins = image.PinnedVersions.ToDictionary(pin => pin.WorkflowId, pin => pin.VersionId);
            var (workflowId, versionId) = pins.Single();
            var workflow = await db.Workflows.AsNoTracking().SingleAsync(found => found.Id == workflowId, cancellationToken);
            var version = await db.WorkflowVersions.AsNoTracking().SingleAsync(found => found.Id == versionId, cancellationToken);
            if (!await MayScriptAsync(services, workflow, version, WorkflowScriptingGate.AtResume, image.ExecutionId))
                throw new MachineLinkException(WorkflowAbandonmentReasons.ScriptingDenied, "The owner may not script.");
            var compiled = await services.GetRequiredService<WorkflowCompilationService>()
                .EnsureProgramAsync(version, pins, cancellationToken);
            return Root(workflow, compiled, pins);
        }
    }

    private sealed class Leaves(IServiceProvider services, MachineLeafRunner runner) : IMachineLeafHost
    {
        public Task<MachineInput> RunAsync(MachineProgram program, RunImage image, InvokeLeaf invoke, CancellationToken cancellationToken) =>
            runner.RunAsync(program, image, invoke, services, cancellationToken);

        public Task<MachineInput?> ResumeAsync(MachineProgram program, RunImage image, MachineDue due, CancellationToken cancellationToken) =>
            runner.ResumeAsync(program, image, due, services, cancellationToken);

        public Task<MachineInput?> DeliverAsync(MachineProgram program, RunImage image, MachineWakeDelivery delivery, CancellationToken cancellationToken) =>
            runner.DeliverAsync(program, image, delivery, services, cancellationToken);

        public ValueTask ReleaseAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    private sealed class NoCallees : IMachineCalleeSource
    {
        public ValueTask<MachineCallee?> LoadAsync(Guid workflowId, Guid versionId, CancellationToken cancellationToken) =>
            ValueTask.FromResult<MachineCallee?>(null);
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

    private sealed class Observer : IMachineRunObserver
    {
        public ValueTask CommittedAsync(MachineRunCommitted committed, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
