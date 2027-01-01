using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Machine.Testing;
using ReeveWorkflow.Machine.Tests.Core;

namespace ReeveWorkflow.Machine.Tests.Helpers;

public sealed class ExpressionReadsTests
{
    private static readonly HelperPath Kitchen = new(["Kitchen", "Light"]);

    private sealed class Space(string name) : IExpressionNamespaceStaticCheck, IExpressionNamespaceResolver
    {
        public string Namespace => name;

        public NamespacePathCheckAnswer CheckWithKeyType(IReadOnlyList<string> segments) => new(NamespacePathCheck.Yes, "String");

        public ResolveResult Resolve(string[] segments) => ResolveResult.Failed();

        public static WorkflowExpressionNamespace Registered(string name) =>
            new(name, 1, new Space(name), (_, _) => Task.FromResult<IExpressionNamespaceResolver>(new Space(name)));
    }

    private static BlockExpressions Expressions(string condition)
    {
        var compilation = new CompilationOptions
        {
            HelperResolver = NullHelperResolver.Instance, NamespaceRegistrations = [Space.Registered("site"), Space.Registered("ctx")],
        }.WithHelperChecks(
            new Dictionary<HelperPath, NamespacePathCheckAnswer> { [Kitchen] = new(NamespacePathCheck.Yes, "String") });
        var world = WaitWorlds.Chain(
            ["w"], _ => true, (plan, _) => plan.Recheck("w", TimeSpan.FromSeconds(10)),
            node => CoreWorld.Configure(node, ("Condition", condition)), compilation: compilation);
        var node = world.Program.LeafOf(MachineNodePath.Of("w"))!.Compiled;
        return new BlockExpressions(node, () => throw new InvalidOperationException("Reading what an expression reads evaluates nothing."));
    }

    [Theory]
    [InlineData("expr:${helper.Kitchen.Light} == \"on\"", true, false)]
    [InlineData("expr:${now.hour} > 7", false, true)]
    [InlineData("expr:toString(${now}) != ${helper.Kitchen.Light}", true, true)]
    [InlineData("expr:1 == 1", false, false)]
    public void The_reads_of_an_input_are_its_helper_paths_and_whether_it_reads_the_clock(string condition, bool helper, bool clock)
    {
        var reads = Expressions(condition).ReadsOf("Condition");

        reads.HelperPaths.Select(segments => new HelperPath(segments)).Should().Equal(helper ? [Kitchen] : Array.Empty<HelperPath>());
        reads.ReadsClock.Should().Be(clock);
        reads.HostNamespaces.Should().BeEmpty();
    }

    [Fact]
    public void The_host_namespaces_an_input_reads_are_named_once_each_in_order()
    {
        var reads = Expressions("expr:${site.a} == ${ctx.b} && ${site.c} != ${previous.start.Name}").ReadsOf("Condition");

        reads.HostNamespaces.Should().Equal("ctx", "site");
        reads.HelperPaths.Should().BeEmpty();
        reads.ReadsClock.Should().BeFalse();
    }

    [Theory]
    [InlineData("In")]
    [InlineData("Nope")]
    [InlineData("Predicate")]
    public void An_input_that_holds_no_expression_is_refused(string input)
    {
        var reads = () => Expressions("expr:1 == 1").ReadsOf(input);

        reads.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void A_context_built_outside_a_run_has_nothing_to_read()
    {
        var context = new WorkflowBlockContext
        {
            ExecutionId = Guid.NewGuid(),
            UserId = Guid.NewGuid(),
            Logger = NullLogger.Instance,
            Services = new ServiceCollection().BuildServiceProvider(),
        };

        var reads = () => context.Expressions.ReadsOf("Condition");

        reads.Should().Throw<InvalidOperationException>();
    }
}
