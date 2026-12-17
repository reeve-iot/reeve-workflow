using System.Diagnostics.CodeAnalysis;
using ReeveWorkflow.Core.Compilation;

namespace ReeveWorkflow.Machine;

/// <summary>One instruction of a <see cref="MachineProgram"/>. Its place in the program is its index; a jump names an index.
/// Only the machine builds instructions.</summary>
[Experimental("RWMACHINE001")]
public abstract record MachineInstruction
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
}

/// <summary>Runs one block. Carries the node as the 1.x compiler produced it, so its wires, literal mappings, expressions and
/// configuration are bound when the leaf runs, never earlier.</summary>
[Experimental("RWMACHINE001")]
public sealed record MachineLeaf : MachineInstruction
{
    internal MachineLeaf(MachineNodePath node, CompiledNode compiled, IReadOnlyList<MachineValueKey> reads)
    {
        Node = node;
        Compiled = compiled;
        Reads = reads;
        Writes = [node];
    }

    public override MachineNodePath Node { get; }

    /// <summary>The node as compiled.</summary>
    public CompiledNode Compiled { get; }

    /// <summary>The block type the leaf runs.</summary>
    public string BlockTypeId => Compiled.Shape.BlockTypeId;

    public override IReadOnlyList<MachineValueKey> Reads { get; }

    public override IReadOnlyList<MachineNodePath> Writes { get; }

    internal override string Kind => "leaf";
}

/// <summary>Continues at <see cref="Target"/>.</summary>
[Experimental("RWMACHINE001")]
public sealed record MachineJump : MachineInstruction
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
public sealed record MachineEnd : MachineInstruction
{
    internal MachineEnd(IReadOnlyList<CompiledNode> outputNodes, IReadOnlyList<MachineValueKey> reads)
    {
        OutputNodes = outputNodes;
        Reads = reads;
    }

    /// <summary>The Workflow Output nodes, in the order their outputs are written.</summary>
    public IReadOnlyList<CompiledNode> OutputNodes { get; }

    public override MachineNodePath? Node => null;

    public override IReadOnlyList<MachineValueKey> Reads { get; }

    public override bool FallsThrough => false;

    internal override string Kind => "end";
}

/// <summary>Declared for conditions and branches: continues at <see cref="Target"/> when the value at
/// <see cref="Condition"/> holds, and with the next instruction otherwise. Lowering does not emit it yet.</summary>
[Experimental("RWMACHINE001")]
public sealed record MachineJumpIf : MachineInstruction
{
    internal MachineJumpIf(MachineNodePath? node, MachineValueKey condition, int target)
    {
        Node = node;
        Condition = condition;
        Target = target;
    }

    public override MachineNodePath? Node { get; }

    public MachineValueKey Condition { get; }

    public int Target { get; }

    public override IReadOnlyList<MachineValueKey> Reads => [Condition];

    public override IReadOnlyList<int> Targets => [Target];

    internal override string Kind => "jump-if";
}

/// <summary>Declared for loops: opens the loop of the node and continues at <see cref="ExitTarget"/> when it has no
/// iteration. Lowering does not emit it yet.</summary>
[Experimental("RWMACHINE001")]
public sealed record MachineLoopEnter : MachineInstruction
{
    internal MachineLoopEnter(MachineNodePath node, int exitTarget)
    {
        Node = node;
        ExitTarget = exitTarget;
    }

    public override MachineNodePath Node { get; }

    public int ExitTarget { get; }

    public override IReadOnlyList<int> Targets => [ExitTarget];

    internal override string Kind => "loop-enter";
}

/// <summary>Declared for loops: ends an iteration, continuing at <see cref="BodyTarget"/> for the next one and with the
/// instruction after it when the loop is done. Lowering does not emit it yet.</summary>
[Experimental("RWMACHINE001")]
public sealed record MachineLoopNext : MachineInstruction
{
    internal MachineLoopNext(MachineNodePath node, int bodyTarget)
    {
        Node = node;
        BodyTarget = bodyTarget;
    }

    public override MachineNodePath Node { get; }

    public int BodyTarget { get; }

    public override IReadOnlyList<int> Targets => [BodyTarget];

    internal override string Kind => "loop-next";
}

/// <summary>Declared for Try: opens a handler whose catch and finally code start at the given indices. Lowering does not
/// emit it yet.</summary>
[Experimental("RWMACHINE001")]
public sealed record MachineTryEnter : MachineInstruction
{
    internal MachineTryEnter(MachineNodePath node, int catchTarget, int finallyTarget)
    {
        Node = node;
        CatchTarget = catchTarget;
        FinallyTarget = finallyTarget;
    }

    public override MachineNodePath Node { get; }

    public int CatchTarget { get; }

    public int FinallyTarget { get; }

    public override IReadOnlyList<int> Targets => [CatchTarget, FinallyTarget];

    internal override string Kind => "try-enter";
}

/// <summary>Declared for Try: closes the handler of the node. Lowering does not emit it yet.</summary>
[Experimental("RWMACHINE001")]
public sealed record MachineTryExit : MachineInstruction
{
    internal MachineTryExit(MachineNodePath node) => Node = node;

    public override MachineNodePath Node { get; }

    internal override string Kind => "try-exit";
}

/// <summary>Declared for a node that spans many instructions: opens its region. Lowering does not emit it yet.</summary>
[Experimental("RWMACHINE001")]
public sealed record MachineRegionEnter : MachineInstruction
{
    internal MachineRegionEnter(MachineNodePath node) => Node = node;

    public override MachineNodePath Node { get; }

    internal override string Kind => "region-enter";
}

/// <summary>Declared for a node that spans many instructions: closes its region. Lowering does not emit it yet.</summary>
[Experimental("RWMACHINE001")]
public sealed record MachineRegionExit : MachineInstruction
{
    internal MachineRegionExit(MachineNodePath node) => Node = node;

    public override MachineNodePath Node { get; }

    internal override string Kind => "region-exit";
}
