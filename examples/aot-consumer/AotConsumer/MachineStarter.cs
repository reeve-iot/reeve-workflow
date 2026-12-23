#pragma warning disable RWMACHINE001

using System.Text.Json;
using ReeveWorkflow.AspNetCore;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine;

namespace AotConsumer;

public sealed class FixtureExecuteStarter(
    PostgresWorkflowStore store, WorkflowCompilationService compiler, CompilationOptions compilation, IWorkflowBlocks blocks,
    ILoggerFactory loggers, IServiceProvider services) : IWorkflowExecuteStarter
{
    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        WorkflowExecuteStart start, CancellationToken cancellationToken)
    {
        var workflow = await store.LoadAsync(start.WorkflowId, cancellationToken)
            ?? throw new WorkflowNotFoundException(start.WorkflowId);
        var version = workflow.CurrentVersion!;
        var pins = new Dictionary<Guid, Guid> { [workflow.Id] = version.Id };
        var compiled = await compiler.EnsureProgramAsync(version, pins, cancellationToken);
        var options = new WorkflowGraphExecutorOptions { TimeProvider = TimeProvider.System };
        var runner = new MachineLeafRunner(
            blocks, loggers, NullHelperResolver.Instance, options, TimeSpan.FromSeconds(5), null, compilation);
        var root = new MachineLinkRoot(
            compiled.Program!, compiled.Verdict, workflow.Id, workflow.CreatedByUserId, new MachineCalleeRunPolicy(null, null),
            pins, new NoCallees());
        var run = new MachineRunStart(
            Guid.NewGuid(), root.OwnerId, start.InputParameters ?? new Dictionary<string, object?>(), null, null, [], null, null);

        var log = new WorkflowExecutionLog(
            run.ExecutionId, null, workflow.Id, version.Id, null, WorkflowExecutionStatus.Running, DateTimeOffset.UtcNow);
        await store.OpenRunAsync(log, cancellationToken);
        var outputs = await DriveAsync(runner, root, run, options, cancellationToken);
        log.Complete(
            WorkflowExecutionStatus.Succeeded, DateTimeOffset.UtcNow,
            outputsJson: JsonSerializer.Serialize(outputs, FixtureWebJsonContext.Default.DictionaryStringJsonElement));
        await store.SaveRunAsync(log, cancellationToken);
        return outputs.ToDictionary(pair => pair.Key, pair => (object?)pair.Value, StringComparer.Ordinal);
    }

    private async Task<Dictionary<string, JsonElement>> DriveAsync(
        MachineLeafRunner runner, MachineLinkRoot root, MachineRunStart run, WorkflowGraphExecutorOptions options,
        CancellationToken cancellationToken)
    {
        var linked = await MachineLinker.LinkStartAsync(
            root, new OpenGate(), new MachineLinkStartChecks(blocks, options, DateTimeOffset.UtcNow), cancellationToken);
        var policy = runner.PolicyFor(linked.Program);
        var image = MachineCore.Start(linked, policy, run, DateTimeOffset.UtcNow).Image;

        while (true)
        {
            switch (MachineCore.Decide(linked.Program, policy, image, DateTimeOffset.UtcNow))
            {
                case Finished { Outcome: MachineOutcome.Completed completed }:
                    return new Dictionary<string, JsonElement>(completed.Outputs, StringComparer.Ordinal);
                case InvokeLeaf invoke:
                    image = MachineCore.Apply(linked.Program, policy, image, new LeafStarted(invoke.Node), DateTimeOffset.UtcNow).Image;
                    var answer = await runner.RunAsync(linked.Program, image, invoke, services, cancellationToken);
                    image = MachineCore.Apply(linked.Program, policy, image, answer, DateTimeOffset.UtcNow).Image;
                    break;
                case Advance advance:
                    image = MachineCore.Apply(linked.Program, policy, image, advance.Input, DateTimeOffset.UtcNow).Image;
                    break;
                case var other:
                    throw new InvalidOperationException($"The fixture does not handle {other}.");
            }
        }
    }

    private sealed class OpenGate : ILinkGate
    {
        public ValueTask<MachineLinkVerdict> DecideAsync(MachineLinkGateRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult(MachineLinkVerdict.Allowed);
    }

    private sealed class NoCallees : IMachineCalleeSource
    {
        public ValueTask<MachineCallee?> LoadAsync(Guid workflowId, Guid versionId, CancellationToken cancellationToken) =>
            ValueTask.FromResult<MachineCallee?>(null);
    }
}
