using System.Diagnostics.CodeAnalysis;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine;

/// <summary>Lowers a compiled workflow to a <see cref="MachineProgram"/>. A canvas without containers or sub-workflow calls
/// becomes one leaf per node the 1.x walk runs, in its order, followed by an end that builds the run's outputs.</summary>
[Experimental("RWMACHINE001")]
public static class MachineLowering
{
    /// <summary>Lowers <paramref name="program"/>, which compiled <paramref name="verdict"/>'s version of the workflow.</summary>
    /// <exception cref="MachineLoweringException">The program holds a node the machine does not lower yet.</exception>
    public static MachineProgram Lower(WorkflowProgram program, Guid workflowId, CompilationVerdict verdict)
    {
        ArgumentNullException.ThrowIfNull(verdict);
        return Lower(
            program, new MachineProgramVersion(workflowId, verdict.WorkflowVersionId, verdict.DefinitionDigest, verdict.DependencyHash));
    }

    /// <summary>Lowers <paramref name="program"/>, which compiled the workflow version <paramref name="version"/>.</summary>
    /// <exception cref="MachineLoweringException">The program holds a node the machine does not lower yet, or a configuration value
    /// with no JSON form (<see cref="MachineLoweringRules.ValueNotFingerprintable"/>).</exception>
    public static MachineProgram Lower(WorkflowProgram program, MachineProgramVersion version)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(version.DefinitionDigest);
        ArgumentNullException.ThrowIfNull(version.DependencyHash);

        var root = program.Canvases.FirstOrDefault(canvas => canvas.CanvasPath == CanvasPath.Root)
            ?? throw new ArgumentException("The compiled program holds no root canvas.", nameof(program));
        var nodes = root.Nodes.ToDictionary(node => node.NodeId, StringComparer.Ordinal);
        RefuseWhatIsNotLowered(program, root, nodes);

        var parameterNodes = root.Nodes
            .Where(node => node.Shape.BlockTypeId == WorkflowGraphHelpers.WorkflowInputBlockTypeId)
            .Select(node => node.NodeId)
            .ToHashSet(StringComparer.Ordinal);

        var instructions = new List<MachineInstruction>();
        var written = new HashSet<string>(StringComparer.Ordinal);
        foreach (var nodeId in root.NodeOrder)
        {
            var node = nodes[nodeId];
            if (IsBoundary(node))
                continue;

            var reads = MachineReads.OfNode(node, parameterNodes);
            RefuseReadsOfUnwrittenValues(node, reads, written);
            instructions.Add(new MachineLeaf(MachineNodePath.Of(node.NodeId), node, reads));
            written.Add(node.NodeId);
        }

        var outputNodes = root.OutputNodeOrder.Select(nodeId => nodes[nodeId]).ToList();
        var endReads = MachineReads.OfOutputs(outputNodes, parameterNodes);
        foreach (var output in outputNodes)
            RefuseReadsOfUnwrittenValues(output, MachineReads.OfOutputs([output], parameterNodes), written);
        instructions.Add(new MachineEnd(outputNodes, endReads));

        return new MachineProgram([version], instructions, MachineLivenessAnalysis.Compute(instructions),
            root.Nodes.FirstOrDefault(node => node.Shape.BlockTypeId == WorkflowGraphHelpers.WorkflowInputBlockTypeId),
            root.Signature);
    }

    private static bool IsBoundary(CompiledNode node) =>
        node.Shape.BlockTypeId is WorkflowGraphHelpers.WorkflowInputBlockTypeId or WorkflowGraphHelpers.WorkflowOutputBlockTypeId;

    private static void RefuseWhatIsNotLowered(
        WorkflowProgram program, CompiledCanvas root, Dictionary<string, CompiledNode> nodes)
    {
        foreach (var nodeId in root.NodeOrder)
        {
            var node = nodes[nodeId];
            if (string.Equals(node.Shape.BlockTypeId, WorkflowGraphHelpers.SubWorkflowBlockTypeId, StringComparison.OrdinalIgnoreCase)
                || node.Shape.RunsWorkflowFrom is not null)
            {
                throw new MachineLoweringException(MachineLoweringRules.SubWorkflowNotLinked, MachineNodePath.Of(node.NodeId),
                    $"Node '{node.NodeId}' calls another workflow, which the machine core does not link into its caller yet. "
                    + "Run this workflow with the 1.x executor.");
            }

            if (node.SubCanvases.Count > 0 || node.Shape.SubCanvasNames.Count > 0)
            {
                throw new MachineLoweringException(MachineLoweringRules.ContainerNotLowered, MachineNodePath.Of(node.NodeId),
                    $"Node '{node.NodeId}' (block '{node.Shape.BlockTypeId}') holds sub-canvases, which the machine core does not lower yet. "
                    + "Run this workflow with the 1.x executor.");
            }
        }

        if (program.Canvases.Count != 1)
        {
            throw new MachineLoweringException(MachineLoweringRules.ContainerNotLowered, null,
                $"The compiled program holds {program.Canvases.Count} canvases; the machine core lowers the root canvas alone. "
                + "Run this workflow with the 1.x executor.");
        }
    }

    private static void RefuseReadsOfUnwrittenValues(
        CompiledNode node, IReadOnlyList<MachineValueKey> reads, HashSet<string> written)
    {
        foreach (var read in reads)
        {
            if (!written.Contains(read.Node.NodeId))
            {
                throw new MachineLoweringException(MachineLoweringRules.ReadOfUnwrittenValue, MachineNodePath.Of(node.NodeId),
                    $"Node '{node.NodeId}' reads output '{read.Output}' of '{read.Node.NodeId}', which no earlier node writes. "
                    + "Recompile the workflow; a compiled workflow never reads a value that is not written before it.");
            }
        }
    }
}
