using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;

namespace ReeveWorkflow.Blocks;

public sealed class IfElseBlock : IWorkflowBlockPlugin
{
    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs,
        WorkflowBlockContext context,
        CancellationToken cancellationToken)
    {
        if (context.SubCanvasExecutor is null)
            throw new InvalidOperationException("IfElse block requires a SubCanvasExecutor.");

        var branchName = ContainerRules.IfElseBranch(inputs);
        return await context.SubCanvasExecutor.ExecuteAsync(branchName, inputs, cancellationToken).ConfigureAwait(false);
    }
}

public sealed class IfElseBlockFactory : IWorkflowBlockFactory
{
    private const string ConditionName = "Condition";

    public string BlockTypeId => "IfElse";
    public string DisplayName => "If / Else";
    public string Description => "Executes the 'Then' sub-canvas when Condition is true, otherwise the 'Else' sub-canvas.";
    public string Category => "Control Flow";
    /// <summary>A retry re-runs the whole chosen branch, and the branch is where the side effects are.</summary>
    public bool IsIdempotent => false;
    /// <summary>The branch is chosen from Condition alone, so the same inputs choose it again.</summary>
    public bool OnlyDrivesItsSubCanvases => true;
    public bool SupportsDeclaredOutputs => true;

    public IReadOnlyCollection<BlockPortDefinition> Inputs =>
    [
        new BlockPortDefinition(ConditionName, ConditionName, PortValueType.Boolean, true)
    ];

    public IReadOnlyCollection<BlockPortDefinition> Outputs => [];

    public IReadOnlyCollection<BlockConfigFieldDefinition> ConfigurationSchema =>
    [
        new BlockConfigFieldDefinition(ConditionName, ConditionName, ConfigFieldType.Boolean,
            Required: false, DefaultValue: "false",
            Description: "A constant, or an expression such as expr: ${previous.read.Value} > 3.")
    ];

    public IReadOnlyCollection<string> SubCanvasNames => ["Then", "Else"];

    public IReadOnlyCollection<BlockPortDefinition> GetSubCanvasOutputs(string subCanvasName) => [];

    public IWorkflowBlockPlugin Create() => new IfElseBlock();
}

public sealed class WhileLoopBlock : IWorkflowBlockPlugin
{
    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs,
        WorkflowBlockContext context,
        CancellationToken cancellationToken)
    {
        if (context.SubCanvasExecutor is null)
            throw new InvalidOperationException("WhileLoop block requires a SubCanvasExecutor.");

        var maxIterations = ContainerRules.WhileMaxIterations(inputs);

        var iteration = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (iteration >= maxIterations)
                throw ContainerRules.WhileExceeded(maxIterations);

            var outputs = await context.SubCanvasExecutor.ExecuteAsync("Body", inputs, cancellationToken).ConfigureAwait(false);
            iteration++;

            if (!ContainerRules.WhileContinues(outputs)) break;
        }

        return new Dictionary<string, object?> { ["Iterations"] = iteration };
    }
}

public sealed class WhileLoopBlockFactory : IWorkflowBlockFactory
{
    public string BlockTypeId => "WhileLoop";
    public string DisplayName => "While Loop";
    public string Description => "Repeats the 'Body' sub-canvas while it outputs Continue = true.";
    public string Category => "Control Flow";
    /// <summary>A retry re-runs the body from iteration one, however far the first attempt got.</summary>
    public bool IsIdempotent => false;
    /// <summary>Whether to go round again is the body's own Continue output, so replaying the bodies that finished
    /// takes the loop back to the iteration it was in.</summary>
    public bool OnlyDrivesItsSubCanvases => true;

    public IReadOnlyCollection<BlockPortDefinition> Inputs => [];

    public IReadOnlyCollection<BlockPortDefinition> Outputs =>
    [
        new BlockPortDefinition("Iterations", "Iterations", PortValueType.Int, false)
    ];

    public IReadOnlyCollection<BlockConfigFieldDefinition> ConfigurationSchema =>
    [
        new BlockConfigFieldDefinition("MaxIterations", "Max Iterations", ConfigFieldType.Int,
            Required: false, DefaultValue: "100",
            Description: "Maximum number of iterations before the loop is aborted.")
    ];

    public IReadOnlyCollection<string> SubCanvasNames => ["Body"];

    public IReadOnlyCollection<BlockPortDefinition> GetSubCanvasOutputs(string subCanvasName) =>
        subCanvasName == "Body" ? [new BlockPortDefinition("Continue", "Continue Loop", PortValueType.Boolean, false)] : [];

    public IWorkflowBlockPlugin Create() => new WhileLoopBlock();
}

public sealed class ForLoopBlock : IWorkflowBlockPlugin
{
    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs,
        WorkflowBlockContext context,
        CancellationToken cancellationToken)
    {
        if (context.SubCanvasExecutor is null)
            throw new InvalidOperationException("ForLoop block requires a SubCanvasExecutor.");

        var plan = ContainerRules.ForPlan(inputs, context.DeclaredOutputs, context.Types);
        var (from, maxIterations) = (plan.From, plan.MaxIterations);
        var step = plan.Step;
        var collected = plan.Collected.ToDictionary(name => name, _ => new List<object?>(), StringComparer.Ordinal);
        var index = 0;
        var current = from;

        while (plan.Holds(current))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (index >= maxIterations)
                throw ContainerRules.ForExceeded(maxIterations);

            var iterInputs = new Dictionary<string, object?>(inputs)
            {
                ["Index"] = index,
                ["Current"] = current
            };

            var output = await context.SubCanvasExecutor.ExecuteAsync("Body", iterInputs, cancellationToken).ConfigureAwait(false);
            foreach (var (name, values) in collected)
                values.Add(output.GetValueOrDefault(name));

            current += step;
            index++;
        }

        var written = new Dictionary<string, object?>(StringComparer.Ordinal) { ["Iterations"] = index };
        foreach (var (name, values) in collected)
        {
            written[name] = ContainerRules.Collection(context.Types, name, values);
        }

        return written;
    }

    internal const int DefaultMaxIterations = (int)ContainerRules.ForDefaultMaxIterations;
}

public sealed class ForLoopBlockFactory : IWorkflowBlockFactory
{
    public string BlockTypeId => "ForLoop";
    public string DisplayName => "For Loop";
    public string Description => "Iterates from From to To (exclusive) with the given Step, passing Index and Current to the 'Body' sub-canvas and collecting each declared output across the iterations.";
    public string Category => "Control Flow";
    /// <summary>A retry re-runs the body from the first index, however far the first attempt got.</summary>
    public bool IsIdempotent => false;
    /// <summary>From, To and Step are inputs, so the same inputs walk the same indexes.</summary>
    public bool OnlyDrivesItsSubCanvases => true;
    public bool SupportsDeclaredOutputs => true;
    public bool DeclaredOutputsCollect => true;

    public IReadOnlyCollection<BlockPortDefinition> Inputs =>
    [
        new BlockPortDefinition("From", "From", PortValueType.Number, false),
        new BlockPortDefinition("To", "To", PortValueType.Number, true),
        new BlockPortDefinition("Step", "Step", PortValueType.Number, false)
    ];

    public IReadOnlyCollection<BlockPortDefinition> Outputs =>
    [
        new BlockPortDefinition("Iterations", "Iterations", PortValueType.Int, false)
    ];

    public IReadOnlyCollection<BlockConfigFieldDefinition> ConfigurationSchema =>
    [
        new BlockConfigFieldDefinition("From", "From", ConfigFieldType.Number,
            Required: false, DefaultValue: "0", Description: "Starting value (inclusive)."),
        new BlockConfigFieldDefinition("To", "To", ConfigFieldType.Number,
            Required: false, Description: "End value (exclusive)."),
        new BlockConfigFieldDefinition("Step", "Step", ConfigFieldType.Number,
            Required: false, DefaultValue: "1", Description: "Increment per iteration."),
        new BlockConfigFieldDefinition("MaxIterations", "Max Iterations", ConfigFieldType.Int,
            Required: false, DefaultValue: "10000",
            Description: "Maximum number of iterations before the loop is aborted.")
    ];

    public IReadOnlyCollection<string> SubCanvasNames => ["Body"];

    public IReadOnlyCollection<BlockPortDefinition> GetSubCanvasInputs(string subCanvasName) =>
        subCanvasName == "Body"
            ?
            [
                new BlockPortDefinition("Index", "Index", PortValueType.Int, false),
                new BlockPortDefinition("Current", "Current Value", PortValueType.Number, false)
            ]
            : [];

    public IWorkflowBlockPlugin Create() => new ForLoopBlock();
}

public sealed class IterateOverBlock : IWorkflowBlockPlugin
{
    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs,
        WorkflowBlockContext context,
        CancellationToken cancellationToken)
    {
        if (context.SubCanvasExecutor is null)
            throw new InvalidOperationException("IterateOver block requires a SubCanvasExecutor.");

        var plan = ContainerRules.IteratePlan(inputs, context.Types);
        var collection = plan.Items;
        var maxItems = plan.MaxItems;
        var writesResults = plan.WritesResults;
        var results = new List<object?>();
        var index = 0;

        foreach (var item in collection)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (index >= maxItems)
                throw ContainerRules.IterateExceeded(maxItems);

            var iterInputs = new Dictionary<string, object?>(inputs)
            {
                ["Item"] = item,
                ["Index"] = index
            };

            var output = await context.SubCanvasExecutor.ExecuteAsync("Body", iterInputs, cancellationToken).ConfigureAwait(false);

            if (output.TryGetValue("Result", out var result))
                results.Add(result);

            index++;
        }

        var written = new Dictionary<string, object?>();
        if (writesResults)
            written["Results"] = ContainerRules.Collection(context.Types, "Results", results);
        return written;
    }

    internal const int DefaultMaxItems = (int)ContainerRules.IterateDefaultMaxItems;
}

public sealed class IterateOverBlockFactory : IWorkflowBlockFactory
{
    public string BlockTypeId => "IterateOver";
    public string DisplayName => "Iterate Over";
    public string Description => "Iterates over a collection, passing each Item and Index to the 'Body' sub-canvas and collecting Result outputs.";
    public string Category => "Control Flow";
    /// <summary>A retry re-runs the body for every item, including the items the first attempt already handled.</summary>
    public bool IsIdempotent => false;
    /// <summary>The collection is an input, so the same inputs walk the same items in the same order.</summary>
    public bool OnlyDrivesItsSubCanvases => true;

    /// <summary><c>$T</c> is the item type, bound by what feeds <c>Collection</c>; <c>$R</c> is the body's result
    /// type, bound by what the body feeds its <c>Result</c>.</summary>
    public IReadOnlyList<WorkflowTypeParameter> TypeParameters => [new("T"), new("R")];

    public IReadOnlyCollection<BlockPortDefinition> Inputs =>
    [
        new BlockPortDefinition("Collection", "Collection", PortValueType.OfDeclaration("Collection<$T>"), true)
    ];

    public IReadOnlyCollection<BlockPortDefinition> Outputs =>
    [
        new BlockPortDefinition("Results", "Results", PortValueType.OfDeclaration("Collection<$R>"), false)
    ];

    public IReadOnlyCollection<BlockConfigFieldDefinition> ConfigurationSchema =>
    [
        new BlockConfigFieldDefinition("MaxItems", "Max Items", ConfigFieldType.Int,
            Required: false, DefaultValue: "10000",
            Description: "Maximum number of items processed before iteration is aborted.")
    ];

    public IReadOnlyCollection<string> SubCanvasNames => ["Body"];

    public IReadOnlyCollection<BlockPortDefinition> GetSubCanvasInputs(string subCanvasName) =>
        subCanvasName == "Body"
            ?
            [
                new BlockPortDefinition("Index", "Index", PortValueType.Int, false),
                new BlockPortDefinition("Item", "Item", PortValueType.OfDeclaration("$T"), false)
            ]
            : [];

    public IReadOnlyCollection<BlockPortDefinition> GetSubCanvasOutputs(string subCanvasName) =>
        subCanvasName == "Body" ? [new BlockPortDefinition("Result", "Result", PortValueType.OfDeclaration("$R"), false)] : [];

    public IWorkflowBlockPlugin Create() => new IterateOverBlock();
}
