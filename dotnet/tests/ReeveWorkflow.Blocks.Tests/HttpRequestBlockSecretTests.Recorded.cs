using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace ReeveWorkflow.Blocks.Tests;

public sealed partial class HttpRequestBlockSecretTests
{
    private const string Cipher = "enc:AAA";
    private const string NameRulePlaintext = "N4MERULE-plaintext-1c9d";

    private static List<(string Key, string? Value)> RecordedHeaders(World world, string inputs = "Headers")
    {
        var step = world.Steps.Should().ContainSingle(s => s.NodeId == "http").Subject;
        var shown = JsonNode.Parse(step.InputsJson!)![inputs]!.AsObject();
        return [.. shown.Select(p => (p.Key, p.Value?.GetValue<string>())).OrderBy(p => p.Key, StringComparer.Ordinal)];
    }

    private static IEnumerable<string> EverythingRecorded(World world) =>
        world.Steps.SelectMany(s => new[] { s.InputsJson, s.OutputsJson, s.ErrorMessage, s.ErrorStackTrace, s.ErrorJson }).OfType<string>()
            .Concat(world.Logs.Select(l => l.Message));

    [Fact]
    public async Task A_recorded_input_shows_a_Protected_and_a_name_rule_entry_as_stars_and_a_reference_as_written()
    {
        var codec = new FakeCodec { [Cipher] = "plain-AAA", ["ref:vault:db#pw"] = "plain-ref", ["ref:vault:db#backup"] = "plain-backup" };
        var world = new World(codec);

        await world.RunAsync(World.Configured(new Dictionary<string, string>
        {
            ["Accept"] = "text/plain",
            ["X-Custom"] = Cipher,
            ["Authorization"] = NameRulePlaintext,
            ["X-Ref"] = "ref:vault:db#pw",
            ["Authorization-Backup"] = "ref:vault:db#backup",
        }));

        RecordedHeaders(world).Should().BeEquivalentTo(new (string, string?)[] {
            ("Accept", "text/plain"),
            ("X-Custom", "***"),
            ("Authorization", "***"),
            ("X-Ref", "ref:vault:db#pw"),
            ("Authorization-Backup", "ref:vault:db#backup") });
        EverythingRecorded(world).Where(text => text.Contains(Cipher, StringComparison.Ordinal) || text.Contains(NameRulePlaintext, StringComparison.Ordinal))
            .Should().BeEmpty("a recorded input holds no ciphertext and no name-rule plaintext");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_node_that_fails_records_its_input_masked_too(bool emitError)
    {
        var codec = new FakeCodec { Failure = new InvalidOperationException("vault down") };
        var world = new World(codec);
        var scenario = World.Configured(
            new Dictionary<string, string> { ["X-Custom"] = Cipher, ["Authorization"] = NameRulePlaintext, ["Accept"] = "a" }, emitError);

        try
        {
            await world.RunAsync(scenario);
        }
        catch (MachineRunFailedException)
        {
            emitError.Should().BeFalse("only a node with no error policy throws");
        }

        RecordedHeaders(world).Should().BeEquivalentTo(new (string, string?)[] {("X-Custom", "***"), ("Authorization", "***"), ("Accept", "a") });
        EverythingRecorded(world).Where(text => text.Contains(Cipher, StringComparison.Ordinal) || text.Contains(NameRulePlaintext, StringComparison.Ordinal))
            .Should().BeEmpty();
    }

    [Fact]
    public async Task A_Protected_entry_that_arrived_by_a_wire_is_recorded_as_stars()
    {
        var world = new World(new FakeCodec { [Cipher] = "plain-AAA" });

        await world.RunAsync(World.Wired(new Dictionary<string, string> { ["X-Custom"] = Cipher, ["Accept"] = "a" }));

        RecordedHeaders(world).Should().BeEquivalentTo(new (string, string?)[] {("X-Custom", "***"), ("Accept", "a") });
    }

    [Fact]
    public async Task A_key_holding_a_colon_shows_nothing_after_it_whether_the_name_rule_matches_or_not()
    {
        var world = new World(new FakeCodec());

        await world.RunAsync(World.Wired(
            new Dictionary<string, string> { ["X-Note: Bearer abc"] = "v", ["Authorization: Bearer xyz"] = "", ["Accept"] = "a" }, emitError: true));

        RecordedHeaders(world).Should().BeEquivalentTo(new (string, string?)[] {("X-Note:***", "v"), ("Authorization:***", "***"), ("Accept", "a") });
        world.Steps.Where(s => s.NodeId == "http").SelectMany(s => new[] { s.InputsJson, s.OutputsJson, s.ErrorMessage, s.ErrorStackTrace, s.ErrorJson }).OfType<string>()
            .Should().NotContain(text => text.Contains("Bearer", StringComparison.Ordinal), "the source node's own outputs are the test fixture's");
    }

    [Fact]
    public async Task With_no_codec_a_name_rule_entry_is_still_stars_and_nothing_else_is_taken_for_a_ciphertext()
    {
        var world = new World(codec: null);

        await world.RunAsync(World.Configured(new Dictionary<string, string> { ["X-Custom"] = Cipher, ["Authorization"] = NameRulePlaintext }));

        RecordedHeaders(world).Should().BeEquivalentTo(new (string, string?)[] {("X-Custom", Cipher), ("Authorization", "***") });
    }

    [Fact]
    public async Task An_input_that_does_not_declare_SecretValues_is_masked_by_the_name_rule_only()
    {
        var world = new World(new FakeCodec());
        world.Probe = (_, _) => Task.CompletedTask;

        await world.RunProbeAsync(
            new Dictionary<string, string> { ["X-Custom"] = Cipher, ["Authorization"] = NameRulePlaintext, ["Accept"] = "a" },
            other: new Dictionary<string, string> { ["X-Custom"] = Cipher, ["Authorization"] = NameRulePlaintext, ["Accept: x"] = "b" });

        RecordedHeaders(world).Should().BeEquivalentTo(new (string, string?)[] {("X-Custom", "***"), ("Authorization", "***"), ("Accept", "a") });
        RecordedHeaders(world, "Other").Should().BeEquivalentTo(new (string, string?)[] {("X-Custom", Cipher), ("Authorization", "***"), ("Accept: x", "b") });
    }

    [Fact]
    public void A_passthrough_of_a_secret_capable_input_is_refused_at_compile_and_one_of_another_input_is_not()
    {
        var world = new World(new FakeCodec());
        var scenario = World.Configured(new Dictionary<string, string> { ["X-Custom"] = Cipher });

        world.Diagnose(scenario, "Headers").Should().ContainSingle(d => d.RuleId == "secret-input-passthrough")
            .Which.NodeId.Should().Be("http");
        world.Diagnose(scenario, "Url").Should().NotContain(d => d.RuleId == "secret-input-passthrough");
    }
}
