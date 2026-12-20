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
        public bool Faulted { get; set; }

        public string Namespace => "trigger";

        public NamespacePathCheckAnswer CheckWithKeyType(IReadOnlyList<string> segments) =>
            Faulted ? throw new InvalidOperationException("the namespace is down")
            : segments is ["k"] ? new(NamespacePathCheck.Yes, "String") : NamespacePathCheckAnswer.No;
    }

    private sealed class TriggerResolver(ExpressionNamespaceScope scope) : IExpressionNamespaceResolver
    {
        public string Namespace => "trigger";

        public ResolveResult Resolve(string[] segments) =>
            scope.TriggerEnvelope?.Payload.TryGetValue(segments[0], out var value) == true ? ResolveResult.Resolved(value) : ResolveResult.Failed();
    }

    private static IReadOnlyList<WorkflowExpressionNamespace> Namespaces(TriggerCheck? check = null) =>
        [new("trigger", 1, check ?? new TriggerCheck(), (scope, _) => Task.FromResult<IExpressionNamespaceResolver>(new TriggerResolver(scope)))];

    private static CoreWorld Reading(TriggerCheck? check = null) => Custom(
        Graph(
            [StartNode(), Node("t", "Expression", new Dictionary<string, object?> { ["Expression"] = "expr:${trigger.k}" }), Node("out", WorkflowGraphHelpers.WorkflowOutputBlockTypeId)],
            [Edge("e0", "start", "t"), Edge("o1", "t", "out", ("Result", "Value"))]),
        Signature(inputs: [("Name", PortValueType.String, false)], outputs: [("Value", PortValueType.String, false)]),
        compilation: new CompilationOptions { NamespaceRegistrations = Namespaces(check) }, namespaces: Namespaces(check));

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
    public void An_empty_payload_with_no_trigger_id_gives_no_trigger_and_a_trigger_id_with_no_envelope_gives_an_envelope_at_the_start()
    {
        var empty = Reading();
        var bare = Reading();

        var none = MachineCore.Start(empty.Linked, empty.Policy, empty.BeginWith(Params, null, new TriggerEnvelope(Start.AddMinutes(-5), new Dictionary<string, object?>())), Start).Image;
        var identified = MachineCore.Start(bare.Linked, bare.Policy, bare.BeginWith(Params, TriggerId), Start).Image;

        none.Trigger.Should().BeNull();
        identified.Trigger!.Terms.Should().BeEmpty();
        identified.Trigger.Envelope.GetProperty("firedAt").GetDateTimeOffset().Should().Be(Start);
    }

    [Fact]
    public void A_reserved_key_gets_its_term_whatever_the_namespace_answers_and_reads_back_from_a_stored_image()
    {
        var world = Reading();

        var image = MachineCore.Start(world.Linked, world.Policy, Fire(world, TriggerId, ("id", "row-7"), ("firedAt", Start), ("k", "door")), Start).Image;
        var stored = RunImageSerializer.Deserialize(RunImageSerializer.Serialize(image).Utf8Json);
        var (id, envelope) = RunImageValues.ReadTrigger(stored, new CompilationOptions().Vocabulary);

        image.Trigger!.Terms.Keys.Should().BeEquivalentTo("id", "firedAt", "k");
        id.Should().Be(TriggerId);
        envelope!.Payload["id"].Should().Be("row-7");
        envelope.Payload["firedAt"].Should().Be(Start);
        envelope.Payload["k"].Should().Be("door");
    }

    [Fact]
    public void A_trigger_namespace_check_that_throws_refuses_the_start_as_a_faulted_admission()
    {
        var check = new TriggerCheck();
        var world = Reading(check);
        check.Faulted = true;

        var refused = Record.Exception(() => MachineCore.Start(world.Linked, world.Policy, Fire(world, TriggerId, ("k", "door")), Start));

        var fault = refused.Should().BeOfType<WorkflowStartRefusedException>().Subject;
        fault.Code.Should().Be(WorkflowStartRefusalCodes.AdmissionFaulted);
        fault.Message.Should().Be("Whether this workflow may start could not be answered.");
        fault.InnerException.Should().BeOfType<InvalidOperationException>();
    }

    [Fact]
    public void A_payload_given_to_a_leaf_runner_built_without_compilation_options_is_refused_naming_the_key_and_the_remedy()
    {
        var world = Reading();
        var bare = world.World.WithCompiled(world.Root with { Compilation = null }).BootForStart();

        var refused = Record.Exception(() => MachineCore.Start(bare.Linked!, bare.Policy, Fire(world, TriggerId, ("z", "x"), ("k", "door")), Start));

        var exception = refused.Should().BeOfType<RunImageException>().Subject;
        exception.Code.Should().Be(RunImageRules.ConstantNotCanonical);
        exception.Message.Should().Contain("Trigger payload 'k'").And.Contain("Build the leaf runner with the CompilationOptions the host compiles with.");
    }

    [Fact]
    public void A_leaf_runner_built_without_compilation_options_starts_a_run_whose_trigger_has_no_payload()
    {
        var world = Reading();
        var bare = world.World.WithCompiled(world.Root with { Compilation = null }).BootForStart();

        var image = MachineCore.Start(bare.Linked!, bare.Policy, world.BeginWith(Params, TriggerId), Start).Image;

        image.Trigger.Should().NotBeNull();
    }

    [Fact]
    public void A_parameter_that_does_not_read_as_its_type_is_refused_with_the_payload_findings_in_one_exception_parameters_first()
    {
        var world = Reading();
        var start = world.BeginWith(new Dictionary<string, object?> { ["Name"] = 5L }, TriggerId, new TriggerEnvelope(Start, new Dictionary<string, object?> { ["k"] = 5L }));

        var refused = Record.Exception(() => MachineCore.Start(world.Linked, world.Policy, start, Start));

        var findings = refused.Should().BeOfType<WorkflowStartFindingsException>().Subject;
        findings.Reason.Should().Be(WorkflowFailureReasons.StartArgumentsInvalid);
        findings.Findings.Select(finding => (finding.Code, finding.Parameter)).Should().Equal(
            (WorkflowStartArgumentCodes.TypeMismatch, "Name"), (WorkflowStartArgumentCodes.TypeMismatch, "trigger.k"));
    }

    [Fact]
    public void An_argument_the_workflow_does_not_declare_is_refused_as_1x_refuses_it()
    {
        var world = Reading();

        var refused = Record.Exception(() => MachineCore.Start(world.Linked, world.Policy, world.BeginWith(new Dictionary<string, object?> { ["Stray"] = "x" }), Start));

        refused.Should().BeOfType<WorkflowStartFindingsException>().Which.Findings.Select(finding => finding.Code).Should().Equal(
            WorkflowStartArgumentCodes.Unknown);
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
