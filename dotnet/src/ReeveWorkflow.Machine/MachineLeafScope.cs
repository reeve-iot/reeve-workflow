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
        var instruction = program.LeafOf(leaf) ?? throw new MachineLeafContextException(
            MachineLeafContextRules.NotALeaf, leaf,
            $"The program has no leaf at '{leaf}'. Only a node that runs a block has a context; a container or a boundary node does not.");
        var factory = host.Blocks.Find(instruction.BlockTypeId) ?? throw new MachineLeafContextException(
            MachineLeafContextRules.BlockNotRegistered, leaf,
            $"No block is registered under '{instruction.BlockTypeId}', which node '{leaf}' runs. Register the block, or run the workflow where it is.");

        var canvas = instruction.Canvas;
        IReadOnlyDictionary<string, object?> parameters;
        Guid? triggerId = null;
        TriggerEnvelope? envelope = null;
        var vocabulary = ExpressionNamespaceValues.VocabularyOf(services) ?? WorkflowTypeVocabulary.Builtin;
        if (canvas.IsRoot)
        {
            parameters = RunImageValues.ReadParameters(image, program);
            (triggerId, envelope) = RunImageValues.ReadTrigger(image, vocabulary);
        }
        else
        {
            parameters = canvas.InputNode is { } input ? RunImageValues.ReadNode(image, program, input) : new Dictionary<string, object?>();
        }

        var sandbox = host.Sandbox is null
            ? null
            : await host.Sandbox.SandboxAsync(factory, services, cancellationToken).ConfigureAwait(false);
        var expressions = await WorkflowWalkExpressions.ResolveAsync(
            host.Options, host.Clock, services, image.ExecutionId, triggerId, envelope,
            WorkflowExecutionHelpers.ParameterScope(parameters, canvas.ParameterSignature), cancellationToken).ConfigureAwait(false);

        return new MachineLeafScope(
            program, image, instruction, factory, host, services, sandbox, expressions, PreviousOutputs(program, image, canvas, parameters));
    }

    private static Dictionary<string, IReadOnlyDictionary<string, object?>> PreviousOutputs(
        MachineProgram program, RunImage image, MachineCanvasContext canvas, IReadOnlyDictionary<string, object?> parameters)
    {
        var previous = RunImageValues.ReadCanvas(image, program, canvas.Container, canvas.Branch);
        if (canvas.IsRoot)
        {
            if (program.ParameterNode is { } input)
                previous[input.NodeId] = parameters;
        }
        else if (canvas.InputNodeId is { } inputId)
        {
            previous[inputId] = parameters;
        }

        return previous;
    }
}
