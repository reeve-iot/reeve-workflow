using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine;

namespace AotConsumer;

public sealed class FixtureClock : TimeProvider
{
    private TimeSpan ahead;

    public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + ahead;

    public void AdvanceTo(DateTimeOffset instant)
    {
        var left = instant - GetUtcNow();
        if (left > TimeSpan.Zero)
            ahead += left;
    }
}

public sealed class FixtureDriver(
    PostgresWorkflowStore store, WorkflowCompilationService compiler, CompilationOptions compilation, IWorkflowBlocks blocks,
    ILoggerFactory loggers, IServiceProvider services, FixtureClock clock)
{
    public async Task<MachineOutcome> RunAsync(
        Workflow workflow, Guid executionId, IReadOnlyDictionary<string, object?> parameters, CancellationToken cancellationToken)
    {
        var version = workflow.CurrentVersion!;
        var pins = await WorkflowVersionManifestBuilder.BuildAsync(
            workflow.Id, version.Id, version.DefinitionJson, store.LoadCurrentVersionOfAsync, cancellationToken);
        var compiled = await compiler.EnsureProgramAsync(version, pins, cancellationToken);
        var program = compiled.Program
            ?? throw new InvalidOperationException(string.Join("; ", compiled.Verdict.Diagnostics.Select(found => found.Message)));
        var options = new WorkflowGraphExecutorOptions { TimeProvider = clock };
        var runner = new MachineLeafRunner(
            blocks, loggers, NullHelperResolver.Instance, options, TimeSpan.FromSeconds(5), null, compilation);
        var root = new MachineLinkRoot(
            program, compiled.Verdict, workflow.Id, workflow.CreatedByUserId, new MachineCalleeRunPolicy(null, null), pins,
            new Callees(store, compiler, pins));
        var run = new MachineRunStart(executionId, root.OwnerId, parameters, null, null, [], null, null);
        var linked = await MachineLinker.LinkStartAsync(
            root, new OpenGate(), new MachineLinkStartChecks(blocks, options, clock.GetUtcNow()), cancellationToken);
        return await DriveAsync(runner, linked, run, cancellationToken);
    }

    private async Task<MachineOutcome> DriveAsync(
        MachineLeafRunner runner, MachineLinkedStart linked, MachineRunStart run, CancellationToken cancellationToken)
    {
        var program = linked.Program;
        var policy = runner.PolicyFor(program);
        var image = MachineCore.Start(linked, policy, run, clock.GetUtcNow()).Image;

        void Apply(MachineInput input) => image = MachineCore.Apply(program, policy, image, input, clock.GetUtcNow()).Image;

        while (true)
        {
            switch (MachineCore.Decide(program, policy, image, clock.GetUtcNow()))
            {
                case Finished finished:
                    return finished.Outcome;
                case InvokeLeaf invoke:
                    Apply(new LeafStarted(invoke.Node));
                    Apply(await runner.RunAsync(program, image, invoke, services, cancellationToken));
                    break;
                case Advance advance:
                    Apply(advance.Input);
                    break;
                case ResumeLeaf resume:
                    Apply(Answered(await runner.ResumeAsync(program, image, resume.Due, services, cancellationToken)));
                    break;
                case Wait { Spec: RunImageWaitTrigger }:
                    var delivery = new MachineWakeDelivery(DoorBlockFactory.Key, new Dictionary<string, object?> { ["opened"] = "front" });
                    Apply(Answered(await runner.DeliverAsync(program, image, delivery, services, cancellationToken)));
                    break;
                case Wait { WakeAt: { } wakeAt }:
                    clock.AdvanceTo(wakeAt);
                    break;
                case var other:
                    throw new InvalidOperationException($"The fixture does not handle {other}.");
            }
        }
    }

    private static MachineInput Answered(MachineInput? input) =>
        input ?? throw new InvalidOperationException("The wait was not answered.");

    private sealed class OpenGate : ILinkGate
    {
        public ValueTask<MachineLinkVerdict> DecideAsync(MachineLinkGateRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult(MachineLinkVerdict.Allowed);
    }

    private sealed class Callees(
        PostgresWorkflowStore store, WorkflowCompilationService compiler, IReadOnlyDictionary<Guid, Guid> pins) : IMachineCalleeSource
    {
        public async ValueTask<MachineCallee?> LoadAsync(Guid workflowId, Guid versionId, CancellationToken cancellationToken)
        {
            if (await store.LoadAsync(workflowId, cancellationToken) is not { CurrentVersion: { } version } workflow || version.Id != versionId)
                return null;
            var compiled = await compiler.EnsureProgramAsync(version, pins, cancellationToken);
            return compiled.Program is { } program
                ? new MachineCallee(program, compiled.Verdict, workflow.CreatedByUserId, new MachineCalleeRunPolicy(null, null))
                : null;
        }
    }
}
