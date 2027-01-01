namespace ReeveWorkflow.Abstractions;

/// <summary>What the typed tree of an <c>Expression&lt;T&gt;</c> input reads that may change while a run waits
/// (<see cref="IWorkflowBlockExpressions.ReadsOf"/>).</summary>
/// <param name="HelperPaths">The distinct helper paths, each as its segments after <c>helper</c>, which are what Core's <c>HelperPath</c> is built from.</param>
/// <param name="ReadsClock">The expression reads <c>now</c> or one of its fields.</param>
public sealed record WorkflowExpressionReads(IReadOnlyList<IReadOnlyList<string>> HelperPaths, bool ReadsClock);
