using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;

namespace ReeveWorkflow.Machine;

internal static class MachineLeafContext
{
    public static async Task<WorkflowBlockContext> BuildAsync(
        MachineProgram program, RunImage image, MachineNodePath leaf, MachineLeafHost host, IServiceProvider services,
        IReadOnlyDictionary<HelperPath, object?> helperValues, IReadOnlyDictionary<string, object?> boundInputs,
        IReadOnlySet<string>? wiredInputs, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(leaf);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(helperValues);
        ArgumentNullException.ThrowIfNull(boundInputs);

        var instruction = program.LeafOf(leaf) ?? throw new MachineLeafContextException(
            MachineLeafContextRules.NotALeaf, leaf,
            $"The program has no leaf at '{leaf}'. Only a node that runs a block has a context; a container or a boundary node does not.");
        var node = instruction.Compiled;
        var factory = host.Blocks.Find(node.Shape.BlockTypeId) ?? throw new MachineLeafContextException(
            MachineLeafContextRules.BlockNotRegistered, leaf,
            $"No block is registered under '{node.Shape.BlockTypeId}', which node '{leaf}' runs. Register the block, or run the workflow where it is.");

        var sandbox = host.Sandbox is null
            ? null
            : await host.Sandbox.SandboxAsync(factory, services, cancellationToken).ConfigureAwait(false);
        var expressions = await ExpressionsAsync(program, image, host, services, cancellationToken).ConfigureAwait(false);

        var secretInputs = BlockSecrets.InputsOf(node);
        var secrets = wiredInputs is null || secretInputs.Count == 0
            ? null
            : BlockSecrets.For(services, node, CanvasPathOf(leaf), image.WorkflowId, boundInputs, wiredInputs, secretInputs);

        return WorkflowBlockContexts.Create(
            image.ExecutionId, image.UserId, host.BlockLogger, services, sandbox, subCanvasExecutor: null, node,
            expressions.For(node, helperValues, PreviousOutputs(program, image, leaf)), secrets);
    }

    public static async Task<WorkflowWalkExpressions> ExpressionsAsync(
        MachineProgram program, RunImage image, MachineLeafHost host, IServiceProvider services, CancellationToken cancellationToken)
    {
        var parameters = RunImageValues.ReadParameters(image, program);
        var vocabulary = ExpressionNamespaceValues.VocabularyOf(services) ?? WorkflowTypeVocabulary.Builtin;
        var (triggerId, envelope) = RunImageValues.ReadTrigger(image, vocabulary);
        return await WorkflowWalkExpressions.ResolveAsync(
            host.Options, host.Clock, services, image.ExecutionId, triggerId, envelope,
            WorkflowExecutionHelpers.ParameterScope(parameters, program.ParameterSignature), cancellationToken).ConfigureAwait(false);
    }

    public static Dictionary<string, IReadOnlyDictionary<string, object?>> PreviousOutputs(
        MachineProgram program, RunImage image, MachineNodePath leaf)
    {
        var live = RunImageValues.ReadLiveValues(image, program);
        var outputs = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal);
        foreach (var (key, value) in live)
        {
            if (key.Output is not { } output || !SitsBesides(key.Node, leaf))
                continue;
            if (!outputs.TryGetValue(key.Node.NodeId, out var node))
                outputs[key.Node.NodeId] = node = new Dictionary<string, object?>(StringComparer.Ordinal);
            node[output] = value;
        }

        var previous = outputs.ToDictionary(entry => entry.Key, entry => (IReadOnlyDictionary<string, object?>)entry.Value, StringComparer.Ordinal);
        if (program.ParameterNode is { } input)
            previous[input.NodeId] = RunImageValues.ReadParameters(image, program);
        return previous;
    }

    private static bool SitsBesides(MachineNodePath node, MachineNodePath leaf)
    {
        var count = leaf.Segments.Count;
        if (node.Segments.Count != count)
            return false;
        for (var index = 0; index < count - 1; index++)
        {
            if (node.Segments[index] != leaf.Segments[index])
                return false;
        }

        return string.Equals(node.Segments[^1].Branch, leaf.Segments[^1].Branch, StringComparison.Ordinal);
    }

    private static CanvasPath CanvasPathOf(MachineNodePath leaf)
    {
        var path = CanvasPath.Root;
        for (var index = 0; index < leaf.Segments.Count - 1; index++)
            path = path.Child(leaf.Segments[index].NodeId, leaf.Segments[index + 1].Branch!);
        return path;
    }
}
