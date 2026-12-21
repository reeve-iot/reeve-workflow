using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;
using static ReeveWorkflow.Machine.Tests.Core.CallPrograms;
using static ReeveWorkflow.Machine.Tests.Core.ContainerPrograms;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineCalleeRunPoliciesTests
{
    private static readonly Guid Caller = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private static IReadOnlyDictionary<Guid, MachineCalleeRunPolicy> Policies(params (Guid Id, MachineCalleeRunPolicy Policy)[] entries) =>
        entries.ToDictionary(entry => entry.Id, entry => entry.Policy);

    [Fact]
    public void A_callee_with_no_run_policy_gives_no_refusal()
    {
        var found = MachineCalleeRunPolicies.Find(Caller, Root(Call("call", A)), Policies((A, new(null, null))));

        found.Should().BeEmpty();
    }

    [Fact]
    public void An_execution_timeout_above_zero_is_a_refusal_naming_the_site_the_callee_and_the_code()
    {
        var found = MachineCalleeRunPolicies.Find(Caller, Root(Call("call", A)), Policies((A, new(30, null))));

        var refusal = found.Should().ContainSingle().Which;
        refusal.Code.Should().Be(MachineLinkRules.CalleeRunPolicy);
        refusal.CallerWorkflowId.Should().Be(Caller);
        refusal.CalleeWorkflowId.Should().Be(A);
        refusal.Site.Should().Be(MachineNodePath.Of("call"));
        refusal.Message.Should().Be(
            $"Workflow {A} sets an execution timeout of 30 seconds, which does not apply when another workflow calls it. Remove the setting from the callee, or set 'timeoutSeconds', 'retryCount' and 'retryEnabled' on the call node 'call' of workflow {Caller} instead.");
    }

    [Fact]
    public void An_execution_timeout_of_zero_is_no_refusal()
    {
        MachineCalleeRunPolicies.Find(Caller, Root(Call("call", A)), Policies((A, new(0, null)))).Should().BeEmpty();
    }

    [Fact]
    public void A_retry_policy_of_more_than_one_attempt_is_a_refusal_and_one_attempt_is_not()
    {
        var retried = MachineCalleeRunPolicies.Find(Caller, Root(Call("call", A)), Policies((A, new(null, """{"maxAttempts":3}"""))));
        var once = MachineCalleeRunPolicies.Find(Caller, Root(Call("call", A)), Policies((A, new(null, """{"maxAttempts":1}"""))));

        retried.Should().ContainSingle().Which.Message.Should().Contain("sets a run retry policy of 3 attempts, which");
        once.Should().BeEmpty();
    }

    [Fact]
    public async Task A_call_nested_in_a_container_branch_has_the_site_the_linker_names()
    {
        var loop = Box("f", "ForLoop", Config(("To", 3)), Body(Canvas([Call("k", A)], Edge("e0", "bin", "k"))), null, null);
        var a = CalleeOf(A, Callee());
        var root = MachineCompiledWorkflow.CompileCalling(
            Graph([StartNode(), loop, Output()], [Edge("e0", "start", "f"), Edge("o1", "f", "out", ("Iterations", "Count"))]),
            Shapes(), Out(("Count", PortValueType.Int)), [a]);
        var policy = new MachineCalleeRunPolicy(30, null);
        root = root with { Callees = new Dictionary<Guid, MachineCompiledWorkflow> { [A] = a with { RunPolicy = policy } } };

        var found = MachineCalleeRunPolicies.Find(root.WorkflowId, root.Definition!, Policies((A, policy)));
        var linked = await Record.ExceptionAsync(() => root.StartedAsync());

        var refused = linked.Should().BeOfType<MachineLinkException>().Which;
        Assert.NotNull(refused.Node);
        found.Should().ContainSingle().Which.Site.Should().Be(refused.Node);
        found[0].Site.ToString().Should().Be("f/k@Body");
        found[0].Message.Should().Be(refused.Message.Replace($"Workflow {A} (version {VersionOf(A)})", $"Workflow {A}"));
        refused.Callee.Should().Be(A);
    }

    [Fact]
    public async Task A_call_two_containers_deep_has_the_site_the_linker_names()
    {
        var inner = Box("g", "ForLoop", Config(("To", 1)), Body(Canvas([Call("k", A)], Edge("e0", "bin", "k"))), null, null);
        var outer = Box("f", "ForLoop", Config(("To", 1)), Body(Canvas([inner], Edge("e0", "bin", "g"))), null, null);
        var a = CalleeOf(A, Callee());
        var root = MachineCompiledWorkflow.CompileCalling(
            Graph([StartNode(), outer, Output()], [Edge("e0", "start", "f"), Edge("o1", "f", "out", ("Iterations", "Count"))]),
            Shapes(), Out(("Count", PortValueType.Int)), [a]);
        var policy = new MachineCalleeRunPolicy(30, null);
        root = root with { Callees = new Dictionary<Guid, MachineCompiledWorkflow> { [A] = a with { RunPolicy = policy } } };

        var found = MachineCalleeRunPolicies.Find(root.WorkflowId, root.Definition!, Policies((A, policy)));
        var linked = await Record.ExceptionAsync(() => root.StartedAsync());

        var refused = linked.Should().BeOfType<MachineLinkException>().Which;
        Assert.NotNull(refused.Node);
        found.Should().ContainSingle().Which.Site.Should().Be(refused.Node);
        found[0].Site.ToString().Should().Be("f/g@Body/k@Body");
    }

    [Fact]
    public void The_same_callee_called_from_two_sites_is_refused_at_each()
    {
        var found = MachineCalleeRunPolicies.Find(Caller, Root(Call("one", A), Call("two", A)), Policies((A, new(30, null))));

        found.Select(refusal => (refusal.Site.ToString(), refusal.CalleeWorkflowId)).Should().Equal(("one", A), ("two", A));
    }

    [Fact]
    public void A_callee_that_is_not_in_the_dictionary_and_a_reference_that_is_no_id_are_skipped()
    {
        var unreadable = Lib("odd", "SubWorkflow", ("WorkflowId", "not an id"));

        var found = MachineCalleeRunPolicies.Find(Caller, Root(Call("call", A), unreadable), Policies((B, new(30, null))));

        found.Should().BeEmpty();
    }

    [Fact]
    public void A_workflow_that_calls_itself_with_a_policy_is_refused_when_it_passes_its_own_id()
    {
        var found = MachineCalleeRunPolicies.Find(Caller, Root(Call("again", Caller)), Policies((Caller, new(10, null))));

        found.Should().ContainSingle().Which.CalleeWorkflowId.Should().Be(Caller);
    }

    [Fact]
    public void Two_sites_give_two_refusals_in_definition_order()
    {
        var found = MachineCalleeRunPolicies.Find(
            Caller, Root(Call("second", B), Call("first", A)), Policies((A, new(30, null)), (B, new(30, null))));

        found.Select(refusal => (refusal.Site.ToString(), refusal.CalleeWorkflowId)).Should().Equal(("second", B), ("first", A));
    }

    [Fact]
    public void Refuse_throws_the_code_the_node_and_the_callee_of_the_first_refusal()
    {
        var definition = Root(Call("first", B), Call("second", A));

        var refused = Record.Exception(() => MachineCalleeRunPolicies.Refuse(Caller, definition, Policies((A, new(30, null)), (B, new(null, """{"maxAttempts":2}""")))));

        var exception = refused.Should().BeOfType<MachineLinkException>().Which;
        exception.Code.Should().Be(MachineLinkRules.CalleeRunPolicy);
        exception.Node.Should().Be(MachineNodePath.Of("first"));
        exception.Callee.Should().Be(B);
    }

    [Fact]
    public void Refuse_returns_when_no_callee_sets_a_policy()
    {
        var refused = Record.Exception(() => MachineCalleeRunPolicies.Refuse(Caller, Root(Call("call", A)), Policies((A, new(null, null)))));

        refused.Should().BeNull();
    }
}
