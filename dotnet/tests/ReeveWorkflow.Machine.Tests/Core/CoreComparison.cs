using AwesomeAssertions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.Machine.Tests.Core;

internal static class CoreComparison
{
    public static IReadOnlyList<string> Steps(OneXResult oneX) => MachineHistory.Steps(oneX.Run.Attempts[0]);

    public static IReadOnlyList<string> Steps(IEnumerable<MachineEvent> events) => MachineHistory.Steps(events, 1);

    public static IReadOnlyList<string> Log(OneXResult oneX) => MachineHistory.Log(oneX.Run.Attempts[0]);

    public static IReadOnlyList<string> Log(IEnumerable<MachineEvent> events) => MachineHistory.Log(events, 1);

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
