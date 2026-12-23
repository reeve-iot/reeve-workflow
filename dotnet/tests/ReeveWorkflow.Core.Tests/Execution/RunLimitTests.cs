using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Tests.TestSupport;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;
using Xunit;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;

namespace ReeveWorkflow.Core.Tests.Execution;

public sealed class RunLimitTests
{
    [Theory]
    [InlineData(5, "00:00:05")]
    [InlineData(60, "00:01:00")]
    public async Task A_container_without_a_timeout_of_its_own_is_stopped_by_the_hosts_ceiling(int ceiling, string allowed)
    {
        var blocks = new UncheckedWorkflowBlocks(
        [
            new Blocks.ForLoopBlockFactory(),
            new HostBlock("hangs", async (_, token) =>
            {
                var stopped = new TaskCompletionSource();
                using var registration = token.Register(() => stopped.TrySetCanceled(token));
                await stopped.Task.ConfigureAwait(false);
                return new Dictionary<string, object?>();
            }),
        ]);
        var loop = new WorkflowNodeDefinition
        {
            Id = "loop",
            BlockTypeId = "ForLoop",
            Config = Node("loop", "ForLoop", new { To = 1.0 }).Config,
            SubCanvases = new() { ["Body"] = Graph([StartNode(), Node("hangs", "hangs")], [Edge("e0", "start", "hangs")]) },
        };
        var compiled = MachineCompiledWorkflow.Compile(
            Graph([StartNode(), loop], [Edge("e0", "start", "loop")]), new CatalogueBlockShapeSource(blocks), Signature());

        var result = await GraphRuns.RunAsync(
            compiled, blocks,
            options: time => new WorkflowGraphExecutorOptions { TimeProvider = time, DefaultContainerTimeoutSeconds = ceiling });

        var failure = result.Failure();
        (failure.NodeId, failure.ExceptionType).Should().Be(("loop", "TimeoutRejectedException"));
        failure.Message.Should().Contain($"'{allowed}'");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    public async Task A_run_whose_retry_policy_names_no_attempts_is_tried_once(int? attempts)
    {
        var calls = 0;
        var blocks = new UncheckedWorkflowBlocks(
        [
            new HostBlock("fails", (_, _) =>
            {
                calls++;
                throw new InvalidOperationException("boom");
            }),
        ]);
        var compiled = MachineCompiledWorkflow.Compile(
            Graph([StartNode(), Node("fails", "fails")], [Edge("e0", "start", "fails")]),
            new CatalogueBlockShapeSource(blocks), Signature());
        var retry = attempts is { } named ? new WorkflowRetryPolicy { MaxAttempts = named, InitialDelayMs = 1 } : null;
        var world = new MachineWorld(
            compiled, () => blocks, new FakeTimeProvider(MachineRuns.Start),
            new MachineRunStart(MachineRuns.ExecutionId, Guid.NewGuid(), new Dictionary<string, object?>(), null, null, [], null, retry));

        var result = await new MachineReferenceDriver(world).RunAsync();

        result.Outcome.Should().BeOfType<MachineOutcome.Failed>();
        result.Events.OfType<RunStarted>().Should().ContainSingle();
        calls.Should().Be(1);
    }
}
