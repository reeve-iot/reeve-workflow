using ReeveWorkflow.Machine;
using System.Text.Json;
using AwesomeAssertions;
using Xunit;

namespace ReeveWorkflow.Machine.Tests.Helpers;

public sealed class WorkflowDurableSleepOutcomeTests
{
    [Fact]
    public void AResumedSleepReportsExactlyWhatASleepInThisProcessReports()
    {
        var outputs = WorkflowDurableSleep.ResumedOutputs(WorkflowDurableSleep.OutcomeJson(600_000));

        outputs.Should().BeEquivalentTo(new Dictionary<string, object?> { ["Completed"] = true, ["DurationMs"] = 600_000 });
        outputs["DurationMs"].Should().BeOfType<long>("an Int is a long, as the in-memory sleep answers it");
    }

    [Theory]
    [InlineData("""{"outcome":"satisfied","durationMs":"600000"}""")]
    [InlineData("""{"outcome":"satisfied","durationMs":1.5}""")]
    [InlineData("{ not json")]
    [InlineData("null")]
    [InlineData("[]")]
    public void A_sleep_outcome_whose_duration_does_not_read_as_an_Int_is_refused_rather_than_read_as_zero(string outcomeJson)
    {
        var read = () => WorkflowDurableSleep.ResumedOutputs(outcomeJson);

        read.Should().Throw<JsonException>();
    }

    [Fact]
    public void TheOutcomeOfASleepSaysWhyItWokeAndHowLongItSlept() =>
        WorkflowDurableSleep.OutcomeJson(5_000).Should().Be("""{"outcome":"satisfied","_resumeReason":"sleep","durationMs":5000}""");
}
