using System.Text.Json;
using ReeveWorkflow.AspNetCore;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine;

namespace AotConsumer;

public sealed class FixtureExecuteStarter(PostgresWorkflowStore store, FixtureDriver driver) : IWorkflowExecuteStarter
{
    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        WorkflowExecuteStart start, CancellationToken cancellationToken)
    {
        var workflow = await store.LoadAsync(start.WorkflowId, cancellationToken)
            ?? throw new WorkflowNotFoundException(start.WorkflowId);
        var executionId = Guid.NewGuid();
        var log = new WorkflowExecutionLog(
            executionId, null, workflow.Id, workflow.CurrentVersion!.Id, null, WorkflowExecutionStatus.Running, DateTimeOffset.UtcNow);
        await store.OpenRunAsync(log, cancellationToken);
        var outcome = await driver.RunAsync(
            workflow, executionId, start.InputParameters ?? new Dictionary<string, object?>(), cancellationToken);
        var outputs = outcome is MachineOutcome.Completed completed
            ? new Dictionary<string, JsonElement>(completed.Outputs, StringComparer.Ordinal)
            : throw new InvalidOperationException($"The fixture's run ended as {outcome}.");
        log.Complete(
            WorkflowExecutionStatus.Succeeded, DateTimeOffset.UtcNow,
            outputsJson: JsonSerializer.Serialize(outputs, FixtureWebJsonContext.Default.DictionaryStringJsonElement));
        await store.SaveRunAsync(log, cancellationToken);
        return outputs.ToDictionary(pair => pair.Key, pair => (object?)pair.Value, StringComparer.Ordinal);
    }
}
