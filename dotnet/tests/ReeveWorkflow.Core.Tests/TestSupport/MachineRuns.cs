using Microsoft.Extensions.Time.Testing;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.Core.Tests.TestSupport;

internal static class MachineRuns
{
    public static readonly Guid ExecutionId = Guid.Parse("5e1f0000-0000-0000-0000-000000000001");

    public static readonly DateTimeOffset Start = new(2026, 12, 17, 10, 30, 0, TimeSpan.Zero);

    public static MachineCompiledWorkflow Pinned(WorkflowProgram program, CompilationOptions? compilation = null) =>
        new(program,
            new CompilationVerdict(
                Guid.Parse("22222222-2222-2222-2222-222222222222"), "digest", "dependencies", true, [], [],
                DependencyFingerprint.CompilerVersion, DateTimeOffset.UnixEpoch),
            Guid.Parse("11111111-1111-1111-1111-111111111111"), CanvasSignature.Empty)
        { Compilation = compilation };

    public static Task<MachineDriveResult> RunAsync(
        MachineCompiledWorkflow compiled, IWorkflowBlocks blocks, IHelperResolver? helpers = null,
        IReadOnlyDictionary<string, object?>? parameters = null, bool retryOnlyIdempotentBlocks = true,
        int? defaultContainerTimeoutSeconds = null, IServiceProvider? services = null)
    {
        var world = new MachineWorld(
            compiled, () => blocks, new FakeTimeProvider(Start),
            new MachineRunStart(ExecutionId, Guid.Parse("44444444-4444-4444-4444-444444444444"), parameters ?? new Dictionary<string, object?>(), null, null, [], null, null),
            time => new WorkflowGraphExecutorOptions
            {
                TimeProvider = time,
                RetryOnlyIdempotentBlocks = retryOnlyIdempotentBlocks,
                DefaultContainerTimeoutSeconds = defaultContainerTimeoutSeconds,
            },
            helpers is null ? null : () => helpers,
            services is null ? null : () => services);
        return new MachineReferenceDriver(world).RunAsync();
    }

    public static IReadOnlyList<NodeFinished> Steps(this MachineDriveResult result, string nodeId) =>
        result.Events.OfType<NodeFinished>().Where(step => step.Node.ToString() == nodeId).ToList();

    public static NodeFinished Step(this MachineDriveResult result, string nodeId) => result.Steps(nodeId).Single();

    public static MachineFailure Failure(this MachineDriveResult result) =>
        result.Outcome is MachineOutcome.Failed failed
            ? failed.Failure
            : throw new InvalidOperationException($"The run did not fail: {result.Outcome}");
}
