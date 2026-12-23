using System.Text.Encodings.Web;
using System.Text.Json;
using AwesomeAssertions;
using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class RecordedHistoryTests
{
    private static readonly JsonSerializerOptions Readable = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static TheoryData<string> Families() => [.. RecordedScenarios.Families.Keys];

    [Fact]
    public void The_stored_record_files_are_those_of_the_families() =>
        Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory, "Records"), "*.json").Select(Path.GetFileNameWithoutExtension)
            .Should().BeEquivalentTo(RecordedScenarios.Families.Keys);

    [Theory(Timeout = 120_000)]
    [MemberData(nameof(Families))]
    public async Task Every_scenario_of_a_family_shows_what_its_record_holds_and_no_record_is_missing_or_surplus(string family)
    {
        await using var echo = new MachineAwaitedTests.EchoServer();
        var records = new SortedDictionary<string, MachineRunRecord>(StringComparer.Ordinal);
        foreach (var scenario in RecordedScenarios.Families[family](echo))
            records.Add(scenario.Name, await MachineHarness.RecordAsync(scenario));
        var stored = Path.Combine(AppContext.BaseDirectory, "Records", family + ".json");
        var actual = JsonSerializer.Serialize(records.Values, Readable).ReplaceLineEndings("\n") + "\n";

        var expected = File.Exists(stored) ? await File.ReadAllTextAsync(stored, TestContext.Current.CancellationToken) : "[]";
        Directory.CreateDirectory(Path.GetDirectoryName(stored)!);
        if (actual != expected)
            await File.WriteAllTextAsync(stored + ".actual", actual, TestContext.Current.CancellationToken);

        Differing(expected, records).Should().BeEmpty($"the records of the machine are written to {stored}.actual");
        actual.Should().Be(expected, $"the records of the machine are written to {stored}.actual");
    }

    private static IReadOnlyList<string> Differing(string expected, IReadOnlyDictionary<string, MachineRunRecord> actual)
    {
        var stored = JsonSerializer.Deserialize<List<MachineRunRecord>>(expected, Readable)!.ToDictionary(record => record.Scenario, StringComparer.Ordinal);
        return
        [
            .. stored.Keys.Except(actual.Keys).Select(name => $"a record with no scenario: {name}"),
            .. actual.Keys.Except(stored.Keys).Select(name => $"a scenario with no record: {name}"),
            .. actual.Keys.Intersect(stored.Keys)
                .Where(name => JsonSerializer.Serialize(actual[name], Readable) != JsonSerializer.Serialize(stored[name], Readable))
                .Select(name => $"a scenario that shows something else: {name}"),
        ];
    }
}
