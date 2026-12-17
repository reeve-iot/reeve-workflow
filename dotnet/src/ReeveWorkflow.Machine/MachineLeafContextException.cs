namespace ReeveWorkflow.Machine;

internal static class MachineLeafContextRules
{
    public const string NotALeaf = "machine-context-not-a-leaf";
    public const string LeafNested = "machine-context-leaf-nested";
    public const string BlockNotRegistered = "machine-context-block-not-registered";
}

internal sealed class MachineLeafContextException(string code, MachineNodePath node, string message) : Exception(message)
{
    public string Code { get; } = code;

    public MachineNodePath Node { get; } = node;
}
