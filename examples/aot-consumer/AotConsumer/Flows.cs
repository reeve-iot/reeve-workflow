using System.Text.Json;
using ReeveWorkflow.Machine;

namespace AotConsumer;

internal static class Flows
{
    public static async Task CheckAsync(
        Checks checks, IServiceProvider services, PostgresWorkflowStore store, Guid ownerId, CancellationToken cancellationToken)
    {
        async Task<MachineOutcome?> RunAsync(string name, Guid workflowId)
        {
            try
            {
                using var scope = services.CreateScope();
                var workflow = await store.LoadAsync(workflowId, cancellationToken);
                return await scope.ServiceProvider.GetRequiredService<FixtureDriver>()
                    .RunAsync(workflow!, Guid.NewGuid(), new Dictionary<string, object?>(), cancellationToken);
            }
            catch (Exception fault) when (fault is not OperationCanceledException)
            {
                checks.True(name, false, $"{fault.GetType().Name}: {fault.Message}");
                return null;
            }
        }

        async Task<Guid> SaveAsync(string definition, string outputs)
        {
            var workflow = new StoredWorkflow(
                Guid.NewGuid(), Guid.NewGuid(), ownerId, "Flow", definition, "[]", outputs, DateTimeOffset.UtcNow);
            await store.SaveAsync(workflow, cancellationToken);
            return workflow.Id;
        }

        async Task CompletesAsync(string name, string expected, string definition, string outputs)
        {
            switch (await RunAsync(name, await SaveAsync(definition, outputs)))
            {
                case MachineOutcome.Completed completed:
                    using (var wanted = JsonDocument.Parse(expected))
                    {
                        checks.True(name, wanted.RootElement.EnumerateObject().All(member =>
                                completed.Outputs.TryGetValue(member.Name, out var value) && Checks.Contains(member.Value, value)),
                            $"expected at least {expected}, got {string.Join(", ", completed.Outputs.Select(pair => $"{pair.Key}={pair.Value.GetRawText()}"))}");
                    }

                    break;
                case { } other:
                    checks.True(name, false, $"the run ended as {other}");
                    break;
            }
        }

        var failing = await RunAsync(
            "a failing node fails the run", await SaveAsync(Chain(Node("work", FailingBlockFactory.TypeId), "Out", "out"), Output("out", "String")));
        if (failing is not null)
        {
            checks.True("a failing node fails the run",
                failing is MachineOutcome.Failed { Failure: { NodeId: "work", ExceptionType: nameof(HttpRequestException) } },
                failing.ToString());
        }

        await CompletesAsync("a failing node continues with its default", """{ "out": "fallback" }""",
            Chain(Node("work", FailingBlockFactory.TypeId, errorPolicy: """{ "policy": "ContinueWithDefault", "defaultOutputJson": "{\"Out\":\"fallback\"}" }"""), "Out", "out"),
            Output("out", "String"));
        await CompletesAsync("a failing node emits its error", """{ "failed": "work" }""",
            Chain(Node("work", FailingBlockFactory.TypeId, errorPolicy: """{ "policy": "EmitError" }"""), "_error", "failed", "$.nodeId"),
            Output("failed", "String"));
        await CompletesAsync("a failing node is skipped", "{}",
            Chain(Node("work", FailingBlockFactory.TypeId, errorPolicy: """{ "policy": "Skip" }"""), "Out", "out"),
            """[{ "name": "out", "type": "String", "isRequired": false }]""");
        await CompletesAsync("a failing node is retried", """{ "out": "recovered" }""",
            Chain(Node("work", FailingBlockFactory.TypeId, """{ "Times": 1, "retryEnabled": true, "retryCount": 1, "retryBackoffSeconds": 60 }"""), "Out", "out"),
            Output("out", "String"));
        await CompletesAsync("a wait until a time wakes", """{ "slept": 3600000 }""",
            Chain(Node("work", SleeperBlockFactory.TypeId), "DurationMs", "slept"), Output("slept", "Int"));
        await CompletesAsync("a trigger wait takes its delivery", """{ "out": "front" }""",
            Chain(Node("work", DoorBlockFactory.TypeId), "Out", "out"), Output("out", "String"));
        await CompletesAsync("a container runs a body whose node fails", """{ "rounds": 2 }""",
            Chain($$"""
                { "id": "work", "blockTypeId": "ForLoop", "position": { "x": 0, "y": 0 }, "configuration": { "From": 0, "To": 2 },
                  "subCanvases": { "Body": { "nodes": [ {{Node("inner", FailingBlockFactory.TypeId, errorPolicy: """{ "policy": "ContinueWithDefault", "defaultOutputJson": "{\"Out\":\"fallback\"}" }""")}} ], "edges": [] } } }
                """, "Iterations", "rounds"),
            Output("rounds", "Int"));

        await CompletesAsync("a node with a map in its configuration runs", """{ "out": "recovered" }""",
            Chain(Node("work", FailingBlockFactory.TypeId, """{ "Times": 0, "Weights": { "hall": 1.5 } }"""), "Out", "out"), Output("out", "String"));

        var child = await SaveAsync(
            Chain(Node("work", "Expression", """{ "Expression": "expr:40 + 2" }"""), "Result", "answer"), Output("answer", "Int"));
        await CompletesAsync("a workflow calls another", """{ "answer": 42 }""",
            Chain(Node("work", "SubWorkflow", $$"""{ "WorkflowId": "{{child}}" }"""), "answer", "answer"), Output("answer", "Int"));
    }

    private static string Output(string name, string type) => $$"""[{ "name": "{{name}}", "type": "{{type}}", "isRequired": true }]""";

    private static string Node(string id, string blockTypeId, string configuration = "{}", string? errorPolicy = null) =>
        $$"""
        { "id": "{{id}}", "blockTypeId": "{{blockTypeId}}", "position": { "x": 0, "y": 0 }, "configuration": {{configuration}}{{(errorPolicy is null ? "" : $", \"errorPolicy\": {errorPolicy}")}} }
        """;

    private static string Chain(string node, string from, string to, string? path = null) =>
        $$"""
        {
          "nodes": [
            { "id": "start", "blockTypeId": "WorkflowInput", "position": { "x": 0, "y": 0 }, "configuration": {} },
            {{node}},
            { "id": "end", "blockTypeId": "WorkflowOutput", "position": { "x": 0, "y": 0 }, "configuration": {} }
          ],
          "edges": [
            { "id": "a", "sourceNodeId": "start", "targetNodeId": "work", "mappings": {} },
            { "id": "b", "sourceNodeId": "work", "targetNodeId": "end", "mappings": { "{{to}}": { "type": "direct", "sourceOutputName": "{{from}}"{{(path is null ? "" : $", \"projection\": {{ \"path\": \"{path}\" }}")}} } } }
          ]
        }
        """;
}
