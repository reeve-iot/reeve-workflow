using ReeveWorkflow.Machine;
using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;

namespace ReeveWorkflow.Machine.Tests.Helpers;

public sealed class TryCatchRulesTests
{
    private static SubCanvasError Error(string message) => new(message, "InvalidOperationException", "node", "block");

    private static SubCanvasRethrowException Rethrow(string message) => new(message);

    private static string[] Parts(TryCatchVerdict verdict) =>
        [.. ((TryCatchVerdict.Unhandled)verdict).Parts.Select(part => part.Message)];

    [Fact]
    public void A_try_that_completes_is_not_caught_and_a_try_that_failed_and_was_handled_is_caught()
    {
        TryCatchRules.Decide(default).Should().Be(new TryCatchVerdict.Completed(false, ""));
        TryCatchRules.Decide(new TryCatchFacts(Error("try boom"), null, null, null, null)).Should().Be(new TryCatchVerdict.Completed(true, "try boom"));
    }

    [Fact]
    public void A_failed_Finally_after_a_completed_Try_is_the_only_part_and_a_rethrow_of_Finally_alone_leaves_as_it_is()
    {
        Parts(TryCatchRules.Decide(new TryCatchFacts(null, null, null, Error("finally boom"), null))).Should().Equal("finally boom");
        var rethrow = Rethrow("finally rethrow");
        TryCatchRules.Decide(new TryCatchFacts(null, null, null, null, rethrow)).Should().BeEquivalentTo(new TryCatchVerdict.Rethrow(rethrow));
    }

    [Fact]
    public void The_original_error_comes_first_and_a_Catch_rethrow_leaves_alone_only_when_Finally_succeeded()
    {
        Parts(TryCatchRules.Decide(new TryCatchFacts(Error("try"), Error("catch"), null, Error("finally"), null))).Should().Equal("try", "catch", "finally");
        Parts(TryCatchRules.Decide(new TryCatchFacts(Error("try"), null, null, null, Rethrow("finally rethrow")))).Should().Equal("try", "finally rethrow");
        var rethrow = Rethrow("catch rethrow");
        TryCatchRules.Decide(new TryCatchFacts(Error("try"), null, rethrow, null, null)).Should().BeEquivalentTo(new TryCatchVerdict.Rethrow(rethrow));
        Parts(TryCatchRules.Decide(new TryCatchFacts(Error("try"), null, rethrow, Error("finally"), null))).Should().Equal("try", "finally");
    }

    [Fact]
    public void The_Catch_input_is_the_node_input_with_the_six_fields_of_the_error()
    {
        var inputs = new Dictionary<string, object?> { ["Code"] = "overwritten", ["Other"] = 1 };

        var catchInputs = TryCatchRules.CatchInputs(inputs, new SubCanvasError("m", "T", null, null, "c", "k"));

        catchInputs.Should().BeEquivalentTo(new Dictionary<string, object?>
        {
            ["Other"] = 1, ["Code"] = "c", ["Category"] = "k", ["Message"] = "m", ["ExceptionType"] = "T", ["FailedNodeId"] = null, ["FailedBlockTypeId"] = null,
        });
    }
}
