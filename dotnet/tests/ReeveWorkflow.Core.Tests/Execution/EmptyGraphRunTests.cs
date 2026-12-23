using AwesomeAssertions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Tests.TestSupport;
using ReeveWorkflow.Machine.Testing;
using Xunit;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;

namespace ReeveWorkflow.Core.Tests.Execution;

public sealed class EmptyGraphRunTests
{
    [Fact]
    public async Task A_graph_with_an_empty_node_list_compiles_and_completes()
    {
        var blocks = new UncheckedWorkflowBlocks([]);
        var compiled = MachineCompiledWorkflow.Compile(Graph([]), new CatalogueBlockShapeSource(blocks), Signature());

        var result = await MachineRuns.RunAsync(compiled, blocks);

        result.Outcome.Should().BeOfType<ReeveWorkflow.Machine.MachineOutcome.Completed>();
    }
}
