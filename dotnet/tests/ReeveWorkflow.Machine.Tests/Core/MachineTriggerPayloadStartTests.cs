using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;
using static ReeveWorkflow.Machine.Tests.Core.CoreWorld;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineTriggerPayloadStartTests
{
    private static readonly Guid TriggerId = Guid.Parse("66666666-6666-6666-6666-666666666666");

    private sealed class TriggerCheck : IExpressionNamespaceStaticCheck
    {
        public string Namespace => "trigger";

        public NamespacePathCheckAnswer CheckWithKeyType(IReadOnlyList<string> segments) =>
            segments is ["k"] ? new(NamespacePathCheck.Yes, "String") : NamespacePathCheckAnswer.No;
    }

    private sealed class TriggerResolver(ExpressionNamespaceScope scope) : IExpressionNamespaceResolver
    {
        public string Namespace => "trigger";

        public ResolveResult Resolve(string[] segments) =>
            scope.TriggerEnvelope?.Payload.TryGetValue(segments[0], out var value) == true ? ResolveResult.Resolved(value) : ResolveResult.Failed();
    }

    private static IReadOnlyList<WorkflowExpressionNamespace> Namespaces() =>
        [new("trigger", 1, new TriggerCheck(), (scope, _) => Task.FromResult<IExpressionNamespaceResolver>(new TriggerResolver(scope)))];

    private static CoreWorld Reading() => Custom(
        Graph(
            [StartNode(), Node("t", "Expression", new Dictionary<string, object?> { ["Expression"] = "expr:${trigger.k}" }), Node("out", WorkflowGraphHelpers.WorkflowOutputBlockTypeId)],
            [Edge("e0", "start", "t"), Edge("o1", "t", "out", ("Result", "Value"))]),
        Signature(inputs: [("Name", PortValueType.String, false)], outputs: [("Value", PortValueType.String, false)]),
        compilation: new CompilationOptions { NamespaceRegistrations = Namespaces() }, namespaces: Namespaces());

    private static IReadOnlyDictionary<string, object?> Params => new Dictionary<string, object?> { ["Name"] = "n" };

    private static MachineRunStart Fire(CoreWorld world, Guid? triggerId, params (string Key, object? Value)[] payload) =>
        world.BeginWith(Params, triggerId, new TriggerEnvelope(Start.AddMinutes(-5), payload.ToDictionary(field => field.Key, field => field.Value)));

    [Fact]
    public async Task A_machine_started_with_a_payload_key_the_trigger_namespace_types_reads_it_as_1x_does()
    {
        var scenario = new MachineScenario("trigger payload read through the compiled options", () =>
        {
            var world = Reading();
            return world.World.WithStart(Fire(world, TriggerId, ("k", "door")));
        });

        var report = await MachineHarness.DifferentialAsync(scenario);
        var run = await new MachineReferenceDriver(scenario.Create()).RunAsync();

        report.Attempts.Should().Be(1);
        run.Outcome.Should().BeOfType<MachineOutcome.Completed>().Which.Outputs["Value"].GetString().Should().Be("door");
    }

    [Fact]
    public void A_payload_key_the_trigger_namespace_gives_no_term_is_dropped_from_the_image_and_a_typed_key_stays()
    {
        var world = Reading();

        var image = MachineCore.Start(world.Linked, world.Policy, Fire(world, TriggerId, ("k", "door"), ("stranger", "x")), Start).Image;

        image.Trigger!.Terms.Should().Equal(new Dictionary<string, string> { ["k"] = "String" });
        image.Trigger.Envelope.GetProperty("payload").EnumerateObject().Select(field => field.Name).Should().Equal("k");
    }

    [Fact]
    public void A_payload_of_keys_without_terms_leaves_an_empty_payload_for_a_trigger_that_has_an_id_and_no_trigger_for_one_that_has_none()
    {
        var identified = Reading();
        var anonymous = Reading();

        var withId = MachineCore.Start(identified.Linked, identified.Policy, Fire(identified, TriggerId, ("stranger", "x")), Start).Image;
        var withoutId = MachineCore.Start(anonymous.Linked, anonymous.Policy, Fire(anonymous, null, ("stranger", "x")), Start).Image;

        withId.Trigger!.Terms.Should().BeEmpty();
        withId.Trigger.Envelope.TryGetProperty("payload", out _).Should().BeFalse();
        withoutId.Trigger.Should().BeNull();
    }

    [Fact]
    public void A_payload_value_that_does_not_read_as_its_term_refuses_the_start_with_the_text_1x_gives()
    {
        var world = Reading();
        var start = Fire(world, TriggerId, ("k", 5L));

        var refused = Record.Exception(() => MachineCore.Start(world.Linked, world.Policy, start, Start));

        var findings = refused.Should().BeOfType<WorkflowStartFindingsException>().Subject;
        findings.Reason.Should().Be(WorkflowFailureReasons.StartArgumentsInvalid);
        findings.WorkflowId.Should().Be(world.Program.Versions[0].WorkflowId);
        var finding = findings.Findings.Should().ContainSingle().Subject;
        finding.Code.Should().Be(WorkflowStartArgumentCodes.TypeMismatch);
        finding.Message.Should().Be("Payload field 'trigger.k' expects String, received a Int64.");
    }
}
