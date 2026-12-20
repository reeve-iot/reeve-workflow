using AwesomeAssertions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineCanonicalTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static MachineEvent Failed(string message, string? stackTrace) => new NodeFinished(
        Now, 1, MachineNodePath.Of("n"), "Count", WorkflowExecutionStepStatus.Failed, Now, Now, 0, null, null,
        new MachineNodeError(message, stackTrace, """{"message":"boom"}"""));

    [Fact]
    public void Two_runs_that_differ_only_in_the_stack_trace_compare_equal()
    {
        var continuous = MachineCanonical.Events([Failed("boom", "at CountBlock.cs:line 37")]);
        var resumed = MachineCanonical.Events([Failed("boom", "at CountBlock.cs:line 34")]);

        resumed.Should().Equal(continuous);
    }

    [Fact]
    public void A_different_message_is_still_a_difference()
    {
        var continuous = MachineCanonical.Events([Failed("boom", "at CountBlock.cs:line 37")]);
        var resumed = MachineCanonical.Events([Failed("bang", "at CountBlock.cs:line 37")]);

        resumed.Should().NotEqual(continuous);
    }
}
