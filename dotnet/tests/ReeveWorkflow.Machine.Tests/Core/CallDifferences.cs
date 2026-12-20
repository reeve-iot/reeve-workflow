using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.Machine.Tests.Core;

internal static class CallDifferences
{
    private sealed record Intended(string Scope, IReadOnlyList<string> Machine, IReadOnlyList<string> OneX, string Name);

    public static IReadOnlyList<MachineIntendedDifference> Of(string name) => [.. Scopes(name).SelectMany(Entries)];

    private static IEnumerable<MachineIntendedDifference> Entries(Intended scope)
    {
        if (scope.Scope is "outcome" or "message")
        {
            var facet = scope.Scope == "outcome" ? MachineDifferenceFacet.Outcome : MachineDifferenceFacet.Message;
            yield return new MachineIntendedDifference(scope.Name, facet, scope.Name, scope.Machine, scope.OneX);
            yield break;
        }

        int? call = scope.Scope == "root" ? null : int.Parse(scope.Scope["call ".Length..], System.Globalization.CultureInfo.InvariantCulture);
        foreach (var (facet, prefix) in new[] { (MachineDifferenceFacet.Steps, "step "), (MachineDifferenceFacet.Log, "log ") })
        {
            var machine = scope.Machine.Where(line => line.StartsWith(prefix, StringComparison.Ordinal)).Select(line => line[prefix.Length..]).ToList();
            var oneX = scope.OneX.Where(line => line.StartsWith(prefix, StringComparison.Ordinal)).Select(line => line[prefix.Length..]).ToList();
            foreach (var node in machine.Concat(oneX).Select(NodeOf).Distinct(StringComparer.Ordinal))
            {
                var shownByMachine = machine.Where(line => NodeOf(line) == node).ToList();
                var shownByOneX = oneX.Where(line => NodeOf(line) == node).ToList();
                if (!shownByMachine.SequenceEqual(shownByOneX))
                    yield return new MachineIntendedDifference(scope.Name, facet, scope.Name, shownByMachine, shownByOneX, node, call);
            }
        }
    }

    private static string NodeOf(string line) => line[..line.IndexOf('|', StringComparison.Ordinal)];

    public const string AroundTry = "container-around-a-try-fails-with-its-own-timeout";

    public const string Rethrow = "nested-rethrow-reaches-the-outer-catch";

    private static IReadOnlyList<Intended> Scopes(string name) => name switch
    {
        "call: the unused-retry warning repeats for each iteration of a loop that calls a callee" =>
        [
            new("root", ["step k|SubWorkflow|Succeeded||-|{\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#1\"}", "step k|SubWorkflow|Succeeded||-|{\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#2\"}", "step k|SubWorkflow|Succeeded||-|{\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#3\"}", "step f|ForLoop|Succeeded||-|{\"To\":3}|{\"Iterations\":3}"], ["step k|SubWorkflow|Succeeded||-|{\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#1\"}", "step k|SubWorkflow|Succeeded||-|{\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#1\"}", "step k|SubWorkflow|Succeeded||-|{\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#1\"}", "step f|ForLoop|Succeeded||-|{\"To\":3}|{\"Iterations\":3}"], CallPrograms.ExecutionId),
            new("call 1", ["step c|count|Succeeded||-|-|{\"Continue\":true,\"N\":2,\"Out\":\"c#2\"}", "log c|Warning|Retry count 2 is not used: block 'count' does not declare itself idempotent and this node does not set 'retryEnabled'. Set it to ask for those retries."], ["step c|count|Succeeded||-|-|{\"Continue\":true,\"N\":1,\"Out\":\"c#1\"}", "log c|Warning|Retry count 2 is not used: block 'count' does not declare itself idempotent and this node does not set 'retryEnabled'. Set it to ask for those retries."], CallPrograms.ExecutionId),
            new("call 2", ["step c|count|Succeeded||-|-|{\"Continue\":false,\"N\":3,\"Out\":\"c#3\"}", "log c|Warning|Retry count 2 is not used: block 'count' does not declare itself idempotent and this node does not set 'retryEnabled'. Set it to ask for those retries."], ["step c|count|Succeeded||-|-|{\"Continue\":true,\"N\":1,\"Out\":\"c#1\"}", "log c|Warning|Retry count 2 is not used: block 'count' does not declare itself idempotent and this node does not set 'retryEnabled'. Set it to ask for those retries."], CallPrograms.ExecutionId),
        ],
        "call: the unused-retry warning repeats for each call of a callee" =>
        [
            new("outcome", ["completed:{\"Result\":\"c#2\"}"], ["completed:{\"Result\":\"c#1\"}"], CallPrograms.ExecutionId),
            new("root", ["step one|SubWorkflow|Succeeded||-|{\"Name\":\"n\",\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#1\"}", "step two|SubWorkflow|Succeeded||-|{\"Name\":\"n\",\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#2\"}"], ["step one|SubWorkflow|Succeeded||-|{\"Name\":\"n\",\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#1\"}", "step two|SubWorkflow|Succeeded||-|{\"Name\":\"n\",\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#1\"}"], CallPrograms.ExecutionId),
            new("call 1", ["step c|count|Succeeded||-|{\"In\":\"n\"}|{\"Continue\":true,\"N\":2,\"Out\":\"c#2\"}", "log c|Warning|Retry count 2 is not used: block 'count' does not declare itself idempotent and this node does not set 'retryEnabled'. Set it to ask for those retries."], ["step c|count|Succeeded||-|{\"In\":\"n\"}|{\"Continue\":true,\"N\":1,\"Out\":\"c#1\"}", "log c|Warning|Retry count 2 is not used: block 'count' does not declare itself idempotent and this node does not set 'retryEnabled'. Set it to ask for those retries."], CallPrograms.ExecutionId),
        ],
        "call: the same callee called from two sites" =>
        [
            new("outcome", ["completed:{\"Result\":\"c#2\"}"], ["completed:{\"Result\":\"c#1\"}"], CallPrograms.ExecutionId),
            new("root", ["step one|SubWorkflow|Succeeded||-|{\"Name\":\"n\",\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#1\"}", "step two|SubWorkflow|Succeeded||-|{\"Name\":\"n\",\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#2\"}"], ["step one|SubWorkflow|Succeeded||-|{\"Name\":\"n\",\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#1\"}", "step two|SubWorkflow|Succeeded||-|{\"Name\":\"n\",\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#1\"}"], CallPrograms.ExecutionId),
            new("call 1", ["step c|count|Succeeded||-|{\"In\":\"n\"}|{\"Continue\":true,\"N\":2,\"Out\":\"c#2\"}"], ["step c|count|Succeeded||-|{\"In\":\"n\"}|{\"Continue\":true,\"N\":1,\"Out\":\"c#1\"}"], CallPrograms.ExecutionId),
        ],
        "call: a Rethrow in a callee reaches the Catch of the caller" =>
        [
            new("outcome", ["completed:{\"Caught\":true,\"Msg\":\"from the callee\",\"V\":\"ff#1\"}"], ["failed:block-failed|*|from the callee"], Rethrow),
            new("message", ["<none>"], ["from the callee"], Rethrow),
            new("root", ["step cc|count|Succeeded||-|-|{\"Continue\":true,\"N\":1,\"Out\":\"cc#1\"}", "step ff|count|Succeeded||-|-|{\"Continue\":true,\"N\":1,\"Out\":\"ff#1\"}", "step tc|TryCatch|Succeeded||-|-|{\"CaughtError\":true,\"ErrorMessage\":\"from the callee\",\"v\":\"ff#1\"}"], [], Rethrow),
        ],
        "call: the call node times out and is retried" =>
        [
            new("outcome", ["completed:{\"Result\":\"c#2\"}"], ["completed:{\"Result\":\"c#1\"}"], CallPrograms.ExecutionId),
            new("root", ["step call|SubWorkflow|Succeeded||-|{\"Name\":\"n\",\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#2\"}", "log call|Warning|Retrying block 'Run Sub-Workflow' (attempt 1/1) due to: The operation didn't complete within the allowed timeout of '00:00:04'."], ["step call|SubWorkflow|Succeeded||-|{\"Name\":\"n\",\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#1\"}", "log call|Warning|Retrying block 'Run Sub-Workflow' (attempt 1/1) due to: The operation didn't complete within the allowed timeout of '00:00:04'."], CallPrograms.ExecutionId),
            new("call 1", ["step c|count|Succeeded||-|{\"In\":\"n\"}|{\"Continue\":true,\"N\":2,\"Out\":\"c#2\"}"], ["step c|count|Succeeded||-|{\"In\":\"n\"}|{\"Continue\":true,\"N\":1,\"Out\":\"c#1\"}"], CallPrograms.ExecutionId),
        ],
        "call: the call node times out while the run is inside a Try of the callee" =>
        [
            new("outcome", ["completed:{\"Result\":\"f2#1\"}"], ["failed:block-failed|call|TryCatch block completed with unhandled sub-canvas errors. (A task was canceled.) (The operation was canceled.) (The operation was canceled.)"], AroundTry),
            new("message", ["<none>"], ["TryCatch block completed with unhandled sub-canvas errors. (A task was canceled.) (The operation was canceled.) (The operation was canceled.)"], AroundTry),
            new("root", ["step call|SubWorkflow|Succeeded||-|{\"Name\":\"n\",\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"f2#1\"}", "log call|Warning|Retrying block 'Run Sub-Workflow' (attempt 1/1) due to: The operation didn't complete within the allowed timeout of '00:00:04'."], ["step call|SubWorkflow|Failed|TryCatch block completed with unhandled sub-canvas errors. (A task was canceled.) (The operation was canceled.) (The operation was canceled.)|{\"blockTypeId\":\"SubWorkflow\",\"caughtBy\":null,\"message\":\"TryCatch block completed with unhandled sub-canvas errors. (A task was canceled.) (The operation was canceled.) (The operation was canceled.)\",\"nodeId\":\"call\",\"policy\":\"FailWorkflow\",\"type\":\"WorkflowNodeExecutionException\"}|{\"Name\":\"n\",\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|-", "log call|Error|Block 'Run Sub-Workflow' failed with error (FailWorkflow policy): TryCatch block completed with unhandled sub-canvas errors. (A task was canceled.) (The operation was canceled.) (The operation was canceled.)"], AroundTry),
            new("call 0", [], ["step tc2|TryCatch|Failed|TryCatch block completed with unhandled sub-canvas errors. (A task was canceled.) (The operation was canceled.) (The operation was canceled.)|{\"blockTypeId\":\"TryCatch\",\"caughtBy\":null,\"message\":\"TryCatch block completed with unhandled sub-canvas errors. (A task was canceled.) (The operation was canceled.) (The operation was canceled.)\",\"nodeId\":\"tc2\",\"policy\":\"FailWorkflow\",\"type\":\"AggregateException\"}|-|-", "log tc2|Error|Block 'Try / Catch' failed with error (FailWorkflow policy): TryCatch block completed with unhandled sub-canvas errors. (A task was canceled.) (The operation was canceled.) (The operation was canceled.)"], AroundTry),
            new("call 1", ["step t2|count|Succeeded||-|-|{\"Continue\":true,\"N\":2,\"Out\":\"t2#2\"}", "step f2|count|Succeeded||-|-|{\"Continue\":true,\"N\":1,\"Out\":\"f2#1\"}", "step tc2|TryCatch|Succeeded||-|-|{\"CaughtError\":false,\"ErrorMessage\":\"\",\"v\":\"f2#1\"}"], [], AroundTry),
        ],
        "call: a container of the caller times out while the run is inside the callee" =>
        [
            new("root", ["step k|SubWorkflow|Succeeded||-|{\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#2\"}", "step k|SubWorkflow|Succeeded||-|{\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#3\"}", "step f|ForLoop|Succeeded||-|{\"To\":2}|{\"Iterations\":2}", "log f|Warning|Retrying block 'For Loop' (attempt 1/1) due to: The operation didn't complete within the allowed timeout of '00:00:04'."], ["step k|SubWorkflow|Succeeded||-|{\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#1\"}", "step k|SubWorkflow|Succeeded||-|{\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#1\"}", "step f|ForLoop|Succeeded||-|{\"To\":2}|{\"Iterations\":2}", "log f|Warning|Retrying block 'For Loop' (attempt 1/1) due to: The operation didn't complete within the allowed timeout of '00:00:04'."], CallPrograms.ExecutionId),
            new("call 1", ["step c|count|Succeeded||-|-|{\"Continue\":true,\"N\":2,\"Out\":\"c#2\"}"], ["step c|count|Succeeded||-|-|{\"Continue\":true,\"N\":1,\"Out\":\"c#1\"}"], CallPrograms.ExecutionId),
            new("call 2", ["step c|count|Succeeded||-|-|{\"Continue\":false,\"N\":3,\"Out\":\"c#3\"}"], ["step c|count|Succeeded||-|-|{\"Continue\":true,\"N\":1,\"Out\":\"c#1\"}"], CallPrograms.ExecutionId),
        ],
        "call: an IterateOver collects the outputs of a call" =>
        [
            new("outcome", ["completed:{\"R\":[\"c#1\",\"c#2\",\"c#3\",\"c#4\",\"c#5\"]}"], ["completed:{\"R\":[\"c#1\",\"c#1\",\"c#1\",\"c#1\",\"c#1\"]}"], CallPrograms.ExecutionId),
            new("root", ["step src|src|Succeeded||-|-|{\"BoolText\":\"true\",\"Doc\":\"{\\u0022a\\u0022:[1,2]}\",\"Flag\":true,\"Items\":[1,3,2,5,4],\"Num\":2.5,\"Text\":\"42\",\"Whole\":7}", "step k|SubWorkflow|Succeeded||-|{\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#1\"}", "step k|SubWorkflow|Succeeded||-|{\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#2\"}", "step k|SubWorkflow|Succeeded||-|{\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#3\"}", "step k|SubWorkflow|Succeeded||-|{\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#4\"}", "step k|SubWorkflow|Succeeded||-|{\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#5\"}", "step it|IterateOver|Succeeded||-|{\"Collection\":[1,3,2,5,4]}|{\"Results\":[\"c#1\",\"c#2\",\"c#3\",\"c#4\",\"c#5\"]}"], ["step src|src|Succeeded||-|-|{\"BoolText\":\"true\",\"Doc\":\"{\\u0022a\\u0022:[1,2]}\",\"Flag\":true,\"Items\":[1,3,2,5,4],\"Num\":2.5,\"Text\":\"42\",\"Whole\":7}", "step k|SubWorkflow|Succeeded||-|{\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#1\"}", "step k|SubWorkflow|Succeeded||-|{\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#1\"}", "step k|SubWorkflow|Succeeded||-|{\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#1\"}", "step k|SubWorkflow|Succeeded||-|{\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#1\"}", "step k|SubWorkflow|Succeeded||-|{\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#1\"}", "step it|IterateOver|Succeeded||-|{\"Collection\":[1,3,2,5,4]}|{\"Results\":[\"c#1\",\"c#1\",\"c#1\",\"c#1\",\"c#1\"]}"], CallPrograms.ExecutionId),
            new("call 1", ["step c|count|Succeeded||-|-|{\"Continue\":true,\"N\":2,\"Out\":\"c#2\"}"], ["step c|count|Succeeded||-|-|{\"Continue\":true,\"N\":1,\"Out\":\"c#1\"}"], CallPrograms.ExecutionId),
            new("call 2", ["step c|count|Succeeded||-|-|{\"Continue\":false,\"N\":3,\"Out\":\"c#3\"}"], ["step c|count|Succeeded||-|-|{\"Continue\":true,\"N\":1,\"Out\":\"c#1\"}"], CallPrograms.ExecutionId),
            new("call 3", ["step c|count|Succeeded||-|-|{\"Continue\":false,\"N\":4,\"Out\":\"c#4\"}"], ["step c|count|Succeeded||-|-|{\"Continue\":true,\"N\":1,\"Out\":\"c#1\"}"], CallPrograms.ExecutionId),
            new("call 4", ["step c|count|Succeeded||-|-|{\"Continue\":false,\"N\":5,\"Out\":\"c#5\"}"], ["step c|count|Succeeded||-|-|{\"Continue\":true,\"N\":1,\"Out\":\"c#1\"}"], CallPrograms.ExecutionId),
        ],
        "call: the same callee called from two sites with different arguments" =>
        [
            new("outcome", ["completed:{\"Result\":\"c#2\"}"], ["completed:{\"Result\":\"c#1\"}"], CallPrograms.ExecutionId),
            new("root", ["step one|SubWorkflow|Succeeded||-|{\"Name\":\"n\",\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#1\"}", "step pre|count|Succeeded||-|{\"In\":\"n\"}|{\"Continue\":true,\"N\":1,\"Out\":\"pre#1\"}", "step two|SubWorkflow|Succeeded||-|{\"Name\":\"pre#1\",\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#2\"}"], ["step one|SubWorkflow|Succeeded||-|{\"Name\":\"n\",\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#1\"}", "step pre|count|Succeeded||-|{\"In\":\"n\"}|{\"Continue\":true,\"N\":1,\"Out\":\"pre#1\"}", "step two|SubWorkflow|Succeeded||-|{\"Name\":\"pre#1\",\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#1\"}"], CallPrograms.ExecutionId),
            new("call 1", ["step c|count|Succeeded||-|{\"In\":\"pre#1\"}|{\"Continue\":true,\"N\":2,\"Out\":\"c#2\"}"], ["step c|count|Succeeded||-|{\"In\":\"pre#1\"}|{\"Continue\":true,\"N\":1,\"Out\":\"c#1\"}"], CallPrograms.ExecutionId),
        ],
        "call: a callee called in each iteration of a ForLoop" =>
        [
            new("root", ["step k|SubWorkflow|Succeeded||-|{\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#1\"}", "step k|SubWorkflow|Succeeded||-|{\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#2\"}", "step k|SubWorkflow|Succeeded||-|{\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#3\"}", "step f|ForLoop|Succeeded||-|{\"To\":3}|{\"Iterations\":3}"], ["step k|SubWorkflow|Succeeded||-|{\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#1\"}", "step k|SubWorkflow|Succeeded||-|{\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#1\"}", "step k|SubWorkflow|Succeeded||-|{\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#1\"}", "step f|ForLoop|Succeeded||-|{\"To\":3}|{\"Iterations\":3}"], CallPrograms.ExecutionId),
            new("call 1", ["step c|count|Succeeded||-|-|{\"Continue\":true,\"N\":2,\"Out\":\"c#2\"}"], ["step c|count|Succeeded||-|-|{\"Continue\":true,\"N\":1,\"Out\":\"c#1\"}"], CallPrograms.ExecutionId),
            new("call 2", ["step c|count|Succeeded||-|-|{\"Continue\":false,\"N\":3,\"Out\":\"c#3\"}"], ["step c|count|Succeeded||-|-|{\"Continue\":true,\"N\":1,\"Out\":\"c#1\"}"], CallPrograms.ExecutionId),
        ],
        "call: a ForLoop inside a callee when the call region times out inside the loop" =>
        [
            new("call 1", ["step k|count|Succeeded||-|-|{\"Continue\":true,\"N\":2,\"Out\":\"k#2\"}", "step k|count|Succeeded||-|-|{\"Continue\":false,\"N\":3,\"Out\":\"k#3\"}", "step k|count|Succeeded||-|-|{\"Continue\":false,\"N\":4,\"Out\":\"k#4\"}", "step lp|ForLoop|Succeeded||-|{\"To\":3}|{\"Iterations\":3}"], ["step k|count|Succeeded||-|-|{\"Continue\":true,\"N\":1,\"Out\":\"k#1\"}", "step k|count|Succeeded||-|-|{\"Continue\":true,\"N\":2,\"Out\":\"k#2\"}", "step k|count|Succeeded||-|-|{\"Continue\":false,\"N\":3,\"Out\":\"k#3\"}", "step lp|ForLoop|Succeeded||-|{\"To\":3}|{\"Iterations\":3}"], CallPrograms.ExecutionId),
        ],
        "call: the root calls itself once under EmitError" =>
        [
            new("outcome", ["completed:{\"Result\":\"t#2\"}"], ["completed:{\"Result\":\"t#1\"}"], CallPrograms.ExecutionId),
            new("root", ["step call|SubWorkflow|Succeeded||-|{\"Name\":\"n\",\"WorkflowId\":\"11111111-1111-1111-1111-111111111111\"}|{\"Result\":\"t#1\"}", "step t|count|Succeeded||-|{\"In\":\"n\"}|{\"Continue\":true,\"N\":2,\"Out\":\"t#2\"}"], ["step call|SubWorkflow|Succeeded||-|{\"Name\":\"n\",\"WorkflowId\":\"11111111-1111-1111-1111-111111111111\"}|{\"Result\":\"t#1\"}", "step t|count|Succeeded||-|{\"In\":\"n\"}|{\"Continue\":true,\"N\":1,\"Out\":\"t#1\"}"], CallPrograms.ExecutionId),
        ],
        _ => [],
    };
}
