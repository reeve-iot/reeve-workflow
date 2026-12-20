using AwesomeAssertions;
using ReeveWorkflow.Core.Model;
using static ReeveWorkflow.Machine.Tests.Core.CoreWorld;

using ReeveWorkflow.Machine.Testing;
namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineCoreDrivenTests
{
    private static readonly WorkflowRetryPolicy RunRetry = new() { MaxAttempts = 2, InitialDelayMs = 700, BackoffStrategy = "exponential" };

    internal sealed record Scenario(Func<CoreWorld> World, Func<CoreWorld, MachineRunStart> Begin);

    public static TheoryData<string> Names() => [.. Scenarios.Keys];

    internal static readonly Dictionary<string, Scenario> Scenarios = new()
    {
        ["a plain chain"] = new(() => Chain(["a", "b", "c"]), world => world.Begin()),
        ["every policy that goes on"] = new(() =>
        {
            var world = Chain(["a", "b", "c", "d"], node =>
            {
                node.ErrorPolicy = node.Id switch
                {
                    "a" => new NodeErrorConfig(NodeErrorPolicy.EmitError),
                    "b" => new NodeErrorConfig(NodeErrorPolicy.ContinueWithDefault, """{"Out":"fallback"}"""),
                    "c" => new NodeErrorConfig(NodeErrorPolicy.Skip),
                    _ => null,
                };
            });
            world.State.Throw("a", _ => new InvalidOperationException("a"));
            world.State.Throw("b", _ => new InvalidOperationException("b"));
            world.State.Throw("c", _ => new InvalidOperationException("c"));
            return world;
        }, world => world.Begin()),
        ["a retry with a backoff"] = new(() =>
        {
            var world = Chain(["a", "b"], node =>
            {
                if (node.Id == "b")
                    Configure(node, ("retryCount", 3), ("retryBackoffSeconds", 2));
            });
            world.State.Throw("b", call => call < 3 ? new HttpRequestException("net") : null);
            return world;
        }, world => world.Begin()),
        ["a node timeout that is retried"] = new(() =>
        {
            var world = Chain(["a", "b"], node =>
            {
                if (node.Id == "b")
                    Configure(node, ("timeoutSeconds", 4), ("retryCount", 1), ("retryBackoffSeconds", 1));
            });
            world.State.Hang("b");
            return world;
        }, world => world.Begin()),
        ["two skips that fan into one node"] = new(() => FanIn(), world => world.Begin()),
        ["a failed run that is attempted again"] = new(() =>
        {
            var world = Chain(["a", "b"]);
            world.State.Throw("b", call => call < 2 ? new InvalidOperationException("first attempt") : null);
            return world;
        }, world => world.Begin(timeoutSeconds: 120, retry: RunRetry)),
        ["a run that times out"] = new(() =>
        {
            var world = Chain(["a", "b"]);
            world.State.Hang("b");
            return world;
        }, world => world.Begin(timeoutSeconds: 9)),
    };

    internal static CoreWorld FanIn()
    {
        var world = CoreWorld.FanInOfSkips();
        world.State.Throw("a", _ => new InvalidOperationException("a"));
        world.State.Throw("b", _ => new InvalidOperationException("b"));
        return world;
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task A_run_driven_one_step_per_fresh_instance_with_the_image_as_json_equals_a_continuous_run(string name)
    {
        var scenario = Scenarios[name];
        var continuous = scenario.World();
        var stepwise = scenario.World();

        var expected = await new MachineReferenceDriver(continuous.World).RunAsync(scenario.Begin(continuous));
        var actual = await new MachineReferenceDriver(stepwise.World, new MachineDriverOptions { RebootEveryStep = true }).RunAsync(scenario.Begin(stepwise));

        MachineCanonical.Outcome(actual.Outcome).Should().Be(MachineCanonical.Outcome(expected.Outcome));
        string.Join("\n", MachineCanonical.Events(actual.Events)).Should().Be(string.Join("\n", MachineCanonical.Events(expected.Events)));
        RunImageSerializer.Serialize(actual.Image).Utf8Json.Should().Equal(RunImageSerializer.Serialize(expected.Image).Utf8Json);
        stepwise.State.CallLog().Should().Equal(continuous.State.CallLog());
        expected.Events.Should().NotBeEmpty();
    }

    [Fact]
    public void Decide_and_apply_run_a_whole_run_from_data_alone_with_no_service_of_any_kind()
    {
        var world = Chain(["a", "b"], node =>
        {
            if (node.Id == "b")
                Configure(node, ("retryCount", 1), ("retryBackoffSeconds", 3));
        });
        var program = world.Program;
        var policy = world.Policy;
        var now = Start;
        var image = MachineCore.Start(world.Linked, policy, world.Begin(), now).Image;
        var scripted = new Queue<Func<InvokeLeaf, MachineInput>>(
        [
            invoke => new LeafCompleted(RunImageValues.Canonicalize(program, invoke.Node, new Dictionary<string, object?> { ["Out"] = "first" }).Json, null),
            _ => new LeafFailed(new MachineLeafError("block-failed", null, "net", "HttpRequestException", null, true, false, true), null),
            invoke => new LeafCompleted(RunImageValues.Canonicalize(program, invoke.Node, new Dictionary<string, object?> { ["Out"] = "second" }).Json, null),
        ]);

        for (var guard = 0; guard < 20; guard++)
        {
            switch (MachineCore.Decide(program, policy, image, now))
            {
                case Finished finished:
                    RunImageValues.ReadRunOutputs(program, finished.Outcome.Should().BeOfType<MachineOutcome.Completed>().Which.Outputs)["Result"].Should().Be("second");
                    scripted.Should().BeEmpty();
                    now.Should().Be(Start.AddSeconds(3));
                    return;
                case Wait wait:
                    now = wait.WakeAt!.Value;
                    break;
                case InvokeLeaf invoke:
                    image = MachineCore.Apply(program, policy, image, new LeafStarted(invoke.Node), now).Image;
                    image = MachineCore.Apply(program, policy, image, scripted.Dequeue()(invoke), now).Image;
                    break;
                case Advance advance:
                    image = MachineCore.Apply(program, policy, image, advance.Input, now).Image;
                    break;
            }
        }

        throw new InvalidOperationException("The run did not end.");
    }
}
