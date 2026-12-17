using System.Diagnostics.CodeAnalysis;

namespace ReeveWorkflow.Machine;

/// <summary>The kebab-case codes of the refusals the machine answers when it builds the context a leaf runs in.</summary>
[Experimental("RWMACHINE001")]
public static class MachineLeafContextRules
{
    /// <summary>The path names no leaf of the program: it is a container, a boundary node, or no node at all.</summary>
    public const string NotALeaf = "machine-context-not-a-leaf";

    /// <summary>No block is registered under the block type the leaf runs.</summary>
    public const string BlockNotRegistered = "machine-context-block-not-registered";
}

/// <summary>A leaf the machine cannot build a context for. <see cref="Code"/> is one of <see cref="MachineLeafContextRules"/>; the
/// message says what the operator can do. An image that belongs to another program is refused with a
/// <see cref="RunImageException"/> of <see cref="RunImageRules.ProgramMismatch"/> instead.</summary>
[Experimental("RWMACHINE001")]
public sealed class MachineLeafContextException(string code, MachineNodePath node, string message) : Exception(message)
{
    /// <summary>The refusal's code.</summary>
    public string Code { get; } = code;

    /// <summary>The node the refusal is about.</summary>
    public MachineNodePath Node { get; } = node;
}
