using System.Text.Json;
using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;
using ReeveWorkflow.Machine.Tests.Leaf;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;
using static ReeveWorkflow.Machine.Tests.Core.CallPrograms;
using static ReeveWorkflow.Machine.Tests.Core.ContainerPrograms;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineCoreCallTests
{
    private const string Nested = "call: nested calls three deep with the same node ids";

    private static async Task<(CoreWorld World, MachineDriveResult Driven)> Drive(string name, Action<CoreWorld>? script = null)
    {
        var scenario = ScenarioOf(name);
        var world = scenario.World();
        script?.Invoke(world);
        var driven = await new MachineReferenceDriver(world.World.WithStart(scenario.Begin(world))).RunAsync();
        return (world, driven);
    }

    [Fact]
    public async Task Events_name_a_callee_node_by_the_chain_of_call_sites_and_each_call_is_entered_once()
    {
        var (_, driven) = await Drive(Nested);

        driven.Events.OfType<CallEntered>().Select(entered => entered.Node.ToString()).Should().Equal("c", "c/c@callee", "c/c@callee/c@callee");
        driven.Events.OfType<CallEntered>().Select(entered => entered.WorkflowId).Should().Equal(A, B, C);
        driven.Events.OfType<NodeStarted>().Select(started => started.Node.ToString()).Should().Contain("c/c@callee/c@callee/c@callee");
        driven.Events.OfType<NodeFinished>().Select(finished => finished.Node.ToString()).Should().Equal(
            "c/c@callee/c@callee/c@callee", "c/c@callee/c@callee", "c/c@callee", "c");
    }

    [Fact]
    public async Task A_log_of_a_callee_node_carries_the_call_stack_and_a_log_of_the_root_carries_none()
    {
        var (_, driven) = await Drive(Nested, world => Throwing(world, "c", _ => new InvalidOperationException("deep")));

        var logs = driven.Events.OfType<NodeLogged>().ToList();
        var error = logs.Single(log => log.Level == LogEntryLevel.Error && log.Node.ToString() == "c/c@callee/c@callee/c@callee");
        JsonSerializer.Deserialize<JsonElement>(error.CallStackJson!).EnumerateArray().Select(entry => (entry.GetProperty("node").GetString(), entry.GetProperty("workflowId").GetGuid(), entry.GetProperty("versionId").GetGuid()))
            .Should().Equal(("c", A, VersionOf(A)), ("c/c@callee", B, VersionOf(B)), ("c/c@callee/c@callee", C, VersionOf(C)));
        logs.Where(log => log.Node.ToString() == "c").Should().AllSatisfy(log => log.CallStackJson.Should().BeNull());
        logs.Single(log => log.Node.ToString() == "c/c@callee/c@callee").CallStackJson.Should().NotBeNull().And.Subject.Should().Contain(B.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_start_and_end_of_a_node_carry_the_calls_the_node_sits_in_and_a_call_node_those_of_its_caller(bool calleeFails)
    {
        var (_, driven) = await Drive(Nested, calleeFails ? world => Throwing(world, "c", _ => new InvalidOperationException("deep")) : null);

        string[] outer = ["c"], middle = ["c", "c/c@callee"], inner = ["c", "c/c@callee", "c/c@callee/c@callee"];
        driven.Events.OfType<NodeFinished>().Select(finished => (finished.Node.ToString(), string.Join(' ', CallsOf(finished.CallStackJson))))
            .Should().Equal(
                ("c/c@callee/c@callee/c@callee", string.Join(' ', inner)),
                ("c/c@callee/c@callee", string.Join(' ', middle)),
                ("c/c@callee", string.Join(' ', outer)),
                ("c", ""));
        var started = driven.Events.OfType<NodeStarted>().Single(node => node.Node.ToString() == "c/c@callee/c@callee/c@callee");
        CallsOf(started.CallStackJson).Should().Equal(inner);
        if (calleeFails)
        {
            var logged = driven.Events.OfType<NodeLogged>().Single(log => log.Level == LogEntryLevel.Error && log.Node.Equals(started.Node));
            started.CallStackJson.Should().Be(logged.CallStackJson);
            driven.Events.OfType<NodeFinished>().First().CallStackJson.Should().Be(logged.CallStackJson);
        }
    }

    [Theory]
    [InlineData("call: the call node times out and is retried")]
    [InlineData("call: a Rethrow in a callee reaches the Catch of the caller")]
    public async Task A_retried_or_caught_call_leaves_no_stack_on_the_nodes_of_the_caller(string name)
    {
        var (_, driven) = await Drive(name);

        var nodes = driven.Events.OfType<NodeStarted>().Select(started => (Path: started.Node.ToString(), started.CallStackJson))
            .Concat(driven.Events.OfType<NodeFinished>().Select(finished => (Path: finished.Node.ToString(), finished.CallStackJson)))
            .ToList();
        nodes.Should().Contain(node => node.Path.Contains("@callee")).And.Contain(node => !node.Path.Contains("@callee"));
        nodes.Should().AllSatisfy(node => CallsOf(node.CallStackJson).Should().HaveCount(node.Path.Split("@callee").Length - 1, node.Path));
    }

    private static IEnumerable<string> CallsOf(string? callStackJson) =>
        callStackJson is null ? [] : JsonSerializer.Deserialize<JsonElement>(callStackJson).EnumerateArray().Select(entry => entry.GetProperty("node").GetString()!).ToList();

    [Fact]
    public async Task A_call_region_that_times_out_while_the_run_is_inside_the_callee_pops_the_call_frame_and_retries_the_callee()
    {
        var (_, driven) = await Drive("call: the call node times out and is retried", world => { });

        driven.Events.OfType<CallEntered>().Select(entered => entered.RetryAttempt).Should().Equal(0, 1);
        driven.Events.OfType<NodeLogged>().Should().Contain(log => log.Node.ToString() == "call"
            && log.Message.StartsWith("Retrying block 'Run Sub-Workflow' (attempt 1/1) due to: The operation didn't complete within the allowed timeout of '00:00:04'.", StringComparison.Ordinal));
        driven.Steps.Where(step => step.Image.Frames.OfType<RunImageCallFrame>().Any()).Should().NotBeEmpty();
        driven.Image.Frames.Should().BeEmpty();
        driven.Outcome.Should().BeOfType<MachineOutcome.Completed>();
    }

    [Fact]
    public async Task The_default_timeout_of_a_call_node_is_thirty_seconds()
    {
        var (_, driven) = await Drive("call: the default timeout of the call node is 30 seconds");

        var step = driven.Events.OfType<NodeFinished>().Single(finished => finished.Node.ToString() == "call");
        JsonDocument.Parse(step.Error!.ErrorJson).RootElement.GetProperty("message").GetString().Should().Be("The operation didn't complete within the allowed timeout of '00:00:30'.");
        (step.EndedAt - step.StartedAt).Should().Be(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task A_cycle_and_the_eleventh_level_fail_the_call_node_with_the_1x_texts_and_the_cycle_is_checked_first()
    {
        var (_, cycle) = await Drive("call: a cycle through another callee fails the call node under EmitError");
        var (_, deep) = await Drive("call: a chain of eleven callees fails at the eleventh level under EmitError");
        var (_, self) = await Drive("call: the root calls itself once under EmitError");

        cycle.Events.OfType<NodeLogged>().Single(log => log.Level == LogEntryLevel.Warning).Message.Should().Be(
            $"Block 'Run Sub-Workflow' failed with error (EmitError policy): Sub-workflow cycle detected: workflow '{A}' is already running on this execution chain.. Emitting error output.");
        deep.Events.OfType<NodeLogged>().Single(log => log.Level == LogEntryLevel.Warning).Message.Should().Be(
            "Block 'Run Sub-Workflow' failed with error (EmitError policy): Sub-workflow call chain exceeded the maximum depth of 10. Possible runaway recursion.. Emitting error output.");
        self.Events.OfType<NodeFinished>().Count(finished => finished.Error is not null).Should().Be(1, "the root runs once more, and its own call finds the root on the chain");
    }

    [Fact]
    public async Task The_parameters_of_a_calling_instance_survive_a_call_that_fails_on_the_chain()
    {
        var (_, driven) = await Drive("call: a callee that calls itself fails the call node under EmitError and goes on");

        driven.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        driven.Events.OfType<NodeFinished>().Where(finished => finished.Node.ToString() == "call/t@callee")
            .Should().ContainSingle().Which.Inputs.Should().NotBeNull().And.Subject.Should().Match(inputs => MachineCanonical.Json(inputs) == """{"In":"n"}""");
    }

    [Fact]
    public async Task What_the_caller_reads_after_the_call_is_kept_while_the_run_is_inside_the_callee()
    {
        var (_, driven) = await Drive("call: values the caller reads after the call stay alive inside the callee");

        var inside = driven.Steps.Where(step => step.Image.Frames.OfType<RunImageCallFrame>().Any() && step.Image.Ending is null).ToList();
        inside.Should().NotBeEmpty();
        inside.Should().AllSatisfy(step => step.Image.LiveValues.Select(value => value.Node.ToMachine().ToString()).Should().Contain("pre"));
    }

    [Fact]
    public async Task After_a_return_the_image_holds_nothing_of_the_callee_and_no_call_frame()
    {
        var (_, driven) = await Drive("call: the same callee called from two sites");

        var after = driven.Steps.SkipWhile(step => !step.Image.Frames.OfType<RunImageCallFrame>().Any()).SkipWhile(step => step.Image.Frames.OfType<RunImageCallFrame>().Any()).TakeWhile(step => !step.Image.Frames.OfType<RunImageCallFrame>().Any()).ToList();
        after.Should().NotBeEmpty();
        after.Should().AllSatisfy(step =>
        {
            step.Image.Frames.OfType<RunImageCallFrame>().Should().BeEmpty();
            step.Image.LiveValues.Select(value => value.Node.ToMachine().ToString()).Should().NotContain(path => path.StartsWith("$wf:", StringComparison.Ordinal));
        });
    }

    [Fact]
    public async Task A_call_region_that_times_out_inside_a_Try_of_the_callee_drops_that_Try_and_its_Finally()
    {
        var (_, driven) = await Drive("call: the call node times out while the run is inside a Try of the callee");

        driven.Events.OfType<NodeFinished>().Count(finished => finished.Node.ToString().EndsWith("f2@Finally@callee", StringComparison.Ordinal) || finished.Node.ToString().EndsWith("f2@Finally", StringComparison.Ordinal)).Should().Be(1, "the Finally of the aborted attempt does not run");
        driven.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        driven.Image.Handlers.Should().BeEmpty();
    }

    [Fact]
    public async Task A_Rethrow_in_a_callee_is_caught_by_the_Catch_of_the_caller_where_1x_ends_the_run()
    {
        var name = "call: a Rethrow in a callee reaches the Catch of the caller";
        var (_, driven) = await Drive(name);
        var oneXWorld = ScenarioOf(name).World();
        var oneX = await MachineOneXEngine.RunAsync(oneXWorld.Root, oneXWorld.Blocks, ScenarioOf(name).Begin(oneXWorld).Parameters, new MachineOneXEngineOptions { Clock = oneXWorld.World.Tracking });

        MachineCanonical.Outcome(driven.Outcome).Should().Be("completed:{\"Caught\":true,\"Msg\":\"from the callee\",\"V\":\"ff#1\"}");
        driven.Image.Frames.Should().BeEmpty();
        driven.Image.Handlers.Should().BeEmpty();
        oneX.Failure.Should().BeOfType<SubCanvasRethrowException>().Which.Message.Should().Be("from the callee");
        oneX.Runs[0].Steps.Select(step => step.NodeId).Should().BeEmpty("1.x ends the run with no step of the Catch or the Finally");
    }

    [Theory]
    [InlineData("call: the unused-retry warning repeats for each call of a callee", 2)]
    [InlineData("call: the unused-retry warning repeats for each iteration of a loop that calls a callee", 3)]
    public async Task The_unused_retry_warning_of_a_callee_leaf_repeats_for_each_call(string name, int calls)
    {
        var (_, driven) = await Drive(name);

        driven.Events.OfType<NodeLogged>().Where(log => log.Level == LogEntryLevel.Warning && log.Node.ToString().EndsWith("c@callee", StringComparison.Ordinal))
            .Should().HaveCount(calls);
    }

    [Fact]
    public async Task A_log_of_a_callee_leaf_carries_the_index_of_the_loop_of_the_callee()
    {
        var (_, driven) = await Drive("call: a leaf of a loop inside a callee fails in its second iteration under ContinueWithDefault");

        driven.Events.OfType<NodeLogged>().Single(log => log.Level == LogEntryLevel.Warning).IterationIndex.Should().Be(1);
    }

    [Fact]
    public async Task A_log_of_a_callee_leaf_outside_a_loop_of_its_own_carries_the_index_of_the_loop_of_the_caller()
    {
        var (_, driven) = await Drive("call: the unused-retry warning repeats for each iteration of a loop that calls a callee");

        driven.Events.OfType<NodeLogged>().Where(log => log.Level == LogEntryLevel.Warning && log.Node.ToString().EndsWith("c@callee", StringComparison.Ordinal))
            .Select(log => log.IterationIndex).Should().Equal(0, 1, 2);
    }

    [Fact]
    public async Task A_call_region_that_times_out_inside_a_loop_of_the_callee_unwinds_the_loop_frame_with_the_call_frame()
    {
        var (_, driven) = await Drive("call: a ForLoop inside a callee when the call region times out inside the loop");

        driven.Steps.Should().Contain(step => step.Image.Frames.OfType<RunImageCallFrame>().Any() && step.Image.Frames.OfType<RunImageLoopFrame>().Any());
        var retried = driven.Steps.First(step => step.Image.Frames.OfType<RunImageRegionFrame>().Any(frame => frame.RetryAttempt == 1));
        retried.Image.Frames.Should().AllBeOfType<RunImageRegionFrame>().And.HaveCount(1);
        driven.Outcome.Should().BeOfType<MachineOutcome.Completed>();
    }

    [Fact]
    public async Task An_argument_that_cannot_be_written_to_the_callee_fails_the_call_region_with_no_frame_and_no_callee_value_left()
    {
        var noName = Graph([StartNode(), Lib("c", CountBlock.Id), Output()], [Edge("e0", "start", "c"), Edge("o", "c", "out", ("Out", "Result"))]);
        CanvasSignature Taking(PortValueType type) => Signature(inputs: [("Name", type, false)], outputs: [("Result", PortValueType.String, false)]);
        var ledger = new RecordingLedger();
        var world = CoreWorld.Custom(
            Graph([StartNode(), Call("call", A, Policy(NodeErrorPolicy.EmitError)), Output()], [Edge("e0", "start", "call", ("Name", "Name")), Edge("o", "call", "out", ("Result", "Result"))]),
            Taking(PortValueType.Number), ledger, [new SourceBlock(), new CountBlock(ledger)], callees: [CalleeOf(A, noName, signature: Taking(PortValueType.Number))]);
        var intInput = CalleeOf(A, noName, signature: Taking(PortValueType.Boolean));
        var linked = await (world.Root with { Callees = new Dictionary<Guid, MachineCompiledWorkflow> { [A] = intInput } })
            .LinkStartAsync(MachineLinkGates.AllowAll, new MachineLinkStartChecks(world.Blocks, world.Options, CoreWorld.Start), CancellationToken.None);
        var program = linked.Program;
        var policy = MachineBlockPolicy.For(program, world.Blocks, world.Options) with { Compilation = world.Root.Compilation };
        var started = MachineCore.Start(linked, policy, world.BeginWith(new Dictionary<string, object?> { ["Name"] = 1.5 }), CoreWorld.Start).Image;
        var invoke = MachineCore.Decide(program, policy, started, CoreWorld.Start).Should().BeOfType<InvokeLeaf>().Subject;
        var running = MachineCore.Apply(program, policy, started, new LeafStarted(invoke.Node), CoreWorld.Start).Image;
        var evaluated = RunImageValues.Canonicalize(program, invoke.Node.InputsOf(), new Dictionary<string, object?> { ["Name"] = 1.5 });

        var step = MachineCore.Apply(program, policy, running, new LeafCompleted(evaluated.Json, null), CoreWorld.Start);

        step.Events.OfType<CallEntered>().Should().BeEmpty();
        step.Events.OfType<NodeFinished>().Single(finished => finished.Node.ToString() == "call").Outputs!["_error"].ToString().Should().Contain("has no canonical JSON form");
        step.Image.Frames.Should().BeEmpty();
        step.Image.LiveValues.Select(value => value.Node.ToMachine().ToString()).Should().NotContain(path => path.StartsWith("$wf:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_callee_leaf_sees_the_workflow_owner_of_the_callee_and_the_run_it_belongs_to()
    {
        var seen = new List<(string Node, Guid User, Guid Execution)>();
        var probe = new ProbeBlock(seen);
        var callee = MachineCompiledWorkflow.Compile(
            Graph([StartNode(), Lib("p", ProbeBlock.Id), Output()], [Edge("e0", "start", "p", ("Name", "In")), Edge("o", "p", "out", ("Out", "Result"))]),
            new CatalogueBlockShapeSource(ReeveWorkflow.Machine.Tests.Leaf.LeafWorld.BlocksWith(probe)), Sig, null, null, A, VersionOf(A));
        var ledger = new RecordingLedger();
        var world = CoreWorld.Custom(Root(Call("call", A)), Sig, ledger, [new SourceBlock(), new CountBlock(ledger), probe], callees: [callee]);

        await new MachineReferenceDriver(world.World.WithStart(world.Begin())).RunAsync();

        seen.Should().ContainSingle().Which.Should().Be(("p", callee.OwnerId, CoreWorld.ExecutionId));
        callee.OwnerId.Should().NotBe(CoreWorld.UserId);
    }

    [Fact]
    public async Task A_hand_built_image_with_a_wrong_call_frame_is_refused_when_it_is_read()
    {
        var (world, driven) = await Drive(Nested);
        var deep = driven.Steps.First(step => step.Image.Frames.OfType<RunImageCallFrame>().Count() == 3 && step.Image.Pending is RunImageNotPending);
        var frames = deep.Image.Frames.ToList();
        var first = frames.FindIndex(frame => frame is RunImageCallFrame);
        var calls = frames.OfType<RunImageCallFrame>().ToList();

        void Refused(Func<List<RunImageFrame>, List<RunImageFrame>> change, string code = MachineRules.ImageFrameMismatch)
        {
            var image = deep.Image with { Frames = change([.. frames]) };
            var thrown = Record.Exception(() => MachineCore.Decide(world.Program, world.Policy, image, deep.At));
            thrown.Should().BeOfType<RunImageException>().Which.Code.Should().Be(code);
        }

        Refused(list => { list.RemoveAt(first); return list; });
        Refused(list => { list.Insert(first, calls[0]); return list; });
        Refused(list => { list[first] = calls[0] with { Return = calls[0].Return + 1 }; return list; });
        Refused(list => { list[first] = calls[0] with { Callee = C }; return list; });
        Refused(list => { var other = list.FindIndex(first + 1, frame => frame is RunImageCallFrame); (list[first], list[other]) = (list[other], list[first]); return list; });
        Refused(list => { list[first] = new RunImageCallFrame(calls[1].Node, calls[0].Callee, calls[0].Return); return list; });
        Refused(list => { list.Add(calls[2] with { Callee = A }); return list; });
    }

    [Fact]
    public async Task A_handler_outside_its_segment_is_refused_when_the_image_is_read()
    {
        var (world, driven) = await Drive("call: a Try around a call to a callee with a Try of its own");
        var inside = driven.Steps.First(step => step.Image.Frames.OfType<RunImageCallFrame>().Any() && step.Image.Handlers.Count == 2 && step.Image.Pending is RunImageNotPending);

        var withoutOuter = inside.Image with { Handlers = [inside.Image.Handlers[1]] };
        var swapped = inside.Image with { Handlers = [inside.Image.Handlers[1], inside.Image.Handlers[0]] };

        foreach (var image in new[] { withoutOuter, swapped })
        {
            Record.Exception(() => MachineCore.Decide(world.Program, world.Policy, image, inside.At)).Should().BeOfType<RunImageException>()
                .Which.Code.Should().Be(MachineRules.ImageHandlerMismatch);
        }
    }

    [Fact]
    public async Task A_leaf_inside_a_callee_that_asks_to_wait_is_refused_when_its_block_cannot_wait()
    {
        var (world, driven) = await Drive("call: a callee of one leaf");
        var inside = driven.Steps.First(step => step.Image.Pending is RunImageStarted && step.Image.Frames.OfType<RunImageCallFrame>().Any());

        var refused = Record.Exception(() => MachineCore.Apply(world.Program, world.Policy, inside.Image, new LeafWaits(new RunImageWaitUntil(inside.At.AddSeconds(5), 5000), null), inside.At));

        refused.Should().BeOfType<MachineStepException>().Which.Code.Should().Be(MachineRules.BlockCannotWait);
    }
}
