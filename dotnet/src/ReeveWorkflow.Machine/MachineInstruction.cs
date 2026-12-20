using System.Diagnostics.CodeAnalysis;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine;

/// <summary>One instruction of a <see cref="MachineProgram"/>. Its place in the program is its index; a jump names an index.
/// Only the machine builds instructions.</summary>
[Experimental("RWMACHINE001")]
internal abstract record MachineInstruction
{
    private protected MachineInstruction()
    {
    }

    /// <summary>The node the instruction belongs to; null for an instruction of no node.</summary>
    public abstract MachineNodePath? Node { get; }

    /// <summary>The values the instruction reads from the run state, ordered.</summary>
    public virtual IReadOnlyList<MachineValueKey> Reads => [];

    /// <summary>The nodes whose outputs the instruction writes, ordered. A write replaces every earlier value of the node.</summary>
    public virtual IReadOnlyList<MachineNodePath> Writes => [];

    /// <summary>The instruction indices the instruction names as targets, a handler's catch and finally included.
    /// Fall-through is <see cref="FallsThrough"/>; the edge a throwing try body takes to its handler and the edge a retried region
    /// takes back to its entry are not listed here.</summary>
    public virtual IReadOnlyList<int> Targets => [];

    /// <summary>Whether the instruction can continue with the one after it.</summary>
    public virtual bool FallsThrough => true;

    internal abstract string Kind { get; }

    internal virtual IEnumerable<(MachineNodePath Path, MachineValueSchema Schema)> Schemas => [];
}

/// <summary>The kind of container a body belongs to.</summary>
[Experimental("RWMACHINE001")]
internal enum MachineContainerKind
{
    IfElse,
    IfPresent,
    WhileLoop,
    ForLoop,
    IterateOver,
    TryCatch,
}

/// <summary>The part of a TryCatch node an instruction belongs to.</summary>
[Experimental("RWMACHINE001")]
internal enum MachineTryPart
{
    Try,
    Catch,
    Finally,
}

/// <summary>Where a leaf's node sits: the canvas it belongs to, and, for a node of a sub-canvas, the node that holds the canvas's parameters.</summary>
internal sealed record MachineCanvasContext(
    CanvasPath Path, MachineNodePath? Container, string? Branch, MachineNodePath? InputNode, CanvasSignature? ParameterSignature,
    MachineCalleeScope? Callee = null)
{
    public static MachineCanvasContext Root(CanvasSignature? signature) => new(CanvasPath.Root, null, null, null, signature);

    public bool IsRoot => Container is null;

    public MachineNodePath PathOf(string nodeId) => Container is null
        ? MachineNodePath.Of(nodeId)
        : Container.Child(nodeId, Branch!);
}

internal sealed record MachineCalleeScope(Guid WorkflowId, Guid VersionId, Guid OwnerId);

/// <summary>The workflow a <see cref="MachineCall"/> calls: its id, pinned version and owner.</summary>
[Experimental("RWMACHINE001")]
internal sealed record MachineCallTarget(Guid WorkflowId, Guid VersionId, Guid OwnerId);

/// <summary>The root canvas of a callee workflow, lowered once: the nodes that hold its parameters, its output nodes, and the facts a call and a return need.</summary>
[Experimental("RWMACHINE001")]
internal sealed class MachineCalleeBlock
{
    internal MachineCalleeBlock(
        MachineNodePath path, MachineCallTarget target, CompiledCanvas canvas, IReadOnlyList<MachineNodePath> inputNodes,
        IReadOnlyList<CompiledNode> outputNodes, IReadOnlyList<MachineValueKey> resultReads, MachineCanvasContext context)
    {
        Path = path;
        Target = target;
        Canvas = canvas;
        InputNodes = inputNodes;
        OutputNodes = outputNodes;
        ResultReads = resultReads;
        Context = context;
    }

    public MachineNodePath Path { get; }

    public MachineCallTarget Target { get; }

    public IReadOnlyList<MachineNodePath> InputNodes { get; }

    internal CompiledCanvas Canvas { get; }

    internal IReadOnlyList<CompiledNode> OutputNodes { get; }

    internal IReadOnlyList<MachineValueKey> ResultReads { get; }

    internal MachineCanvasContext Context { get; }
}

/// <summary>Calls the workflow <see cref="MachineCall.Target"/>: checks the call chain as 1.x does, writes the arguments as the callee's parameters, pushes a call frame whose return address is the next instruction, and continues at the callee's entry.</summary>
[Experimental("RWMACHINE001")]
internal sealed record MachineCall : MachineInstruction
{
    internal MachineCall(MachineNodePath node, CompiledNode compiled, MachineCalleeBlock callee, int entry)
    {
        Node = node;
        Compiled = compiled;
        Callee = callee;
        Entry = entry;
    }

    public override MachineNodePath Node { get; }

    internal CompiledNode Compiled { get; }

    public MachineCalleeBlock Callee { get; }

    public MachineCallTarget Target => Callee.Target;

    public int Entry { get; }

    public override IReadOnlyList<MachineValueKey> Reads => [new MachineValueKey(Node.InputsOf(), null)];

    public override IReadOnlyList<int> Targets => [Entry];

    internal override string Kind => "call";

    internal override IEnumerable<(MachineNodePath Path, MachineValueSchema Schema)> Schemas =>
        Callee.InputNodes.Select(node => (node, MachineValueSchema.OfCanvasInputs(Callee.Canvas)));
}

/// <summary>Ends a callee: maps its outputs to the outputs of the call node that called it, pops the call frame and continues at the return address. A callee has one return, shared by every call site.</summary>
[Experimental("RWMACHINE001")]
internal sealed record MachineReturn : MachineInstruction
{
    internal MachineReturn(MachineCalleeBlock callee, IReadOnlyList<int> returnSites)
    {
        Callee = callee;
        ReturnSites = returnSites;
    }

    public override MachineNodePath Node => Callee.Path;

    public MachineCalleeBlock Callee { get; }

    public IReadOnlyList<int> ReturnSites { get; }

    public override IReadOnlyList<MachineValueKey> Reads => Callee.ResultReads;

    public override IReadOnlyList<int> Targets => ReturnSites;

    public override bool FallsThrough => false;

    internal override string Kind => "return";
}

/// <summary>What a body needs to be entered and left: the facts of its sub-canvas as compiled.</summary>
[Experimental("RWMACHINE001")]
internal sealed class MachineBody
{
    internal MachineBody(
        MachineNodePath container, CompiledNode containerNode, string branch, CompiledCanvas canvas, IReadOnlyList<MachineNodePath> inputNodes,
        IReadOnlyList<CompiledNode> outputNodes, IReadOnlyList<MachineValueKey> resultReads, bool circularId, int depth, MachineCanvasContext context)
    {
        Container = container;
        ContainerNode = containerNode;
        Branch = branch;
        Canvas = canvas;
        InputNodes = inputNodes;
        OutputNodes = outputNodes;
        ResultReads = resultReads;
        CircularId = circularId;
        Depth = depth;
        Context = context;
    }

    public MachineNodePath Container { get; }

    public string Branch { get; }

    public IReadOnlyList<MachineNodePath> InputNodes { get; }

    public bool CircularId { get; }

    public int Depth { get; }

    internal CompiledNode ContainerNode { get; }

    internal CompiledCanvas Canvas { get; }

    internal IReadOnlyList<CompiledNode> OutputNodes { get; }

    internal IReadOnlyList<MachineValueKey> ResultReads { get; }

    internal MachineCanvasContext Context { get; }

    internal IEnumerable<(MachineNodePath Path, MachineValueSchema Schema)> InputSchemas =>
        InputNodes.Select(node => (node, MachineValueSchema.OfCanvasInputs(Canvas)));
}

/// <summary>Runs one block, or, when <see cref="Evaluates"/>, binds the inputs of a container node and writes them as the live values of the node's inputs. Carries the node as the 1.x compiler produced it, so its wires, literal mappings, expressions and
/// configuration are bound when the leaf runs, never earlier.</summary>
[Experimental("RWMACHINE001")]
internal sealed record MachineLeaf : MachineInstruction
{
    internal MachineLeaf(
        MachineNodePath node, CompiledNode compiled, IReadOnlyList<MachineValueKey> reads, MachineCanvasContext canvas,
        IReadOnlyList<MachineNodePath> downstream, bool evaluates = false, int? continueAt = null)
    {
        Node = node;
        Compiled = compiled;
        Reads = reads;
        Canvas = canvas;
        Downstream = downstream;
        Evaluates = evaluates;
        ContinueAt = continueAt;
        Writes = [evaluates ? node.InputsOf() : node];
    }

    public override MachineNodePath Node { get; }

    /// <summary>The node as compiled.</summary>
    public CompiledNode Compiled { get; }

    /// <summary>The block type the leaf runs.</summary>
    public string BlockTypeId => Compiled.Shape.BlockTypeId;

    /// <summary>Whether the leaf only binds the inputs of a container node: it runs no block, has no timeout and may run again after a crash.</summary>
    public bool Evaluates { get; }

    internal bool IsCall => Evaluates && string.Equals(Compiled.Shape.BlockTypeId, WorkflowGraphHelpers.SubWorkflowBlockTypeId, StringComparison.OrdinalIgnoreCase);

    /// <summary>The instruction to continue at when the node ends by its error policy or is skipped, null for the next one.</summary>
    public int? ContinueAt { get; }

    public IReadOnlyList<MachineNodePath> Downstream { get; }

    internal MachineCanvasContext Canvas { get; }

    public override IReadOnlyList<MachineValueKey> Reads { get; }

    public override IReadOnlyList<MachineNodePath> Writes { get; }

    internal override string Kind => Evaluates ? "evaluate" : "leaf";

    internal override IEnumerable<(MachineNodePath Path, MachineValueSchema Schema)> Schemas => Evaluates
        ? [(Node.InputsOf(), MachineValueSchema.OpenInputsOf(Compiled)), (Node, MachineValueSchema.OutputsOf(Compiled))]
        : [(Node, MachineValueSchema.OutputsOf(Compiled))];
}

/// <summary>Continues at <see cref="Target"/>.</summary>
[Experimental("RWMACHINE001")]
internal sealed record MachineJump : MachineInstruction
{
    internal MachineJump(int target) => Target = target;

    public int Target { get; }

    public override MachineNodePath? Node => null;

    public override IReadOnlyList<int> Targets => [Target];

    public override bool FallsThrough => false;

    internal override string Kind => "jump";
}

/// <summary>Ends the run and builds its outputs from the Workflow Output nodes as compiled, whose wires read the run state.</summary>
[Experimental("RWMACHINE001")]
internal sealed record MachineEnd : MachineInstruction
{
    internal MachineEnd(IReadOnlyList<CompiledNode> outputNodes, IReadOnlyList<MachineValueKey> reads, IReadOnlyDictionary<string, ClosedPortType?> outputTypes)
    {
        OutputNodes = outputNodes;
        Reads = reads;
        OutputTypes = outputTypes;
    }

    internal IReadOnlyDictionary<string, ClosedPortType?> OutputTypes { get; }

    /// <summary>The Workflow Output nodes, in the order their outputs are written.</summary>
    public IReadOnlyList<CompiledNode> OutputNodes { get; }

    public override MachineNodePath? Node => null;

    public override IReadOnlyList<MachineValueKey> Reads { get; }

    public override bool FallsThrough => false;

    internal override string Kind => "end";
}

/// <summary>What <see cref="MachineJumpIf"/> asks of its value.</summary>
[Experimental("RWMACHINE001")]
internal enum MachineJumpTest
{
    IsTrue,
    IsPresent,
}

/// <summary>Continues at <see cref="Target"/> when the value at <see cref="Condition"/> holds, and with the next instruction otherwise.</summary>
[Experimental("RWMACHINE001")]
internal sealed record MachineJumpIf : MachineInstruction
{
    internal MachineJumpIf(MachineNodePath? node, MachineValueKey condition, MachineJumpTest test, int target)
    {
        Node = node;
        Condition = condition;
        Test = test;
        Target = target;
    }

    public override MachineNodePath? Node { get; }

    public MachineValueKey Condition { get; }

    public MachineJumpTest Test { get; }

    public int Target { get; }

    public override IReadOnlyList<MachineValueKey> Reads => Node is null ? [Condition] : [Condition, new MachineValueKey(Node.InputsOf(), null)];

    public override IReadOnlyList<int> Targets => [Target];

    internal override string Kind => "jump-if";
}

/// <summary>Opens the loop of the node: checks its bounds, enters the body for the first iteration, and continues at <see cref="ExitTarget"/> when there is no iteration.</summary>
[Experimental("RWMACHINE001")]
internal sealed record MachineLoopEnter : MachineInstruction
{
    internal MachineLoopEnter(MachineNodePath node, MachineContainerKind containerKind, MachineBody body, int exitTarget)
    {
        Node = node;
        ContainerKind = containerKind;
        Body = body;
        ExitTarget = exitTarget;
        Writes = [.. body.InputNodes, node];
    }

    public override MachineNodePath Node { get; }

    public MachineContainerKind ContainerKind { get; }

    public MachineBody Body { get; }

    public int ExitTarget { get; }

    public override IReadOnlyList<MachineValueKey> Reads => [new MachineValueKey(Node.InputsOf(), null)];

    public override IReadOnlyList<MachineNodePath> Writes { get; }

    public override IReadOnlyList<int> Targets => [ExitTarget];

    internal override string Kind => "loop-enter";

    internal override IEnumerable<(MachineNodePath Path, MachineValueSchema Schema)> Schemas => Body.InputSchemas;
}

/// <summary>Ends an iteration: collects what the body produced, and either enters the body again at <see cref="BodyTarget"/> or writes the container's outputs and continues with the next instruction.</summary>
[Experimental("RWMACHINE001")]
internal sealed record MachineLoopNext : MachineInstruction
{
    internal MachineLoopNext(MachineNodePath node, MachineContainerKind containerKind, MachineBody body, int bodyTarget)
    {
        Node = node;
        ContainerKind = containerKind;
        Body = body;
        BodyTarget = bodyTarget;
        Writes = [.. body.InputNodes, node];
    }

    public override MachineNodePath Node { get; }

    public MachineContainerKind ContainerKind { get; }

    public MachineBody Body { get; }

    public int BodyTarget { get; }

    public override IReadOnlyList<MachineValueKey> Reads => [.. Body.ResultReads, new MachineValueKey(Node.InputsOf(), null)];

    public override IReadOnlyList<MachineNodePath> Writes { get; }

    public override IReadOnlyList<int> Targets => [BodyTarget];

    internal override string Kind => "loop-next";

    internal override IEnumerable<(MachineNodePath Path, MachineValueSchema Schema)> Schemas => Body.InputSchemas;
}

/// <summary>Enters the sub-canvas an If container chose: clears the scope of the container's bodies and writes the body's inputs.</summary>
[Experimental("RWMACHINE001")]
internal sealed record MachineBranchEnter : MachineInstruction
{
    internal MachineBranchEnter(MachineNodePath node, MachineBody body)
    {
        Node = node;
        Body = body;
        Writes = [.. body.InputNodes];
    }

    public override MachineNodePath Node { get; }

    public MachineBody Body { get; }

    public override IReadOnlyList<MachineValueKey> Reads => [new MachineValueKey(Node.InputsOf(), null)];

    public override IReadOnlyList<MachineNodePath> Writes { get; }

    internal override string Kind => "branch-enter";

    internal override IEnumerable<(MachineNodePath Path, MachineValueSchema Schema)> Schemas => Body.InputSchemas;
}

/// <summary>Leaves the sub-canvas an If container chose: the container's outputs are the body's result.</summary>
[Experimental("RWMACHINE001")]
internal sealed record MachineBranchExit : MachineInstruction
{
    internal MachineBranchExit(MachineNodePath node, MachineBody body)
    {
        Node = node;
        Body = body;
    }

    public override MachineNodePath Node { get; }

    public MachineBody Body { get; }

    public override IReadOnlyList<MachineValueKey> Reads => [.. Body.ResultReads, new MachineValueKey(Node.InputsOf(), null)];

    public override IReadOnlyList<MachineNodePath> Writes => [Node];

    internal override string Kind => "branch-exit";
}

/// <summary>Enters one part of a TryCatch node. The Try part also opens the handler of the node: it clears the results of an earlier attempt, pushes the handler and records where
/// Catch and Finally start and where the handler ends (the handler table). The Catch part enters the Catch body with the six fields of the caught error, and the Finally part enters the Finally body.</summary>
[Experimental("RWMACHINE001")]
internal sealed record MachineTryEnter : MachineInstruction
{
    internal MachineTryEnter(MachineNodePath node, MachineTryPart part, MachineBody body, int? catchTarget = null, int? finallyTarget = null, int? exitIndex = null)
    {
        Node = node;
        Part = part;
        Body = body;
        CatchTarget = catchTarget;
        FinallyTarget = finallyTarget;
        ExitIndex = exitIndex;
        Writes = part == MachineTryPart.Try
            ? [.. body.InputNodes, node.ResultOf(MachineTryPart.Try), node.ResultOf(MachineTryPart.Catch)]
            : [.. body.InputNodes];
    }

    public override MachineNodePath Node { get; }

    public MachineTryPart Part { get; }

    public MachineBody Body { get; }

    /// <summary>Where Catch starts. The handler table lives on the Try part, so the Catch and Finally parts carry no targets and these are null there.</summary>
    public int? CatchTarget { get; }

    public int? FinallyTarget { get; }

    /// <summary>The <see cref="MachineTryExit"/> of the Finally part, where the handler ends.</summary>
    public int? ExitIndex { get; }

    public override IReadOnlyList<MachineValueKey> Reads => [new MachineValueKey(Node.InputsOf(), null)];

    public override IReadOnlyList<MachineNodePath> Writes { get; }

    public override IReadOnlyList<int> Targets => CatchTarget is { } catchTarget && FinallyTarget is { } finallyTarget ? [catchTarget, finallyTarget] : [];

    internal override string Kind => "try-enter";

    internal override IEnumerable<(MachineNodePath Path, MachineValueSchema Schema)> Schemas => Body.InputSchemas;
}

/// <summary>Ends one part of a TryCatch node. The Try and Catch parts keep the body's result for the end of the handler. The Finally part computes Finally's result, concludes the handler
/// (the verdict over the Try error, the Catch outcome and Finally's own outcome), pops it and writes the node's merged outputs.</summary>
[Experimental("RWMACHINE001")]
internal sealed record MachineTryExit : MachineInstruction
{
    internal MachineTryExit(MachineNodePath node, MachineTryPart part, MachineBody body)
    {
        Node = node;
        Part = part;
        Body = body;
        Writes = part == MachineTryPart.Finally ? [node] : [node.ResultOf(part)];
        Reads = part == MachineTryPart.Finally
            ? [.. body.ResultReads, new MachineValueKey(node.ResultOf(MachineTryPart.Try), null), new MachineValueKey(node.ResultOf(MachineTryPart.Catch), null), new MachineValueKey(node.InputsOf(), null)]
            : body.ResultReads;
    }

    public override MachineNodePath Node { get; }

    public MachineTryPart Part { get; }

    public MachineBody Body { get; }

    public override IReadOnlyList<MachineValueKey> Reads { get; }

    public override IReadOnlyList<MachineNodePath> Writes { get; }

    internal override string Kind => "try-exit";

    internal override IEnumerable<(MachineNodePath Path, MachineValueSchema Schema)> Schemas =>
        Part == MachineTryPart.Finally ? [] : [(Node.ResultOf(Part), MachineValueSchema.OfCall(Body))];
}

/// <summary>Opens the region of a container node: its frame, its deadline and its retry. A retried region restarts here. <see cref="ExitIndex"/> is the region's <see cref="MachineRegionExit"/>
/// and <see cref="ContinueAt"/> the instruction after it.</summary>
[Experimental("RWMACHINE001")]
internal sealed record MachineRegionEnter : MachineInstruction
{
    internal MachineRegionEnter(MachineNodePath node, int exitIndex, bool canRetry)
    {
        Node = node;
        ExitIndex = exitIndex;
        CanRetry = canRetry;
    }

    public override MachineNodePath Node { get; }

    public int ExitIndex { get; }

    public int ContinueAt => ExitIndex + 1;

    public bool CanRetry { get; }

    internal override string Kind => "region-enter";
}

/// <summary>Closes the region of a container node and records the node's step.</summary>
[Experimental("RWMACHINE001")]
internal sealed record MachineRegionExit : MachineInstruction
{
    internal MachineRegionExit(MachineNodePath node) => Node = node;

    public override MachineNodePath Node { get; }

    public override IReadOnlyList<MachineValueKey> Reads => [new MachineValueKey(Node, null), new MachineValueKey(Node.InputsOf(), null)];

    internal override string Kind => "region-exit";
}
