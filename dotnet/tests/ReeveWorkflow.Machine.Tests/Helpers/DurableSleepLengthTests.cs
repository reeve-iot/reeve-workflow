using AwesomeAssertions;
using Xunit;

namespace ReeveWorkflow.Machine.Tests.Helpers;

public sealed class DurableSleepLengthTests
{
    [Fact]
    public void The_durable_sleep_refuses_text_instead_of_parsing_it()
    {
        var read = () => MachineRunValues.ResolveSleepDurationMs(new Dictionary<string, object?> { ["DurationMs"] = "7" });
        read.Should().Throw<ArgumentException>().WithMessage("DurationMs must be an integer.");
    }

    [Theory]
    [InlineData(3_000_000_000L)]
    [InlineData(long.MaxValue)]
    public void The_durable_sleep_keeps_the_long_it_is_given(long milliseconds) =>
        MachineRunValues.ResolveSleepDurationMs(new Dictionary<string, object?> { ["DurationMs"] = milliseconds })
            .Should().Be(milliseconds);

    [Fact]
    public void A_sleep_no_clock_can_name_is_an_overflow()
    {
        var act = () => MachineRunValues.SleepEnd(DateTimeOffset.UtcNow, long.MaxValue);

        act.Should().Throw<OverflowException>();
    }
}
