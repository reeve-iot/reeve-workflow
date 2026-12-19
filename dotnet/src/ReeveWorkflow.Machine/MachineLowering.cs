using System.Diagnostics.CodeAnalysis;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine;

/// <summary>Lowers a compiled workflow to a <see cref="MachineProgram"/>. A canvas becomes one leaf per node the 1.x walk runs, in its order, followed by an end that builds the run's outputs.
/// An IfElse, IfPresent, WhileLoop, ForLoop, IterateOver or TryCatch node becomes the span of an evaluation leaf, a region, the control of its kind and its bodies, lowered in place at any depth.</summary>
[Experimental("RWMACHINE001")]
public static class MachineLowering
{
    private static readonly Dictionary<string, (MachineContainerKind Kind, string[] Branches)> Containers = new(StringComparer.Ordinal)
    {
        ["IfElse"] = (MachineContainerKind.IfElse, ["Else", "Then"]),
        ["IfPresent"] = (MachineContainerKind.IfPresent, ["Absent", "Present"]),
        ["WhileLoop"] = (MachineContainerKind.WhileLoop, ["Body"]),
        ["ForLoop"] = (MachineContainerKind.ForLoop, ["Body"]),
        ["IterateOver"] = (MachineContainerKind.IterateOver, ["Body"]),
        ["TryCatch"] = (MachineContainerKind.TryCatch, ["Try", "Catch", "Finally"]),
    };

    /// <summary>Lowers <paramref name="program"/>, which compiled <paramref name="verdict"/>'s version of the workflow.</summary>
    /// <exception cref="MachineLoweringException">The program holds a node the machine does not lower.</exception>
    public static MachineProgram Lower(WorkflowProgram program, Guid workflowId, CompilationVerdict verdict)
    {
        ArgumentNullException.ThrowIfNull(verdict);
        return Lower(
            program, new MachineProgramVersion(workflowId, verdict.WorkflowVersionId, verdict.DefinitionDigest, verdict.DependencyHash));
    }

    /// <summary>Lowers <paramref name="program"/>, which compiled the workflow version <paramref name="version"/>.</summary>
    /// <exception cref="MachineLoweringException">The program holds a node the machine does not lower, or a configuration value
    /// with no JSON form (<see cref="MachineLoweringRules.ValueNotFingerprintable"/>).</exception>
    public static MachineProgram Lower(WorkflowProgram program, MachineProgramVersion version)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(version.DefinitionDigest);
        ArgumentNullException.ThrowIfNull(version.DependencyHash);

        var root = program.Canvases.FirstOrDefault(canvas => canvas.CanvasPath == CanvasPath.Root)
            ?? throw new ArgumentException("The compiled program holds no root canvas.", nameof(program));
        var walk = CompiledWalk.Root(program);
        var lowerer = new Lowerer();
        var context = MachineCanvasContext.Root(root.Signature);
        lowerer.Canvas(walk, context, []);

        var inputIds = InputIds(root);
        var outputNodes = root.OutputNodeOrder.Select(nodeId => walk.Required(nodeId)).ToList();
        var endReads = MachineReads.OfOutputs(outputNodes, context, inputIds);
        foreach (var output in outputNodes)
            lowerer.RefuseUnwritten(MachineNodePath.Of(output.NodeId), output, MachineReads.OfOutputs([output], context, inputIds));
        lowerer.Instructions.Add(new MachineEnd(outputNodes, endReads));

        return new MachineProgram([version], lowerer.Instructions, MachineLivenessAnalysis.Compute(lowerer.Instructions),
            root.Nodes.FirstOrDefault(node => node.Shape.BlockTypeId == WorkflowGraphHelpers.WorkflowInputBlockTypeId),
            root.Signature);
    }

    private static HashSet<string> InputIds(CompiledCanvas canvas) =>
        canvas.Nodes.Where(node => node.Shape.BlockTypeId == WorkflowGraphHelpers.WorkflowInputBlockTypeId).Select(node => node.NodeId).ToHashSet(StringComparer.Ordinal);

    private static bool IsBoundary(CompiledNode node) =>
        node.Shape.BlockTypeId is WorkflowGraphHelpers.WorkflowInputBlockTypeId or WorkflowGraphHelpers.WorkflowOutputBlockTypeId;

    private sealed class Lowerer
    {
        private readonly HashSet<MachineNodePath> written = [];

        public List<MachineInstruction> Instructions { get; } = [];

        public void Canvas(CompiledWalk walk, MachineCanvasContext context, IReadOnlyList<string> ancestors)
        {
            var inputIds = InputIds(walk.Canvas);
            foreach (var nodeId in walk.Canvas.NodeOrder)
            {
                var node = walk.Required(nodeId);
                RefuseSubWorkflow(node, context);
                if (IsBoundary(node))
                    continue;
                if (node.NodeId.StartsWith('$'))
                {
                    throw new MachineLoweringException(MachineLoweringRules.NodeIdReserved, context.PathOf(node.NodeId),
                        $"Node id '{node.NodeId}' starts with '$', which the machine core reserves. Rename the node.");
                }

                var path = context.PathOf(node.NodeId);
                var reads = MachineReads.OfNode(node, context, inputIds);
                RefuseUnwritten(path, node, reads);
                var downstream = DownstreamOf(walk, node, context);
                if (node.SubCanvases.Count == 0 && node.Shape.SubCanvasNames.Count == 0)
                {
                    Instructions.Add(new MachineLeaf(path, node, reads, context, downstream));
                    written.Add(path);
                    continue;
                }

                Container(walk, node, path, reads, downstream, context, ancestors);
                written.Add(path);
            }
        }

        public void RefuseUnwritten(MachineNodePath at, CompiledNode node, IReadOnlyList<MachineValueKey> reads)
        {
            foreach (var read in reads)
            {
                if (!written.Contains(read.Node))
                {
                    throw new MachineLoweringException(MachineLoweringRules.ReadOfUnwrittenValue, at,
                        $"Node '{node.NodeId}' reads output '{read.Output}' of '{read.Node}', which no earlier node writes. "
                        + "Recompile the workflow; a compiled workflow never reads a value that is not written before it.");
                }
            }
        }

        private static IReadOnlyList<MachineNodePath> DownstreamOf(CompiledWalk walk, CompiledNode node, MachineCanvasContext context)
        {
            if (node.ErrorPolicy.Policy != NodeErrorPolicy.Skip)
                return [];
            return [.. walk.Downstream(node.NodeId)
                .Where(id => walk.Node(id) is { } downstream && !IsBoundary(downstream))
                .Select(context.PathOf).Order()];
        }

        private static void RefuseSubWorkflow(CompiledNode node, MachineCanvasContext context)
        {
            if (string.Equals(node.Shape.BlockTypeId, WorkflowGraphHelpers.SubWorkflowBlockTypeId, StringComparison.OrdinalIgnoreCase)
                || node.Shape.RunsWorkflowFrom is not null)
            {
                throw new MachineLoweringException(MachineLoweringRules.SubWorkflowNotLinked, context.PathOf(node.NodeId),
                    $"Node '{node.NodeId}' calls another workflow, which the machine core does not link into its caller yet. "
                    + "Run this workflow with the 1.x executor.");
            }
        }

        private void Container(
            CompiledWalk walk, CompiledNode node, MachineNodePath path, IReadOnlyList<MachineValueKey> reads,
            IReadOnlyList<MachineNodePath> downstream, MachineCanvasContext context, IReadOnlyList<string> ancestors)
        {
            if (!Containers.TryGetValue(node.Shape.BlockTypeId, out var known))
            {
                throw new MachineLoweringException(MachineLoweringRules.ContainerNotLowered, path,
                    $"Node '{node.NodeId}' (block '{node.Shape.BlockTypeId}') holds sub-canvases, and the machine core lowers IfElse, IfPresent, WhileLoop, ForLoop, IterateOver and TryCatch only. "
                    + "Run this workflow with the 1.x executor.");
            }

            if (!node.Shape.SubCanvasNames.OrderBy(name => name, StringComparer.Ordinal).SequenceEqual(known.Branches.Order(StringComparer.Ordinal)))
            {
                throw new MachineLoweringException(MachineLoweringRules.ContainerShapeUnexpected, path,
                    $"Node '{node.NodeId}' (block '{node.Shape.BlockTypeId}') declares the sub-canvases {string.Join(", ", node.Shape.SubCanvasNames)}, and the machine core lowers {string.Join(", ", known.Branches)}. "
                    + "Run this workflow with the 1.x executor.");
            }

            var inner = new List<string>(ancestors) { node.NodeId };
            var evaluate = Instructions.Count;
            Instructions.Add(null!);
            written.Add(path.InputsOf());
            var enter = Instructions.Count;
            Instructions.Add(null!);

            switch (known.Kind)
            {
                case MachineContainerKind.IfElse or MachineContainerKind.IfPresent:
                {
                    var jumpIf = Instructions.Count;
                    Instructions.Add(null!);
                    Branch(walk, node, path, known.Branches[0], context, inner, ancestors);
                    var jump = Instructions.Count;
                    Instructions.Add(null!);
                    var second = Instructions.Count;
                    Branch(walk, node, path, known.Branches[1], context, inner, ancestors);
                    var exit = Instructions.Count;
                    Instructions.Add(new MachineRegionExit(path));
                    var isIf = known.Kind == MachineContainerKind.IfElse;
                    Instructions[jumpIf] = new MachineJumpIf(
                        path, new MachineValueKey(path.InputsOf(), isIf ? "Condition" : "Value"),
                        isIf ? MachineJumpTest.IsTrue : MachineJumpTest.IsPresent, second);
                    Instructions[jump] = new MachineJump(exit);
                    Close(node, path, reads, downstream, context, evaluate, enter, exit);
                    break;
                }

                case MachineContainerKind.TryCatch:
                {
                    var tryBody = BodyOf(walk, node, path, "Try", context, ancestors);
                    var catchBody = BodyOf(walk, node, path, "Catch", context, ancestors);
                    var finallyBody = BodyOf(walk, node, path, "Finally", context, ancestors);
                    written.Add(path.ResultOf(MachineTryPart.Try));
                    written.Add(path.ResultOf(MachineTryPart.Catch));
                    var tryEnter = Instructions.Count;
                    Instructions.Add(null!);
                    Canvas(walk.Child(node.NodeId, "Try")!, tryBody.Context, inner);
                    Instructions.Add(new MachineTryExit(path, MachineTryPart.Try, tryBody));
                    var jump = Instructions.Count;
                    Instructions.Add(null!);
                    var catchEnter = Instructions.Count;
                    Instructions.Add(new MachineTryEnter(path, MachineTryPart.Catch, catchBody, -1, -1, -1));
                    Canvas(walk.Child(node.NodeId, "Catch")!, catchBody.Context, inner);
                    Instructions.Add(new MachineTryExit(path, MachineTryPart.Catch, catchBody));
                    var finallyEnter = Instructions.Count;
                    Instructions.Add(new MachineTryEnter(path, MachineTryPart.Finally, finallyBody, -1, -1, -1));
                    Canvas(walk.Child(node.NodeId, "Finally")!, finallyBody.Context, inner);
                    var tryExit = Instructions.Count;
                    Instructions.Add(new MachineTryExit(path, MachineTryPart.Finally, finallyBody));
                    var exit = Instructions.Count;
                    Instructions.Add(new MachineRegionExit(path));
                    Instructions[tryEnter] = new MachineTryEnter(path, MachineTryPart.Try, tryBody, catchEnter, finallyEnter, tryExit);
                    Instructions[jump] = new MachineJump(finallyEnter);
                    Close(node, path, reads, downstream, context, evaluate, enter, exit);
                    break;
                }

                default:
                {
                    var loop = Instructions.Count;
                    Instructions.Add(null!);
                    var body = BodyOf(walk, node, path, known.Branches[0], context, ancestors);
                    var bodyStart = Instructions.Count;
                    Canvas(walk.Child(node.NodeId, body.Branch)!, body.Context, inner);
                    Instructions.Add(new MachineLoopNext(path, known.Kind, body, bodyStart));
                    var exit = Instructions.Count;
                    Instructions.Add(new MachineRegionExit(path));
                    Instructions[loop] = new MachineLoopEnter(path, known.Kind, body, exit);
                    Close(node, path, reads, downstream, context, evaluate, enter, exit);
                    break;
                }
            }
        }

        private void Close(
            CompiledNode node, MachineNodePath path, IReadOnlyList<MachineValueKey> reads, IReadOnlyList<MachineNodePath> downstream,
            MachineCanvasContext context, int evaluate, int enter, int exit)
        {
            Instructions[evaluate] = new MachineLeaf(path, node, reads, context, downstream, evaluates: true, continueAt: exit + 1);
            var resilience = node.Resilience;
            Instructions[enter] = new MachineRegionEnter(path, exit, resilience.RetryEnabled != false && resilience.RetryCount is not <= 0);
        }

        private void Branch(
            CompiledWalk walk, CompiledNode node, MachineNodePath path, string branch, MachineCanvasContext context,
            IReadOnlyList<string> inner, IReadOnlyList<string> ancestors)
        {
            var body = BodyOf(walk, node, path, branch, context, ancestors);
            Instructions.Add(new MachineBranchEnter(path, body));
            Canvas(walk.Child(node.NodeId, branch)!, body.Context, inner);
            Instructions.Add(new MachineBranchExit(path, body));
        }

        private MachineBody BodyOf(
            CompiledWalk walk, CompiledNode node, MachineNodePath path, string branch, MachineCanvasContext context, IReadOnlyList<string> ancestors)
        {
            var child = walk.Child(node.NodeId, branch)
                ?? throw new MachineLoweringException(MachineLoweringRules.ContainerShapeUnexpected, path,
                    $"Node '{node.NodeId}' (block '{node.Shape.BlockTypeId}') has no compiled sub-canvas '{branch}'. Run this workflow with the 1.x executor.");
            var inputs = child.Canvas.Nodes.Where(n => n.Shape.BlockTypeId == WorkflowGraphHelpers.WorkflowInputBlockTypeId)
                .Select(n => path.Child(n.NodeId, branch)).ToList();
            if (inputs.Count == 0)
                inputs.Add(path.Child("$input", branch));
            var bodyContext = new MachineCanvasContext(
                child.Canvas.CanvasPath, path, branch, inputs[0],
                InlineSubCanvasExecutor.BodyParameterSignature(child.Canvas.Signature, node.Passthrough));
            foreach (var input in inputs)
                written.Add(input);
            var outputNodes = child.Canvas.OutputNodeOrder.Select(child.Required).ToList();
            var inputIds = InputIds(child.Canvas);
            var resultReads = MachineReads.OfOutputs(outputNodes, bodyContext, inputIds);
            var body = new MachineBody(
                path, node, branch, child.Canvas, inputs, outputNodes, resultReads, ancestors.Contains(node.NodeId),
                ancestors.Count + 1, bodyContext);
            return body;
        }
    }
}
