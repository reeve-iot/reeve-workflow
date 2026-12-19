using System.Diagnostics.CodeAnalysis;

namespace ReeveWorkflow.Machine;

/// <summary>The kebab-case codes of the refusals <see cref="MachineLowering"/> answers.</summary>
[Experimental("RWMACHINE001")]
public static class MachineLoweringRules
{
    /// <summary>A node holds sub-canvases and is not IfElse, IfPresent, WhileLoop, ForLoop, IterateOver or TryCatch, so the machine does not lower it.</summary>
    public const string ContainerNotLowered = "machine-container-not-lowered";

    /// <summary>A node calls another workflow, which the machine will flatten into its caller but does not link yet.</summary>
    public const string SubWorkflowNotLinked = "machine-subworkflow-not-linked";

    /// <summary>A node reads an output of a node that no earlier instruction writes.</summary>
    public const string ReadOfUnwrittenValue = "machine-read-of-unwritten-value";

    /// <summary>A configuration value has no JSON form, which the fingerprint renders it through.</summary>
    public const string ValueNotFingerprintable = "machine-value-not-fingerprintable";

    /// <summary>A lowered container's block type declares sub-canvases other than the ones the machine lowers, or a declared sub-canvas has no compiled canvas.</summary>
    public const string ContainerShapeUnexpected = "machine-container-shape-unexpected";

    /// <summary>A node id starts with the character the machine reserves for the inputs of a container.</summary>
    public const string NodeIdReserved = "machine-node-id-reserved";

    /// <summary>The program's try instructions do not form handlers: an exit with no enter, or the parts out of order.</summary>
    public const string TryLayoutMalformed = "machine-try-layout-malformed";

    /// <summary>The program's call instructions do not form calls: a call outside its region, a callee with no or two returns, or a call that does not jump to its callee's entry.</summary>
    public const string CallLayoutMalformed = "machine-call-layout-malformed";
}

/// <summary>A compiled workflow the machine refuses to lower. <see cref="Code"/> is one of <see cref="MachineLoweringRules"/>;
/// the message says what the operator can do.</summary>
[Experimental("RWMACHINE001")]
public sealed class MachineLoweringException : Exception
{
    public MachineLoweringException(string code, MachineNodePath? node, string message) : base(message)
    {
        Code = code;
        Node = node;
    }

    /// <summary>The refusal's code.</summary>
    public string Code { get; }

    /// <summary>The node the refusal is about; null when it is about the program as a whole.</summary>
    public MachineNodePath? Node { get; }
}
