using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting.Defaults;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Tests.TestSupport;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;
using Xunit;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;

namespace ReeveWorkflow.Core.Tests.Execution;

public sealed class RootOutputMappingRunTests
{
    private const string Produce = "t23.produce";

    public static TheoryData<string, string?, bool> Declarations() => new()
    {
        { "none declared (null)", null, false },
        { "none declared ([])", "[]", false },
        { "only another declared", """[{"name":"Other","type":"String","isRequired":false}]""", false },
        { "declared in another case", """[{"name":"Final","type":"String","isRequired":false}]""", false },
        { "declared", """[{"name":"final","type":"String","isRequired":false}]""", true },
    };

    private static WorkflowDefinition Mapped() => Graph(
        [StartNode(), Node("p", Produce), Node("wo", WorkflowGraphHelpers.WorkflowOutputBlockTypeId)],
        [Edge("e1", "start", "p"), Edge("e2", "p", "wo", ("Value", "final"))]);

    [Theory]
    [MemberData(nameof(Declarations))]
    public async Task A_run_writes_the_wired_name_and_the_compiler_refuses_it_unless_declared(
        string label, string? outputParametersJson, bool declared)
    {
        var run = await MachineRuns.RunAsync(MachineRuns.Pinned(TestPrograms.Program(Mapped(), Blocks())), Blocks());
        var outputs = run.Outcome.Should().BeOfType<MachineOutcome.Completed>().Subject.Outputs;
        outputs.Keys.Should().Equal("final");
        outputs["final"].GetString().Should().Be("A", label);

        CanvasSignature.TryRead(null, outputParametersJson, out var signature, out _).Should().BeTrue();
        var diagnostics = WorkflowCompiler.Compile(Mapped(), new CatalogueBlockShapeSource(Blocks()), signature!).Diagnostics;

        if (declared)
        {
            diagnostics.Should().BeEmpty(label);
            return;
        }

        diagnostics.Should().ContainSingle(label).Which.Should().Match<CompilationDiagnostic>(d =>
            d.RuleId == CompilationRules.WirePortUnknown && d.NodeId == "wo" && d.PortName == "final"
            && d.CanvasPath.Count == 0 && d.Message.Contains("has no input 'final'"));
    }

    private static RegisteredWorkflowBlocks Blocks() => new([new ProduceFactory()]);

    private sealed class ProduceFactory : IWorkflowBlockFactory
    {
        public string BlockTypeId => Produce;
        public string DisplayName => Produce;
        public string Description => string.Empty;
        public string Category => "test";
        public IReadOnlyCollection<BlockPortDefinition> Inputs => [];
        public IReadOnlyCollection<BlockPortDefinition> Outputs =>
            [new BlockPortDefinition("Value", "Value", PortValueType.String, false)];
        public bool IsIdempotent => true;
        public IWorkflowBlockPlugin Create() => new Plugin();

        private sealed class Plugin : IWorkflowBlockPlugin
        {
            public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
                IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
                Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?> { ["Value"] = "A" });
        }
    }
}
