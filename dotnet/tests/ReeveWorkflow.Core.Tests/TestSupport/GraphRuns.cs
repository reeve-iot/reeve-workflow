using Microsoft.Extensions.Time.Testing;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.Core.Tests.TestSupport;

internal static class GraphRuns
{
    public static MachineCompiledWorkflow Unchecked(
        WorkflowDefinition graph, IWorkflowBlocks blocks, IEnumerable<WorkflowExpressionNamespace>? namespaces = null) =>
        MachineRuns.Pinned(TestPrograms.Program(graph, blocks, namespaces: namespaces));

    public static Task<MachineDriveResult> RunAsync(
        MachineCompiledWorkflow compiled, IWorkflowBlocks blocks, Func<TimeProvider, WorkflowGraphExecutorOptions>? options = null,
        IHelperResolver? helpers = null, IServiceProvider? services = null, FakeTimeProvider? clock = null,
        IReadOnlyDictionary<string, object?>? parameters = null, Guid? executionId = null, Guid? triggerId = null,
        TriggerEnvelope? envelope = null, CancellationToken cancellationToken = default,
        IWorkflowBlockSandbox? sandbox = null, IReadOnlyList<MachineDelivery>? deliveries = null)
    {
        var world = new MachineWorld(
            compiled, () => blocks, clock ?? new FakeTimeProvider(MachineRuns.Start),
            new MachineRunStart(
                executionId ?? MachineRuns.ExecutionId, Guid.Parse("44444444-4444-4444-4444-444444444444"),
                parameters ?? new Dictionary<string, object?>(), triggerId, envelope, [], null, null),
            options ?? (time => new WorkflowGraphExecutorOptions { TimeProvider = time }),
            helpers is null ? null : () => helpers,
            services is null ? null : () => services,
            sandbox: sandbox);
        return new MachineReferenceDriver(world.WithDeliveries(deliveries ?? [])).RunAsync(cancellationToken: cancellationToken);
    }
}
