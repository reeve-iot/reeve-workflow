using System.Text.Json;
using ReeveWorkflow.Abstractions;

namespace ReeveWorkflow.Core.Tests.TestSupport;

internal class HostBlock(
    string blockTypeId,
    Func<IReadOnlyDictionary<string, object?>, CancellationToken, Task<IReadOnlyDictionary<string, object?>>> run,
    IReadOnlyCollection<BlockPortDefinition>? inputs = null,
    IReadOnlyCollection<BlockPortDefinition>? outputs = null) : IWorkflowBlockFactory, IWorkflowBlockPlugin
{
    public string BlockTypeId => blockTypeId;
    public string DisplayName => blockTypeId;
    public string Description => "";
    public string Category => "test";
    public bool IsIdempotent => true;
    public IReadOnlyCollection<BlockPortDefinition> Inputs => inputs ?? [];
    public IReadOnlyCollection<BlockPortDefinition> Outputs => outputs ?? [];

    public IWorkflowBlockPlugin Create() => this;

    public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> blockInputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
        run(blockInputs, cancellationToken);
}

internal sealed class WaitingBlock(
    string blockTypeId,
    WorkflowWait wait,
    IReadOnlyCollection<BlockPortDefinition>? inputs = null,
    IReadOnlyCollection<BlockPortDefinition>? outputs = null)
    : HostBlock(blockTypeId, (_, _) => throw new WorkflowBlockNotExecutableException(blockTypeId), inputs, outputs), IWorkflowLeafWaits
{
    public const string Key = "k";

    public static WorkflowWait Trigger(WorkflowWaitCheck? check = null) =>
        new WorkflowWaitTrigger([Key], check, TimeSpan.FromHours(1), null);

    public Task<WorkflowLeafAnswer> ExecuteOrWaitAsync(
        IReadOnlyDictionary<string, object?> blockInputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
        Task.FromResult(WorkflowLeafAnswer.Wait(wait));
}
