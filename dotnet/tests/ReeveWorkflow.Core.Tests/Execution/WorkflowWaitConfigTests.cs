using AwesomeAssertions;
using ReeveWorkflow.Core.Execution;
using Xunit;

namespace ReeveWorkflow.Core.Tests.Execution;

public sealed class WorkflowWaitConfigTests
{
    [Theory]
    [InlineData("", "k", "Input")]
    [InlineData(" ", "k", "Input")]
    [InlineData("Predicate", "", "Keys")]
    [InlineData("Predicate", "  ", "Keys")]
    public void A_predicate_config_with_an_empty_input_or_a_blank_key_throws(string input, string key, string parameter)
    {
        var build = () => new WorkflowPredicateWaitConfig(input, [key], null);

        build.Should().Throw<ArgumentException>().Which.ParamName.Should().Be(parameter);
    }
}
