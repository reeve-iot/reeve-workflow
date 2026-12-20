using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class WaitSpikeTests
{
    private static MachineOneXEngine Park(WaitWorld world, int? runTimeoutSeconds = null) =>
        MachineOneXEngine.Create(world.World.Root, world.World.World.NewBlocks(), world.World.World.Tracking, runTimeoutSeconds: runTimeoutSeconds);

    private static readonly IReadOnlyDictionary<string, object?> Parameters = new Dictionary<string, object?> { ["Name"] = "n" };

    [Fact]
    public async Task A_run_parked_on_a_trigger_wait_resumes_through_the_resumer_and_both_segments_are_readable()
    {
        var world = WaitWorlds.Chain(["a", "w", "b"], id => id == "w", (plan, _) => plan.Trigger("w", ["k"]));
        var engine = Park(world);

        await engine.StartAsync(Parameters);

        engine.Failure.Should().BeNull();
        var run = engine.Journal.Opened.Single();
        engine.Suspensions.Rows.Should().ContainSingle().Which.Kind.Should().Be(WorkflowSuspensionKind.WaitForTrigger);
        world.Clock.Advance(TimeSpan.FromMinutes(10));
        var moved = await engine.WakeAsync(new WorkflowSuspensionWake
        {
            Reason = WorkflowSuspensionWakeReasons.Trigger, ExecutionLogId = run.Id, Data = new Dictionary<string, object?> { ["data"] = "payload" },
        });

        moved.Should().Be(1, string.Join("\n", engine.Logs.Lines));
        engine.Suspensions.Resolved.Should().ContainSingle().Which.OutcomeJson.Should().Contain("satisfied").And.Contain("payload");
        engine.Journal.Opened.Single().Status.Should().Be(WorkflowExecutionStatus.Succeeded, engine.Describe());
        var segments = engine.Journal.DetailsOf(run.Id);
        segments.Select(segment => string.Join(",", segment.Steps.Select(step => step.NodeId))).Should().Equal("a,w", "b");
        world.State.CallsOf("a").Should().Be(1);
        world.State.CallsOf("b").Should().Be(1);
    }

    [Fact]
    public async Task A_run_parked_inside_a_container_body_resumes_through_the_resumer_each_time()
    {
        var world = WaitPrograms.ForLoop(2, (plan, _) => plan.Trigger("w", ["k"]));
        var engine = Park(world);

        await engine.StartAsync(Parameters);

        engine.Failure.Should().BeNull(string.Join("\n", engine.Logs.Lines));
        var run = engine.Journal.Opened.Single();
        engine.Suspensions.Rows.Should().ContainSingle();
        world.Clock.Advance(TimeSpan.FromMinutes(1));
        (await engine.WakeAsync(new WorkflowSuspensionWake { Reason = WorkflowSuspensionWakeReasons.Trigger, ExecutionLogId = run.Id })).Should().Be(1, string.Join("\n", engine.Logs.Lines));
        engine.Suspensions.Rows.Should().HaveCount(2, engine.Describe());
        world.Clock.Advance(TimeSpan.FromMinutes(1));
        (await engine.WakeAsync(new WorkflowSuspensionWake { Reason = WorkflowSuspensionWakeReasons.Trigger, ExecutionLogId = run.Id })).Should().Be(1, string.Join("\n", engine.Logs.Lines));

        engine.Journal.Opened.Single().Status.Should().Be(WorkflowExecutionStatus.Succeeded, engine.Describe());
        engine.Journal.DetailsOf(run.Id).Should().HaveCount(3);
    }

    [Fact]
    public async Task A_timeout_resolves_through_the_waker_pass_and_the_outcome_json_is_the_one_the_resume_store_captured()
    {
        var world = WaitWorlds.Chain(["a", "w", "b"], id => id == "w", (plan, _) => plan.Trigger("w", ["k"], TimeSpan.FromSeconds(60)));
        var engine = Park(world);
        await engine.StartAsync(Parameters);
        engine.Suspensions.Rows.Single().TimeoutAtUtc.Should().Be(CoreWorld.Start.AddSeconds(60));

        world.Clock.Advance(TimeSpan.FromSeconds(61));
        var moved = await engine.PassAsync();

        moved.Should().Be(1, string.Join("\n", engine.Logs.Lines));
        engine.Suspensions.Resolved.Single().OutcomeJson.Should().Contain("timed_out").And.Contain("timeout");
        engine.Journal.Opened.Single().Status.Should().Be(WorkflowExecutionStatus.Succeeded, engine.Describe());
    }

    [Fact]
    public async Task The_resumed_segment_gets_a_fresh_run_timeout_and_the_park_does_not_count_against_the_first()
    {
        var world = WaitWorlds.Chain(["a", "w", "b"], id => id == "w", (plan, _) => plan.Trigger("w", ["k"]));
        var engine = Park(world, runTimeoutSeconds: 60);
        world.State.Behaviours["b"] = async call =>
        {
            await Task.Delay(TimeSpan.FromSeconds(20), engine.Clock, call.Token).ConfigureAwait(false);
            return RecordingBlock.Default(call);
        };
        await engine.StartAsync(Parameters);
        var run = engine.Journal.Opened.Single();
        world.Clock.Advance(TimeSpan.FromHours(1));

        var waking = engine.WakeAsync(new WorkflowSuspensionWake { Reason = WorkflowSuspensionWakeReasons.Trigger, ExecutionLogId = run.Id });
        await engine.PumpAsync(waking);

        (await waking).Should().Be(1, string.Join("\n", engine.Logs.Lines));
        engine.Journal.Opened.Single().Status.Should().Be(WorkflowExecutionStatus.Succeeded, engine.Describe());
    }
}
