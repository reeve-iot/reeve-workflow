using AwesomeAssertions;
using ReeveWorkflow.Core.Execution;
using Xunit;

namespace ReeveWorkflow.Core.Tests.Execution;

public sealed class LogEntryCutTests
{
    [Fact]
    public void A_message_is_cut_one_character_past_the_column_and_kept_at_the_column_itself()
    {
        var fits = new string('m', 4000);

        WorkflowLogEntryRules.Cut(fits).Should().Be(fits);
        WorkflowLogEntryRules.Cut(fits + "n").Should().Be(fits);
    }
}
