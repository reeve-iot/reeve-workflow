using AwesomeAssertions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;
using static ReeveWorkflow.Machine.Tests.Core.ContainerPrograms;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineFailureCodeTests
{
    private const string Code = "own-code";

    private const string Category = "own-category";

    private static WorkflowResumedFaultException Own() => new(Code, Category, "boom");

    private static (string, object)[] Twice => Config(("From", 0), ("To", 2));

    private static WorkflowDefinition TwoBranches() =>
        Canvas([Lib("a", CountBlock.Id), Lib("c", CountBlock.Id)], Edge("e0", "bin", "a"), Edge("e1", "bin", "c"), Edge("o", "c", "bout", ("N", "Squares")));

    private static WorkflowNodeDefinition Loop(string id, WorkflowDefinition body, NodeErrorConfig? policy = null) =>
        Box(id, "ForLoop", Twice, Body(body), policy);

    private static CoreWorld Failing(CoreWorld world, string node = "c")
    {
        Throwing(world, node, _ => Own());
        return world;
    }

    private static Task<MachineDriveResult> Drive(CoreWorld world) =>
        new MachineReferenceDriver(world.World.WithStart(world.Begin())).RunAsync();

    private static CoreWorld InALoop(NodeErrorConfig? policy = null) => Failing(ForLoop(CountingBody(), Twice, policy));

    private static CoreWorld InABranchOfALoop() => Failing(ForLoop(TwoBranches(), Twice));

    private static CoreWorld InAContainerInAContainer() =>
        Failing(ForLoop(Canvas([Loop("inner", Quiet())], Edge("e0", "bin", "inner")), Twice, declared: null));

    private static CoreWorld InACalledWorkflow()
    {
        var called = CallPrograms.World(CallPrograms.Root(CallPrograms.Call("call", CallPrograms.A)), CallPrograms.CalleeOf(CallPrograms.A, CallPrograms.Callee()));
        return Failing(called);
    }

    private static CoreWorld Caught(WorkflowDefinition tryBody, WorkflowDefinition catchBody) =>
        Failing(TryPrograms.Root(TryPrograms.Try("tc", tryBody, catchBody, TryPrograms.Part("fin"))));

    private static WorkflowDefinition LoopInside(string id, WorkflowDefinition body) =>
        Canvas([Loop(id, body)], Edge("e0", "bin", id));

    public static TheoryData<string> Places() => ["a loop", "a parallel branch", "a container in a container", "a called workflow"];

    [Theory]
    [MemberData(nameof(Places))]
    public async Task A_run_that_fails_inside_names_the_code_and_category_of_the_cause(string place)
    {
        var world = place switch
        {
            "a loop" => InALoop(),
            "a parallel branch" => InABranchOfALoop(),
            "a container in a container" => InAContainerInAContainer(),
            _ => InACalledWorkflow(),
        };

        var run = await Drive(world);

        var failure = run.Outcome.Should().BeOfType<MachineOutcome.Failed>().Which.Failure;
        (failure.Code, failure.Category).Should().Be((Code, Category));
    }

    [Fact]
    public async Task A_TryCatch_around_a_container_catches_the_code_and_category_of_the_cause()
    {
        var run = await Drive(Caught(LoopInside("loop", Quiet()), TryPrograms.Part("k")));

        var caught = run.Steps.SelectMany(step => step.Image.Handlers).First(handler => handler.Caught is not null).Caught!;
        (caught.Code, caught.Category).Should().Be((Code, Category));
    }

    [Fact]
    public async Task An_error_a_container_emits_names_the_code_and_category_of_the_cause()
    {
        var run = await Drive(InALoop(new NodeErrorConfig(NodeErrorPolicy.EmitError)));

        var error = run.Events.OfType<NodeFinished>().Single(step => step.Node.NodeId == "f").Outputs!["_error"];
        (error.GetProperty("code").GetString(), error.GetProperty("category").GetString()).Should().Be((Code, Category));
    }

    [Theory]
    [InlineData("a Catch that rethrows")]
    [InlineData("a Catch that rethrows inside a loop")]
    [InlineData("a Catch that fails too")]
    public async Task A_TryCatch_that_does_not_handle_a_failure_passes_its_code_and_category_on(string how)
    {
        var catchBody = how switch
        {
            "a Catch that rethrows" => TryPrograms.Rethrowing(),
            "a Catch that rethrows inside a loop" => LoopInside("again", TryPrograms.Rethrowing()),
            _ => TryPrograms.Part("c"),
        };

        var run = await Drive(Caught(TryPrograms.Part("c", outputs: false), catchBody));

        var failure = run.Outcome.Should().BeOfType<MachineOutcome.Failed>().Which.Failure;
        (failure.Code, failure.Category).Should().Be((Code, Category));
    }

    [Fact]
    public async Task A_container_that_runs_out_of_time_keeps_its_own_code()
    {
        var run = await new MachineReferenceDriver(M4Programs.Of("container: a timeout under FailWorkflow").Create()).RunAsync();

        run.Outcome.Should().BeOfType<MachineOutcome.Failed>().Which.Failure.Code.Should().Be("block-failed");
    }
}
