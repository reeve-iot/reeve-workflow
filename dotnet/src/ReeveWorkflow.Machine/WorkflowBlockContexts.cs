using Microsoft.Extensions.Logging;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;

namespace ReeveWorkflow.Machine;

internal static class WorkflowBlockContexts
{
    internal static WorkflowBlockContext Create(
        Guid executionId, Guid userId, ILogger blockLogger, IServiceProvider services, WorkflowBlockSandbox? sandbox,
        CompiledNode node, IWorkflowBlockExpressions expressions,
        IWorkflowBlockSecrets? secrets, IReadOnlyList<Guid>? startChain) =>
        new()
        {
            ExecutionId = executionId,
            UserId = userId,
            Logger = new WorkflowBlockLogger(blockLogger, executionId, node.NodeId),
            Services = sandbox?.BlockServices ?? services,
            HostServices = sandbox?.HostServices,
            NodeId = node.NodeId,
            Types = node.Types,
            OutputTypes = node.OutputTypes,
            DeclaredOutputs = [.. node.OutputPorts.Select(p => p.Name)],
            Expressions = sandbox is not null ? sandbox.WrapExpressions(expressions) : expressions,
            Secrets = secrets ?? WorkflowBlockContext.Unrevealed,
            StartChain = startChain,
        };
}
