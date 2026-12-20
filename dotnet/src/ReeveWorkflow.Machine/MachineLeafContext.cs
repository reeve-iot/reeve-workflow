using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;

namespace ReeveWorkflow.Machine;

internal static class MachineLeafContext
{
    public static WorkflowBlockContext Build(
        MachineLeafScope scope, IReadOnlyDictionary<HelperPath, object?> helperValues,
        IReadOnlyDictionary<string, object?> boundInputs, IReadOnlySet<string> wiredInputs)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(helperValues);
        ArgumentNullException.ThrowIfNull(boundInputs);
        ArgumentNullException.ThrowIfNull(wiredInputs);

        var node = scope.Node;
        var secretInputs = BlockSecrets.InputsOf(node);
        var secrets = secretInputs.Count == 0
            ? null
            : BlockSecrets.For(scope.Services, node, scope.Leaf.Canvas.Path, scope.Leaf.Canvas.Callee?.WorkflowId ?? scope.Image.WorkflowId, boundInputs, wiredInputs, secretInputs);

        return WorkflowBlockContexts.Create(
            scope.Image.ExecutionId, scope.Leaf.Canvas.Callee?.OwnerId ?? scope.Image.UserId, scope.Host.BlockLogger, scope.Services, scope.Sandbox,
            subCanvasExecutor: null, node, scope.Expressions.For(node, helperValues, scope.Previous), secrets, [.. scope.Image.StartChain]);
    }
}
