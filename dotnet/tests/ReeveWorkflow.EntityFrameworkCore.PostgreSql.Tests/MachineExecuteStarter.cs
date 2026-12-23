#pragma warning disable RWMACHINE001

using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.AspNetCore;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Kernel;

namespace ReeveWorkflow.TestHosting;

internal sealed class MachineExecuteStarter(IServiceProvider services, ILogger<MachineExecuteStarter> logger) : IWorkflowExecuteStarter
{
    private static readonly TimeSpan LeafTimeout = TimeSpan.FromMinutes(1);

    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(WorkflowExecuteStart start, CancellationToken cancellationToken)
    {
        var clock = services.GetService<TimeProvider>() ?? TimeProvider.System;
        var db = services.GetRequiredService<WorkflowDbContext>();
        var workflow = await db.Workflows.AsNoTracking().SingleAsync(found => found.Id == start.WorkflowId, cancellationToken);
        var version = await db.WorkflowVersions.AsNoTracking()
            .SingleAsync(found => found.Id == workflow.CurrentVersionId, cancellationToken);
        var pins = await PinsAsync(db, workflow, version, cancellationToken);
        var executionId = Guid.NewGuid();
        var runner = Runner();

        await RefuseUnpermittedScriptsAsync(workflow, version, WorkflowScriptingGate.AtAdmission, executionId, cancellationToken);
        var compiled = await services.GetRequiredService<WorkflowCompilationService>().EnsureProgramAsync(version, pins, cancellationToken);
        if (compiled.Program is null)
            await RefuseDoesNotCompileAsync(db, compiled.Verdict, start, executionId, clock.GetUtcNow(), cancellationToken);

        await AdmitAsync(runner, Root(workflow, compiled, pins), version, start, executionId, clock, cancellationToken);
        return await DriveAsync(runner, executionId, clock, cancellationToken);
    }

    private MachineLeafRunner Runner() => new(
        services.GetRequiredService<IWorkflowBlocks>(), services.GetRequiredService<ILoggerFactory>(),
        services.GetService<IHelperResolver>() ?? NullHelperResolver.Instance, services.GetWorkflowExecutorOptions(),
        LeafTimeout, null, services.GetRequiredService<CompilationOptions>());

    private async Task AdmitAsync(
        MachineLeafRunner runner, MachineLinkRoot root, WorkflowVersion version, WorkflowExecuteStart start, Guid executionId,
        TimeProvider clock, CancellationToken cancellationToken)
    {
        var executor = services.GetWorkflowExecutorOptions();
        var run = new MachineRunStart(
            executionId, root.OwnerId, start.InputParameters ?? new Dictionary<string, object?>(), null, null, [], null, null);
        var request = new WorkflowStartRequest(root.WorkflowId, version.Id, WorkflowStartKind.Manual);
        await MachineStartAdmission.AdmitArgumentsAsync(runner, root, run, request, services, cancellationToken);
        var linked = await MachineLinker.LinkStartAsync(
            root, new OpenGate(),
            new MachineLinkStartChecks(services.GetRequiredService<IWorkflowBlocks>(), executor, clock.GetUtcNow()), cancellationToken);
        var started = MachineCore.Start(linked, runner.PolicyFor(linked.Program), run, clock.GetUtcNow());
        var store = services.GetRequiredService<IMachineRunStore>();
        await MachineRunAdmissions.AdmitAsync(
            store, started,
            new MachineRunColumns(root.OwnerId, null, WorkflowStartKind.Manual, services.GetRequiredService<WorkflowEngineOptions>().TraceMode, start.RecordLogEntries),
            cancellationToken);
        var actions = await new MachineWorkflowKernel(root.WorkflowId, new MachineWorkflowKernelServices(store, clock))
            .ReconcileAsync(cancellationToken);
        if (!actions.Run.Any(row => row.ExecutionId == executionId))
            throw new InvalidOperationException($"This host runs a run only when it is granted at once, and run {executionId} was not.");
    }

    private async Task<IReadOnlyDictionary<string, object?>> DriveAsync(
        MachineLeafRunner runner, Guid executionId, TimeProvider clock, CancellationToken cancellationToken)
    {
        var scheduler = new Scheduler();
        var observer = new Observer();
        using var kernel = new MachineRunKernel(executionId, new MachineRunKernelServices(
            services.GetRequiredService<IMachineRunStore>(), runner, new Leaves(services, runner), scheduler, new Eligible(),
            new Programs(this), observer));
        var activation = await kernel.ActivateAsync(cancellationToken);
        if (activation is not (MachineRunActivation.Step or MachineRunActivation.Idle))
            throw new InvalidOperationException($"This host does not handle the activation {activation.GetType().Name}.");

        while (true)
        {
            var step = await kernel.StepAsync(cancellationToken);
            foreach (var failure in step.Failures)
                logger.LogError(failure, "A duty after a commit of run {ExecutionId} failed.", executionId);

            switch (step)
            {
                case MachineRunStep.Continue:
                    break;
                case MachineRunStep.Ended:
                    return observer.Outputs;
                case MachineRunStep.Idle when scheduler.Wake is { } wake:
                    await WaitUntilAsync(wake.At, clock, cancellationToken);
                    kernel.Wake();
                    break;
                default:
                    throw new InvalidOperationException($"This host does not handle the step {step.GetType().Name}.");
            }
        }
    }

    private static Task WaitUntilAsync(DateTimeOffset at, TimeProvider clock, CancellationToken cancellationToken)
    {
        var left = at - clock.GetUtcNow();
        return left > TimeSpan.Zero ? Task.Delay(left, clock, cancellationToken) : Task.CompletedTask;
    }

    private static MachineLinkRoot Root(Workflow workflow, CompiledWorkflowVersion compiled, IReadOnlyDictionary<Guid, Guid> pins, IMachineCalleeSource callees) =>
        new(compiled.Program!, compiled.Verdict, workflow.Id, workflow.CreatedByUserId, new MachineCalleeRunPolicy(null, null), pins, callees);

    private MachineLinkRoot Root(Workflow workflow, CompiledWorkflowVersion compiled, IReadOnlyDictionary<Guid, Guid> pins) =>
        Root(workflow, compiled, pins, new Callees(services, pins));

    private static Task<IReadOnlyDictionary<Guid, Guid>> PinsAsync(
        WorkflowDbContext db, Workflow workflow, WorkflowVersion version, CancellationToken cancellationToken) =>
        WorkflowVersionManifestBuilder.BuildAsync(
            workflow.Id, version.Id, version.DefinitionJson,
            async (childId, token) =>
            {
                var child = await db.Workflows.AsNoTracking().Include(found => found.CurrentVersion)
                    .SingleOrDefaultAsync(found => found.Id == childId && found.CreatedByUserId == workflow.CreatedByUserId, token);
                return child?.CurrentVersion is { } current ? (current.Id, current.DefinitionJson) : null;
            },
            cancellationToken);

    private async Task RefuseUnpermittedScriptsAsync(
        Workflow workflow, WorkflowVersion version, string reason, Guid executionId, CancellationToken cancellationToken)
    {
        var permitted = await WorkflowScriptingGate.PermitsAsync(
            services.GetRequiredService<IWorkflowBlocks>(), services.GetRequiredService<IWorkflowAuthorization>(),
            services.GetRequiredService<IWorkflowAuditSink>(), NullLogger.Instance, workflow, version, reason, executionId,
            cancellationToken);
        if (!permitted)
            throw new MachineLinkException(WorkflowAbandonmentReasons.ScriptingDenied, "The owner may not script.");
    }

    private static async Task RefuseDoesNotCompileAsync(
        WorkflowDbContext db, CompilationVerdict verdict, WorkflowExecuteStart start, Guid executionId, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var refusal = new WorkflowDoesNotCompileException(verdict.Diagnostics);
        var row = new WorkflowExecutionLog(
            executionId, null, start.WorkflowId, verdict.WorkflowVersionId, start.CallerUserId, WorkflowExecutionStatus.Running, now);
        row.EndRefused(WorkflowFailureReasons.DidNotCompile, now, refusal.Message);
        db.WorkflowExecutionLogs.Add(row);
        db.WorkflowExecutionLogEntries.AddRange(verdict.Diagnostics.Select(found =>
            WorkflowStartRefusalEntries.For(executionId, found, start.WorkflowId, verdict.WorkflowVersionId, now)));
        await db.SaveChangesAsync(cancellationToken);
        throw refusal;
    }

    private sealed class OpenGate : ILinkGate
    {
        public ValueTask<MachineLinkVerdict> DecideAsync(MachineLinkGateRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult(MachineLinkVerdict.Allowed);
    }

    private sealed class Callees(IServiceProvider services, IReadOnlyDictionary<Guid, Guid> pins) : IMachineCalleeSource
    {
        public async ValueTask<MachineCallee?> LoadAsync(Guid workflowId, Guid versionId, CancellationToken cancellationToken)
        {
            var db = services.GetRequiredService<WorkflowDbContext>();
            var workflow = await db.Workflows.AsNoTracking().SingleOrDefaultAsync(found => found.Id == workflowId, cancellationToken);
            var version = await db.WorkflowVersions.AsNoTracking().SingleOrDefaultAsync(found => found.Id == versionId, cancellationToken);
            if (workflow is null || version is null)
                return null;

            var compiled = await services.GetRequiredService<WorkflowCompilationService>().EnsureProgramAsync(version, pins, cancellationToken);
            return compiled.Program is { } program
                ? new MachineCallee(program, compiled.Verdict, workflow.CreatedByUserId, new MachineCalleeRunPolicy(null, null))
                : null;
        }
    }

    private sealed class Programs(MachineExecuteStarter starter) : IMachineProgramSource
    {
        public async Task<MachineLinkRoot> RootForResumeAsync(RunImage image, CancellationToken cancellationToken)
        {
            var services = starter.Services;
            var db = services.GetRequiredService<WorkflowDbContext>();
            var pins = image.PinnedVersions.ToDictionary(pin => pin.WorkflowId, pin => pin.VersionId);
            var workflow = await db.Workflows.AsNoTracking().SingleAsync(found => found.Id == image.WorkflowId, cancellationToken);
            var version = await db.WorkflowVersions.AsNoTracking()
                .SingleAsync(found => found.Id == pins[image.WorkflowId], cancellationToken);
            await starter.RefuseUnpermittedScriptsAsync(workflow, version, WorkflowScriptingGate.AtResume, image.ExecutionId, cancellationToken);
            var compiled = await services.GetRequiredService<WorkflowCompilationService>().EnsureProgramAsync(version, pins, cancellationToken);
            return starter.Root(workflow, compiled, pins);
        }
    }

    private IServiceProvider Services => services;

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

    private sealed class Scheduler : IMachineWakeScheduler
    {
        public MachineWake? Wake { get; private set; }

        public ValueTask SetBackstopAsync(bool armed, CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask SetWakeAsync(MachineWake? wake, CancellationToken cancellationToken)
        {
            Wake = wake;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Eligible : IMachineRunEligibility
    {
        public ValueTask<MachineEligibility> CheckAsync(string blockTypeId, CancellationToken cancellationToken) =>
            ValueTask.FromResult<MachineEligibility>(new MachineEligibility.Eligible());
    }

    private sealed class Observer : IMachineRunObserver
    {
        public IReadOnlyDictionary<string, object?> Outputs { get; private set; } = new Dictionary<string, object?>();

        public ValueTask CommittedAsync(MachineRunCommitted committed, CancellationToken cancellationToken)
        {
            foreach (var finished in committed.Events.OfType<RunFinished>())
                Outputs = finished.Outputs?.ToDictionary(pair => pair.Key, pair => (object?)pair.Value, StringComparer.Ordinal)
                    ?? new Dictionary<string, object?>();

            return ValueTask.CompletedTask;
        }
    }
}
