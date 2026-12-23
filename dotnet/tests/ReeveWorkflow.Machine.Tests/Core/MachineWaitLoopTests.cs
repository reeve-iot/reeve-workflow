using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;
using ReeveWorkflow.Machine.Tests.Leaf;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;
using static ReeveWorkflow.Machine.Tests.Core.ContainerPrograms;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineWaitLoopTests
{
    private static readonly DateTimeOffset T = CoreWorld.Start;

    private static readonly PortValueType Texts = PortValueType.OfDeclaration("Collection<String?>");

    private static Dictionary<string, WorkflowDefinition> Waiting(string collected) =>
        Body(Canvas([Node("w", WaitBlock.DefaultTypeId)], Edge("e0", "bin", "w"), Edge("o", "w", "bout", ("Out", collected))));

    private static WaitWorld World(WorkflowNodeDefinition[] nodes, WorkflowConnectionDefinition[] edges, (string From, string To, PortValueType Type)[] outputs)
    {
        var clock = new FakeTimeProvider(T);
        var state = new RecordingLedger();
        var plan = new WaitPlan().Trigger("w", ["k"]);
        var world = CoreWorld.Custom(
            Graph([StartNode(), .. nodes, Output()], [.. edges, Edge("end", "f", "out", [.. outputs.Select(output => (output.From, output.To))])]),
            Out([.. outputs.Select(output => (output.To, output.Type))]), state,
            [new WaitBlock(state, plan), new CountBlock(state), new SourceBlock()], clock: clock);
        return new WaitWorld(world, plan, clock);
    }

    private static WaitWorld ForLoop() => World(
        [Box("f", "ForLoop", Config(("To", 3)), Waiting("Seen"), declared: "Seen", declaredType: PortValueType.String)],
        [Edge("e0", "start", "f")], [("Seen", "All", Texts), ("Iterations", "Count", PortValueType.Int)]);

    private static WaitWorld IterateOver() => World(
        [Node("src2", "src"), Box("f", "IterateOver", [], Waiting("Result"))],
        [Edge("e0", "start", "src2"), Edge("e1", "src2", "f", ("Items", "Collection"))], [("Results", "All", Texts)]);

    private static WaitWorld WhileLoop() => World(
        [Box("f", "WhileLoop", [], Body(Canvas(
            [Lib("c", CountBlock.Id, ("Limit", 3)), Node("w", WaitBlock.DefaultTypeId)],
            Edge("e0", "bin", "c"), Edge("e1", "c", "w"), Edge("o", "c", "bout", ("Continue", "Continue")))))],
        [Edge("e0", "start", "f")], [("Iterations", "Count", PortValueType.Int)]);

    private static async Task<(MachineDriveResult Through, RunImage Parked, WaitWorld Fresh, MachineDriveResult Resumed)> ParkAndResume(
        Func<WaitWorld> create, int iterations)
    {
        var deliveries = Enumerable.Range(1, iterations)
            .Select(hour => new MachineDelivery(T.AddHours(hour), "k", new Dictionary<string, object?> { ["data"] = $"d{hour}" }))
            .ToList();
        var first = create();
        var through = await new MachineReferenceDriver(first.World.World.WithStart(first.World.Begin()).WithDeliveries(deliveries)).RunAsync();
        var parked = through.Steps.Last(step => step.Image.Pending is RunImageWaiting).Image;
        var fresh = create();
        fresh.Clock.SetUtcNow(T.AddHours(iterations - 1));
        var resumed = await new MachineReferenceDriver(fresh.World.World.WithStart(fresh.World.Begin()).WithDeliveries(deliveries))
            .ResumeAsync(RunImageSerializer.Deserialize(RunImageSerializer.Serialize(parked).Utf8Json));
        through.Events.OfType<NodeWaiting>().Should().HaveCount(iterations);
        first.State.CallsOf("w").Should().Be(iterations);
        parked.Frames.OfType<RunImageLoopFrame>().Single().Index.Should().Be(iterations - 1);
        return (through, parked, fresh, resumed);
    }

    [Theory]
    [InlineData("ForLoop", 3)]
    [InlineData("IterateOver", 5)]
    public async Task A_loop_that_waits_in_every_iteration_keeps_what_it_collected_when_it_resumes_from_a_parked_image(string kind, int iterations)
    {
        var (_, _, fresh, resumed) = await ParkAndResume(kind == "ForLoop" ? ForLoop : IterateOver, iterations);

        var outputs = resumed.Outcome.Should().BeOfType<MachineOutcome.Completed>().Which.Outputs;
        outputs["All"].EnumerateArray().Select(item => item.GetString()).Should()
            .Equal(Enumerable.Range(1, iterations).Select(hour => $"w(satisfied:\"d{hour}\")"));
        fresh.State.CallLog().Should().BeEmpty();
    }

    [Fact]
    public async Task A_while_loop_that_waits_in_every_iteration_ends_after_its_resume_and_runs_no_body_block_again()
    {
        var (_, _, fresh, resumed) = await ParkAndResume(WhileLoop, 3);

        resumed.Outcome.Should().BeOfType<MachineOutcome.Completed>().Which.Outputs["Count"].GetInt64().Should().Be(3L);
        fresh.State.CallLog().Should().BeEmpty();
    }

    private sealed class Sink : IWorkflowBlockFactory, IWorkflowBlockPlugin
    {
        public List<object?> Received { get; } = [];


        public string BlockTypeId => "sink";
        public string DisplayName => BlockTypeId;
        public string Description => "";
        public string Category => "test";
        public bool IsIdempotent => true;
        public IReadOnlyCollection<BlockPortDefinition> Inputs => [new("Items", "Items", PortValueType.OfDeclaration("Collection<Int>"), true)];
        public IReadOnlyCollection<BlockPortDefinition> Outputs => [];
        public IWorkflowBlockPlugin Create() => this;

        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
        {
            Received.Add(inputs["Items"]);
            return Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>());
        }
    }

    [Fact]
    public async Task What_a_filter_kept_reaches_the_next_block_as_a_list_of_the_item_type()
    {
        var sink = new Sink();
        var world = CoreWorld.Custom(
            Graph(
                [StartNode(), Node("src2", "src"), Lib("flt", "Filter", ("Predicate", "expr:${item} > 2")), Node("s", "sink"), Output()],
                [Edge("e0", "start", "src2"), Edge("e1", "src2", "flt", ("Items", "Collection")), Edge("e2", "flt", "s", ("Filtered", "Items")),
                 Edge("e3", "s", "out")]),
            Out(), null, [new SourceBlock(), sink]);

        var driven = await new MachineReferenceDriver(world.World.WithStart(world.Begin())).RunAsync();

        driven.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        sink.Received.Should().ContainSingle().Which.Should().BeAssignableTo<IList<long>>().Which.Should().Equal(3L, 5L, 4L);
    }
}
