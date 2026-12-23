using AwesomeAssertions;
using ReeveWorkflow.Core.Hosting;
using Xunit;

namespace ReeveWorkflow.Core.Tests.Execution;

public sealed class WorkflowStartDecisionTests
{
    [Theory]
    [InlineData(" ", "no", "code")]
    [InlineData(WorkflowStartRefusalCodes.AdmissionFaulted, "no", "code")]
    [InlineData("host-says-no", " ", "message")]
    public void A_refusal_without_a_code_or_a_message_or_with_the_librarys_code_is_refused(string code, string message, string parameter)
    {
        var refuse = () => WorkflowStartDecision.Refuse(code, message);

        refuse.Should().Throw<ArgumentException>().Which.ParamName.Should().Be(parameter);
    }

    [Fact]
    public void A_refusal_carries_the_hosts_code_and_message_and_is_not_an_admission()
    {
        var refused = WorkflowStartDecision.Refuse("host-says-no", "Not today.");

        (refused.IsAdmitted, refused.Code, refused.Message).Should().Be((false, "host-says-no", "Not today."));
        WorkflowStartDecision.Admit.IsAdmitted.Should().BeTrue();
    }
}
