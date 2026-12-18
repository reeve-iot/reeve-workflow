using ReeveWorkflow.Core.Compilation;

namespace ReeveWorkflow.Machine;

internal static class MachineReads
{
    private const string PreviousNamespace = "previous";

    private const string ParameterNamespace = "parameter";

    public static IReadOnlyList<MachineValueKey> OfNode(CompiledNode node, MachineCanvasContext canvas, IReadOnlySet<string> inputIds)
    {
        var reads = new SortedSet<MachineValueKey>();
        AddWires(reads, node, canvas, inputIds);
        foreach (var expression in node.Expressions.Values)
        {
            foreach (var read in expression.Tree.Reads())
            {
                if (read.Namespace == PreviousNamespace)
                    AddSource(reads, read.Key[0], read.Key[1], canvas, inputIds);
                else if (read.Namespace == ParameterNamespace && !canvas.IsRoot)
                    reads.Add(new MachineValueKey(InputNodeOf(canvas, node), read.Key[0]));
            }
        }

        return [.. reads];
    }

    public static IReadOnlyList<MachineValueKey> OfOutputs(IEnumerable<CompiledNode> outputNodes, MachineCanvasContext canvas, IReadOnlySet<string> inputIds)
    {
        var reads = new SortedSet<MachineValueKey>();
        foreach (var node in outputNodes)
            AddWires(reads, node, canvas, inputIds);
        return [.. reads];
    }

    private static void AddWires(SortedSet<MachineValueKey> reads, CompiledNode node, MachineCanvasContext canvas, IReadOnlySet<string> inputIds)
    {
        foreach (var edge in node.Incoming)
        {
            foreach (var mapping in edge.Mappings)
            {
                if (!mapping.IsLiteral)
                    AddSource(reads, edge.SourceNodeId, mapping.SourceOutput, canvas, inputIds);
            }
        }
    }

    private static void AddSource(SortedSet<MachineValueKey> reads, string sourceId, string output, MachineCanvasContext canvas, IReadOnlySet<string> inputIds)
    {
        if (inputIds.Contains(sourceId))
        {
            if (!canvas.IsRoot)
                reads.Add(new MachineValueKey(canvas.InputNode ?? throw NoInput(sourceId), output));
            return;
        }

        reads.Add(new MachineValueKey(canvas.PathOf(sourceId), output));
    }

    private static MachineNodePath InputNodeOf(MachineCanvasContext canvas, CompiledNode node) =>
        canvas.InputNode ?? throw new MachineLoweringException(MachineLoweringRules.BodyInputNodes, canvas.PathOf(node.NodeId),
            $"Node '{node.NodeId}' reads a parameter of a sub-canvas that holds no input node. Give the sub-canvas its input node.");

    private static MachineLoweringException NoInput(string sourceId) =>
        new(MachineLoweringRules.BodyInputNodes, null, $"A node reads input node '{sourceId}' of a sub-canvas whose input node the machine cannot name.");
}
