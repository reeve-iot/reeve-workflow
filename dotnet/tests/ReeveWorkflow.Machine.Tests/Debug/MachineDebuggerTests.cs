using AwesomeAssertions;
using System.Text.Json;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Tests.Core;
using static ReeveWorkflow.Machine.Tests.Core.CallPrograms;
using static ReeveWorkflow.Machine.Tests.Core.ContainerPrograms;
using ReeveWorkflow.Machine.Testing;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;
using static ReeveWorkflow.Machine.Tests.Core.CoreWorld;

namespace ReeveWorkflow.Machine.Tests.Debug;

public sealed class MachineDebuggerTests
{
    private static MachineNodePath Path(string id) => MachineNodePath.Of(id);

    [Fact]
    public async Task A_breakpoint_holds_the_run_before_its_node_runs()
    {
        var world = Chain(["a", "b", "c"]);
        var run = new DebugRun(world, ["b"]);

        await run.RunUntilHeldOrEndedAsync();

        run.State.Status.Should().Be(MachineDebugStatus.Paused);
        run.Pause!.Node.Should().Be(Path("b"));
        run.Pause.BlockTypeId.Should().Be(ScriptBlock.Id);
        world.State.CallsOf("a").Should().Be(1);
        world.State.CallsOf("b").Should().Be(0);
        run.Outcome.Should().BeNull();
    }

    [Fact]
    public async Task Resume_runs_the_node_and_stops_at_the_next_breakpoint_or_the_end()
    {
        var world = Chain(["a", "b", "c", "d"]);
        var run = new DebugRun(world, ["a", "c"]);

        await run.RunUntilHeldOrEndedAsync();
        run.Pause!.Node.Should().Be(Path("a"));
        run.Command(MachineDebugCommand.Resume).Should().BeOfType<MachineDebugCommandResult.Applied>();
        await run.RunUntilHeldOrEndedAsync();

        run.Pause!.Node.Should().Be(Path("c"));
        world.State.CallsOf("a").Should().Be(1);
        world.State.CallsOf("b").Should().Be(1);
        world.State.CallsOf("c").Should().Be(0);

        run.Command(MachineDebugCommand.Resume);
        await run.RunUntilHeldOrEndedAsync();

        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        run.State.Status.Should().Be(MachineDebugStatus.Ended);
        world.State.CallsOf("c").Should().Be(1);
        world.State.CallsOf("d").Should().Be(1);
        run.Pauses.Select(pause => pause.Node.NodeId).Should().Equal("a", "c");
    }

    [Fact]
    public async Task Step_lets_the_node_run_and_holds_the_run_at_the_next_node_whatever_the_breakpoints()
    {
        var world = Chain(["a", "b", "c"]);
        var run = new DebugRun(world, ["a"]);

        await run.RunUntilHeldOrEndedAsync();
        run.Command(MachineDebugCommand.Step);
        await run.RunUntilHeldOrEndedAsync();

        run.Pause!.Node.Should().Be(Path("b"));
        world.State.CallsOf("a").Should().Be(1);
        world.State.CallsOf("b").Should().Be(0);

        run.Command(MachineDebugCommand.Step);
        await run.RunUntilHeldOrEndedAsync();
        run.Pause!.Node.Should().Be(Path("c"));

        run.Command(MachineDebugCommand.Step);
        await run.RunUntilHeldOrEndedAsync();
        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        world.State.CallsOf("c").Should().Be(1);
    }

    [Fact]
    public async Task Breakpoints_set_while_the_run_is_held_take_effect()
    {
        var world = Chain(["a", "b", "c"]);
        var run = new DebugRun(world, ["a"]);

        await run.RunUntilHeldOrEndedAsync();
        run.SetBreakpoints("c");
        run.Command(MachineDebugCommand.Resume);
        await run.RunUntilHeldOrEndedAsync();

        run.Pause!.Node.Should().Be(Path("c"));
        world.State.CallsOf("b").Should().Be(1);
    }

    [Fact]
    public async Task A_node_retried_by_its_policy_is_held_once_and_not_again_for_the_retry()
    {
        var world = Chain(["a", "b"], node =>
        {
            if (node.Id == "b")
                Configure(node, ("retryCount", 3), ("retryBackoffSeconds", 2));
        });
        world.State.Throw("b", call => call < 3 ? new HttpRequestException("net") : null);
        var run = new DebugRun(world, ["b"]);

        await run.RunUntilHeldOrEndedAsync();
        run.Command(MachineDebugCommand.Resume);
        await run.RunUntilHeldOrEndedAsync();

        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        world.State.CallsOf("b").Should().Be(3);
        run.Pauses.Should().ContainSingle();
    }

    [Fact]
    public async Task A_node_in_a_loop_is_held_in_each_iteration()
    {
        var world = ForLoop(CountingBody(), Config(("To", 3)));
        var run = new DebugRun(world, ["c"]);

        for (var iteration = 1; iteration <= 3; iteration++)
        {
            await run.RunUntilHeldOrEndedAsync();
            run.Pause!.Node.NodeId.Should().Be("c");
            world.State.CallsOf("c").Should().Be(iteration - 1);
            run.Command(MachineDebugCommand.Resume);
        }

        await run.RunUntilHeldOrEndedAsync();

        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        run.Pauses.Should().HaveCount(3);
        world.State.CallsOf("c").Should().Be(3);
    }

    [Fact]
    public async Task A_container_is_held_once_before_its_body_and_a_node_inside_it_is_held_too()
    {
        var world = ForLoop(CountingBody(), Config(("To", 2)));
        var run = new DebugRun(world, ["f"]);

        await run.RunUntilHeldOrEndedAsync();
        run.Pause!.Node.Should().Be(Path("f"));
        world.State.CallsOf("c").Should().Be(0);

        run.Command(MachineDebugCommand.Step);
        await run.RunUntilHeldOrEndedAsync();
        run.Pause!.Node.NodeId.Should().Be("c");
        run.Pause.Node.Segments.Should().HaveCount(2);
        world.State.CallsOf("c").Should().Be(0);
    }

    [Fact]
    public async Task A_container_is_held_once_whatever_its_body_does_when_it_is_retried()
    {
        var world = ForLoop(CountingBody(), Config(("To", 2), ("retryCount", 1), ("retryEnabled", true), ("retryBackoffSeconds", 1)));
        Throwing(world, "c", call => call == 1 ? new HttpRequestException("net") : null);
        var run = new DebugRun(world, ["f"]);

        await run.RunUntilHeldOrEndedAsync();
        run.Command(MachineDebugCommand.Resume);
        await run.RunUntilHeldOrEndedAsync();

        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        world.State.CallsOf("c").Should().Be(3);
        run.Pauses.Should().ContainSingle();
    }

    [Fact]
    public async Task A_node_inside_a_called_workflow_is_never_held_and_the_call_node_is()
    {
        var world = CallPrograms.World(Root(Call("k", A)), CalleeOf(A, Callee()));
        var run = new DebugRun(world, ["c"]);

        await run.RunUntilHeldOrEndedAsync();

        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        run.Pauses.Should().BeEmpty();
        world.State.CallsOf("c").Should().Be(1);

        var stepping = CallPrograms.World(Root(Call("k", A)), CalleeOf(A, Callee()));
        var single = new DebugRun(stepping, ["k"]);
        await single.RunUntilHeldOrEndedAsync();
        single.Pause!.Node.Should().Be(Path("k"));
        stepping.State.CallsOf("c").Should().Be(0);

        single.Command(MachineDebugCommand.Step);
        await single.RunUntilHeldOrEndedAsync();
        single.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        single.Pauses.Should().ContainSingle();
        stepping.State.CallsOf("c").Should().Be(1);
    }

    [Fact]
    public async Task The_snapshot_holds_the_outputs_of_the_nodes_that_finished_and_none_of_a_called_workflow()
    {
        var world = CallPrograms.World(Root(Call("k1", A), Call("k2", A)), CalleeOf(A, Callee()));
        var run = new DebugRun(world, ["k2"]);

        await run.RunUntilHeldOrEndedAsync();

        var snapshot = run.Pause!.Snapshot;
        snapshot.Node.Should().Be(Path("k2"));
        snapshot.Since.Should().Be(run.Pause.Since);
        snapshot.Attempt.Should().Be(1);
        snapshot.Outputs.Keys.Should().BeEquivalentTo([Path("k1")]);
        snapshot.Outputs[Path("k1")].Keys.Should().Contain("Result");
        snapshot.Outputs[Path("k1")]["Result"].GetString().Should().Be("c#1");
    }

    [Fact]
    public async Task The_snapshot_of_a_chain_holds_the_last_outputs_by_port_and_the_paused_node()
    {
        var world = Chain(["a", "b", "c"]);
        var run = new DebugRun(world, ["c"]);

        await run.RunUntilHeldOrEndedAsync();

        var snapshot = run.Pause!.Snapshot;
        snapshot.Node.Should().Be(Path("c"));
        snapshot.BlockTypeId.Should().Be(ScriptBlock.Id);
        snapshot.Outputs.Keys.Should().BeEquivalentTo([Path("a"), Path("b")]);
        snapshot.Outputs[Path("b")]["Out"].GetString().Should().Be("b(a(n))");
    }

    [Fact]
    public async Task An_unanswered_pause_abandons_the_run_after_the_orphan_timeout_and_the_node_never_runs()
    {
        var world = Chain(["a", "b"]);
        var run = new DebugRun(world, ["b"]);

        await run.RunUntilHeldOrEndedAsync();
        run.Pause!.OrphanDeadline.Should().Be(run.Pause.Since.AddSeconds(300));
        run.Pause.WakeAt.Should().Be(run.Pause.OrphanDeadline);

        run.Advance(TimeSpan.FromSeconds(299));
        await run.RunUntilHeldOrEndedAsync();
        run.State.Status.Should().Be(MachineDebugStatus.Paused);

        run.Advance(TimeSpan.FromSeconds(1));
        await run.RunUntilHeldOrEndedAsync();

        run.Outcome.Should().BeOfType<MachineOutcome.Cancelled>();
        run.State.Status.Should().Be(MachineDebugStatus.Ended);
        world.State.CallsOf("b").Should().Be(0);
    }

    [Fact]
    public async Task The_orphan_timeout_is_the_one_the_options_give()
    {
        var world = Chain(["a", "b"]);
        var run = new DebugRun(world, ["b"], options: new MachineDebugOptions { OrphanTimeout = TimeSpan.FromSeconds(30) });

        await run.RunUntilHeldOrEndedAsync();
        run.Pause!.OrphanDeadline.Should().Be(run.Pause.Since.AddSeconds(30));
        run.Advance(TimeSpan.FromSeconds(30));
        await run.RunUntilHeldOrEndedAsync();

        run.Outcome.Should().BeOfType<MachineOutcome.Cancelled>();
    }

    [Fact]
    public async Task A_step_or_resume_after_the_orphan_deadline_is_expired_but_a_kill_is_not()
    {
        var run = new DebugRun(Chain(["a", "b"]), ["b"]);

        await run.RunUntilHeldOrEndedAsync();
        run.Advance(TimeSpan.FromSeconds(300));

        run.Command(MachineDebugCommand.Resume).Should().Be(new MachineDebugCommandResult.Expired(run.Pause!.OrphanDeadline));
        run.Command(MachineDebugCommand.Step).Should().Be(new MachineDebugCommandResult.Expired(run.Pause.OrphanDeadline));
        run.Command(MachineDebugCommand.Kill).Should().BeOfType<MachineDebugCommandResult.CancelRun>();
    }

    [Fact]
    public async Task A_kill_while_held_ends_the_run_cancelled_without_running_the_node()
    {
        var world = Chain(["a", "b"]);
        var run = new DebugRun(world, ["b"]);

        await run.RunUntilHeldOrEndedAsync();
        run.Command(MachineDebugCommand.Kill).Should().BeOfType<MachineDebugCommandResult.CancelRun>();
        run.State.Status.Should().Be(MachineDebugStatus.Ended);
        await run.RunUntilHeldOrEndedAsync();

        run.Outcome.Should().BeOfType<MachineOutcome.Cancelled>();
        world.State.CallsOf("b").Should().Be(0);
    }

    [Fact]
    public void Step_and_resume_are_refused_while_the_run_is_running()
    {
        var state = MachineDebugger.Begin([]);

        MachineDebugger.Command(state, MachineDebugCommand.Step, DateTimeOffset.UnixEpoch).Should().Be(new MachineDebugCommandResult.WrongState(MachineDebugStatus.Running));
        MachineDebugger.Command(state, MachineDebugCommand.Resume, DateTimeOffset.UnixEpoch).Should().Be(new MachineDebugCommandResult.WrongState(MachineDebugStatus.Running));
        MachineDebugger.Command(state, MachineDebugCommand.Kill, DateTimeOffset.UnixEpoch).Should().BeOfType<MachineDebugCommandResult.CancelRun>();
    }

    [Fact]
    public async Task Every_command_is_refused_once_the_run_has_ended()
    {
        var run = new DebugRun(Chain(["a"]), []);

        await run.RunUntilHeldOrEndedAsync();

        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        foreach (var command in Enum.GetValues<MachineDebugCommand>())
            run.Command(command).Should().Be(new MachineDebugCommandResult.WrongState(MachineDebugStatus.Ended));
    }

    [Fact]
    public async Task The_run_deadline_passing_while_held_ends_the_hold_and_the_run_times_out_without_running_the_node()
    {
        var world = Chain(["a", "b"]);
        var run = new DebugRun(world, ["b"], timeoutSeconds: 60);

        await run.RunUntilHeldOrEndedAsync();
        run.Pause!.WakeAt.Should().Be(run.Pause.Since.AddSeconds(60));

        run.Advance(TimeSpan.FromSeconds(60));
        await run.RunUntilHeldOrEndedAsync();

        run.Outcome.Should().BeOfType<MachineOutcome.TimedOut>();
        run.State.Status.Should().Be(MachineDebugStatus.Ended);
        world.State.CallsOf("b").Should().Be(0);
    }

    [Fact]
    public async Task A_run_with_no_matching_breakpoint_runs_to_its_end_without_a_hold()
    {
        var world = Chain(["a", "b"]);
        var run = new DebugRun(world, ["zzz"]);

        await run.RunUntilHeldOrEndedAsync();

        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        run.Pauses.Should().BeEmpty();
    }

    [Fact]
    public void A_null_or_empty_breakpoint_id_is_refused()
    {
        var state = MachineDebugger.Begin([]);

        FluentActions.Invoking(() => MachineDebugger.Begin(["a", ""])).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => MachineDebugger.SetBreakpoints(state, ["a", null!])).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => MachineDebugger.SetBreakpoints(state, null!)).Should().Throw<ArgumentNullException>();
    }

    [Theory]
    [InlineData(29)]
    [InlineData(3601)]
    public void An_orphan_timeout_outside_thirty_to_thirty_six_hundred_seconds_is_refused_and_says_the_range(int seconds)
    {
        FluentActions.Invoking(() => new MachineDebugOptions { OrphanTimeout = TimeSpan.FromSeconds(seconds) })
            .Should().Throw<ArgumentOutOfRangeException>().WithMessage("*between 30 and 3600 seconds*");
    }

    [Theory]
    [InlineData(30)]
    [InlineData(3600)]
    public void An_orphan_timeout_on_the_edge_of_the_range_is_admitted(int seconds)
    {
        new MachineDebugOptions { OrphanTimeout = TimeSpan.FromSeconds(seconds) }.OrphanTimeout.Should().Be(TimeSpan.FromSeconds(seconds));
    }

    private static readonly WorkflowRetryPolicy RunRetry = new() { MaxAttempts = 2, InitialDelayMs = 700, BackoffStrategy = "exponential" };

    [Fact]
    public async Task Only_the_first_attempt_of_a_run_is_debugged()
    {
        var world = Chain(["a", "b"]);
        world.State.Throw("b", call => call < 2 ? new InvalidOperationException("first attempt") : null);
        var run = new DebugRun(world, ["b"], timeoutSeconds: 120, retry: RunRetry);

        await run.RunUntilHeldOrEndedAsync();
        run.Pause!.Snapshot.Attempt.Should().Be(1);
        run.Command(MachineDebugCommand.Resume);
        await run.RunUntilHeldOrEndedAsync();

        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        run.Pauses.Should().ContainSingle();
        world.State.CallsOf("b").Should().Be(2);
        run.State.Status.Should().Be(MachineDebugStatus.Ended);
        run.Command(MachineDebugCommand.Kill).Should().Be(new MachineDebugCommandResult.WrongState(MachineDebugStatus.Ended));
    }

    [Fact]
    public async Task The_run_deadline_equal_to_the_orphan_deadline_times_the_run_out_and_does_not_abandon_it()
    {
        var world = Chain(["a", "b"]);
        var run = new DebugRun(world, ["b"], timeoutSeconds: 300);

        await run.RunUntilHeldOrEndedAsync();
        run.Pause!.WakeAt.Should().Be(run.Pause.OrphanDeadline);
        run.Advance(TimeSpan.FromSeconds(300));
        await run.RunUntilHeldOrEndedAsync();

        run.Outcome.Should().BeOfType<MachineOutcome.TimedOut>();
        world.State.CallsOf("b").Should().Be(0);
    }

    [Fact]
    public async Task The_deadline_of_a_region_wakes_the_hold_and_the_body_node_is_held_again_when_the_timed_out_region_restarts()
    {
        var world = ForLoop(CountingBody(), Config(("To", 1), ("timeoutSeconds", 4), ("retryCount", 1), ("retryEnabled", true), ("retryBackoffSeconds", 1)));
        var run = new DebugRun(world, ["c"]);

        await run.RunUntilHeldOrEndedAsync();
        var first = run.Pause!;
        first.WakeAt.Should().Be(first.Since.AddSeconds(4));

        run.Advance(TimeSpan.FromSeconds(4));
        await run.RunUntilHeldOrEndedAsync();

        run.Pauses.Should().HaveCount(2);
        run.Pause!.Since.Should().BeAfter(first.Since);
        world.State.CallsOf("c").Should().Be(0);
        run.Command(MachineDebugCommand.Resume);
        await run.RunUntilHeldOrEndedAsync();
        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        world.State.CallsOf("c").Should().Be(1);
    }

    [Fact]
    public async Task The_snapshot_of_a_later_iteration_leaves_out_what_a_node_after_the_held_one_produced_before()
    {
        var body = Canvas([Lib("c", CountBlock.Id), Lib("d", CountBlock.Id)], Edge("e0", "bin", "c"), Edge("e1", "c", "d"));
        var loop = Box("f", "ForLoop", Config(("To", 2)), Body(body), null, null, null);
        var world = Of(
            [Lib("pre", CountBlock.Id), loop, Output()],
            [Edge("e0", "start", "pre"), Edge("e1", "pre", "f"), Edge("o1", "f", "out", ("Iterations", "Count"))],
            Out(("Count", PortValueType.Int)));
        var run = new DebugRun(world, ["c"]);

        await run.RunUntilHeldOrEndedAsync();
        run.Pause!.Snapshot.Outputs.Keys.Select(node => node.NodeId).Should().BeEquivalentTo(["pre"]);
        run.Command(MachineDebugCommand.Resume);
        await run.RunUntilHeldOrEndedAsync();

        world.State.CallsOf("d").Should().Be(1);
        run.Pauses.Should().HaveCount(2);
        run.Pause!.Snapshot.Outputs.Keys.Select(node => node.NodeId).Should().BeEquivalentTo(["pre"]);
    }

    [Fact]
    public void The_snapshot_masks_a_sensitive_port_and_cuts_a_long_value()
    {
        var world = Chain(["a"]);
        var node = Path("a");
        var outputs = new Dictionary<string, JsonElement>
        {
            ["password"] = JsonSerializer.SerializeToElement("hunter2"),
            ["Out"] = JsonSerializer.SerializeToElement(new string('x', MachineDebugger.SnapshotValueBudgetBytes + 10)),
            ["Extra"] = JsonSerializer.SerializeToElement("short"),
        };
        var finished = new NodeFinished(CoreWorld.Start, 1, node, ScriptBlock.Id, WorkflowExecutionStepStatus.Succeeded, CoreWorld.Start, CoreWorld.Start, 0, null, outputs, null);

        var state = MachineDebugger.Observe(MachineDebugger.Begin([]), world.Program, [finished]);

        var shown = state.LastOutputs[node];
        shown["password"].GetString().Should().Be("***");
        shown["Out"].GetString().Should().EndWith("...[truncated]").And.HaveLength(MachineDebugger.SnapshotValueBudgetBytes + "...[truncated]".Length);
        shown["Extra"].GetString().Should().Be("short");
    }

    [Fact]
    public async Task A_kill_while_a_leaf_runs_reaches_the_leaf_and_the_run_ends_cancelled_with_no_second_attempt()
    {
        var world = Chain(["a", "b"]);
        DebugRun run = null!;
        var leafSawTheCancel = false;
        world.State.Behaviours["b"] = async call =>
        {
            var cancelled = new TaskCompletionSource();
            await using var registration = call.Token.Register(() => cancelled.TrySetResult());
            run.Command(MachineDebugCommand.Kill).Should().BeOfType<MachineDebugCommandResult.CancelRun>();
            await cancelled.Task;
            leafSawTheCancel = true;
            throw new InvalidOperationException("the leaf fails once cancelled");
        };
        run = new DebugRun(world, [], timeoutSeconds: 120, retry: RunRetry);

        await run.RunUntilHeldOrEndedAsync();

        leafSawTheCancel.Should().BeTrue();
        run.Outcome.Should().BeOfType<MachineOutcome.Cancelled>();
        world.State.CallsOf("b").Should().Be(1);
        run.Image.Clock.Attempt.Should().Be(1);
    }

    [Fact]
    public async Task A_kill_while_the_run_is_parked_on_a_wait_cancels_it_at_once()
    {
        var run = new DebugRun(WaitWorlds.Trigger().World, []);

        await run.RunUntilHeldOrEndedAsync();
        run.Outcome.Should().BeNull();
        run.Command(MachineDebugCommand.Kill).Should().BeOfType<MachineDebugCommandResult.CancelRun>();
        await run.RunUntilHeldOrEndedAsync();

        run.Outcome.Should().BeOfType<MachineOutcome.Cancelled>();
    }

    [Fact]
    public async Task A_node_after_an_if_else_does_not_show_the_output_of_the_arm_an_earlier_iteration_took()
    {
        var inner = Box("ife", "IfElse", [], Branches(Leafy("t"), Leafy("e")), declared: "v", declaredType: PortValueType.String);
        var idx = Lib("idx", "Coalesce", ("Default", 0));
        var cond = Lib("cond", "Expression", ("Expression", "expr:${previous.idx.Result} > 0"));
        var body = Canvas(
            [idx, cond, inner, Lib("z", CountBlock.Id)],
            Edge("a", "bin", "idx", ("Index", "Value")), Edge("a2", "idx", "cond"), Edge("b", "cond", "ife", ("Result", "Condition")),
            Edge("c", "ife", "z", ("v", "In")), Edge("o", "z", "bout", ("Out", "Squares")));
        var loop = Box("f", "ForLoop", Config(("To", 2)), Body(body), declared: "Squares", declaredType: PortValueType.String);
        var world = Of(
            [loop, Output()],
            [Edge("e0", "start", "f"), Edge("o1", "f", "out", ("Squares", "R"))],
            Out(("R", PortValueType.OfDeclaration("Collection<String?>"))));
        var run = new DebugRun(world, ["z"]);

        await run.RunUntilHeldOrEndedAsync();
        run.Pause!.Snapshot.Outputs.Keys.Select(node => node.NodeId).Should().Contain("e").And.NotContain("t");
        run.Command(MachineDebugCommand.Resume);
        await run.RunUntilHeldOrEndedAsync();

        var shown = run.Pause!.Snapshot.Outputs.Keys.Select(node => node.NodeId).ToList();
        shown.Should().Contain("t").And.NotContain("e");
    }
}
