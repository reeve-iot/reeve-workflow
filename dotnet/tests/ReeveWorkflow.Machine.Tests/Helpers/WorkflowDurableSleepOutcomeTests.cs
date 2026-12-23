using ReeveWorkflow.Machine;
using System.Text.Json;
using AwesomeAssertions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace ReeveWorkflow.Machine.Tests.Helpers;

public sealed class WorkflowDurableSleepOutcomeTests
{
    private static readonly JsonSerializerOptions Json = WorkflowGraphHelpers.JsonOptions;

    private static readonly DateTimeOffset Parked = new(2026, 9, 17, 8, 0, 0, TimeSpan.Zero);

    private static string SleepConfig(long durationMs) =>
        JsonSerializer.Serialize(new WorkflowSleepConfig(durationMs, Parked.AddMilliseconds(durationMs)), Json);

    [Fact]
    public void AResumedSleepReportsExactlyWhatASleepInThisProcessReports()
    {
        var outputs = WorkflowDurableSleep.ResumedOutputs(
            WorkflowDurableSleep.OutcomeJson(SleepConfig(600_000), Parked, Parked.AddMinutes(10)));

        outputs.Should().BeEquivalentTo(new Dictionary<string, object?> { ["Completed"] = true, ["DurationMs"] = 600_000 });
        outputs["DurationMs"].Should().BeOfType<long>("an Int is a long, as the in-memory sleep answers it");
    }

    [Fact]
    public void ASleepWhoseConfigCannotBeReadStillReportsTheLengthItWasParkedFor()
    {
        var outputs = WorkflowDurableSleep.ResumedOutputs(
            WorkflowDurableSleep.OutcomeJson("{ not json", Parked, Parked.AddSeconds(90)));

        outputs["DurationMs"].Should().Be(90_000);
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
    public void TheOutcomeOfASleepSaysWhyItWoke()
    {
        using var outcome = JsonDocument.Parse(
            WorkflowDurableSleep.OutcomeJson(SleepConfig(5_000), Parked, Parked.AddSeconds(5)));

        outcome.RootElement.GetProperty("_resumeReason").GetString().Should().Be("sleep");
        outcome.RootElement.GetProperty("durationMs").GetInt64().Should().Be(5_000);
    }
}
