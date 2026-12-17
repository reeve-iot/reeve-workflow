using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine.Tests.Core;

internal static class CoreComparison
{
    public static IReadOnlyList<string> Steps(OneXResult oneX) =>
        [.. oneX.Steps.Select(step => $"{step.NodeId}|{step.Status}|{step.ErrorMessage}|{Normalised(step.ErrorJson)}|{step.InputsJson ?? "-"}")];

    public static IReadOnlyList<string> Steps(IEnumerable<MachineEvent> events) =>
        [.. events.OfType<NodeFinished>().Select(step => $"{step.Node.NodeId}|{step.Status}|{step.Error?.Message}|{Normalised(step.Error?.ErrorJson)}|{(step.Inputs is null ? null : PayloadSanitizer.SerializeAndSanitize(step.Inputs, 8 * 1024)) ?? "-"}")];

    public static IReadOnlyList<string> Log(OneXResult oneX) =>
        [.. oneX.Log.Select(entry => $"{entry.NodeId}|{entry.Level}|{entry.Message}")];

    public static IReadOnlyList<string> Log(IEnumerable<MachineEvent> events) =>
        [.. events.OfType<NodeLogged>().Select(entry => $"{entry.Node.NodeId}|{entry.Level}|{entry.Message}")];

    public static string Normalised(string? errorJson)
    {
        if (errorJson is null)
            return "-";
        var node = JsonNode.Parse(errorJson)!.AsObject();
        node.Remove("timestampUtc");
        return node.ToJsonString();
    }

    public static string? Result(OneXResult oneX) =>
        oneX.Outputs is not null && oneX.Outputs.TryGetValue("c", out var outputs) && outputs.TryGetValue("Out", out var value) ? (string?)value : null;

    public static string? Result(MachineOutcome outcome) =>
        outcome is Completed completed && completed.Outputs.TryGetValue("Result", out var value) ? (string?)value : null;

    public static void ShouldAgree(OneXResult oneX, DriveResult machine)
    {
        Steps(machine.Events).Should().Equal(Steps(oneX));
        Log(machine.Events).Should().Equal(Log(oneX));
        if (oneX.Failure is { } failure)
        {
            var failed = machine.Outcome.Should().BeOfType<Failed>().Subject;
            var node = failure.Should().BeOfType<WorkflowNodeExecutionException>().Subject;
            failed.Failure.Message.Should().Be(node.Message);
            failed.Failure.NodeId.Should().Be(node.NodeId);
            failed.Failure.Code.Should().Be(WorkflowFailureCoding.OfNode(node).Code);
        }
        else
        {
            machine.Outcome.Should().BeOfType<Completed>();
            Result(machine.Outcome).Should().Be(Result(oneX));
        }
    }
}
