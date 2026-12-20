using AwesomeAssertions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.Machine.Tests.Core;

internal static class CoreComparison
{
    public static string? Result(MachineOneXRun oneX) =>
        oneX.NodeOutputs is not null && oneX.NodeOutputs.TryGetValue("c", out var outputs) && outputs.TryGetValue("Out", out var value) ? (string?)value : null;

    public static string? Result(MachineOutcome outcome) =>
        outcome is MachineOutcome.Completed completed && completed.Outputs.TryGetValue("Result", out var value) ? value.GetString() : null;

    public static void ShouldAgree(MachineOneXRun oneX, MachineDriveResult machine)
    {
        machine.Events.Select(machineEvent => machineEvent.Attempt).Distinct().Should().HaveCount(oneX.Attempts.Count);
        foreach (var attempt in oneX.Attempts)
        {
            MachineHistory.Steps(machine.Events, attempt.Number).Should().Equal(MachineHistory.Steps(attempt));
            MachineHistory.Log(machine.Events, attempt.Number).Should().Equal(MachineHistory.Log(attempt));
        }

        if (oneX.Last.Failure is { } failure)
        {
            var failed = machine.Outcome.Should().BeOfType<MachineOutcome.Failed>().Subject;
            var node = failure.Should().BeOfType<WorkflowNodeExecutionException>().Subject;
            failed.Failure.Message.Should().Be(node.Message);
            failed.Failure.NodeId.Should().Be(node.NodeId);
            failed.Failure.Code.Should().Be(WorkflowFailureCoding.OfNode(node).Code);
        }
        else
        {
            machine.Outcome.Should().BeOfType<MachineOutcome.Completed>();
            Result(machine.Outcome).Should().Be(Result(oneX));
        }
    }
}
