using AwesomeAssertions;
using ReeveWorkflow.Core.Execution;
using Xunit;

namespace ReeveWorkflow.Core.Tests.Execution;

public sealed class RunTimeValueReadingTests
{
    [Fact]
    public void The_reader_accepts_bound_Int_values_and_refuses_text_and_other_numeric_types()
    {
        RunTimeValueReading.TryInt(7L, out var integer).Should().BeTrue();
        integer.Should().Be(7L);
        RunTimeValueReading.TryInt(7, out _).Should().BeFalse();
        RunTimeValueReading.TryInt(7.0, out _).Should().BeFalse();
    }
}
