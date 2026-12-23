using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Blocks;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;
using static ReeveWorkflow.Machine.Tests.Support.MachineFixtures;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineContainerTests
{
    private static MachineWorld World(string name) => M4Programs.Of(name).Create();

    private static async Task<MachineDriveResult> Drive(MachineWorld world) => await new MachineReferenceDriver(world).RunAsync();

    private static async Task<(MachineDriveResult Resumed, MachineWorld World, RunImage Cut)> ResumeAt(string name, Func<RunImage, bool> cut)
    {
        var probe = await Drive(World(name));
        var index = probe.Steps.ToList().FindIndex(step => cut(step.Image));
        index.Should().BeGreaterThan(0, "the run reaches the cut");
        var world = World(name);
        var run = MachineReferenceDriver.Begin(world, new MachineDriverOptions(), MachineCoreAdapter.Factory, null, 0);
        run.Start(world.Start);
        (await run.ContinueAsync(index, CancellationToken.None)).Should().BeNull();
        var image = RunImageSerializer.Deserialize(RunImageSerializer.Serialize(run.Image).Utf8Json);
        var resumed = await new MachineReferenceDriver(world).ResumeAsync(image);
        return (resumed, world, image);
    }

    private static bool InLoopAt(RunImage image, int index) =>
        image.Pending is RunImageStarted && image.Frames.OfType<RunImageLoopFrame>().Any(frame => frame.Index == index);

    [Fact]
    public async Task A_while_loop_cut_in_its_third_iteration_ends_with_three_iterations_and_runs_no_body_twice()
    {
        var (resumed, world, cut) = await ResumeAt("container: WhileLoop that stops on the third body", image => image.Pending is RunImageNotPending && image.Frames.OfType<RunImageLoopFrame>().Any(frame => frame.Index == 2));

        cut.Frames.OfType<RunImageLoopFrame>().Single().Index.Should().Be(2);
        resumed.Outcome.Should().BeOfType<MachineOutcome.Completed>().Which.Outputs["Count"].GetInt64().Should().Be(3L);
        world.Ledger!.CallsOf("c").Should().Be(3, "iterations 1 and 2 ran before the cut and are not run again");
    }

    [Fact]
    public async Task An_iterate_over_cut_inside_ends_with_the_typed_result_list_and_runs_no_body_twice()
    {
        var (resumed, world, _) = await ResumeAt("container: IterateOver with typed results", image => InLoopAt(image, 3));

        var results = RunImageValues.ReadRunOutputs(world.Compiled.Lower(), resumed.Outcome.Should().BeOfType<MachineOutcome.Completed>().Which.Outputs)["R"];
        results.Should().BeAssignableTo<IList<long>>().Which.Should().Equal(1, 3, 2, 5, 4);
        world.Ledger!.CallsOf("c").Should().Be(5);
    }

    [Fact]
    public async Task A_container_under_a_retry_policy_restarts_its_body_once_per_attempt()
    {
        var world = World("container: a retried container restarts its body once per attempt");

        var run = await Drive(world);

        world.Ledger!.CallsOf("c").Should().Be(5, "two calls in the first attempt and three in the second");
        run.Events.OfType<NodeLogged>().Where(entry => entry.Message.StartsWith("Retrying block 'For Loop'", StringComparison.Ordinal)).Should().ContainSingle();
        var backoff = run.Steps.Single(step => step.Image.Frames.OfType<RunImageRegionFrame>().Any(frame => frame.NotBefore is not null));
        backoff.Image.Frames.OfType<RunImageRegionFrame>().Single().RetryAttempt.Should().Be(1);
        backoff.Image.Frames.OfType<RunImageLoopFrame>().Should().BeEmpty();
        backoff.Image.LeafStates.Should().BeEmpty("a retried region leaves nothing of the attempt that failed");
        backoff.Image.LiveValues.Select(value => value.Node.ToMachine()).Should().NotContain(path => path.Segments.Count > 1 && path.NodeId != MachineNodePath.InputsId);
        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
    }

    [Fact]
    public async Task A_container_timeout_ends_the_region_on_fake_time_with_the_message_of_1x()
    {
        var world = World("container: a timeout under FailWorkflow");

        var run = await Drive(world);

        var failed = run.Outcome.Should().BeOfType<MachineOutcome.Failed>().Which.Failure;
        failed.Code.Should().Be("block-failed");
        failed.NodeId.Should().Be("f");
        failed.Message.Should().Be("The operation didn't complete within the allowed timeout of '00:00:04'.");
        run.Events.OfType<RunFinished>().Single().At.Should().Be(CoreWorld.Start.AddSeconds(4));
        run.Events.OfType<NodeFinished>().Count(step => step.Node.NodeId == "c").Should().Be(1, "the hung leaf records no step");
    }

    [Fact]
    public async Task A_region_deadline_wins_over_the_retry_backoff_of_a_body_leaf()
    {
        var world = World(ContainerPrograms.RegionDeadlineInRetryDelay);

        var run = await Drive(world);

        run.Events.OfType<NodeFinished>().Single(step => step.Node.NodeId == "f").At.Should().Be(CoreWorld.Start.AddSeconds(5));
        MachineCanonical.Outcome(run.Outcome).Should().StartWith("completed:");
    }

    [Fact]
    public async Task A_log_line_carries_the_index_of_the_innermost_loop_it_sits_in()
    {
        var run = await Drive(World("container: a skipped body leaf does not leak into the next iteration"));

        run.Events.OfType<NodeLogged>().Where(entry => entry.Node.NodeId is "s" or "t").Select(entry => (entry.Node.NodeId, entry.IterationIndex))
            .Should().Equal(("s", 1), ("t", 1));
        run.Events.OfType<NodeLogged>().Where(entry => entry.Node.NodeId == "f").Should().OnlyContain(entry => entry.IterationIndex == null);
    }

    [Fact]
    public async Task The_image_at_the_end_of_a_run_holds_no_frame_no_value_and_no_body_skip()
    {
        var run = await Drive(World("container: a skipped body leaf does not leak into the next iteration"));

        var last = run.Steps[^1].Image;
        last.Frames.Should().BeEmpty();
        last.Skipped.Should().BeEmpty();
        last.LiveValues.Should().OnlyContain(value => value.Node.Segments.Count == 1, "no input and no body value outlives the container");
    }

    [Fact]
    public void A_loops_inputs_are_live_through_its_body_and_a_body_value_is_dead_after_the_iteration_that_read_it()
    {
        var program = M4Programs.Of("container: ForLoop collecting a declared output").Create().BootForStart().Program;
        var enter = program.Instructions.OfType<MachineLoopEnter>().Single();
        var next = program.Instructions.OfType<MachineLoopNext>().Single();
        var inputs = new MachineValueKey(enter.Node.InputsOf(), null);
        var bodyInput = new MachineValueKey(enter.Body.InputNodes.Single(), null);

        var index = program.Instructions.ToList().IndexOf(next);
        var body = program.Instructions.OfType<MachineLeaf>().Single(leaf => !leaf.Evaluates && leaf.Node.NodeId == "c");

        program.Liveness[program.Instructions.ToList().IndexOf(body)].LiveIn.Should().Contain(inputs);
        program.Liveness[index].LiveOut.Should().Contain(inputs, "the back edge carries what LoopNext reads to the next iteration");
        var exit = program.Instructions.ToList().FindIndex(instruction => instruction is MachineRegionExit);
        program.Liveness[exit].LiveOut.Select(key => key.Node).Should().NotContain([inputs.Node, bodyInput.Node]);
        program.Liveness[index].LiveOut.Select(key => key.Node).Should().NotContain(path => path.NodeId == "c", "a body value is dead after the iteration that read it");
    }

    [Fact]
    public async Task An_unknown_container_is_refused_by_name_with_its_block_type()
    {
        var graph = Graph([StartNode(), Typed("fancy", "FancyLoop")], [Edge("e0", "start", "fancy")]);
        var fixture = Compile(graph, ShapeCatalogue(more: Shape("FancyLoop", subCanvasNames: ["Body"])));

        var lower = () => fixture.Lower();

        var refusal = lower.Should().Throw<MachineLoweringException>().Which;
        refusal.Code.Should().Be(MachineLoweringRules.ContainerNotLowered);
        refusal.Message.Should().Contain("FancyLoop");
        refusal.Node.Should().Be(MachineNodePath.Of("fancy"));
    }

    [Fact]
    public async Task A_lowered_container_type_with_other_sub_canvases_is_refused_by_name()
    {
        var graph = Graph([StartNode(), Typed("ife", "IfElse")], [Edge("e0", "start", "ife")]);
        var fixture = Compile(graph, ShapeCatalogue(more: Shape("IfElse", subCanvasNames: ["Only"])));

        var lower = () => fixture.Lower();

        lower.Should().Throw<MachineLoweringException>().Which.Code.Should().Be(MachineLoweringRules.ContainerShapeUnexpected);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task A_frame_stack_that_is_not_the_containers_around_the_instruction_pointer_is_refused_by_name()
    {
        var world = World("container: ForLoop collecting a declared output");
        var run = await Drive(world);
        var inside = run.Steps.First(step => step.Image.Frames.OfType<RunImageLoopFrame>().Any()).Image;
        var tampered = inside with { Frames = [] };
        var process = world.BootForStart();

        var decide = () => MachineCore.Decide(process.Program, process.Policy, tampered, CoreWorld.Start);

        decide.Should().Throw<RunImageException>().Which.Code.Should().Be(MachineRules.ImageFrameMismatch);
    }

    [Fact]
    public async Task A_leaf_in_a_container_that_asks_to_wait_is_refused_when_its_block_cannot_wait()
    {
        var world = World("container: ForLoop collecting a declared output");
        var run = await Drive(world);
        var started = run.Steps.First(step => step.Image.Pending is RunImageStarted && step.Image.Frames.Count > 0).Image;
        var process = world.BootForStart();

        var apply = () => MachineCore.Apply(process.Program, process.Policy, started, new LeafWaits(new RunImageWaitUntil(CoreWorld.Start.AddHours(1), 3_600_000), null), CoreWorld.Start);

        apply.Should().Throw<MachineStepException>().Which.Code.Should().Be(MachineRules.BlockCannotWait);
    }

    [Fact]
    public void The_rules_of_the_containers_refuse_a_non_boolean_condition_a_non_boolean_continue_and_a_text_collection_as_the_blocks_do()
    {
        var text = new Dictionary<string, object?> { ["Condition"] = "yes" };

        FluentActions.Invoking(() => ContainerRules.IfElseBranch(text)).Should().Throw<ArgumentException>()
            .WithMessage("Input 'Condition' is required and must be a boolean.");
        FluentActions.Invoking(() => ContainerRules.WhileContinues(new Dictionary<string, object?> { ["Continue"] = "yes" })).Should().Throw<ArgumentException>()
            .WithMessage("Output 'Continue' cannot be read as Boolean.");
        FluentActions.Invoking(() => ContainerRules.ReadCollection(new Dictionary<string, object?> { ["Collection"] = "abc" }, "Collection"))
            .Should().Throw<ArgumentException>().WithMessage("Input 'Collection' must be a collection, not text.");
        ContainerRules.WhileContinues(new Dictionary<string, object?>()).Should().BeFalse();
    }

    [Fact]
    public async Task The_blocks_and_the_rules_fail_alike_on_a_non_boolean_condition()
    {
        var context = new WorkflowBlockContext
        {
            ExecutionId = Guid.NewGuid(), UserId = Guid.NewGuid(), SubCanvasExecutor = new NoCall(),
            Logger = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, Services = new NoServices(),
        };

        var block = () => new IfElseBlock().ExecuteAsync(new Dictionary<string, object?> { ["Condition"] = 1L }, context, CancellationToken.None);

        (await block.Should().ThrowAsync<ArgumentException>()).WithMessage("Input 'Condition' is required and must be a boolean.");
    }

    private sealed class NoServices : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed class NoCall : ISubCanvasExecutor
    {
        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(string subCanvasName, IReadOnlyDictionary<string, object?> inputs, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("no call expected");

        public Task<SubCanvasResult> TryExecuteAsync(string subCanvasName, IReadOnlyDictionary<string, object?> inputs, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("no call expected");
    }

    internal static MachineScenario AwaitedLoop()
    {
        return new MachineScenario("an awaited loop", () =>
        {
            var world = M4Programs.Of("container: ForLoop collecting a declared output").Create();
            world.Ledger!.Behaviours["c"] = async call =>
            {
                await Task.Yield();
                return CountBlock.Default(call, call.Inputs);
            };
            return world.WithLeafMode(MachineLeafMode.Awaited);
        });
    }

    [Fact]
    public async Task A_container_runs_in_awaited_mode_with_frames_open_at_every_cut_and_agrees_with_1x()
    {
        var scenario = AwaitedLoop();

        var cuts = await MachineHarness.CutAnywhereAsync(scenario);
        var diff = await MachineHarness.DifferentialAsync(scenario);

        cuts.Cuts.Should().BeGreaterThan(5);
        diff.Attempts.Should().Be(1);
    }

    public static TheoryData<string, string> Outcomes() => new()
    {
        { "container: WhileLoop over its limit under FailWorkflow", "failed:block-failed|w|WhileLoop exceeded the maximum iteration limit of 2." },
        { "container: WhileLoop over its limit under EmitError", "completed:" },
        { "container: ForLoop over its limit", "completed:" },
        { "container: ForLoop with no iteration", "completed:{\"Count\":0,\"Squares\":[]}" },
        { "container: IterateOver of an empty collection", "completed:{\"R\":[]}" },
        { "container: IterateOver over its item limit", "completed:" },
        { "container: eleven containers deep fail at the eleventh body call", "failed:block-failed|d1|Workflow execution exceeded max depth of 10. Possible recursion." },
        { "container: ten containers deep run to the end", "completed:" },
        { "container: a container whose id repeats an ancestor's fails its body call", "completed:" },
        { "container: a repeated id with no iteration never fails", "completed:{\"Count\":1}" },
        { "container: the run deadline in the middle of an iteration", "timed_out" },
        { "container: FailWorkflow in the body, FailWorkflow on the container", "failed:block-failed|f|body failed" },
        { "container: a timeout under FailWorkflow", "failed:block-failed|f|The operation didn't complete within the allowed timeout of '00:00:04'." },
        { "container: a retried container that stays hung falls to its policy", "completed:" },
        { "container: a container input that cannot be evaluated", "completed:" },
        { "container: IfElse takes the Else branch", "completed:{\"R\":\"e#1\"}" },
        { "container: IfElse takes the Then branch", "completed:{\"R\":\"t#1\"}" },
    };

    [Theory]
    [MemberData(nameof(Outcomes))]
    public async Task A_container_program_ends_the_way_its_scenario_says_it_does(string name, string expected)
    {
        var run = await Drive(World(name));

        MachineCanonical.Outcome(run.Outcome).Should().StartWith(expected);
    }

    [Fact]
    public void A_node_id_that_starts_with_the_reserved_character_is_refused_by_name()
    {
        var fixture = Compile(Graph([StartNode(), StepNode("$x")], [Edge("e0", "start", "$x")]));

        var lower = () => fixture.Lower();

        lower.Should().Throw<MachineLoweringException>().Which.Code.Should().Be(MachineLoweringRules.NodeIdReserved);
    }

    [Fact]
    public void A_program_with_containers_has_the_same_fingerprint_in_every_lowering_and_another_when_a_container_differs()
    {
        var first = M4Programs.Of("container: ForLoop collecting a declared output").Create().BootForStart().Program;
        var again = M4Programs.Of("container: ForLoop collecting a declared output").Create().BootForStart().Program;
        var other = M4Programs.Of("container: ForLoop counting down").Create().BootForStart().Program;

        first.Fingerprint.Should().Be(again.Fingerprint);
        first.Fingerprint.Should().NotBe(other.Fingerprint);
    }

    [Fact]
    public async Task A_leaf_in_a_region_is_given_the_time_the_region_has_left()
    {
        var world = World("container: a timeout under FailWorkflow");
        var run = await Drive(world);
        var process = world.BootForStart();
        var rest = run.Steps.First(step => step.Image.Frames.OfType<RunImageRegionFrame>().Any(frame => frame.Deadline is not null) && step.Image.Pending is RunImageNotPending && step.Image.Frames.OfType<RunImageLoopFrame>().Any());

        var action = MachineCore.Decide(process.Program, process.Policy, rest.Image, rest.At.AddSeconds(1));

        action.Should().BeOfType<InvokeLeaf>().Which.Timeout.Should().Be(TimeSpan.FromSeconds(3));
    }

    private static async Task<(MachineWorld World, MachineDriveResult Run)> Ran(string name)
    {
        var world = World(name);
        return (world, await Drive(world));
    }

    [Fact]
    public async Task A_bad_loop_frame_is_refused_by_name_and_never_becomes_the_error_of_the_container()
    {
        var (world, run) = await Ran("container: ForLoop over its limit");
        var inside = run.Steps.First(step => step.Image.Frames.OfType<RunImageLoopFrame>().Any()).Image;
        var loop = inside.Frames.OfType<RunImageLoopFrame>().Single();
        var process = world.BootForStart();
        RunImageFrame[] bad =
        [
            loop with { Current = null },
            loop with { Index = -1 },
            loop with { Index = 3 },
            loop with { Collected = new Dictionary<string, IReadOnlyList<System.Text.Json.JsonElement>> { ["Nope"] = [] } },
        ];

        foreach (var frame in bad)
        {
            var tampered = inside with { Frames = [.. inside.Frames.Select(candidate => candidate is RunImageLoopFrame ? frame : candidate)] };
            var decide = () => MachineCore.Decide(process.Program, process.Policy, tampered, CoreWorld.Start);
            decide.Should().Throw<RunImageException>().Which.Code.Should().Be(MachineRules.ImageFrameMismatch);
        }
    }

    [Fact]
    public async Task A_loop_frame_past_the_end_of_its_collection_is_refused_at_the_end_of_the_iteration()
    {
        var (world, run) = await Ran("container: IterateOver with typed results");
        var leaf = MachineNodePath.Of(new MachineNodeSegment("it", null), new MachineNodeSegment("c", "Body"));
        var inside = run.Steps.First(step => step.Image.Pending is RunImageStarted started && started.Node.ToMachine() == leaf).Image;
        var loop = inside.Frames.OfType<RunImageLoopFrame>().Single();
        var tampered = inside with { Frames = [.. inside.Frames.Select(candidate => candidate is RunImageLoopFrame ? loop with { Index = 99 } : candidate)] };
        var process = world.BootForStart();
        var outputs = RunImageValues.Canonicalize(process.Program, leaf, new Dictionary<string, object?> { ["N"] = 1L });

        var apply = () => MachineCore.Apply(process.Program, process.Policy, tampered, new LeafCompleted(outputs.Json, null), CoreWorld.Start);

        apply.Should().Throw<RunImageException>().Which.Code.Should().Be(MachineRules.ImageFrameMismatch);
    }

    [Fact]
    public async Task A_retry_backoff_on_a_frame_that_is_not_at_its_entry_is_refused_by_name()
    {
        var (world, run) = await Ran("container: a retried container restarts its body once per attempt");
        var inside = run.Steps.First(step => step.Image.Frames.OfType<RunImageRegionFrame>().Any() && step.Image.Pending is RunImageStarted).Image;
        var tampered = inside with { Frames = [.. inside.Frames.Select(candidate => candidate is RunImageRegionFrame region ? region with { NotBefore = CoreWorld.Start } : candidate)] };
        var process = world.BootForStart();

        var decide = () => MachineCore.Decide(process.Program, process.Policy, tampered, CoreWorld.Start);

        decide.Should().Throw<RunImageException>().Which.Code.Should().Be(MachineRules.ImageFrameMismatch);
    }

    [Fact]
    public async Task An_evaluation_leaf_that_is_reported_timed_out_with_nothing_due_is_refused()
    {
        var (world, run) = await Ran("container: ForLoop collecting a declared output");
        var started = run.Steps.First(step => step.Image.Pending is RunImageStarted pending && pending.Node.ToMachine() == MachineNodePath.Of("f")).Image;
        var process = world.BootForStart();

        var apply = () => MachineCore.Apply(process.Program, process.Policy, started, new LeafTimedOut(null), CoreWorld.Start);

        apply.Should().Throw<MachineStepException>().Which.Code.Should().Be(MachineRules.TimeoutNotDue);
    }

    [Fact]
    public async Task A_run_resumed_after_a_region_deadline_has_passed_ends_the_region_at_once()
    {
        var probe = await Drive(World("container: a timeout under FailWorkflow"));
        var cut = probe.Steps.First(step => step.Image.Pending is RunImageStarted && step.Image.Frames.OfType<RunImageRegionFrame>().Any());
        var deadline = cut.Image.Frames.OfType<RunImageRegionFrame>().Single().Deadline!.Value;
        var fresh = World("container: a timeout under FailWorkflow");
        fresh.Clock.SetUtcNow(deadline.AddSeconds(30));

        var resumed = await new MachineReferenceDriver(fresh).ResumeAsync(RunImageSerializer.Deserialize(RunImageSerializer.Serialize(cut.Image).Utf8Json));

        resumed.Outcome.Should().BeOfType<MachineOutcome.Failed>().Which.Failure.Message.Should().StartWith("The operation didn't complete within the allowed timeout");
        resumed.Events.OfType<NodeStarted>().Should().BeEmpty("the leaf is not run again once its region is over");
    }

    [Fact]
    public void A_declared_sub_canvas_with_no_compiled_canvas_is_refused_by_name()
    {
        var program = M4Programs.Of("container: IfElse takes the Then branch").Create().Compiled;
        var canvases = program.Program.Canvases.Where(canvas => canvas.CanvasPath.Segments.LastOrDefault().BranchName != "Else");
        var tampered = new ReeveWorkflow.Core.Compilation.WorkflowProgram([.. canvases]);

        var lower = () => MachineLowering.Lower(tampered, program.WorkflowId, program.Verdict);

        lower.Should().Throw<MachineLoweringException>().Which.Code.Should().Be(MachineLoweringRules.ContainerShapeUnexpected);
    }

    [Fact]
    public async Task A_container_whose_factory_is_not_the_standard_one_is_refused_at_the_start_by_name()
    {
        var (world, _) = await Ran("container: ForLoop collecting a declared output");
        var process = world.BootForStart();
        var foreign = process.Policy with
        {
            Blocks = process.Policy.Blocks.ToDictionary(entry => entry.Key, entry => entry.Key == "ForLoop" ? entry.Value with { IsStandard = false } : entry.Value),
        };

        var start = () => MachineCore.Start(process.Linked!, foreign, world.Start, CoreWorld.Start);

        start.Should().Throw<MachineStepException>().Which.Code.Should().Be(MachineRules.ContainerFactoryNotStandard);
    }

    [Fact]
    public async Task A_ten_thousand_item_iterate_over_of_pure_body_nodes_completes_with_the_typed_list()
    {
        var world = ContainerPrograms.Big().World().World.WithStart(new MachineRunStart(CoreWorld.ExecutionId, CoreWorld.UserId, new Dictionary<string, object?> { ["Name"] = "n" }, null, null, [], null, null));
        var run = await Drive(world);

        var list = RunImageValues.ReadRunOutputs(world.Compiled.Lower(), run.Outcome.Should().BeOfType<MachineOutcome.Completed>().Which.Outputs)["R"].Should().BeAssignableTo<IList<long>>().Subject;
        list.Should().HaveCount(10_000);
        list[0].Should().Be(0);
        list[9_999].Should().Be(9_999);
    }


    private async Task<RunImageException> RefusedAt(string name, string container, Func<RunImageLoopFrame, RunImageLoopFrame> tamper, string output)
    {
        var (world, run) = await Ran(name);
        var leaf = MachineNodePath.Of(new MachineNodeSegment(container, null), new MachineNodeSegment("c", "Body"));
        var inside = run.Steps.First(step => step.Image.Pending is RunImageStarted started && started.Node.ToMachine() == leaf && step.Image.Frames.OfType<RunImageLoopFrame>().Any()).Image;
        var tampered = inside with { Frames = [.. inside.Frames.Select(candidate => candidate is RunImageLoopFrame loop ? tamper(loop) : candidate)] };
        var process = world.BootForStart();
        var outputs = RunImageValues.Canonicalize(process.Program, leaf, new Dictionary<string, object?> { [output] = output == "N" ? 1L : true });

        var apply = () => MachineCore.Apply(process.Program, process.Policy, tampered, new LeafCompleted(outputs.Json, null), CoreWorld.Start);

        return apply.Should().Throw<RunImageException>().Which;
    }

    [Fact]
    public async Task A_while_frame_past_its_limit_is_refused_by_name_and_not_failed_under_the_policy_of_the_container()
    {
        var refused = await RefusedAt("container: WhileLoop over its limit under EmitError", "w", loop => loop with { Index = 5 }, "Continue");

        refused.Code.Should().Be(MachineRules.ImageFrameMismatch);
    }

    [Fact]
    public async Task A_for_frame_past_its_limit_or_off_the_value_its_iterations_reached_is_refused_by_name()
    {
        static System.Text.Json.JsonElement Number(string text) => System.Text.Json.JsonDocument.Parse(text).RootElement.Clone();
        var squares = (int count) => new Dictionary<string, IReadOnlyList<System.Text.Json.JsonElement>> { ["Squares"] = [.. Enumerable.Repeat(Number("null"), count)] };

        var pastTheLimit = await RefusedAt("container: ForLoop over its limit", "f", loop => loop with { Index = 2, Current = Number("2"), Collected = squares(2) }, "N");
        var offTheValue = await RefusedAt("container: ForLoop over its limit", "f", loop => loop with { Index = 1, Current = Number("99"), Collected = squares(1) }, "N");

        pastTheLimit.Code.Should().Be(MachineRules.ImageFrameMismatch);
        offTheValue.Code.Should().Be(MachineRules.ImageFrameMismatch);
        offTheValue.Message.Should().Contain("could have reached");
    }

    [Fact]
    public async Task The_policy_of_a_host_that_registers_its_own_factory_under_a_container_id_marks_it_not_standard()
    {
        var (world, _) = await Ran("container: ForLoop collecting a declared output");
        var process = world.BootForStart();
        var foreign = new ForeignForLoop(world.NewBlocks());

        var policy = MachineBlockPolicy.For(process.Program, foreign, world.Options);

        policy.Blocks["ForLoop"].IsStandard.Should().BeFalse();
        process.Policy.Blocks["ForLoop"].IsStandard.Should().BeTrue();
    }

    private sealed class ForeignForLoop(IWorkflowBlocks inner) : IWorkflowBlocks
    {
        private readonly IWorkflowBlockFactory foreign = new EmitBlock(PortValueType.Int, _ => 0L, "ForLoop");

        public IWorkflowBlockFactory? Find(string blockTypeId) => blockTypeId == "ForLoop" ? foreign : inner.Find(blockTypeId);

        public bool ContainsPrivilegedBlock(string? definitionJson) => inner.ContainsPrivilegedBlock(definitionJson);

        public IReadOnlyCollection<IWorkflowBlockFactory> GetAll() => inner.GetAll();
    }

    [Fact]
    public async Task A_step_decodes_the_inputs_of_a_container_once_however_many_iterations_it_runs()
    {
        foreach (var (scenario, pure) in new[] { (ContainerPrograms.Big(50), true), (ContainerPrograms.Of("container: ForLoop collecting a declared output"), false) })
        {
            var world = scenario.World().World.WithStart(new MachineRunStart(CoreWorld.ExecutionId, CoreWorld.UserId, new Dictionary<string, object?> { ["Name"] = "n" }, null, null, [], null, null));
            var run = await Drive(world);
            var process = world.BootForStart();
            var counts = new List<int>();

            for (var index = 1; index < run.Steps.Count; index++)
            {
                var step = run.Steps[index];
                var transition = new MachineTransition(process.Program, process.Policy, run.Steps[index - 1].Image, step.At);
                transition.Apply(step.Input!);
                counts.Add(transition.InputsDecoded);
            }

            counts.Should().OnlyContain(count => count <= 1);
            counts.Should().Contain(1);
            if (pure)
                counts.Count(count => count == 1).Should().BeGreaterThan(0, "all fifty iterations of a pure body run in one step");
        }
    }
}
