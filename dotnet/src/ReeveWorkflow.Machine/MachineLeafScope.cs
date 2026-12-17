using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;

namespace ReeveWorkflow.Machine;

internal sealed class MachineLeafScope
{
    private MachineLeafScope(
        MachineProgram program, RunImage image, MachineLeaf leaf, IWorkflowBlockFactory factory, MachineLeafHost host,
        IServiceProvider services, WorkflowBlockSandbox? sandbox, WorkflowWalkExpressions expressions,
        Dictionary<string, IReadOnlyDictionary<string, object?>> previous)
    {
        Program = program;
        Image = image;
        Leaf = leaf;
        Factory = factory;
        Host = host;
        Services = services;
        Sandbox = sandbox;
        Expressions = expressions;
        Previous = previous;
    }

    public MachineProgram Program { get; }

    public RunImage Image { get; }

    public MachineLeaf Leaf { get; }

    public CompiledNode Node => Leaf.Compiled;

    public IWorkflowBlockFactory Factory { get; }

    public MachineLeafHost Host { get; }

    public IServiceProvider Services { get; }

    public WorkflowBlockSandbox? Sandbox { get; }

    public WorkflowWalkExpressions Expressions { get; }

    public Dictionary<string, IReadOnlyDictionary<string, object?>> Previous { get; }

    public static async Task<MachineLeafScope> CreateAsync(
        MachineProgram program, RunImage image, MachineNodePath leaf, MachineLeafHost host, IServiceProvider services,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(leaf);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(services);

        RunImageValues.Verify(image, program);
        if (leaf.Segments.Count != 1)
            throw new MachineLeafContextException(MachineLeafContextRules.LeafNested, leaf,
                $"Node '{leaf}' sits inside a container, whose leaves the machine core does not run yet. Run this workflow with the 1.x executor.");
        var instruction = program.LeafOf(leaf) ?? throw new MachineLeafContextException(
            MachineLeafContextRules.NotALeaf, leaf,
            $"The program has no leaf at '{leaf}'. Only a node that runs a block has a context; a container or a boundary node does not.");
        var factory = host.Blocks.Find(instruction.BlockTypeId) ?? throw new MachineLeafContextException(
            MachineLeafContextRules.BlockNotRegistered, leaf,
            $"No block is registered under '{instruction.BlockTypeId}', which node '{leaf}' runs. Register the block, or run the workflow where it is.");

        var live = RunImageValues.ReadLiveValues(image, program);
        var parameters = RunImageValues.ReadParameters(image, program);
        var vocabulary = ExpressionNamespaceValues.VocabularyOf(services) ?? WorkflowTypeVocabulary.Builtin;
        var (triggerId, envelope) = RunImageValues.ReadTrigger(image, vocabulary);

        var sandbox = host.Sandbox is null
            ? null
            : await host.Sandbox.SandboxAsync(factory, services, cancellationToken).ConfigureAwait(false);
        var expressions = await WorkflowWalkExpressions.ResolveAsync(
            host.Options, host.Clock, services, image.ExecutionId, triggerId, envelope,
            WorkflowExecutionHelpers.ParameterScope(parameters, program.ParameterSignature), cancellationToken).ConfigureAwait(false);

        return new MachineLeafScope(
            program, image, instruction, factory, host, services, sandbox, expressions, PreviousOutputs(program, live, parameters));
    }

    private static Dictionary<string, IReadOnlyDictionary<string, object?>> PreviousOutputs(
        MachineProgram program, IReadOnlyDictionary<MachineValueKey, object?> live, IReadOnlyDictionary<string, object?> parameters)
    {
        var outputs = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal);
        foreach (var (key, value) in live)
        {
            if (key.Output is not { } output)
                continue;
            if (!outputs.TryGetValue(key.Node.NodeId, out var node))
                outputs[key.Node.NodeId] = node = new Dictionary<string, object?>(StringComparer.Ordinal);
            node[output] = value;
        }

        var previous = outputs.ToDictionary(entry => entry.Key, entry => (IReadOnlyDictionary<string, object?>)entry.Value, StringComparer.Ordinal);
        if (program.ParameterNode is { } input)
            previous[input.NodeId] = parameters;
        return previous;
    }
}
