using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Machine.Testing;
using ReeveWorkflow.Machine.Tests.Leaf;
using ReeveWorkflow.Machine.Tests.Support;
using static ReeveWorkflow.Machine.Tests.Core.CallPrograms;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineCallImageTests
{
    private const string Nested = "call: nested calls three deep with the same node ids";

    [Fact]
    public async Task An_image_inside_nested_calls_round_trips_with_its_whole_call_stack_and_resumes()
    {
        var scenario = ScenarioOf(Nested);
        var world = scenario.World();
        var driven = await new MachineReferenceDriver(world.World.WithStart(scenario.Begin(world))).RunAsync();
        var deep = driven.Steps.First(step => step.Image.Frames.OfType<RunImageCallFrame>().Count() == 3 && step.Image.Pending is RunImageNotPending);

        var read = RunImageSerializer.Deserialize(RunImageSerializer.Serialize(deep.Image).Utf8Json);
        var resumed = await new MachineReferenceDriver(scenario.World().World).ResumeAsync(read);

        read.Frames.OfType<RunImageCallFrame>().Select(frame => frame.Callee).Should().Equal(A, B, C);
        read.Frames.OfType<RunImageCallFrame>().Select(frame => frame.Node.ToMachine().ToString()).Should().Equal("c", "$wf:" + A.ToString("N") + "/c@callee", "$wf:" + B.ToString("N") + "/c@callee");
        resumed.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        driven.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        resumed.Image.Frames.Should().BeEmpty();
    }

    [Fact]
    public async Task A_loop_frame_of_a_callee_that_is_a_region_frame_is_refused_when_the_image_is_read()
    {
        var scenario = ScenarioOf("call: a ForLoop inside a callee");
        var world = scenario.World();
        var driven = await new MachineReferenceDriver(world.World.WithStart(scenario.Begin(world))).RunAsync();
        var inside = driven.Steps.First(step => step.Image.Frames.OfType<RunImageCallFrame>().Any() && step.Image.Frames.OfType<RunImageLoopFrame>().Any() && step.Image.Pending is RunImageNotPending);
        var loop = inside.Image.Frames.OfType<RunImageLoopFrame>().First();

        var image = inside.Image with { Frames = [.. inside.Image.Frames.Select(frame => ReferenceEquals(frame, loop) ? new RunImageRegionFrame(loop.Node, inside.At, null, 0, null) : frame)] };

        Record.Exception(() => MachineCore.Decide(world.Program, world.Policy, image, inside.At)).Should().BeOfType<RunImageException>().Which.Code.Should().Be(MachineRules.ImageFrameMismatch);
    }

    [Fact]
    public void A_call_frame_that_misses_a_member_does_not_read()
    {
        var json = System.Text.Encoding.UTF8.GetString(RunImageSerializer.Serialize(Minimal(new RunImageCallFrame(RunImageNodePath.Of(MachineNodePath.Of("c")), A, 3))).Utf8Json);

        var withoutReturn = json.Replace(",\"return\":3", string.Empty, StringComparison.Ordinal);

        withoutReturn.Should().NotBe(json);
        Record.Exception(() => RunImageSerializer.Deserialize(withoutReturn)).Should().BeOfType<RunImageException>().Which.Code.Should().Be(RunImageRules.FormatUnknown);
    }

    [Fact]
    public void A_call_node_with_two_call_frames_of_one_site_is_refused_by_the_serializer()
    {
        var frame = new RunImageCallFrame(RunImageNodePath.Of(MachineNodePath.Of("c")), A, 3);

        Record.Exception(() => RunImageSerializer.Serialize(Minimal(frame, frame))).Should().BeOfType<RunImageException>().Which.Code.Should().Be(RunImageRules.EntryRepeated);
    }

    [Fact]
    public async Task A_callee_whose_block_is_not_registered_refuses_the_start_even_when_the_root_registers_everything_it_runs()
    {
        var world = ScenarioOf("call: a callee of one leaf").World();
        var policy = world.Policy with { Blocks = world.Policy.Blocks.Where(entry => entry.Key != CountBlock.Id).ToDictionary() };

        var refused = Record.Exception(() => MachineCore.Start(world.Linked, policy, world.Begin(), CoreWorld.Start));

        refused.Should().BeOfType<MachineStepException>().Which.Code.Should().Be(MachineRules.BlockNotRegistered);
        await Task.CompletedTask;
    }

    [Fact]
    public void A_call_whose_factory_is_not_the_standard_call_refuses_the_start_and_a_derived_one_is_accepted()
    {
        var world = ScenarioOf("call: a callee of one leaf").World();
        var facts = world.Policy.Blocks["SubWorkflow"];

        var refused = Record.Exception(() => MachineCore.Start(
            world.Linked, world.Policy with { Blocks = world.Policy.Blocks.ToDictionary(entry => entry.Key, entry => entry.Key == "SubWorkflow" ? facts with { IsStandardCall = false } : entry.Value) },
            world.Begin(), CoreWorld.Start));
        var derived = MachineBlockPolicy.For(world.Program, LeafWorld.BlocksWith(new DerivedCall(), new CountBlock(new RecordingLedger())), world.Options);

        facts.IsStandardCall.Should().BeTrue();
        refused.Should().BeOfType<MachineStepException>().Which.Code.Should().Be(MachineRules.CallFactoryNotStandard);
        derived.Blocks["SubWorkflow"].IsStandardCall.Should().BeTrue();
    }

    private sealed class DerivedCall : ReeveWorkflow.Blocks.SubWorkflowBlockFactory;

    private sealed class DerivedCallWithSecretInput : ReeveWorkflow.Blocks.SubWorkflowBlockFactory, IWorkflowBlockFactory
    {
        public new IReadOnlyCollection<BlockPortDefinition> Inputs { get; } =
        [
            new("WorkflowId", "Workflow ID", PortValueType.String, true),
            new("Key", "Key", PortValueType.MapOf(PortValueType.String), false) { SecretValues = true },
        ];
    }

    [Fact]
    public void A_call_of_a_standard_derived_block_that_declares_a_secret_input_is_refused_with_the_secret_code_and_not_the_factory_code()
    {
        var ledger = new RecordingLedger();
        var callee = CalleeOf(A, Callee());
        var world = CoreWorld.Custom(Root(Call("call", A)), Sig, ledger, [new SourceBlock(), new CountBlock(ledger), new DerivedCallWithSecretInput()], callees: [callee]);

        var refused = Record.Exception(() => MachineCore.Start(world.Linked, world.Policy, world.Begin(), CoreWorld.Start));

        world.Policy.Blocks["SubWorkflow"].IsStandardCall.Should().BeTrue();
        refused.Should().BeOfType<MachineStepException>().Which.Code.Should().Be(MachineRules.SecretInputNotMaskable);
    }

    private static RunImage Minimal(params RunImageFrame[] frames) => RunImageFixtures.ImageOf(MachineFixtures.FixedProgram()) with { Frames = frames };
}
