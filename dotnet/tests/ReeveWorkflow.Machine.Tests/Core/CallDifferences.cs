using ReeveWorkflow.Machine.Tests.Core;

namespace ReeveWorkflow.Machine.Tests.Core;

internal static class CallDifferences
{
    public const string AroundTry = "container-around-a-try-fails-with-its-own-timeout";

    public const string Rethrow = "nested-rethrow-reaches-the-outer-catch";

    public static IReadOnlyList<CallPrograms.Intended> Of(string name) => name switch
    {
        "call: the same callee called from two sites" =>
        [
            new("outcome", ["completed:{\"Result\":\"c#2\"}"], ["completed:{\"Result\":\"c#1\"}"], CallPrograms.ExecutionId),
            new("root", ["step one|SubWorkflow|Succeeded||-|{\"Name\":\"n\",\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#1\"}", "step two|SubWorkflow|Succeeded||-|{\"Name\":\"n\",\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#2\"}"], ["step one|SubWorkflow|Succeeded||-|{\"Name\":\"n\",\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#1\"}", "step two|SubWorkflow|Succeeded||-|{\"Name\":\"n\",\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"c#1\"}"], CallPrograms.ExecutionId),
            new("call 1", ["step c|count|Succeeded||-|{\"In\":\"n\"}|{\"Continue\":true,\"N\":2,\"Out\":\"c#2\"}"], ["step c|count|Succeeded||-|{\"In\":\"n\"}|{\"Continue\":true,\"N\":1,\"Out\":\"c#1\"}"], CallPrograms.ExecutionId),
        ],
        "call: a Rethrow in a callee reaches the Catch of the caller" =>
        [
            new("outcome", ["completed:{\"Caught\":true,\"Msg\":\"from the callee\",\"V\":\"ff#1\"}"], ["failed:block-failed|*|from the callee"], Rethrow),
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
            new("root", ["step call|SubWorkflow|Succeeded||-|{\"Name\":\"n\",\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|{\"Result\":\"f2#1\"}", "log call|Warning|Retrying block 'Run Sub-Workflow' (attempt 1/1) due to: The operation didn't complete within the allowed timeout of '00:00:04'."], ["step call|SubWorkflow|Failed|TryCatch block completed with unhandled sub-canvas errors. (A task was canceled.) (The operation was canceled.) (The operation was canceled.)|{\"blockTypeId\":\"SubWorkflow\",\"caughtBy\":null,\"message\":\"TryCatch block completed with unhandled sub-canvas errors. (A task was canceled.) (The operation was canceled.) (The operation was canceled.)\",\"nodeId\":\"call\",\"policy\":\"FailWorkflow\",\"type\":\"WorkflowNodeExecutionException\"}|{\"Name\":\"n\",\"WorkflowId\":\"aaaaaaaa-0000-0000-0000-00000000000a\"}|-", "log call|Error|Block 'Run Sub-Workflow' failed with error (FailWorkflow policy): TryCatch block completed with unhandled sub-canvas errors. (A task was canceled.) (The operation was canceled.) (The operation was canceled.)"], AroundTry),
            new("call 0", [], ["step tc2|TryCatch|Failed|TryCatch block completed with unhandled sub-canvas errors. (A task was canceled.) (The operation was canceled.) (The operation was canceled.)|{\"blockTypeId\":\"TryCatch\",\"caughtBy\":null,\"message\":\"TryCatch block completed with unhandled sub-canvas errors. (A task was canceled.) (The operation was canceled.) (The operation was canceled.)\",\"nodeId\":\"tc2\",\"policy\":\"FailWorkflow\",\"type\":\"AggregateException\"}|-|-", "log tc2|Error|Block 'Try / Catch' failed with error (FailWorkflow policy): TryCatch block completed with unhandled sub-canvas errors. (A task was canceled.) (The operation was canceled.) (The operation was canceled.)"], AroundTry),
            new("call 1", ["step t2|count|Succeeded||-|-|{\"Continue\":true,\"N\":2,\"Out\":\"t2#2\"}", "step f2|count|Succeeded||-|-|{\"Continue\":true,\"N\":1,\"Out\":\"f2#1\"}", "step tc2|TryCatch|Succeeded||-|-|{\"CaughtError\":false,\"ErrorMessage\":\"\",\"v\":\"f2#1\"}"], [], AroundTry),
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
        "call: the root calls itself once under EmitError" =>
        [
            new("outcome", ["completed:{\"Result\":\"t#2\"}"], ["completed:{\"Result\":\"t#1\"}"], CallPrograms.ExecutionId),
            new("root", ["step call|SubWorkflow|Succeeded||-|{\"Name\":\"n\",\"WorkflowId\":\"11111111-1111-1111-1111-111111111111\"}|{\"Result\":\"t#1\"}", "step t|count|Succeeded||-|{\"In\":\"n\"}|{\"Continue\":true,\"N\":2,\"Out\":\"t#2\"}"], ["step call|SubWorkflow|Succeeded||-|{\"Name\":\"n\",\"WorkflowId\":\"11111111-1111-1111-1111-111111111111\"}|{\"Result\":\"t#1\"}", "step t|count|Succeeded||-|{\"In\":\"n\"}|{\"Continue\":true,\"N\":1,\"Out\":\"t#1\"}"], CallPrograms.ExecutionId),
        ],
        _ => [],
    };
}
