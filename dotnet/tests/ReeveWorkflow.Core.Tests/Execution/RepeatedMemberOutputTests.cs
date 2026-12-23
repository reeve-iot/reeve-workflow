using System.Text.Json;
using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Tests.TestSupport;
using Xunit;

namespace ReeveWorkflow.Core.Tests.Execution;

public sealed class RepeatedMemberOutputTests
{
    [Fact]
    public async Task A_block_output_that_repeats_a_member_name_fails_the_node_that_wrote_it()
    {
        var blocks = new UncheckedWorkflowBlocks([new Produce("""{"m":{"a":1,"a":2}}""")]);

        var result = await MachineRuns.RunAsync(
            MachineRuns.Pinned(TestPrograms.Program(new WorkflowDefinition { Nodes = [new() { Id = "src", BlockTypeId = "test.produce" }] }, blocks)), blocks);

        (result.Failure().NodeId, result.Failure().Code).Should().Be(("src", "output_not_canonical"));
        result.Step("src").Outputs.Should().BeNull();
    }

    private sealed class Produce(string document) : IWorkflowBlockFactory, IWorkflowBlockPlugin
    {
        public string BlockTypeId => "test.produce";
        public string DisplayName => BlockTypeId;
        public string Description => "";
        public string Category => "test";
        public bool IsIdempotent => true;
        public IReadOnlyCollection<BlockPortDefinition> Inputs => [];
        public IReadOnlyCollection<BlockPortDefinition> Outputs => [new("doc", "doc", PortValueType.Json, true)];
        public IWorkflowBlockPlugin Create() => this;

        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?> { ["doc"] = JsonElement.Parse(document) });
    }
}
