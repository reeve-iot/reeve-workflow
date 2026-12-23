using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.Blocks.Tests;

internal sealed class MachineRunFailedException(MachineFailure failure) : Exception(failure.Message)
{
    public MachineFailure Failure { get; } = failure;
}

internal sealed record MachineRun(MachineOutcome Outcome, IReadOnlyList<MachineEvent> Events)
{
    private static readonly MachineHistoryOptions History = new(MachineGraph.UserId, null, WorkflowStartKind.Manual, WorkflowTraceMode.Full, true);

    public IReadOnlyList<WorkflowExecutionStep> Steps => Project().Batch.Steps.ToList();

    public IReadOnlyList<WorkflowExecutionLogEntry> Logs => Project().Batch.Entries.ToList();

    public Dictionary<string, IReadOnlyDictionary<string, object?>> Outputs => Events.OfType<NodeFinished>()
        .Where(node => node.Outputs is not null)
        .GroupBy(node => node.Node.NodeId)
        .ToDictionary(
            group => group.Key,
            group => (IReadOnlyDictionary<string, object?>)group.Last().Outputs!.ToDictionary(
                output => output.Key, output => WorkflowGraphHelpers.JsonToValue(output.Value)));

    public MachineRun Completed() => Outcome is MachineOutcome.Failed failed ? throw new MachineRunFailedException(failed.Failure) : this;

    private MachineHistoryResult Project() => MachineHistoryProjection.Project(Events, MachineHistoryCursor.Initial, History);
}

internal static class MachineGraph
{
    public static readonly Guid UserId = Guid.Parse("44444444-4444-4444-4444-444444444444");

    public static Task<MachineRun> RunAsync(
        WorkflowDefinition definition, IWorkflowBlocks blocks, IServiceProvider? services = null, Guid? workflowId = null,
        CancellationToken cancellation = default) =>
        RunAsync(
            MachineCompiledWorkflow.Compile(definition, new CatalogueBlockShapeSource(blocks), CanvasSignature.Empty, workflowId: workflowId),
            blocks, services, cancellation);

    public static async Task<MachineRun> RunAsync(
        MachineCompiledWorkflow compiled, IWorkflowBlocks blocks, IServiceProvider? services = null, CancellationToken cancellation = default)
    {
        var start = new MachineRunStart(Guid.NewGuid(), UserId, new Dictionary<string, object?>(), null, null, [], null, null);
        var world = new MachineWorld(
            compiled, () => blocks, new FakeTimeProvider(), start, services: services is null ? null : () => services,
            cancellation: cancellation, leafMode: MachineLeafMode.Awaited);
        var result = await new MachineReferenceDriver(world).RunAsync(cancellationToken: CancellationToken.None);
        return new MachineRun(result.Outcome, result.Events);
    }
}
