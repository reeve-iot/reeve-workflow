using System.Text;
using AwesomeAssertions;

namespace ReeveWorkflow.Machine.Tests;

public class RunImageUpgradeTests
{
    private const string Head =
        """{"format":"reeve.run-image/1","executionId":"33333333-3333-3333-3333-333333333333","userId":"55555555-5555-5555-5555-555555555555","workflowId":"11111111-1111-1111-1111-111111111111","rootVersionId":"22222222-2222-2222-2222-222222222222","pinnedVersions":[],"programFingerprint":"fingerprint","parameters":{},"trigger":null,"startChain":[],"clock":{"startedAt":"2026-12-17T09:15:00+00:00","deadline":null,"attempt":1,"segmentFirstAttempt":1},"ip":1,"frames":[],"handlers":[],"liveValues":[],"skipped":[],"pending":{"kind":"waiting","node":[{"node":"b"}],"spec":""";

    private const string Tail =
        ""","observedJson":"{\u0022In\u0022:\u0022x\u0022}"},"leafStates":[],"run":{"timeoutSeconds":null,"maxAttempts":1,"initialDelayMs":0,"backoff":"Fixed"},"noted":[],"ending":null,"restart":null}""";

    private const string Since = ""","since":"2026-12-17T09:15:00+00:00" """;

    public static TheoryData<string, string> Waits() => new()
    {
        { """{"kind":"trigger","keys":["door"],"check":null,"timeout":null,"hostJson":null}""", "null" },
        { """{"kind":"trigger","keys":["level"],"check":{"input":"Condition"},"timeout":"00:05:00","hostJson":"{\u0022a\u0022:1}"}""", "null" },
        { """{"kind":"until","time":"2026-12-17T11:15:00+00:00","durationMs":7200000,"hostJson":null}""", "null" },
        { """{"kind":"recheck","interval":"00:00:10","check":{"input":"Condition"},"keys":["a"],"timeout":"01:00:00","hostJson":null}""", "\"2026-12-17T09:15:30+00:00\"" },
        { """{"kind":"sleep","time":"2026-12-17T09:15:05+00:00","durationMs":5000,"outputsJson":"{\u0022Completed\u0022:true,\u0022DurationMs\u0022:5000}","hostJson":null}""", "null" },
    };

    private static string Stored(string spec, string nextCheck) => $"{Head}{spec}{Since.TrimEnd()},\"nextCheck\":{nextCheck}{Tail}";

    [Theory]
    [MemberData(nameof(Waits))]
    public void An_image_of_the_first_format_reads_and_is_written_in_the_current_one(string spec, string nextCheck)
    {
        var stored = Stored(spec, nextCheck);

        var read = RunImageSerializer.Deserialize(stored);
        var written = Encoding.UTF8.GetString(RunImageSerializer.Serialize(read).Utf8Json);

        read.Format.Should().Be(RunImage.FormatTag);
        written.Should().Be($"{Head}{spec}{Since.TrimEnd()}{Tail}".Replace("reeve.run-image/1", "reeve.run-image/2"));
        RunImageSerializer.Deserialize(written).Pending.Should().Be(read.Pending);
    }

    [Theory]
    [MemberData(nameof(Waits))]
    public void An_image_of_the_current_format_that_holds_a_next_check_is_refused(string spec, string nextCheck)
    {
        var stored = Stored(spec, nextCheck).Replace("reeve.run-image/1", "reeve.run-image/2");

        var refused = () => RunImageSerializer.Deserialize(stored);

        refused.Should().Throw<RunImageException>().Which.Code.Should().Be(RunImageRules.FormatUnknown);
    }

    [Theory]
    [InlineData("\"since\":", "\"since\":\"2026-12-17T09:15:00+00:00\",\"since\":")]
    [InlineData("\"keys\":", "\"keys\":[],\"keys\":")]
    public void A_wait_of_the_first_format_that_holds_a_member_twice_is_refused(string member, string twice)
    {
        var stored = Stored("""{"kind":"trigger","keys":["door"],"check":null,"timeout":null,"hostJson":null}""", "null").Replace(member, twice);

        var refused = () => RunImageSerializer.Deserialize(stored);

        refused.Should().Throw<RunImageException>().Which.Code.Should().Be(RunImageRules.FormatUnknown);
    }

    [Fact]
    public void An_image_of_the_first_format_with_a_deeply_nested_parameter_reads()
    {
        var nested = $"{new string('[', 100)}{new string(']', 100)}";
        var stored = Stored("""{"kind":"trigger","keys":["door"],"check":null,"timeout":null,"hostJson":null}""", "null")
            .Replace("\"parameters\":{}", $"\"parameters\":{{\"deep\":{nested}}}");

        var read = RunImageSerializer.Deserialize(stored);

        read.Parameters["deep"].GetRawText().Should().Be(nested);
    }

    [Theory]
    [InlineData("\"format\":\"reeve.run-image/1\",\"format\":\"reeve.run-image/1\"")]
    [InlineData("\"format\":\"reeve.run-image/1\",\"ip\":1")]
    [InlineData("\"format\":\"reeve.run-image/1\",\"unknown\":1")]
    [InlineData("\"format\":\"reeve.run-image/1\",\"pending\":{}")]
    public void An_image_of_the_first_format_is_read_as_strictly_as_the_current_one(string start)
    {
        var stored = Stored("""{"kind":"trigger","keys":["door"],"check":null,"timeout":null,"hostJson":null}""", "null")
            .Replace("\"format\":\"reeve.run-image/1\"", start);

        var refused = () => RunImageSerializer.Deserialize(stored);

        refused.Should().Throw<RunImageException>().Which.Code.Should().Be(RunImageRules.FormatUnknown);
    }
}
