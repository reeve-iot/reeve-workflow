using System.Text.Json;
using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;

namespace ReeveWorkflow.Blocks.Tests;

public sealed class ContainerRulesTests
{
    private static readonly Dictionary<string, ClosedPortType> Untyped = new();

    private static Dictionary<string, object?> Inputs(string port, object? value) => new() { ["To"] = 1.0, [port] = value };

    private static Dictionary<string, ClosedPortType> Types(params (string Name, string Term)[] ports) => ports.ToDictionary(
        p => p.Name, p => WorkflowTypeVocabulary.Builtin.ClosedTypeOf(PortTerm.Parse(p.Term, PortTermGrammar.Document))!);

    private static void Read(string container, IReadOnlyDictionary<string, object?> inputs)
    {
        if (container == "WhileLoop")
            ContainerRules.WhileMaxIterations(inputs);
        else if (container == "ForLoop")
            ContainerRules.ForPlan(inputs, [], Untyped);
        else
            ContainerRules.IteratePlan(new Dictionary<string, object?>(inputs) { ["Collection"] = new List<object?> { 1 } }, Types(("$T", "Int")));
    }

    [Theory]
    [InlineData("WhileLoop", "MaxIterations")]
    [InlineData("ForLoop", "MaxIterations")]
    [InlineData("ForLoop", "From")]
    [InlineData("ForLoop", "To")]
    [InlineData("ForLoop", "Step")]
    [InlineData("IterateOver", "MaxItems")]
    public void A_value_a_container_port_cannot_read_is_refused_naming_the_port(string container, string port)
    {
        foreach (var value in new object?[] { true, "5", "2.5", null, JsonElement.Parse("null") })
        {
            var read = () => Read(container, Inputs(port, value));

            read.Should().Throw<ArgumentException>().WithMessage($"Input '{port}' cannot be read as*");
        }
    }

    [Theory]
    [InlineData("WhileLoop", "MaxIterations", 0L)]
    [InlineData("WhileLoop", "MaxIterations", -1L)]
    [InlineData("ForLoop", "MaxIterations", -3L)]
    [InlineData("IterateOver", "MaxItems", -1L)]
    public void A_limit_that_is_not_positive_is_refused(string container, string port, long limit)
    {
        var read = () => Read(container, Inputs(port, limit));

        read.Should().Throw<ArgumentException>().WithMessage($"'{port}' must be greater than 0.");
    }

    [Fact]
    public void A_for_loop_without_an_end_is_refused()
    {
        var read = () => ContainerRules.ForPlan(new Dictionary<string, object?> { ["From"] = 0.0, ["Step"] = 1.0 }, [], Untyped);

        read.Should().Throw<ArgumentException>().WithMessage("'To' is required.");
    }

    [Fact]
    public void Absent_loop_inputs_take_the_documented_defaults_and_a_limit_beyond_int32_is_read_whole()
    {
        var plan = ContainerRules.ForPlan(new Dictionary<string, object?> { ["To"] = 2.0 }, [], Untyped);

        (plan.From, plan.Step, plan.MaxIterations).Should().Be((0.0, 1.0, 10_000L));
        ContainerRules.WhileMaxIterations(new Dictionary<string, object?>()).Should().Be(100L);
        ContainerRules.WhileMaxIterations(new Dictionary<string, object?> { ["MaxIterations"] = 3_000_000_000L }).Should().Be(3_000_000_000L);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(null)]
    public void A_continue_that_is_present_and_not_a_boolean_is_refused(object? value)
    {
        var read = () => ContainerRules.WhileContinues(new Dictionary<string, object?> { ["Continue"] = value });

        read.Should().Throw<ArgumentException>().WithMessage("Output 'Continue' cannot be read as Boolean.");
    }

    [Fact]
    public void A_container_of_a_node_that_was_not_compiled_is_refused_before_it_collects()
    {
        var iterate = () => ContainerRules.IteratePlan(new Dictionary<string, object?> { ["Collection"] = new List<object?> { "a" } }, Untyped);
        var loop = () => ContainerRules.ForPlan(new Dictionary<string, object?> { ["To"] = 3.0 }, ["Sum"], Untyped);

        iterate.Should().Throw<InvalidOperationException>().WithMessage("*not compiled*");
        loop.Should().Throw<InvalidOperationException>().WithMessage("*not compiled*");
    }

    [Fact]
    public void A_missing_type_of_a_collected_output_is_refused_naming_it()
    {
        var iterate = () => ContainerRules.IteratePlan(
            new Dictionary<string, object?> { ["Collection"] = new List<object?> { "a" } }, Types(("$T", "String"), ("$R", "Int")));
        var loop = () => ContainerRules.ForPlan(new Dictionary<string, object?> { ["To"] = 3.0 }, ["Sum"], Types(("Other", "Collection<Number?>")));

        iterate.Should().Throw<InvalidOperationException>().WithMessage("*'Results'*");
        loop.Should().Throw<InvalidOperationException>().WithMessage("*'Sum'*");
    }

    [Fact]
    public void An_iterate_over_whose_compile_dropped_Results_writes_none()
    {
        var plan = ContainerRules.IteratePlan(
            new Dictionary<string, object?> { ["Collection"] = new List<string> { "a" } }, Types(("$T", "String")));

        plan.WritesResults.Should().BeFalse();
    }

    [Fact]
    public void An_element_off_the_declared_term_is_refused_rather_than_collected()
    {
        var collect = () => ContainerRules.Collection(Types(("Sum", "Collection<Number?>")), "Sum", ["not a number"]);

        collect.Should().Throw<ArgumentException>().WithMessage("*Element 0 is a String*Number?*");
    }

    [Fact]
    public void Collected_values_become_a_collection_of_the_CLR_type_of_the_declared_term()
    {
        ContainerRules.Collection(Types(("Sum", "Collection<Int?>")), "Sum", [0L, null, 4L])
            .Should().BeOfType<List<long?>>().Which.Should().Equal(0L, null, 4L);
        ContainerRules.Collection(Types(("Labels", "Collection<String?>")), "Labels", [])
            .Should().BeOfType<List<string?>>().Which.Should().BeEmpty();
    }

    [Fact]
    public void An_if_present_takes_Absent_for_a_value_that_is_missing_or_null()
    {
        ContainerRules.IfPresentBranch(new Dictionary<string, object?>()).Should().Be("Absent");
        ContainerRules.IfPresentBranch(new Dictionary<string, object?> { ["Value"] = null }).Should().Be("Absent");
        ContainerRules.IfPresentBranch(new Dictionary<string, object?> { ["Value"] = 0L }).Should().Be("Present");
    }
}
