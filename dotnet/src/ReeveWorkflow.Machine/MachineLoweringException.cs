using System.Diagnostics.CodeAnalysis;

namespace ReeveWorkflow.Machine;

/// <summary>The kebab-case codes of the refusals <see cref="MachineLowering"/> answers.</summary>
[Experimental("RWMACHINE001")]
public static class MachineLoweringRules
{
    /// <summary>A node holds sub-canvases, so it is a container, which the machine does not lower yet.</summary>
    public const string ContainerNotLowered = "machine-container-not-lowered";

    /// <summary>A node calls another workflow, which the machine will flatten into its caller but does not link yet.</summary>
    public const string SubWorkflowNotLinked = "machine-subworkflow-not-linked";

    /// <summary>A node reads an output of a node that no earlier instruction writes.</summary>
    public const string ReadOfUnwrittenValue = "machine-read-of-unwritten-value";
}

/// <summary>A compiled workflow the machine refuses to lower. <see cref="Code"/> is one of <see cref="MachineLoweringRules"/>;
/// the message says what the operator can do.</summary>
[Experimental("RWMACHINE001")]
public sealed class MachineLoweringException : Exception
{
    public MachineLoweringException(string code, string? nodeId, string message) : base(message)
    {
        Code = code;
        NodeId = nodeId;
    }

    /// <summary>The refusal's code.</summary>
    public string Code { get; }

    /// <summary>The id of the node the refusal is about; null when it is about the program as a whole.</summary>
    public string? NodeId { get; }
}
