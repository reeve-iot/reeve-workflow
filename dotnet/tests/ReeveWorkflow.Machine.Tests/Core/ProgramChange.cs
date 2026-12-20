using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;
using ReeveWorkflow.Machine.Tests.Leaf;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;

namespace ReeveWorkflow.Machine.Tests.Core;

internal sealed class UsersSeenBlocks(IWorkflowBlocks inner, string blockTypeId) : IWorkflowBlocks
{
    private readonly List<Guid> users = [];

    public IReadOnlyList<Guid> Users
    {
        get
        {
            lock (users)
                return [.. users];
        }
    }

    public IWorkflowBlockFactory? Find(string id) =>
        inner.Find(id) is { } factory && string.Equals(id, blockTypeId, StringComparison.OrdinalIgnoreCase) ? new Watched(factory, this) : inner.Find(id);

    public bool ContainsPrivilegedBlock(string? definitionJson) => inner.ContainsPrivilegedBlock(definitionJson);

    public IReadOnlyCollection<IWorkflowBlockFactory> GetAll() => inner.GetAll();

    public string Generation => inner.Generation;

    private sealed class Watched(IWorkflowBlockFactory factory, UsersSeenBlocks owner) : IWorkflowBlockFactory, IWorkflowBlockPlugin
    {
        public string BlockTypeId => factory.BlockTypeId;
        public string DisplayName => factory.DisplayName;
        public string Description => factory.Description;
        public string Category => factory.Category;
        public bool IsIdempotent => factory.IsIdempotent;
        public IReadOnlyCollection<BlockPortDefinition> Inputs => factory.Inputs;
        public IReadOnlyCollection<BlockPortDefinition> Outputs => factory.Outputs;

        public IWorkflowBlockPlugin Create() => this;

        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
        {
            lock (owner.users)
                owner.users.Add(context.UserId);
            return factory.Create().ExecuteAsync(inputs, context, cancellationToken);
        }
    }
}

internal sealed class ShapeChangedWait(WaitBlock inner) : IWorkflowBlockFactory, IWorkflowBlockPlugin, IWorkflowLeafWaits, IWorkflowResumedOutputs
{
    public string BlockTypeId => inner.BlockTypeId;
    public string DisplayName => inner.DisplayName;
    public string Description => inner.Description;
    public string Category => inner.Category;
    public bool IsIdempotent => inner.IsIdempotent;
    public bool CanSuspend => inner.CanSuspend;

    public IReadOnlyCollection<BlockPortDefinition> Inputs =>
        [.. inner.Inputs, new BlockPortDefinition("Added", "Added", PortValueType.String, false)];

    public IReadOnlyCollection<BlockPortDefinition> Outputs => inner.Outputs;

    public IWorkflowBlockPlugin Create() => this;

    public Task<WorkflowLeafAnswer> ExecuteOrWaitAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
        inner.ExecuteOrWaitAsync(inputs, context, cancellationToken);

    public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
        inner.ExecuteAsync(inputs, context, cancellationToken);

    public IReadOnlyDictionary<string, object?> ResumedOutputs(JsonElement outcome, WorkflowBlockContext context) =>
        inner.ResumedOutputs(outcome, context);
}

internal sealed class ShapeShiftingBlocks(IWorkflowBlocks inner) : IWorkflowBlocks
{
    private bool shifted;

    public int ShiftedFinds { get; private set; }

    public void Shift() => shifted = true;

    public IWorkflowBlockFactory? Find(string blockTypeId)
    {
        if (inner.Find(blockTypeId) is not WaitBlock wait || !shifted)
            return inner.Find(blockTypeId);
        ShiftedFinds++;
        return new ShapeChangedWait(wait);
    }

    public bool ContainsPrivilegedBlock(string? definitionJson) => inner.ContainsPrivilegedBlock(definitionJson);

    public IReadOnlyCollection<IWorkflowBlockFactory> GetAll() => inner.GetAll();

    public string Generation => shifted ? inner.Generation + "+shifted" : inner.Generation;
}

internal static class ProgramChange
{
    public static readonly Guid OtherOwner = Guid.Parse("66666666-6666-6666-6666-666666666666");

    public static WaitWorld CallingAfterAWait()
    {
        var clock = new FakeTimeProvider(CoreWorld.Start);
        var state = new RecordingLedger();
        var plan = new WaitPlan().Trigger("w", ["k"]);
        var callee = CallPrograms.CalleeOf(CallPrograms.A, CallPrograms.Callee());
        var graph = Graph(
            [StartNode(), Node("a", ScriptBlock.Id), Node("w", WaitBlock.DefaultTypeId), CallPrograms.Call("call", CallPrograms.A), Node("out", WorkflowGraphHelpers.WorkflowOutputBlockTypeId)],
            [
                Edge("e0", "start", "a", ("Name", "In")), Edge("e1", "a", "w", ("Out", "In")), Edge("e2", "w", "call", ("Out", "Name")),
                Edge("o", "call", "out", ("Result", "Result")),
            ]);
        var world = CoreWorld.Custom(
            graph, CallPrograms.Sig, state, [new SourceBlock(), new CountBlock(state), new WaitBlock(state, plan, clock)], clock: clock, callees: [callee]);
        return new WaitWorld(world, plan, clock);
    }

    public static MachineCompiledWorkflow WithAnotherWaitShape(WaitWorld world)
    {
        var blocks = LeafWorld.BlocksWith(
            new RecordingBlock(world.State, true, false, ScriptBlock.Id, "Script"), new ShapeChangedWait(new WaitBlock(world.State, world.Plan, world.Clock)));
        var root = world.World.Root;
        return MachineCompiledWorkflow.Compile(
            root.Definition!, new CatalogueBlockShapeSource(blocks), root.Signature, root.Compilation, root.Verdict.DefinitionDigest, root.WorkflowId, root.Verdict.WorkflowVersionId);
    }

    public static MachineCompiledWorkflow WithAnotherCalleeOwner(MachineCompiledWorkflow root) =>
        root with { Callees = root.Callees.ToDictionary(entry => entry.Key, entry => entry.Value with { OwnerId = OtherOwner }) };
}
