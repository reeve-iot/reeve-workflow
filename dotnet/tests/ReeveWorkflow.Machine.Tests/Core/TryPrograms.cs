using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;
using static ReeveWorkflow.Machine.Tests.Core.ContainerPrograms;

namespace ReeveWorkflow.Machine.Tests.Core;

internal static class TryPrograms
{
    public const string NestedRethrow = "nested-rethrow-reaches-the-outer-catch";

    public static IReadOnlySet<string> NotComparable => NotComparableReasons.Keys.ToHashSet(StringComparer.Ordinal);

    public static readonly IReadOnlyDictionary<string, string> NotComparableReasons = new Dictionary<string, string>(StringComparer.Ordinal)
    {
    };

    private static readonly Dictionary<string, MachineCoreDrivenTests.Scenario> Table = Build();

    public static IEnumerable<string> Names => Table.Keys;

    public static void AddTo(Dictionary<string, MachineCoreDrivenTests.Scenario> table)
    {
        foreach (var (name, scenario) in Table)
            table[name] = scenario;
    }

    public static MachineCoreDrivenTests.Scenario Of(string name) => Table[name];

    public static IReadOnlyList<MachineIntendedDifference> Intended(string name) => Differences.TryGetValue(name, out var differences) ? differences : LibraryPrograms.Intended(name);

    private const string NestedRethrowReason = "A Rethrow reaching a Try call is caught by that Try's TryCatch like any error of its body (and a Rethrow raised in a Catch or a Finally reaches the Try call of the TryCatch around it), so the Catch and the Finally run and the run goes on; the 1.x executor lets it leave the block at the Try call (TryCatchBlock.cs:18, InlineSubCanvasExecutor.cs:67-70), so neither runs and the run fails.";

    private static IReadOnlyList<MachineIntendedDifference> NestedRethrowDifferences(
        string machineOutcome, string oneXOutcome, string oneXMessage, (string Node, string Line)[] machineOnly) =>
    [
        new(NestedRethrow, MachineDifferenceFacet.Outcome, NestedRethrowReason, [machineOutcome], [oneXOutcome]),
        new(NestedRethrow, MachineDifferenceFacet.Message, NestedRethrowReason, ["attempt 1: <none>"], [oneXMessage]),
        .. machineOnly.Select(step => new MachineIntendedDifference(NestedRethrow, MachineDifferenceFacet.Steps, NestedRethrowReason, ["attempt 1: " + step.Line], [], step.Node)),
    ];

    public const string Own = "node-timeout-during-try-runs-catch";

    private const string OwnReason = "The timeout of a TryCatch node that fires while Try runs is captured as the Try error and Catch and Finally run with that timeout cleared for the rest of the attempt; 1.x runs them under the node's cancelled token, where no leaf can run, so a Catch or Finally with a leaf fails and the node fails with an AggregateException of the cancellations (an empty Catch and Finally behave the same on both sides).";

    public const string RetriedNode = "node-timeout-during-catch-or-finally-is-retried";

    private const string RetriedNodeReason = "The timeout of a TryCatch node that first fires in Catch or Finally fails the node's region with its timeout, which is retried under the node's policy and restarts Try, Catch and Finally; 1.x gives an AggregateException of the cancellations, which retry does not handle, so the node fails and is never retried.";

    public const string AroundTry = "container-around-a-try-fails-with-its-own-timeout";

    private const string AroundTryReason = "The timeout of a container around a TryCatch fails that container's region with its timeout, retried under its policy, and drops the handler and the Try of the attempt without running its Catch or Finally; 1.x lets the TryCatch's Try call catch the cancellation, so the TryCatch node fails with an AggregateException and the container is never retried.";

    public const string NestedOwn = "own-timeout-inside-a-nested-try";

    private const string NestedOwnReason = "The timeout of a TryCatch node that fires inside a TryCatch nested in its Try is the Try error of the node, which drops the nested handler and runs the node's Catch and Finally; 1.x lets the nested Try call catch the cancellation first and then fails the node with an AggregateException when its Catch or Finally holds a leaf.";

    public const string RunDeadline = "try-swallows-run-cancellation";

    private const string RunDeadlineReason = "A run deadline (or a run cancel) that fires while Try runs ends the run at once in the machine, with no Catch, no Finally and no step for the TryCatch node; 1.x catches the cancellation at the Try call, runs Catch and Finally under the cancelled token, and records the TryCatch node as failed with an AggregateException (Failed step, Error log) when Catch or Finally hold a leaf, or lets an empty Catch and Finally succeed so that a run whose last node is the TryCatch ends Succeeded. A caller cancel while a Try leaf runs, after which the leaf throws, ends the run cancelled in the machine once the failure is taken by the handler, before the first Catch leaf; 1.x takes the throw as the Try error, hands each Catch and Finally leaf a cancellation before its block runs, and leaves the aggregate to the TryCatch node's own policy: FailWorkflow fails the node (Failed step, Error log) and the run ends cancelled, while ContinueWithDefault lets the node succeed with its default outputs (Succeeded step, Warning log), so a run whose last node is the TryCatch ends Succeeded.";

    private static readonly Dictionary<string, IReadOnlyList<MachineIntendedDifference>> Differences = new()
    {
        ["try: the run deadline during Try with a leaf in Catch"] =
        [
            new(RunDeadline, MachineDifferenceFacet.Steps, RunDeadlineReason, [], ["attempt 1: tc|TryCatch|Failed|TryCatch block completed with unhandled sub-canvas errors. (A task was canceled.) (The operation was canceled.) (The operation was canceled.)|{\"blockTypeId\":\"TryCatch\",\"caughtBy\":null,\"message\":\"TryCatch block completed with unhandled sub-canvas errors. (A task was canceled.) (The operation was canceled.) (The operation was canceled.)\",\"nodeId\":\"tc\",\"policy\":\"FailWorkflow\",\"type\":\"AggregateException\"}|-|-"], "tc"),
            new(RunDeadline, MachineDifferenceFacet.Log, RunDeadlineReason, [], ["attempt 1: tc|Error|Block 'Try / Catch' failed with error (FailWorkflow policy): TryCatch block completed with unhandled sub-canvas errors. (A task was canceled.) (The operation was canceled.) (The operation was canceled.)"], "tc"),
        ],
        [CallerCancelInTry + " under FailWorkflow"] =
        [
            new(RunDeadline, MachineDifferenceFacet.Steps, RunDeadlineReason, [], ["attempt 1: tc|TryCatch|Failed|TryCatch block completed with unhandled sub-canvas errors. (thrown after the cancel) (The operation was canceled.) (The operation was canceled.)|{\"blockTypeId\":\"TryCatch\",\"caughtBy\":null,\"message\":\"TryCatch block completed with unhandled sub-canvas errors. (thrown after the cancel) (The operation was canceled.) (The operation was canceled.)\",\"nodeId\":\"tc\",\"policy\":\"FailWorkflow\",\"type\":\"AggregateException\"}|-|-"], "tc"),
            new(RunDeadline, MachineDifferenceFacet.Log, RunDeadlineReason, [], ["attempt 1: tc|Error|Block 'Try / Catch' failed with error (FailWorkflow policy): TryCatch block completed with unhandled sub-canvas errors. (thrown after the cancel) (The operation was canceled.) (The operation was canceled.)"], "tc"),
        ],
        [CallerCancelInTry + " under ContinueWithDefault"] =
        [
            new(RunDeadline, MachineDifferenceFacet.Outcome, RunDeadlineReason, ["cancelled in 1 attempt(s)"], ["completed:{\"Caught\":false,\"Msg\":\"\",\"V\":\"fallback\"} in 1 attempt(s)"]),
            new(RunDeadline, MachineDifferenceFacet.Message, RunDeadlineReason, ["attempt 1: Workflow execution was cancelled."], ["attempt 1: <none>"]),
            new(RunDeadline, MachineDifferenceFacet.Steps, RunDeadlineReason, [], ["attempt 1: tc|TryCatch|Succeeded||{\"blockTypeId\":\"TryCatch\",\"caughtBy\":\"errorPolicy\",\"message\":\"TryCatch block completed with unhandled sub-canvas errors. (thrown after the cancel) (The operation was canceled.) (The operation was canceled.)\",\"nodeId\":\"tc\",\"policy\":\"ContinueWithDefault\",\"type\":\"AggregateException\"}|-|{\"CaughtError\":false,\"ErrorMessage\":\"\",\"v\":\"fallback\"}"], "tc"),
            new(RunDeadline, MachineDifferenceFacet.Log, RunDeadlineReason, [], ["attempt 1: tc|Warning|Block 'Try / Catch' failed with error (ContinueWithDefault policy): TryCatch block completed with unhandled sub-canvas errors. (thrown after the cancel) (The operation was canceled.) (The operation was canceled.). Using default output."], "tc"),
        ],
        ["try: a block's own cancellation in Try reaches Catch as a failure of the leaf"] =
        [
            new(M4Programs.CancelName, MachineDifferenceFacet.Steps, M4Programs.CancelReason, ["attempt 1: c5|Coalesce|Succeeded||-|{\"Default\":\"none\",\"Value\":\"t\"}|{\"Result\":\"t\"}"], ["attempt 1: c5|Coalesce|Succeeded||-|{\"Default\":\"none\",\"Value\":null}|{\"Result\":\"none\"}"], "c5"),
            new(M4Programs.CancelName, MachineDifferenceFacet.Steps, M4Programs.CancelReason, ["attempt 1: c6|Coalesce|Succeeded||-|{\"Default\":\"none\",\"Value\":\"count\"}|{\"Result\":\"count\"}"], ["attempt 1: c6|Coalesce|Succeeded||-|{\"Default\":\"none\",\"Value\":null}|{\"Result\":\"none\"}"], "c6"),
            new(M4Programs.CancelName, MachineDifferenceFacet.Steps, M4Programs.CancelReason, ["attempt 1: t|count|Failed|the block's own client timed out|{\"blockTypeId\":\"count\",\"caughtBy\":\"TryCatch\",\"message\":\"the block\\u0027s own client timed out\",\"nodeId\":\"t\",\"policy\":\"FailWorkflow\",\"type\":\"TaskCanceledException\"}|-|-"], [], "t"),
            new(M4Programs.CancelName, MachineDifferenceFacet.Log, M4Programs.CancelReason, ["attempt 1: t|Warning|Retrying block 'Count' (attempt 1/3) due to: the block's own client timed out", "attempt 1: t|Warning|Retrying block 'Count' (attempt 2/3) due to: the block's own client timed out", "attempt 1: t|Warning|Retrying block 'Count' (attempt 3/3) due to: the block's own client timed out", "attempt 1: t|Error|Block 'Count' failed with error (FailWorkflow policy): the block's own client timed out"], ["attempt 1: t|Warning|Retrying block 'Count' (attempt 1/3) due to: the block's own client timed out", "attempt 1: t|Warning|Retrying block 'Count' (attempt 2/3) due to: the block's own client timed out", "attempt 1: t|Warning|Retrying block 'Count' (attempt 3/3) due to: the block's own client timed out"], "t"),
        ],
        ["try: the run deadline during Try with an empty Catch"] =
        [
            new(RunDeadline, MachineDifferenceFacet.Outcome, RunDeadlineReason, ["timed_out in 1 attempt(s)"], ["completed:{\"Caught\":true,\"Msg\":\"A task was canceled.\",\"V\":\"A task was canceled.\"} in 1 attempt(s)"]),
            new(RunDeadline, MachineDifferenceFacet.Message, RunDeadlineReason, ["attempt 1: Workflow execution timed out after 5 seconds."], ["attempt 1: <none>"]),
            new(RunDeadline, MachineDifferenceFacet.Steps, RunDeadlineReason, [], ["attempt 1: tc|TryCatch|Succeeded||-|-|{\"CaughtError\":true,\"ErrorMessage\":\"A task was canceled.\",\"v\":\"A task was canceled.\"}"], "tc"),
        ],
        ["try: a retried TryCatch node does not merge the Catch result of its first attempt"] =
        [
            new(RetriedNode, MachineDifferenceFacet.Outcome, RetriedNodeReason, ["completed:{\"Caught\":false,\"Msg\":\"\",\"V\":\"t#2\"} in 1 attempt(s)"], ["failed:block-failed|tc|TryCatch block completed with unhandled sub-canvas errors. (first attempt) (A task was canceled.) in 1 attempt(s)"]),
            new(RetriedNode, MachineDifferenceFacet.Message, RetriedNodeReason, ["attempt 1: <none>"], ["attempt 1: TryCatch block completed with unhandled sub-canvas errors. (first attempt) (A task was canceled.)"]),
            new(RetriedNode, MachineDifferenceFacet.Steps, RetriedNodeReason, ["attempt 1: t|count|Failed|first attempt|{\"blockTypeId\":\"count\",\"caughtBy\":\"TryCatch\",\"message\":\"first attempt\",\"nodeId\":\"t\",\"policy\":\"FailWorkflow\",\"type\":\"InvalidOperationException\"}|-|-", "attempt 1: t|count|Succeeded||-|-|{\"Continue\":true,\"N\":2,\"Out\":\"t#2\"}"], ["attempt 1: t|count|Failed|first attempt|{\"blockTypeId\":\"count\",\"caughtBy\":\"TryCatch\",\"message\":\"first attempt\",\"nodeId\":\"t\",\"policy\":\"FailWorkflow\",\"type\":\"InvalidOperationException\"}|-|-"], "t"),
            new(RetriedNode, MachineDifferenceFacet.Steps, RetriedNodeReason, ["attempt 1: tc|TryCatch|Succeeded||-|-|{\"CaughtError\":false,\"ErrorMessage\":\"\",\"v\":\"t#2\"}"], ["attempt 1: tc|TryCatch|Failed|TryCatch block completed with unhandled sub-canvas errors. (first attempt) (A task was canceled.)|{\"blockTypeId\":\"TryCatch\",\"caughtBy\":null,\"message\":\"TryCatch block completed with unhandled sub-canvas errors. (first attempt) (A task was canceled.)\",\"nodeId\":\"tc\",\"policy\":\"FailWorkflow\",\"type\":\"AggregateException\"}|-|-"], "tc"),
            new(RetriedNode, MachineDifferenceFacet.Steps, RetriedNodeReason, ["attempt 1: f|count|Succeeded||-|-|{\"Continue\":true,\"N\":2,\"Out\":\"f#2\"}"], [], "f"),
            new(RetriedNode, MachineDifferenceFacet.Log, RetriedNodeReason, ["attempt 1: tc|Warning|Retrying block 'Try / Catch' (attempt 1/1) due to: The operation didn't complete within the allowed timeout of '00:00:05'."], ["attempt 1: tc|Error|Block 'Try / Catch' failed with error (FailWorkflow policy): TryCatch block completed with unhandled sub-canvas errors. (first attempt) (A task was canceled.)"], "tc"),
        ],
        ["try: a Try inside a retried container is dropped with the attempt"] =
        [
            new(AroundTry, MachineDifferenceFacet.Outcome, AroundTryReason, ["completed:{\"Count\":2,\"Squares\":[\"f#1\",\"f#2\"]} in 1 attempt(s)"], ["failed:block-failed|f|TryCatch block completed with unhandled sub-canvas errors. (A task was canceled.) (The operation was canceled.) (The operation was canceled.) in 1 attempt(s)"]),
            new(AroundTry, MachineDifferenceFacet.Message, AroundTryReason, ["attempt 1: <none>"], ["attempt 1: TryCatch block completed with unhandled sub-canvas errors. (A task was canceled.) (The operation was canceled.) (The operation was canceled.)"]),
            new(AroundTry, MachineDifferenceFacet.Steps, AroundTryReason, ["attempt 1: tc|TryCatch|Succeeded||-|-|{\"CaughtError\":false,\"ErrorMessage\":\"\",\"v\":\"f#1\"}", "attempt 1: tc|TryCatch|Succeeded||-|-|{\"CaughtError\":false,\"ErrorMessage\":\"\",\"v\":\"f#2\"}"], ["attempt 1: tc|TryCatch|Failed|TryCatch block completed with unhandled sub-canvas errors. (A task was canceled.) (The operation was canceled.) (The operation was canceled.)|{\"blockTypeId\":\"TryCatch\",\"caughtBy\":null,\"message\":\"TryCatch block completed with unhandled sub-canvas errors. (A task was canceled.) (The operation was canceled.) (The operation was canceled.)\",\"nodeId\":\"tc\",\"policy\":\"FailWorkflow\",\"type\":\"AggregateException\"}|-|-"], "tc"),
            new(AroundTry, MachineDifferenceFacet.Steps, AroundTryReason, ["attempt 1: f|count|Succeeded||-|-|{\"Continue\":true,\"N\":1,\"Out\":\"f#1\"}", "attempt 1: f|count|Succeeded||-|-|{\"Continue\":true,\"N\":2,\"Out\":\"f#2\"}", "attempt 1: f|ForLoop|Succeeded||-|{\"To\":2}|{\"Iterations\":2,\"Squares\":[\"f#1\",\"f#2\"]}"], ["attempt 1: f|ForLoop|Failed|TryCatch block completed with unhandled sub-canvas errors. (A task was canceled.) (The operation was canceled.) (The operation was canceled.)|{\"blockTypeId\":\"ForLoop\",\"caughtBy\":null,\"message\":\"TryCatch block completed with unhandled sub-canvas errors. (A task was canceled.) (The operation was canceled.) (The operation was canceled.)\",\"nodeId\":\"f\",\"policy\":\"FailWorkflow\",\"type\":\"WorkflowNodeExecutionException\"}|{\"To\":2}|-"], "f"),
            new(AroundTry, MachineDifferenceFacet.Steps, AroundTryReason, ["attempt 1: t|count|Succeeded||-|-|{\"Continue\":true,\"N\":2,\"Out\":\"t#2\"}", "attempt 1: t|count|Succeeded||-|-|{\"Continue\":false,\"N\":3,\"Out\":\"t#3\"}"], [], "t"),
            new(AroundTry, MachineDifferenceFacet.Log, AroundTryReason, [], ["attempt 1: tc|Error|Block 'Try / Catch' failed with error (FailWorkflow policy): TryCatch block completed with unhandled sub-canvas errors. (A task was canceled.) (The operation was canceled.) (The operation was canceled.)"], "tc"),
            new(AroundTry, MachineDifferenceFacet.Log, AroundTryReason, ["attempt 1: f|Warning|Retrying block 'For Loop' (attempt 1/1) due to: The operation didn't complete within the allowed timeout of '00:00:05'."], ["attempt 1: f|Error|Block 'For Loop' failed with error (FailWorkflow policy): TryCatch block completed with unhandled sub-canvas errors. (A task was canceled.) (The operation was canceled.) (The operation was canceled.)"], "f"),
        ],
        ["try: the TryCatch node's own timeout during a Try nested in its Try"] =
        [
            new(NestedOwn, MachineDifferenceFacet.Outcome, NestedOwnReason, ["completed:{\"Caught\":true,\"Msg\":\"A task was canceled.\",\"V\":\"f#1\"} in 1 attempt(s)"], ["failed:block-failed|outer|TryCatch block completed with unhandled sub-canvas errors. (The operation was canceled.) in 1 attempt(s)"]),
            new(NestedOwn, MachineDifferenceFacet.Message, NestedOwnReason, ["attempt 1: <none>"], ["attempt 1: TryCatch block completed with unhandled sub-canvas errors. (The operation was canceled.)"]),
            new(NestedOwn, MachineDifferenceFacet.Steps, NestedOwnReason, [], ["attempt 1: inner|TryCatch|Succeeded||-|-|{\"CaughtError\":true,\"ErrorMessage\":\"A task was canceled.\"}"], "inner"),
            new(NestedOwn, MachineDifferenceFacet.Steps, NestedOwnReason, ["attempt 1: outer|TryCatch|Succeeded||-|-|{\"CaughtError\":true,\"ErrorMessage\":\"A task was canceled.\",\"v\":\"f#1\"}"], ["attempt 1: outer|TryCatch|Failed|TryCatch block completed with unhandled sub-canvas errors. (The operation was canceled.)|{\"blockTypeId\":\"TryCatch\",\"caughtBy\":null,\"message\":\"TryCatch block completed with unhandled sub-canvas errors. (The operation was canceled.)\",\"nodeId\":\"outer\",\"policy\":\"FailWorkflow\",\"type\":\"AggregateException\"}|-|-"], "outer"),
            new(NestedOwn, MachineDifferenceFacet.Steps, NestedOwnReason, ["attempt 1: k|count|Succeeded||-|-|{\"Continue\":true,\"N\":1,\"Out\":\"k#1\"}"], [], "k"),
            new(NestedOwn, MachineDifferenceFacet.Steps, NestedOwnReason, ["attempt 1: f|count|Succeeded||-|-|{\"Continue\":true,\"N\":1,\"Out\":\"f#1\"}"], [], "f"),
            new(NestedOwn, MachineDifferenceFacet.Log, NestedOwnReason, [], ["attempt 1: outer|Error|Block 'Try / Catch' failed with error (FailWorkflow policy): TryCatch block completed with unhandled sub-canvas errors. (The operation was canceled.)"], "outer"),
        ],

        ["try: the TryCatch node's own timeout during Try with a leaf in Catch"] =
        [
        new(Own, MachineDifferenceFacet.Outcome, OwnReason, ["completed:{\"Caught\":true,\"Msg\":\"A task was canceled.\",\"V\":\"f#1\"} in 1 attempt(s)"], ["failed:block-failed|tc|TryCatch block completed with unhandled sub-canvas errors. (A task was canceled.) (The operation was canceled.) (The operation was canceled.) in 1 attempt(s)"]),
        new(Own, MachineDifferenceFacet.Message, OwnReason, ["attempt 1: <none>"], ["attempt 1: TryCatch block completed with unhandled sub-canvas errors. (A task was canceled.) (The operation was canceled.) (The operation was canceled.)"]),
        new(Own, MachineDifferenceFacet.Steps, OwnReason, ["attempt 1: tc|TryCatch|Succeeded||-|-|{\"CaughtError\":true,\"ErrorMessage\":\"A task was canceled.\",\"v\":\"f#1\"}"], ["attempt 1: tc|TryCatch|Failed|TryCatch block completed with unhandled sub-canvas errors. (A task was canceled.) (The operation was canceled.) (The operation was canceled.)|{\"blockTypeId\":\"TryCatch\",\"caughtBy\":null,\"message\":\"TryCatch block completed with unhandled sub-canvas errors. (A task was canceled.) (The operation was canceled.) (The operation was canceled.)\",\"nodeId\":\"tc\",\"policy\":\"FailWorkflow\",\"type\":\"AggregateException\"}|-|-"], "tc"),
        new(Own, MachineDifferenceFacet.Steps, OwnReason, ["attempt 1: c1|Coalesce|Succeeded||-|{\"Default\":\"none\",\"Value\":\"block-failed\"}|{\"Result\":\"block-failed\"}"], [], "c1"),
        new(Own, MachineDifferenceFacet.Steps, OwnReason, ["attempt 1: c2|Coalesce|Succeeded||-|{\"Default\":\"none\",\"Value\":null}|{\"Result\":\"none\"}"], [], "c2"),
        new(Own, MachineDifferenceFacet.Steps, OwnReason, ["attempt 1: c3|Coalesce|Succeeded||-|{\"Default\":\"none\",\"Value\":\"A task was canceled.\"}|{\"Result\":\"A task was canceled.\"}"], [], "c3"),
        new(Own, MachineDifferenceFacet.Steps, OwnReason, ["attempt 1: c4|Coalesce|Succeeded||-|{\"Default\":\"none\",\"Value\":\"OperationCanceledException\"}|{\"Result\":\"OperationCanceledException\"}"], [], "c4"),
        new(Own, MachineDifferenceFacet.Steps, OwnReason, ["attempt 1: c5|Coalesce|Succeeded||-|{\"Default\":\"none\",\"Value\":null}|{\"Result\":\"none\"}"], [], "c5"),
        new(Own, MachineDifferenceFacet.Steps, OwnReason, ["attempt 1: c6|Coalesce|Succeeded||-|{\"Default\":\"none\",\"Value\":null}|{\"Result\":\"none\"}"], [], "c6"),
        new(Own, MachineDifferenceFacet.Steps, OwnReason, ["attempt 1: k|count|Succeeded||-|-|{\"Continue\":true,\"N\":1,\"Out\":\"k#1\"}"], [], "k"),
        new(Own, MachineDifferenceFacet.Steps, OwnReason, ["attempt 1: f|count|Succeeded||-|-|{\"Continue\":true,\"N\":1,\"Out\":\"f#1\"}"], [], "f"),
        new(Own, MachineDifferenceFacet.Log, OwnReason, [], ["attempt 1: tc|Error|Block 'Try / Catch' failed with error (FailWorkflow policy): TryCatch block completed with unhandled sub-canvas errors. (A task was canceled.) (The operation was canceled.) (The operation was canceled.)"], "tc"),
        ],
        ["try: a Rethrow raised in a Try body is caught by its own Catch"] = NestedRethrowDifferences(
            "completed:{\"Caught\":true,\"Msg\":\"passed up\",\"V\":\"f#1\"} in 1 attempt(s)", "failed:block-failed|*|passed up in 1 attempt(s)", "attempt 1: passed up",
            [
            ("c1", "c1|Coalesce|Succeeded||-|{\"Default\":\"none\",\"Value\":\"block-failed\"}|{\"Result\":\"block-failed\"}"),
            ("c2", "c2|Coalesce|Succeeded||-|{\"Default\":\"none\",\"Value\":null}|{\"Result\":\"none\"}"),
            ("c3", "c3|Coalesce|Succeeded||-|{\"Default\":\"none\",\"Value\":\"passed up\"}|{\"Result\":\"passed up\"}"),
            ("c4", "c4|Coalesce|Succeeded||-|{\"Default\":\"none\",\"Value\":\"SubCanvasRethrowException\"}|{\"Result\":\"SubCanvasRethrowException\"}"),
            ("c5", "c5|Coalesce|Succeeded||-|{\"Default\":\"none\",\"Value\":null}|{\"Result\":\"none\"}"),
            ("c6", "c6|Coalesce|Succeeded||-|{\"Default\":\"none\",\"Value\":null}|{\"Result\":\"none\"}"),
            ("k", "k|count|Succeeded||-|-|{\"Continue\":true,\"N\":1,\"Out\":\"k#1\"}"),
            ("f", "f|count|Succeeded||-|-|{\"Continue\":true,\"N\":1,\"Out\":\"f#1\"}"),
            ("tc", "tc|TryCatch|Succeeded||-|-|{\"CaughtError\":true,\"ErrorMessage\":\"passed up\",\"v\":\"f#1\"}")
            ]),
        ["try: a Rethrow from an inner Catch reaches the outer Catch"] = NestedRethrowDifferences(
            "completed:{\"Caught\":true,\"Msg\":\"passed up\",\"V\":\"f2#1\"} in 1 attempt(s)", "failed:block-failed|*|passed up in 1 attempt(s)", "attempt 1: passed up",
            [
            ("c1", "c1|Coalesce|Succeeded||-|{\"Default\":\"none\",\"Value\":\"block-failed\"}|{\"Result\":\"block-failed\"}"),
            ("c2", "c2|Coalesce|Succeeded||-|{\"Default\":\"none\",\"Value\":null}|{\"Result\":\"none\"}"),
            ("c3", "c3|Coalesce|Succeeded||-|{\"Default\":\"none\",\"Value\":\"passed up\"}|{\"Result\":\"passed up\"}"),
            ("c4", "c4|Coalesce|Succeeded||-|{\"Default\":\"none\",\"Value\":\"SubCanvasRethrowException\"}|{\"Result\":\"SubCanvasRethrowException\"}"),
            ("c5", "c5|Coalesce|Succeeded||-|{\"Default\":\"none\",\"Value\":null}|{\"Result\":\"none\"}"),
            ("c6", "c6|Coalesce|Succeeded||-|{\"Default\":\"none\",\"Value\":null}|{\"Result\":\"none\"}"),
            ("k", "k|count|Succeeded||-|-|{\"Continue\":true,\"N\":1,\"Out\":\"k#1\"}"),
            ("f2", "f2|count|Succeeded||-|-|{\"Continue\":true,\"N\":1,\"Out\":\"f2#1\"}"),
            ("outer", "outer|TryCatch|Succeeded||-|-|{\"CaughtError\":true,\"ErrorMessage\":\"passed up\",\"v\":\"f2#1\"}")
            ]),
        ["try: a Rethrow in a Try body inside a container reaches the Catch of the Try"] = NestedRethrowDifferences(
            "completed:{\"Caught\":true,\"Msg\":\"from the loop\",\"V\":\"f#1\"} in 1 attempt(s)", "failed:block-failed|*|from the loop in 1 attempt(s)", "attempt 1: from the loop",
            [
            ("c1", "c1|Coalesce|Succeeded||-|{\"Default\":\"none\",\"Value\":\"block-failed\"}|{\"Result\":\"block-failed\"}"),
            ("c2", "c2|Coalesce|Succeeded||-|{\"Default\":\"none\",\"Value\":null}|{\"Result\":\"none\"}"),
            ("c3", "c3|Coalesce|Succeeded||-|{\"Default\":\"none\",\"Value\":\"from the loop\"}|{\"Result\":\"from the loop\"}"),
            ("c4", "c4|Coalesce|Succeeded||-|{\"Default\":\"none\",\"Value\":\"SubCanvasRethrowException\"}|{\"Result\":\"SubCanvasRethrowException\"}"),
            ("c5", "c5|Coalesce|Succeeded||-|{\"Default\":\"none\",\"Value\":null}|{\"Result\":\"none\"}"),
            ("c6", "c6|Coalesce|Succeeded||-|{\"Default\":\"none\",\"Value\":null}|{\"Result\":\"none\"}"),
            ("k", "k|count|Succeeded||-|-|{\"Continue\":true,\"N\":1,\"Out\":\"k#1\"}"),
            ("f", "f|count|Succeeded||-|-|{\"Continue\":true,\"N\":1,\"Out\":\"f#1\"}"),
            ("tc", "tc|TryCatch|Succeeded||-|-|{\"CaughtError\":true,\"ErrorMessage\":\"from the loop\",\"v\":\"f#1\"}")
            ]),
        ["try: a Rethrow from an inner Finally reaches the outer Catch"] = NestedRethrowDifferences(
            "completed:{\"Caught\":true,\"Msg\":\"passed up\",\"V\":\"f2#1\"} in 1 attempt(s)", "failed:block-failed|*|passed up in 1 attempt(s)", "attempt 1: passed up",
            [
            ("c1", "c1|Coalesce|Succeeded||-|{\"Default\":\"none\",\"Value\":\"block-failed\"}|{\"Result\":\"block-failed\"}"),
            ("c2", "c2|Coalesce|Succeeded||-|{\"Default\":\"none\",\"Value\":null}|{\"Result\":\"none\"}"),
            ("c3", "c3|Coalesce|Succeeded||-|{\"Default\":\"none\",\"Value\":\"passed up\"}|{\"Result\":\"passed up\"}"),
            ("c4", "c4|Coalesce|Succeeded||-|{\"Default\":\"none\",\"Value\":\"SubCanvasRethrowException\"}|{\"Result\":\"SubCanvasRethrowException\"}"),
            ("c5", "c5|Coalesce|Succeeded||-|{\"Default\":\"none\",\"Value\":null}|{\"Result\":\"none\"}"),
            ("c6", "c6|Coalesce|Succeeded||-|{\"Default\":\"none\",\"Value\":null}|{\"Result\":\"none\"}"),
            ("k", "k|count|Succeeded||-|-|{\"Continue\":true,\"N\":1,\"Out\":\"k#1\"}"),
            ("f2", "f2|count|Succeeded||-|-|{\"Continue\":true,\"N\":1,\"Out\":\"f2#1\"}"),
            ("outer", "outer|TryCatch|Succeeded||-|-|{\"CaughtError\":true,\"ErrorMessage\":\"passed up\",\"v\":\"f2#1\"}")
            ]),
    };

    internal static WorkflowDefinition Part(string leaf, bool outputs = true) =>
        Canvas([Lib(leaf, CountBlock.Id)], [Edge("e0", "bin", leaf), .. outputs ? [Edge("o", leaf, "bout", ("Out", "v"))] : Array.Empty<WorkflowConnectionDefinition>()]);

    internal static WorkflowDefinition Fields(string leaf = "k")
    {
        string[] names = ["Code", "Category", "Message", "ExceptionType", "FailedNodeId", "FailedBlockTypeId"];
        var nodes = names.Select((name, index) => Lib($"c{index + 1}", "Coalesce", ("Default", "none"))).ToList();
        nodes.Add(Lib(leaf, CountBlock.Id));
        var edges = names.Select((name, index) => Edge($"w{index + 1}", "bin", $"c{index + 1}", (name, "Value"))).ToList();
        edges.Add(Edge("e0", "c6", leaf));
        edges.Add(Edge("o", leaf, "bout", ("Out", "v")));
        return Canvas(nodes, [.. edges]);
    }

    internal static WorkflowDefinition Rethrowing(string node = "r") => Canvas([Lib(node, "Rethrow", ("Message", "passed up"))], Edge("e0", "bin", node));

    internal static WorkflowNodeDefinition Try(
        string id, WorkflowDefinition tryBody, WorkflowDefinition catchBody, WorkflowDefinition finallyBody, NodeErrorConfig? policy = null,
        params (string Key, object Value)[] config) =>
        Box(id, "TryCatch", config,
            new Dictionary<string, WorkflowDefinition>(StringComparer.Ordinal) { ["Try"] = tryBody, ["Catch"] = catchBody, ["Finally"] = finallyBody },
            policy, "v", PortValueType.String);

    internal static CoreWorld Root(WorkflowNodeDefinition tryCatch, Action<CoreWorld>? script = null, bool idempotent = true, CancellationToken cancellation = default) =>
        ContainerPrograms.Of([tryCatch, Output()],
            [Edge("e0", "start", tryCatch.Id), Edge("o1", tryCatch.Id, "out", ("v", "V"), ("CaughtError", "Caught"), ("ErrorMessage", "Msg"))],
            Out(("V", PortValueType.String), ("Caught", PortValueType.Boolean), ("Msg", PortValueType.String)), idempotent, script, cancellation: cancellation);

    public const string CallerCancelInTry = "try: a caller cancel and then a failure in Try with a leaf in Catch";

    private static CoreWorld CancelledInTry(NodeErrorConfig? policy)
    {
        var cancelling = new CancellationTokenSource();
        return Root(Try("tc", Part("t"), Part("k"), Part("f"), policy), world =>
        {
            world.State.Behaviours["t"] = _ =>
            {
                cancelling.Cancel();
                throw new InvalidOperationException("thrown after the cancel");
            };
        }, cancellation: cancelling.Token);
    }

    public const string StaleResult = "try: a retried TryCatch node does not merge the Catch result of its first attempt";

    public const string OwnTimeoutNested = "try: the TryCatch node's own timeout during a Try nested in its Try";

    public const string HandlerInRetriedRegion = "try: a Try inside a retried container is dropped with the attempt";

    private static WorkflowDefinition BadResult() =>
        Canvas([Lib("pj", "ParseJson", ("Json", "{\"a\":[1]}"))], Edge("e0", "bin", "pj"), ProjectionEdge("o", "pj", "bout", "Value", "v", "$.a[5]"));

    private static CoreWorld Simple(
        WorkflowDefinition tryBody, WorkflowDefinition catchBody, WorkflowDefinition finallyBody, NodeErrorConfig? policy = null,
        Action<CoreWorld>? script = null, bool idempotent = true, params (string Key, object Value)[] config) =>
        Root(Try("tc", tryBody, catchBody, finallyBody, policy, config), script, idempotent);

    public static CoreWorld CatchThatHangs() =>
        Simple(Part("t"), Part("k"), Part("f"), script: world =>
        {
            Fail("t")(world);
            world.State.Hang("k");
        }, config: [("timeoutSeconds", 5), ("retryEnabled", false)]);

    private static Action<CoreWorld> Fail(string node, string message = "boom") =>
        world => Throwing(world, node, _ => new InvalidOperationException(message));

    private static Dictionary<string, MachineCoreDrivenTests.Scenario> Build()
    {
        var table = new Dictionary<string, MachineCoreDrivenTests.Scenario>();

        table["try: Try completes, Catch is skipped and Finally runs"] = Run(() => Simple(Part("t"), Part("k"), Part("f")));
        table["try: a failing Try reaches Catch with the six fields of the error"] = Run(() => Simple(Part("t"), Fields(), Part("f"), script: Fail("t")));
        table["try: a failure through a ForLoop in Try reaches Catch as a wrapped failure"] = Run(() =>
            Simple(
                Canvas([Box("lp", "ForLoop", Config(("To", 3)), Body(CountingBody()), declared: "Squares", declaredType: PortValueType.Int)], Edge("e0", "bin", "lp"), Edge("o", "bin", "bout")),
                Fields(), Part("f"), script: world => Throwing(world, "c", call => call == 2 ? new InvalidOperationException("loop body failed") : null)));

        foreach (var policy in new[] { NodeErrorPolicy.ContinueWithDefault, NodeErrorPolicy.EmitError, NodeErrorPolicy.Skip })
        {
            var captured = policy;
            table[$"try: a Try leaf under {captured} never reaches Catch"] = Run(() =>
            {
                var body = Part("t");
                body.Nodes.First(node => node.Id == "t").ErrorPolicy = Policy(captured, captured == NodeErrorPolicy.ContinueWithDefault ? """{"Out":"fallback"}""" : null);
                return Simple(body, Part("k"), Part("f"), script: Fail("t"));
            });
        }

        table["try: a Try leaf that recovers on retry never reaches Catch"] = Run(() =>
            Simple(
                Canvas([Lib("t", CountBlock.Id, ("retryEnabled", true), ("retryCount", 2), ("retryBackoffSeconds", 0))], Edge("e0", "bin", "t"), Edge("o", "t", "bout", ("Out", "v"))),
                Part("k"), Part("f"),
                script: world => Throwing(world, "t", call => call == 1 ? new HttpRequestException("net") : null)));
        table["try: a Try leaf that exhausts its retries reaches Catch"] = Run(() =>
            Simple(
                Canvas([Lib("t", CountBlock.Id, ("retryEnabled", true), ("retryCount", 1), ("retryBackoffSeconds", 0))], Edge("e0", "bin", "t"), Edge("o", "t", "bout", ("Out", "v"))),
                Fields(), Part("f"),
                script: world => Throwing(world, "t", _ => new HttpRequestException("net"))));

        table["try: Catch fails, Finally still runs, the node fails with the aggregate"] = Run(() => Simple(Part("t"), Part("k"), Part("f"), script: world =>
        {
            Fail("t")(world);
            Fail("k", "catch boom")(world);
        }));
        table["try: Finally fails after Try completed"] = Run(() => Simple(Part("t"), Part("k"), Part("f"), script: Fail("f", "finally boom")));
        table["try: Try, Catch and Finally all fail"] = Run(() => Simple(Part("t"), Part("k"), Part("f"), script: world =>
        {
            Fail("t")(world);
            Fail("k", "catch boom")(world);
            Fail("f", "finally boom")(world);
        }));
        foreach (var policy in new[] { NodeErrorPolicy.FailWorkflow, NodeErrorPolicy.ContinueWithDefault, NodeErrorPolicy.EmitError, NodeErrorPolicy.Skip })
        {
            var captured = policy;
            table[$"try: an aggregate under {captured} on the TryCatch node"] = Run(() => Simple(
                Part("t"), Part("k"), Part("f"), Policy(captured, captured == NodeErrorPolicy.ContinueWithDefault ? """{"v":"fallback"}""" : null), script: Fail("f", "finally boom")));
        }

        table["try: Catch rethrows and Finally succeeds"] = Run(() => Simple(Part("t"), Rethrowing(), Part("f"), script: Fail("t")));
        table["try: Catch rethrows and Finally fails"] = Run(() => Simple(Part("t"), Rethrowing(), Part("f"), script: world =>
        {
            Fail("t")(world);
            Fail("f", "finally boom")(world);
        }));
        table["try: Finally rethrows after Try completed"] = Run(() => Simple(Part("t"), Part("k"), Rethrowing()));

        table["try: a container with a timeout inside Try fails under its policy and reaches Catch"] = Run(() =>
            Simple(
                Canvas([Box("lp", "ForLoop", Config(("To", 3), ("timeoutSeconds", 4)), Body(CountingBody()), declared: "Squares", declaredType: PortValueType.Int)], Edge("e0", "bin", "lp"), Edge("o", "bin", "bout")),
                Fields(), Part("f"), script: world => HangOn(world, "c", 2)));

        table["try: a Try inside a ForLoop fails on the second iteration and Finally runs once per iteration"] = Run(() =>
        {
            var inner = Try("tc", Part("t"), Part("k"), Part("f"));
            var body = Canvas([inner], Edge("e0", "bin", "tc"), Edge("o", "tc", "bout", ("v", "Squares")));
            return ForLoop(body, Config(("To", 3)), declared: "Squares", declaredType: PortValueType.String, listType: PortValueType.OfDeclaration("Collection<String?>"),
                script: world => Throwing(world, "t", call => call == 2 ? new InvalidOperationException("iteration 2") : null));
        });

        table["try: three Try nodes deep with the same ids in every part"] = Run(() =>
        {
            var innermost = Try("tc", Part("t"), Part("k"), Part("f"));
            var middle = Try("tc", Canvas([innermost], Edge("e0", "bin", "tc"), Edge("o", "tc", "bout", ("v", "v"))), Part("k"), Part("f"));
            var outer = Try("tc", Canvas([middle], Edge("e0", "bin", "tc"), Edge("o", "tc", "bout", ("v", "v"))), Part("k"), Part("f"));
            return Root(outer, script: world => Throwing(world, "t", _ => new InvalidOperationException("deep")));
        });

        table["try: a container in Catch and a failing container in Finally"] = Run(() =>
            Simple(
                Part("t"),
                Canvas([Box("lp", "ForLoop", Config(("To", 2)), Body(CountingBody()), declared: "Squares", declaredType: PortValueType.Int)], Edge("e0", "bin", "lp"), Edge("o", "bin", "bout")),
                Canvas([Box("lp", "ForLoop", Config(("To", 2)), Body(CountingBody()), declared: "Squares", declaredType: PortValueType.Int)], Edge("e0", "bin", "lp"), Edge("o", "bin", "bout")),
                script: world => Throwing(world, "t", _ => new InvalidOperationException("boom"))));

        table["try: the TryCatch node reads its policy once the aggregate is outside another Try"] = Run(() =>
        {
            var inner = Try("tc", Part("t"), Part("k"), Part("f"));
            var outer = Try("outer", Canvas([inner], Edge("e0", "bin", "tc"), Edge("o", "tc", "bout", ("v", "v"))), Fields("ok"), Part("of"));
            return Root(outer, script: world =>
            {
                Fail("t")(world);
                Fail("k", "catch boom")(world);
            });
        });

        table["try: a Rethrow from an inner Catch reaches the outer Catch"] = Run(() =>
        {
            var inner = Try("inner", Part("t"), Rethrowing(), Part("f1"));
            var outer = Try("outer", Canvas([inner], Edge("e0", "bin", "inner"), Edge("o", "inner", "bout", ("v", "v"))), Fields(), Part("f2"));
            return Root(outer, script: Fail("t"));
        });
        table["try: a Rethrow from an inner Finally reaches the outer Catch"] = Run(() =>
        {
            var inner = Try("inner", Part("t"), Part("k1"), Rethrowing());
            var outer = Try("outer", Canvas([inner], Edge("e0", "bin", "inner"), Edge("o", "inner", "bout", ("v", "v"))), Fields(), Part("f2"));
            return Root(outer);
        });
        table["try: a Rethrow raised in a Try body is caught by its own Catch"] = Run(() => Simple(Rethrowing(), Fields(), Part("f")));
        table["try: a Rethrow in a Try body inside a container reaches the Catch of the Try"] = Run(() =>
            Simple(
                Canvas([Box("lp", "ForLoop", Config(("To", 2)), Body(Canvas([Lib("r", "Rethrow", ("Message", "from the loop"))], Edge("e0", "bin", "r"))), declared: "Squares", declaredType: PortValueType.Int)], Edge("e0", "bin", "lp"), Edge("o", "bin", "bout")),
                Fields(), Part("f")));

        table["try: the TryCatch node's own timeout during Try runs an empty Catch and Finally"] = Run(() =>
            Simple(Part("t"), Canvas([], Edge("o", "bin", "bout", ("Message", "v"))), Canvas([]), script: world => world.State.Hang("t"), config: [("timeoutSeconds", 5)]));
        foreach (var field in new[] { "ExceptionType", "Code" })
        {
            var captured = field;
            table[$"try: the TryCatch node's own timeout during Try shows {captured} to an empty Catch"] = Run(() =>
                Simple(Part("t"), Canvas([], Edge("o", "bin", "bout", (captured, "v"))), Canvas([]), script: world => world.State.Hang("t"), config: [("timeoutSeconds", 5)]));
        }

        table["try: the TryCatch node's own timeout during Try with a leaf in Catch"] = Run(() =>
            Simple(Part("t"), Fields(), Part("f"), script: world => world.State.Hang("t"), config: [("timeoutSeconds", 5)]));

        table["try: Finally's result mapping fails after Try completed"] = Run(() => Simple(Part("t"), Part("k"), BadResult()));
        table["try: Finally's result mapping fails after Try and Catch failed"] = Run(() => Simple(Part("t"), Part("k"), BadResult(), script: world =>
        {
            Fail("t")(world);
            Fail("k", "catch boom")(world);
        }));

        table[StaleResult] = Run(() => Simple(
            Part("t"), Part("k"), Part("f", outputs: false), script: world =>
            {
                Throwing(world, "t", call => call == 1 ? new InvalidOperationException("first attempt") : null);
                HangOn(world, "f", 1);
            },
            config: [("timeoutSeconds", 5), ("retryEnabled", true), ("retryCount", 1), ("retryBackoffSeconds", 0)]));

        table[HandlerInRetriedRegion] = Run(() =>
        {
            var inner = Try("tc", Part("t"), Part("k"), Part("f"));
            var body = Canvas([inner], Edge("e0", "bin", "tc"), Edge("o", "tc", "bout", ("v", "Squares")));
            return ForLoop(body, Config(("To", 2), ("timeoutSeconds", 5), ("retryEnabled", true), ("retryCount", 1), ("retryBackoffSeconds", 0)),
                declared: "Squares", declaredType: PortValueType.String, listType: PortValueType.OfDeclaration("Collection<String?>"),
                script: world => HangOn(world, "t", 1));
        });

        table["try: a block's own cancellation in Try reaches Catch as a failure of the leaf"] = Run(() =>
            Simple(Part("t"), Fields(), Part("f"), script: world => Throwing(world, "t", _ => new TaskCanceledException("the block's own client timed out"))));

        table["try: the run deadline during Try with an empty Catch"] = new(
            () => Simple(Part("t"), Canvas([], Edge("o", "bin", "bout", ("Message", "v"))), Canvas([]), script: world => world.State.Hang("t")),
            world => world.Begin(timeoutSeconds: 5));
        table[CallerCancelInTry + " under FailWorkflow"] = Run(() => CancelledInTry(null));
        table[CallerCancelInTry + " under ContinueWithDefault"] = Run(() =>
            CancelledInTry(Policy(NodeErrorPolicy.ContinueWithDefault, """{"v":"fallback","CaughtError":false,"ErrorMessage":""}""")));
        table["try: the run deadline during Try with a leaf in Catch"] = new(
            () => Simple(Part("t"), Fields(), Part("f"), script: world => world.State.Hang("t")),
            world => world.Begin(timeoutSeconds: 5));

        table[OwnTimeoutNested] = Run(() =>
        {
            var inner = Try("inner", Part("t"), Canvas([]), Canvas([]));
            var outer = Try("outer", Canvas([inner], Edge("e0", "bin", "inner"), Edge("o", "inner", "bout", ("v", "v"))), Part("k"), Part("f"), null, ("timeoutSeconds", 5));
            return Root(outer, script: world => world.State.Hang("t"));
        });

        table["try: an unused retry count on the TryCatch node is noted once"] = Run(() => Simple(Part("t"), Part("k"), Part("f"), idempotent: true, config: [("retryCount", 2)]));

        table["try: a Finally whose block is not idempotent"] = Run(() => Simple(Part("t"), Part("k"), Part("f"), script: Fail("t"), idempotent: false));

        return table;
    }
}
