using ReeveWorkflow.Machine;
using System.Text.Json;
using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Tests.TestSupport;
using ReeveWorkflow.Core.Tests;
using Xunit;

namespace ReeveWorkflow.Machine.Tests.Helpers;

public sealed class StartArgumentAdmissionTests
{
    private static JsonElement Json(string text) => JsonElement.Parse(text);

    private static WorkflowTypeVocabulary Vocabulary => new WorkflowTypeRegistry([]).Current;

    private static CanvasSignature Signature(params (string Name, string Term, bool Required)[] parameters) =>
        new([.. parameters.Select(p => new PortShape(p.Name, PortValueType.Of(p.Term), p.Required))], []);

    [Fact]
    public void A_JSON_argument_is_read_as_its_parameters_term()
    {
        var signature = Signature(("Count", "Int", true), ("Ratio", "Number", true), ("Tags", "Collection<Int>", true),
            ("When", "DateTime", true), ("Doc", "Json", true), ("Name", "String?", true));
        var supplied = new Dictionary<string, object?>
        {
            ["Count"] = Json("3"), ["Ratio"] = Json("4"), ["Tags"] = Json("[1,2]"), ["When"] = Json("\"2026-10-13T10:00:00Z\""),
            ["Doc"] = Json("""{"a":1}"""), ["Name"] = Json("null"),
        };

        var outcome = WorkflowStartArguments.Check(signature, supplied, Vocabulary);

        outcome.Findings.Should().BeEmpty();
        outcome.Values["Count"].Should().BeOfType<long>().Which.Should().Be(3L);
        outcome.Values["Ratio"].Should().BeOfType<double>().Which.Should().Be(4.0);
        outcome.Values["Tags"].Should().BeAssignableTo<IReadOnlyList<long>>().Which.Should().Equal(1L, 2L);
        outcome.Values["When"].Should().BeOfType<DateTimeOffset>().Which.Should().Be(new DateTimeOffset(2026, 10, 13, 10, 0, 0, TimeSpan.Zero));
        outcome.Values["Doc"].Should().BeOfType<JsonElement>().Which.GetProperty("a").GetInt32().Should().Be(1);
        outcome.Values["Name"].Should().BeNull();
    }

    [Fact]
    public void A_CLR_argument_is_checked_against_its_terms_CLR_type_and_only_a_scalar_is_widened()
    {
        var signature = Signature(("Count", "Int", true), ("Tags", "Collection<Int>", true), ("Ratio", "Number", true));
        var tags = new List<long> { 1, 2 };
        var supplied = new Dictionary<string, object?> { ["Count"] = 3, ["Tags"] = tags, ["Ratio"] = 2.5f };

        var outcome = WorkflowStartArguments.Check(signature, supplied, Vocabulary);

        outcome.Findings.Should().BeEmpty();
        outcome.Values["Count"].Should().BeOfType<long>().Which.Should().Be(3L);
        outcome.Values["Tags"].Should().BeSameAs(tags);
        outcome.Values["Ratio"].Should().BeOfType<double>();
    }

    [Theory]
    [InlineData("Collection<Int>", "ints")]
    [InlineData("Collection<String>", "objects")]
    [InlineData("Int", "double-for-int")]
    [InlineData("Json", "node")]
    public void A_CLR_argument_that_is_not_a_value_of_its_term_is_a_mismatch_and_is_never_rebuilt(string term, string kind)
    {
        object argument = kind switch
        {
            "ints" => new[] { 1, 2 },
            "objects" => new List<object?> { "a", "b" },
            "double-for-int" => 1.5,
            _ => System.Text.Json.Nodes.JsonNode.Parse("{}")!,
        };

        var outcome = WorkflowStartArguments.Check(
            Signature(("P", term, true)), new Dictionary<string, object?> { ["P"] = argument }, Vocabulary);

        outcome.Findings.Should().ContainSingle().Which.Code.Should().Be(WorkflowStartArgumentCodes.TypeMismatch);
    }

    [Theory]
    [InlineData("Int", "1.5")]
    [InlineData("Int", "\"3\"")]
    [InlineData("Int", "null")]
    [InlineData("Number", "\"x\"")]
    [InlineData("String", "7")]
    [InlineData("Boolean", "1")]
    [InlineData("DateTime", "\"not a date\"")]
    [InlineData("Collection<Int>", "[1,\"x\"]")]
    [InlineData("Collection<Int>", "{}")]
    public void An_argument_that_is_not_a_value_of_its_term_is_a_type_mismatch_that_never_echoes_it(string term, string argument)
    {
        var outcome = WorkflowStartArguments.Check(
            Signature(("P", term, true)), new Dictionary<string, object?> { ["P"] = Json(argument) }, Vocabulary);

        var finding = outcome.Findings.Should().ContainSingle().Subject;
        (finding.Code, finding.Parameter).Should().Be((WorkflowStartArgumentCodes.TypeMismatch, "P"));
        finding.Message.Should().Contain(term).And.NotContain("not a date");
    }

    public sealed record Color(int R, int G, int B);

    private static WorkflowTypeVocabulary ColorVocabulary => new WorkflowTypeRegistry([new WorkflowTypeRecord("Color", typeof(Color))
    {
        Claims = new HashSet<WorkflowCapability> { WorkflowCapability.JsonSerializable },
        JsonTypeInfo = StrictJson.Info(typeof(Color)),
    }]).Current;

    [Theory]
    [InlineData("Json", """{"a":{"k":1,"k":2}}""")]
    [InlineData("Collection<Json>", """[{"k":1,"k":2}]""")]
    [InlineData("Color", """{"R":1,"R":2,"G":0,"B":0}""")]
    [InlineData("Collection<Color>", """[{"R":1,"G":0,"B":0},{"R":1,"G":0,"G":1,"B":0}]""")]
    public void A_JSON_argument_that_repeats_a_member_name_is_a_type_mismatch_that_never_names_the_member(string term, string argument)
    {
        var outcome = WorkflowStartArguments.Check(
            Signature(("P", term, true)), new Dictionary<string, object?> { ["P"] = Json(argument) }, ColorVocabulary);

        var finding = outcome.Findings.Should().ContainSingle().Subject;
        (finding.Code, finding.Parameter).Should().Be((WorkflowStartArgumentCodes.TypeMismatch, "P"));
        finding.Message.Should().Contain("a repeated member name").And.NotContain("'k'");
    }

    [Fact]
    public void A_trigger_payload_field_that_repeats_a_member_name_is_a_mismatch_naming_the_key()
    {
        var trigger = new WorkflowExpressionNamespace("trigger", 1, new TriggerCheck(_ => "Json?"),
            (_, _) => throw new InvalidOperationException("no resolver"));
        var findings = new List<WorkflowValidationFinding>();

        var read = WorkflowStartArguments.ReadPayload(
            new Dictionary<string, object?> { ["doc"] = Json("""{"a":{"k":1,"k":2}}"""), ["fine"] = Json("""{"a":1}""") },
            trigger, Vocabulary, findings);

        read.Should().ContainKey("fine").And.NotContainKey("doc");
        var finding = findings.Should().ContainSingle().Subject;
        (finding.Code, finding.Parameter).Should().Be((WorkflowStartArgumentCodes.TypeMismatch, "trigger.doc"));
        finding.Message.Should().Contain("a repeated member name");
    }

    [Fact]
    public void A_required_parameter_left_out_is_missing_an_optional_one_is_not_and_a_stranger_is_unknown()
    {
        var signature = Signature(("Need", "Int", true), ("Maybe", "Int", false));

        var outcome = WorkflowStartArguments.Check(signature, new Dictionary<string, object?> { ["Stranger"] = Json("1") }, Vocabulary);

        outcome.Findings.Select(f => (f.Code, f.Parameter)).Should().BeEquivalentTo(
            [(WorkflowStartArgumentCodes.Missing, "Need"), (WorkflowStartArgumentCodes.Unknown, "Stranger")]);
        outcome.Values.Should().NotContainKey("Maybe");
    }

    [Fact]
    public void A_trigger_payload_field_is_read_into_the_term_the_namespace_answers_and_a_mismatch_names_the_key()
    {
        var trigger = new WorkflowExpressionNamespace("trigger", 1, new TriggerCheck(_ => "Int"),
            (_, _) => throw new InvalidOperationException("no resolver"));
        var findings = new List<WorkflowValidationFinding>();

        var read = WorkflowStartArguments.ReadPayload(
            new Dictionary<string, object?> { ["count"] = 3, ["wide"] = Json("7"), ["bad"] = "text" }, trigger, Vocabulary, findings);

        read["count"].Should().BeOfType<long>();
        read["wide"].Should().BeOfType<long>();
        var finding = findings.Should().ContainSingle().Subject;
        (finding.Code, finding.Parameter).Should().Be((WorkflowStartArgumentCodes.TypeMismatch, "trigger.bad"));
    }

    [Fact]
    public void A_Json_answer_serialises_a_CLR_value_keeps_a_present_null_and_drops_a_key_the_check_does_not_accept()
    {
        var trigger = new WorkflowExpressionNamespace("trigger", 1, new TriggerCheck(key => key == "secret" ? null : "Json?"),
            (_, _) => throw new InvalidOperationException("no resolver"));
        var findings = new List<WorkflowValidationFinding>();

        var read = WorkflowStartArguments.ReadPayload(new Dictionary<string, object?>
        {
            ["doc"] = new Dictionary<string, object?> { ["a"] = 1 }, ["nothing"] = null, ["secret"] = "x", [TriggerEnvelope.IdKey] = "id-1",
        }, trigger, Vocabulary, findings);

        findings.Should().BeEmpty();
        read["doc"].Should().BeOfType<JsonElement>().Which.GetProperty("a").GetInt32().Should().Be(1);
        read.Should().ContainKey("nothing").WhoseValue.Should().BeNull();
        read.Should().NotContainKey("secret");
        read[TriggerEnvelope.IdKey].Should().BeOfType<string>().Which.Should().Be("id-1",
            "the trigger id is read by String?, whatever the namespace answers for other keys");
    }

    [Fact]
    public void A_reserved_firedAt_is_held_as_its_DateTime_term_and_one_that_is_not_a_time_is_a_mismatch()
    {
        var trigger = new WorkflowExpressionNamespace("trigger", 1, new TriggerCheck(_ => "Json?"),
            (_, _) => throw new InvalidOperationException("no resolver"));
        var at = new DateTimeOffset(2026, 10, 14, 9, 30, 0, TimeSpan.FromHours(2));
        var findings = new List<WorkflowValidationFinding>();

        var read = WorkflowStartArguments.ReadPayload(
            new Dictionary<string, object?> { [TriggerEnvelope.FiredAtKey] = at }, trigger, Vocabulary, findings);
        WorkflowStartArguments.ReadPayload(
            new Dictionary<string, object?> { [TriggerEnvelope.FiredAtKey] = "t" }, trigger, Vocabulary, findings);

        read[TriggerEnvelope.FiredAtKey].Should().BeOfType<DateTimeOffset>().Which.Should().Be(at);
        var finding = findings.Should().ContainSingle().Subject;
        (finding.Code, finding.Parameter).Should().Be((WorkflowStartArgumentCodes.TypeMismatch, $"trigger.{TriggerEnvelope.FiredAtKey}"));
    }

    [Fact]
    public void With_no_trigger_namespace_no_payload_key_is_kept_because_no_expression_can_read_it()
    {
        var read = WorkflowStartArguments.ReadPayload(
            new Dictionary<string, object?> { ["temp"] = 21, [TriggerEnvelope.FiredAtKey] = "t" }, null, Vocabulary, []);

        read.Should().BeEmpty();
    }

    [Fact]
    public void A_validator_finding_refuses_a_code_the_library_owns()
    {
        FluentActions.Invoking(() => new WorkflowValidationFinding(WorkflowStartArgumentCodes.Missing, "x"))
            .Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => new WorkflowValidationFinding(WorkflowEditorFindingCodes.HostValidatorFaulted, "x"))
            .Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => new WorkflowValidationFinding(" ", "x")).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => new WorkflowValidationFinding("host-code", " ")).Should().Throw<ArgumentException>();
        new WorkflowValidationFinding("host-code", "x").Code.Should().Be("host-code");
    }

    private sealed class TriggerCheck(Func<string, string?> term, string name = "trigger") : IExpressionNamespaceStaticCheck
    {
        public string Namespace => name;

        public NamespacePathCheckAnswer CheckWithKeyType(IReadOnlyList<string> segments) =>
            term(segments[0]) is { } answer ? new(NamespacePathCheck.Yes, answer) : new(NamespacePathCheck.No, null);
    }
}
