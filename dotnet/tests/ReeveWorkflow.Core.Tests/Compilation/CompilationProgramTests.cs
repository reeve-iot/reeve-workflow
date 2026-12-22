#pragma warning disable RWMACHINE001

using System.Text.Json;
using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using static ReeveWorkflow.Core.Tests.Compilation.CompilationServiceTests;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;

namespace ReeveWorkflow.Core.Tests.Compilation;

public sealed class CompilationProgramTests
{
    private static WorkflowDefinition Noop() => Graph([StartNode(), Node("n", "noop")], [Edge("e1", "start", "n")]);

    [Fact]
    public async Task A_valid_version_answers_its_verdict_and_program_also_from_the_memo()
    {
        var world = new ServiceWorld();
        var version = Version(Noop());

        var first = await world.Service.EnsureProgramAsync(version, null, CancellationToken.None);
        var second = await world.Service.EnsureProgramAsync(version, null, CancellationToken.None);

        first.Verdict.IsValid.Should().BeTrue();
        first.Program!.Canvases.Should().ContainSingle().Which.Nodes.Select(node => node.NodeId).Should().Contain("n");
        second.Verdict.Should().BeSameAs(first.Verdict);
        second.Program.Should().BeSameAs(first.Program);
    }

    [Fact]
    public async Task A_memo_entry_made_without_a_program_still_answers_one()
    {
        var world = new ServiceWorld();
        var version = Version(Noop());
        await world.Service.EnsureAsync(version, null, CancellationToken.None);
        world.Rebuild();
        await world.Service.EnsureAsync(version, null, CancellationToken.None);

        var compiled = await world.Service.EnsureProgramAsync(version, null, CancellationToken.None);

        compiled.Verdict.IsValid.Should().BeTrue();
        compiled.Program.Should().NotBeNull();
    }

    [Fact]
    public async Task An_invalid_version_answers_no_program_on_a_miss_a_memo_hit_and_a_stored_hit()
    {
        var world = new ServiceWorld();
        var version = Version(Graph([StartNode(), Node("bad", "unknown.block")], [Edge("e1", "start", "bad")]));

        var miss = await world.Service.EnsureProgramAsync(version, null, CancellationToken.None);
        var memo = await world.Service.EnsureProgramAsync(version, null, CancellationToken.None);
        world.Rebuild();
        var stored = await world.Service.EnsureProgramAsync(version, null, CancellationToken.None);

        foreach (var compiled in new[] { miss, memo, stored })
        {
            compiled.Verdict.Diagnostics.Should().ContainSingle().Which.RuleId.Should().Be(CompilationRules.BlockTypeUnknown);
            compiled.Program.Should().BeNull();
        }
    }

    [Fact]
    public async Task A_verdict_an_earlier_service_stored_still_answers_a_program()
    {
        var world = new ServiceWorld();
        var version = Version(Noop());
        await world.Service.EnsureAsync(version, null, CancellationToken.None);
        world.Rebuild();

        var compiled = await world.Service.EnsureProgramAsync(version, null, CancellationToken.None);

        compiled.Verdict.IsValid.Should().BeTrue();
        compiled.Program.Should().NotBeNull();
        world.Store.Saves.Should().Be(1);
    }

    [Fact]
    public async Task A_pin_manifest_compiles_against_the_pinned_callee_and_not_the_current_one()
    {
        var childId = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var world = new ServiceWorld(extraShapes: [SubWorkflowShape(), Shape("act", inputs: [("In", PortValueType.String, true)])]);
        var pinned = Child(childId, 1, "First");
        var child = new Workflow(childId, "child", null, owner, T0);
        world.WorkflowStore.AddVersion(pinned);
        child.SetCurrentVersion(Child(childId, 2, "Second"), T0);
        world.WorkflowStore.AddPublished(child);
        var parent = new Workflow(Guid.NewGuid(), "parent", null, owner, T0);
        var version = Version(Graph(
            [StartNode(), Node("call", WorkflowGraphHelpers.SubWorkflowBlockTypeId, new { WorkflowId = childId.ToString() }), Node("use", "act")],
            [Edge("e1", "start", "call"), Edge("e2", "call", "use", ("First", "In"))]), workflowId: parent.Id);
        parent.SetCurrentVersion(version, T0);
        world.WorkflowStore.AddPublished(parent);

        var underPin = await world.Service.EnsureProgramAsync(
            version, new Dictionary<Guid, Guid> { [childId] = pinned.Id }, CancellationToken.None);
        var underCurrent = await world.Service.EnsureProgramAsync(version, null, CancellationToken.None);

        underPin.Verdict.Diagnostics.Should().BeEmpty();
        underPin.Program.Should().NotBeNull();
        underCurrent.Verdict.IsValid.Should().BeFalse();
        underCurrent.Program.Should().BeNull();
    }

    private static WorkflowVersion Child(Guid workflowId, int number, string output) =>
        new(Guid.NewGuid(), workflowId, number, "{}", null,
            JsonSerializer.Serialize(new[] { new { name = output, type = "String" } }), Guid.NewGuid(), T0);

    [Fact]
    public async Task The_validator_request_of_a_compiled_version_names_each_node_and_its_literals()
    {
        var world = new ServiceWorld(extraShapes: [Shape("act", inputs: [("In", PortValueType.String, true)])]);
        var version = Version(Graph(
            [StartNode(), Node("use", "act", new { Mode = "fast" })],
            [LiteralEdge("e1", "start", "use", "In", "hello")]));
        var compiled = await world.Service.EnsureProgramAsync(version, null, CancellationToken.None);

        var request = WorkflowNodeValidationRequest.For(version, compiled.Program!, WorkflowValidationPhase.Publish);

        request.WorkflowId.Should().Be(version.WorkflowId);
        request.VersionId.Should().Be(version.Id);
        request.Phase.Should().Be(WorkflowValidationPhase.Publish);
        var use = request.Nodes.Should().ContainSingle(node => node.NodeId == "use").Subject;
        use.BlockTypeId.Should().Be("act");
        use.Configuration["Mode"].GetString().Should().Be("fast");
        use.Literals["In"].Value.GetString().Should().Be("hello");
        use.Literals["In"].Term.Should().Be("String");
    }
}
