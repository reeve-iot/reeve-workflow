using System.Text.Json;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;
using static ReeveWorkflow.Machine.Tests.Support.MachineFixtures;

namespace ReeveWorkflow.Machine.Tests.Support;

internal static class RunImageFixtures
{
    public static readonly Guid ExecutionId = Guid.Parse("33333333-3333-3333-3333-333333333333");

    public static readonly Guid UserId = Guid.Parse("44444444-4444-4444-4444-444444444444");

    public static readonly Guid WorkflowId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    public static readonly Guid VersionId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    public static readonly DateTimeOffset StartedAt = new(2026, 12, 17, 8, 0, 0, TimeSpan.Zero);

    public static MachineNodePath Path(string id) => MachineNodePath.Of(id);

    public static CompiledFixture CompileTyped(string term, CompilationOptions? options = null)
    {
        var blocks = ShapeCatalogue(false, Shape("typed", outputs: [("Out", PortValueType.Of(term))]));
        var passesThrough = term != "Json";
        var signature = passesThrough
            ? Signature(inputs: [("P", PortValueType.Of(term), false)], outputs: [("Result", PortValueType.Of(term), false)])
            : Signature();
        var graph = Graph(
            [StartNode(), Typed("t", "typed"), Node("out", WorkflowGraphHelpers.WorkflowOutputBlockTypeId)],
            passesThrough ? [Edge("e0", "start", "t"), Edge("e1", "t", "out", ("Out", "Result"))] : [Edge("e0", "start", "t"), Edge("e1", "t", "out")]);
        return Compile(graph, blocks, signature, compilation: options);
    }

    public static ClosedPortType OutputType(MachineProgram program, string node, string port) =>
        ((MachineLeaf)program.Instructions.First(i => i is MachineLeaf leaf && leaf.Node.NodeId == node)).Compiled.OutputTypes[port];

    public static RunImage ImageOf(MachineProgram program, int? ip = null, params RunImageLiveValue[] live) => new()
    {
        ExecutionId = ExecutionId,
        UserId = UserId,
        WorkflowId = WorkflowId,
        RootVersionId = VersionId,
        PinnedVersions = [new RunImagePinnedVersion(WorkflowId, VersionId)],
        ProgramFingerprint = program.Fingerprint,
        Parameters = new Dictionary<string, JsonElement>(),
        StartChain = [],
        Clock = new RunImageClock(StartedAt, null, 1, 1),
        Ip = ip ?? program.Instructions.Count - 1,
        Frames = [],
        Handlers = [],
        LiveValues = live,
        Skipped = [],
        Pending = new RunImageNotPending(),
        LeafStates = [],
        Noted = [],
        Run = RunImageRunPolicy.Once,
    };

    public static JsonElement Json(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    public static string Rendered(ClosedPortType type, object? value) => type.ToJson(value)?.GetRawText() ?? "null";
}
