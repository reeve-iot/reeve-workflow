using System.Text.RegularExpressions;
using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineCoreTryTests
{
    private const string Fields = "try: a failing Try reaches Catch with the six fields of the error";

    private static MachineWorld World(string name) => M4Programs.Of(name).Create();

    private static async Task<(MachineDriveResult Run, MachineWorld World)> Drive(string name)
    {
        var world = World(name);
        return (await new MachineReferenceDriver(world).RunAsync(), world);
    }

    private static IEnumerable<MachineDriveStep> InPhase(MachineDriveResult run, RunImageHandlerPhase phase) =>
        run.Steps.Where(step => step.Image.Handlers.Count > 0 && step.Image.Handlers[^1].Phase == phase);

    [Fact]
    public async Task A_failure_in_Try_is_captured_in_the_same_step_and_the_image_rests_in_Catch_with_the_six_fields()
    {
        var (run, _) = await Drive(Fields);

        var first = InPhase(run, RunImageHandlerPhase.Catch).First();
        first.Input.Should().BeOfType<LeafFailed>("the failing leaf, the capture and the entry of Catch are one transition");
        var handler = first.Image.Handlers.Should().ContainSingle().Which;
        handler.Caught.Should().Be(new RunImageCaughtError("block-failed", null, "boom", "InvalidOperationException", "t", "count"));
        handler.CatchResult.Should().BeNull();
        first.Image.Pending.Should().BeOfType<RunImageNotPending>();
    }

    [Fact]
    public async Task The_policy_of_the_failing_leaf_is_recorded_before_Catch_starts()
    {
        var (run, _) = await Drive(Fields);

        var failed = run.Events.ToList().FindIndex(item => item is NodeFinished { Node.NodeId: "t", Status: WorkflowExecutionStepStatus.Failed } finished && finished.Error!.ErrorJson.Contains("\"caughtBy\":\"TryCatch\""));
        var catchStarted = run.Events.ToList().FindIndex(item => item is NodeStarted { Node.NodeId: "c1" });
        failed.Should().BeGreaterThanOrEqualTo(0);
        catchStarted.Should().BeGreaterThan(failed);
        run.Events.OfType<NodeLogged>().Should().Contain(entry => entry.Message == "Block 'Count' failed with error (FailWorkflow policy): boom");
    }

    [Fact]
    public async Task Finally_runs_once_whether_Try_completes_fails_or_Catch_fails()
    {
        foreach (var name in new[] { "try: Try completes, Catch is skipped and Finally runs", Fields, "try: Catch fails, Finally still runs, the node fails with the aggregate" })
        {
            var (run, world) = await Drive(name);

            world.Ledger!.CallsOf("f").Should().Be(1, name);
            run.Events.OfType<NodeStarted>().Count(started => started.Node.NodeId == "f").Should().Be(1, name);
        }
    }

    [Fact]
    public async Task A_cut_inside_Try_Catch_and_Finally_resumes_without_running_a_part_twice()
    {
        foreach (var name in new[] { Fields, "try: Try completes, Catch is skipped and Finally runs" })
        {
            var report = await MachineHarness.CutAnywhereAsync(M4Programs.Of(name));

            report.Cuts.Should().BeGreaterThan(5);
            report.CrashCuts.Should().BeGreaterThan(2);
        }
    }

    [Fact]
    public async Task A_retried_TryCatch_node_does_not_merge_the_Catch_result_of_its_first_attempt()
    {
        var (run, world) = await Drive(TryPrograms.StaleResult);

        var outputs = RunImageValues.ReadRunOutputs(world.Compiled.Lower(), run.Outcome.Should().BeOfType<MachineOutcome.Completed>().Which.Outputs);
        outputs["V"].Should().Be("t#2", "the second attempt's Try succeeded, and Catch ran only in the first");
        outputs["Caught"].Should().Be(false);
        world.Ledger!.CallsOf("k").Should().Be(1);
        world.Ledger.CallsOf("f").Should().Be(2);
        var node = MachineNodePath.Of("tc");
        var restarted = run.Steps.SkipWhile(step => !step.Image.Frames.OfType<RunImageRegionFrame>().Any(frame => frame.RetryAttempt == 1)).ToList();
        restarted.Should().NotBeEmpty();
        restarted.Where(step => step.Image.Ending is null).Select(step => step.Image.LiveValues).Should().OnlyContain(
            values => values.All(value => value.Node.ToMachine() != node.ResultOf(MachineTryPart.Catch)), "the Catch result of the first attempt is gone from the image of the second");
    }

    [Fact]
    public async Task A_Try_inside_a_container_that_is_retried_is_dropped_with_the_attempt_and_its_Finally_does_not_run()
    {
        var (run, world) = await Drive(TryPrograms.HandlerInRetriedRegion);

        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        var restarted = run.Steps.Where(step => step.Image.Frames.OfType<RunImageRegionFrame>().Any(frame => frame.RetryAttempt == 1) && step.Image.Pending is RunImageNotPending).ToList();
        restarted.Should().NotBeEmpty();
        restarted.First().Image.Handlers.Should().BeEmpty("the handler of the attempt that timed out is gone");
        restarted.Should().Contain(step => step.Image.Handlers.Count == 1 && step.Image.Handlers[0].Phase == RunImageHandlerPhase.Body, "a new handler, pushed by the restarted attempt");
        world.Ledger!.CallsOf("k").Should().Be(0);
        world.Ledger.CallsOf("f").Should().Be(2, "once per iteration of the attempt that completed, never for the attempt that timed out");
    }

    [Fact]
    public async Task The_timeout_of_the_node_during_Try_clears_its_deadline_and_Catch_and_Finally_run_with_leaves()
    {
        var (run, world) = await Drive("try: the TryCatch node's own timeout during Try with a leaf in Catch");

        run.Outcome.Should().BeOfType<MachineOutcome.Completed>().Which.Outputs["Caught"].GetBoolean().Should().BeTrue();
        InPhase(run, RunImageHandlerPhase.Catch).Should().OnlyContain(step => step.Image.Frames.OfType<RunImageRegionFrame>().Single().Deadline == null);
        InPhase(run, RunImageHandlerPhase.Catch).First().Image.Handlers[^1].Caught.Should()
            .Be(new RunImageCaughtError("block-failed", null, "A task was canceled.", "OperationCanceledException", null, null));
        world.Ledger!.CallsOf("f").Should().Be(1);
    }

    [Fact]
    public async Task The_run_deadline_during_Try_ends_the_run_with_no_handler_and_runs_neither_Catch_nor_Finally()
    {
        var (run, world) = await Drive("try: the run deadline during Try with a leaf in Catch");

        run.Outcome.Should().BeOfType<MachineOutcome.TimedOut>();
        run.Image.Handlers.Should().BeEmpty();
        world.Ledger!.CallsOf("k").Should().Be(0);
        world.Ledger.CallsOf("f").Should().Be(0);
    }

    [Theory]
    [InlineData(RunImageHandlerPhase.Body)]
    [InlineData(RunImageHandlerPhase.Catch)]
    [InlineData(RunImageHandlerPhase.Finally)]
    public async Task A_cancel_in_any_part_of_a_Try_ends_the_run_with_no_handler(RunImageHandlerPhase phase)
    {
        var name = "try: Catch fails, Finally still runs, the node fails with the aggregate";
        var (run, world) = await Drive(name);
        var process = world.BootForStart();
        var cut = InPhase(run, phase).First();

        var step = MachineCore.Apply(process.Program, process.Policy, cut.Image, new Cancel(), cut.At);

        step.Image.Handlers.Should().BeEmpty();
        step.Image.Ending!.Kind.Should().Be(RunImageEndingKind.Cancelled);
    }

    [Fact]
    public async Task A_Rethrow_inside_a_container_in_Try_unwinds_it_without_a_step_and_leaves_no_trace_of_its_body()
    {
        var (run, _) = await Drive("try: a Rethrow in a Try body inside a container reaches the Catch of the Try");

        var inCatch = InPhase(run, RunImageHandlerPhase.Catch).First();
        inCatch.Image.Frames.Should().ContainSingle().Which.Should().BeOfType<RunImageRegionFrame>().Which.Node.ToMachine().Should().Be(MachineNodePath.Of("tc"), "the loop's region and frames are gone, the node's own region stays");
        inCatch.Image.LeafStates.Should().BeEmpty();
        inCatch.Image.LiveValues.Select(value => value.Node.ToMachine()).Should().NotContain(path => path.IsInBodyOf(MachineNodePath.Of("tc")) && path.Segments[1].Branch == "Try");
        run.Events.OfType<NodeFinished>().Should().NotContain(finished => finished.Node.NodeId == "lp" || finished.Node.NodeId == "r");
        inCatch.Image.Handlers.Single().Caught.Should().Be(new RunImageCaughtError("block-failed", null, "from the loop", "SubCanvasRethrowException", null, null));
    }

    [Fact]
    public async Task A_Rethrow_from_an_inner_Catch_runs_the_inner_Finally_then_the_outer_Catch_and_the_outer_Finally()
    {
        var (run, world) = await Drive("try: a Rethrow from an inner Catch reaches the outer Catch");

        run.Outcome.Should().BeOfType<MachineOutcome.Completed>().Which.Outputs["Caught"].GetBoolean().Should().BeTrue();
        var order = run.Events.OfType<NodeStarted>().Select(started => started.Node.NodeId).Where(id => id is "t" or "f1" or "k" or "f2").ToList();
        order.Should().Equal("t", "f1", "k", "f2");
        run.Events.OfType<NodeFinished>().Should().NotContain(finished => finished.Node.NodeId == "inner", "a Rethrow passes the node it leaves without a step");
        world.Ledger!.CallsOf("f1").Should().Be(1);
    }

    [Fact]
    public async Task The_aggregate_of_a_failed_Catch_or_Finally_names_each_part_in_order()
    {
        var (run, _) = await Drive("try: Try, Catch and Finally all fail");

        var failure = run.Outcome.Should().BeOfType<MachineOutcome.Failed>().Which.Failure;
        failure.Message.Should().StartWith("TryCatch block completed with unhandled sub-canvas errors.");
        Regex.Matches(failure.Message, @"\) \(").Count.Should().Be(2);
        failure.NodeId.Should().Be("tc");
        failure.ExceptionType.Should().Be("AggregateException");
    }

    [Theory]
    [InlineData("try: Finally's result mapping fails after Try completed", 0)]
    [InlineData("try: Finally's result mapping fails after Try and Catch failed", 2)]
    public async Task A_failure_of_the_result_mapping_of_Finally_is_a_Finally_error_in_the_verdict(string name, int separators)
    {
        var (run, _) = await Drive(name);

        var failure = run.Outcome.Should().BeOfType<MachineOutcome.Failed>().Which.Failure;
        failure.ExceptionType.Should().Be("AggregateException");
        Regex.Matches(failure.Message, @"\) \(").Count.Should().Be(separators);
        run.Events.OfType<NodeFinished>().Should().Contain(finished => finished.Node.NodeId == "tc" && finished.Status == WorkflowExecutionStepStatus.Failed);
    }

    [Fact]
    public async Task After_the_node_the_image_holds_no_handler_no_result_path_and_no_body_value()
    {
        var (run, _) = await Drive("try: Try completes, Catch is skipped and Finally runs");

        run.Image.Handlers.Should().BeEmpty();
        run.Image.LiveValues.Select(value => value.Node.ToMachine()).Should().NotContain(path => path.Segments.Count > 1 && path.NodeId != MachineNodePath.InputsId || path.NodeId.StartsWith("$result", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_hand_built_image_whose_handlers_do_not_fit_its_instruction_pointer_is_refused_by_name()
    {
        var (run, world) = await Drive(Fields);
        var process = world.BootForStart();
        var cut = InPhase(run, RunImageHandlerPhase.Catch).First();
        var handler = cut.Image.Handlers.Single();
        var broken = new[]
        {
            cut.Image with { Handlers = [] },
            cut.Image with { Handlers = [handler with { Phase = RunImageHandlerPhase.Body }] },
            cut.Image with { Handlers = [handler with { Caught = null }] },
            cut.Image with { Handlers = [handler with { CatchResult = new RunImageCatchCompleted() }] },
            cut.Image with { Handlers = [handler with { Node = RunImageNodePath.Of(MachineNodePath.Of("elsewhere")) }] },
            cut.Image with { Handlers = [handler, handler] },
        };

        foreach (var image in broken)
        {
            var decide = () => MachineCore.Decide(process.Program, process.Policy, image, cut.At);
            decide.Should().Throw<RunImageException>().Which.Code.Should().Be(MachineRules.ImageHandlerMismatch);
        }
    }

    [Fact]
    public void A_try_is_lowered_to_nine_instructions_with_its_handler_table_in_the_program()
    {
        var program = World("try: Try completes, Catch is skipped and Finally runs").BootForStart().Program;

        program.Instructions.Select(instruction => instruction.Kind).Should().Equal(
            "evaluate", "region-enter", "try-enter", "leaf", "try-exit", "jump", "try-enter", "leaf", "try-exit", "try-enter", "leaf", "try-exit", "region-exit", "end");
        var span = program.TryOf(MachineNodePath.Of("tc"));
        (span.Enter, span.Catch, span.Finally, span.Exit).Should().Be((2, 6, 9, 11));
        program.HandlersAt(1).Should().BeEmpty();
        program.HandlersAt(3).Should().ContainSingle();
        program.HandlersAt(11).Should().ContainSingle();
        program.HandlersAt(12).Should().BeEmpty();
        program.Instructions.OfType<MachineTryEnter>().First().Targets.Should().Equal(6, 9);
    }

    [Fact]
    public void The_results_of_an_earlier_attempt_are_dead_from_the_region_entry_and_live_at_the_end_of_Finally()
    {
        var program = World("try: Try completes, Catch is skipped and Finally runs").BootForStart().Program;
        var node = MachineNodePath.Of("tc");

        program.Liveness[1].LiveIn.Select(key => key.Node).Should().NotContain(node.ResultOf(MachineTryPart.Try)).And.NotContain(node.ResultOf(MachineTryPart.Catch));
        program.Liveness[11].LiveIn.Select(key => key.Node).Should().Contain(node.ResultOf(MachineTryPart.Try)).And.Contain(node.ResultOf(MachineTryPart.Catch)).And.Contain(node.InputsOf());
        program.Liveness[3].LiveIn.Select(key => key.Node).Should().Contain(node.ResultOf(MachineTryPart.Try), "a failure in Try reaches Catch, which leads to the end of Finally");
        program.Liveness[6].LiveIn.Select(key => key.Node).Should().Contain(node.InputsOf());
        program.Liveness[7].LiveIn.Select(key => key.Node).Should().Contain(node.ResultOf(MachineTryPart.Try), "the Try result is read at the end of Finally, through Catch");
    }

    [Fact]
    public void Changing_a_part_changes_the_fingerprint()
    {
        var baseline = World("try: Try completes, Catch is skipped and Finally runs").BootForStart().Program.Fingerprint;

        World("try: Try completes, Catch is skipped and Finally runs").BootForStart().Program.Fingerprint.Should().Be(baseline);
        World(Fields).BootForStart().Program.Fingerprint.Should().NotBe(baseline);
        World("try: Finally fails after Try completed").BootForStart().Program.Fingerprint.Should().Be(baseline, "only a script differs");
        World("try: Finally's result mapping fails after Try completed").BootForStart().Program.Fingerprint.Should().NotBe(baseline);
    }

    [Fact]
    public async Task The_timeout_of_the_node_during_a_nested_Try_drops_the_nested_handler_and_enters_the_Catch_of_the_node()
    {
        var (run, world) = await Drive(TryPrograms.OwnTimeoutNested);

        var inCatch = InPhase(run, RunImageHandlerPhase.Catch).First();
        inCatch.Image.Handlers.Should().ContainSingle().Which.Node.ToMachine().Should().Be(MachineNodePath.Of("outer"));
        world.Ledger!.CallsOf("k").Should().Be(1);
        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
    }

    [Fact]
    public async Task A_run_that_starts_another_attempt_after_an_escape_inside_a_Try_starts_it_with_no_handler()
    {
        var (run, world) = await Drive(Fields);
        var process = world.BootForStart();
        var cut = InPhase(run, RunImageHandlerPhase.Body).First(step => step.Image.Pending is RunImageStarted);
        var running = new MachineStep(cut.Image with { Run = new RunImageRunPolicy(null, 2, 0, RunImageBackoff.Fixed) }, []);
        running.Image.Handlers.Should().ContainSingle();

        var escaped = MachineCore.Apply(
            process.Program, process.Policy, running.Image,
            new LeafFailed(new MachineLeafError("block-failed", null, "owner lost", "WorkflowRunOwnershipLostException", null, false, true, true), null), cut.At);

        escaped.Image.Pending.Should().BeOfType<RunImageRestarting>();
        escaped.Image.Handlers.Should().BeEmpty();
        escaped.Image.Frames.Should().BeEmpty();
    }

    [Theory]
    [InlineData(RunImageHandlerPhase.Catch)]
    [InlineData(RunImageHandlerPhase.Finally)]
    public async Task An_escape_that_is_not_a_Rethrow_in_Catch_or_Finally_ends_the_run_at_once_and_no_Finally_follows(RunImageHandlerPhase phase)
    {
        var (run, world) = await Drive(Fields);
        var process = world.BootForStart();
        var cut = InPhase(run, phase).First(step => step.Image.Pending is RunImageStarted);

        var step = MachineCore.Apply(
            process.Program, process.Policy, cut.Image,
            new LeafFailed(new MachineLeafError("owner-lost", null, "owner lost", "WorkflowRunOwnershipLostException", null, false, true, false), null), cut.At);

        step.Image.Handlers.Should().BeEmpty();
        step.Image.Ending!.Failure!.Code.Should().Be("owner-lost");
        step.Events.OfType<NodeStarted>().Should().BeEmpty("neither the rest of Catch nor Finally starts");
        step.Events.OfType<NodeFinished>().Should().BeEmpty();
    }

    [Fact]
    public void Two_tries_for_the_same_node_are_refused_by_name()
    {
        var program = World("try: Try completes, Catch is skipped and Finally runs").BootForStart().Program;
        var instructions = program.Instructions.ToList();
        var offset = instructions.Count;
        foreach (var instruction in program.Instructions.Skip(2).Take(10))
        {
            instructions.Add(instruction switch
            {
                MachineTryEnter { Part: MachineTryPart.Try } enter => new MachineTryEnter(enter.Node, enter.Part, enter.Body, enter.CatchTarget + offset - 2, enter.FinallyTarget + offset - 2, enter.ExitIndex + offset - 2),
                MachineTryEnter enter => new MachineTryEnter(enter.Node, enter.Part, enter.Body),
                MachineJump jump => new MachineJump(jump.Target + offset - 2),
                _ => instruction,
            });
        }

        MachineTryLayout.Of(instructions.Take(offset).ToList()).Should().ContainSingle("the original alone is a valid layout");
        var layout = () => MachineTryLayout.Of(instructions);

        layout.Should().Throw<MachineLoweringException>().Which.Code.Should().Be(MachineLoweringRules.TryLayoutMalformed);
    }

    [Fact]
    public async Task The_timeout_of_the_node_that_first_fires_in_Catch_fails_the_node_with_its_timeout_and_Finally_does_not_run()
    {
        var world = TryPrograms.CatchThatHangs();

        var run = await new MachineReferenceDriver(world.World).RunAsync();

        var failure = run.Outcome.Should().BeOfType<MachineOutcome.Failed>().Which.Failure;
        failure.NodeId.Should().Be("tc");
        failure.ExceptionType.Should().Be("TimeoutRejectedException");
        failure.Message.Should().Be("The operation didn't complete within the allowed timeout of '00:00:05'.");
        world.State.CallsOf("f").Should().Be(0);
        run.Image.Handlers.Should().BeEmpty();
    }
}
