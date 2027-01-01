namespace ReeveWorkflow.Abstractions;

/// <summary>What the typed tree of an <c>Expression&lt;T&gt;</c> input reads that may change while a run waits
/// (<see cref="IWorkflowBlockExpressions.ReadsOf"/>).</summary>
public sealed record WorkflowExpressionReads
{
    /// <summary>The distinct helper paths, each as its segments after <c>helper</c>, which are what Core's <c>HelperPath</c> is built from.</summary>
    public required IReadOnlyList<IReadOnlyList<string>> HelperPaths { get; init; }

    /// <summary>The expression reads <c>now</c> or one of its fields.</summary>
    public required bool ReadsClock { get; init; }

    /// <summary>The distinct names, in ordinal order, of the namespaces registered by the host that the expression reads. The host resolves
    /// them again at every wake, and only the host knows which of them never change.</summary>
    public required IReadOnlyList<string> HostNamespaces { get; init; }
}
