using System.Text.Json;
using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using Xunit;

namespace ReeveWorkflow.Machine.Tests.Helpers;

[CollectionDefinition("LocalTimeZone", DisableParallelization = true)]
public sealed class LocalTimeZoneCollection;

[Collection("LocalTimeZone")]
public sealed class StoredDateTimeWithoutOffsetTests
{
    public static TheoryData<string, int> Zones() => new() { { "Pacific/Kiritimati", 14 }, { "Pacific/Pago_Pago", -11 }, { "UTC", 0 } };

    private static WorkflowTypeVocabulary Vocabulary => WorkflowTypeVocabulary.Builtin;

    private static ClosedPortType Term(string term) => Vocabulary.ClosedTypeOf(PortTerm.Parse(term, PortTermGrammar.Document))!;

    private static JsonElement Json(string text) => JsonElement.Parse(text);

    private static void InZone(string zone, int hours, Action read)
    {
        var before = Environment.GetEnvironmentVariable("TZ");
        try
        {
            Environment.SetEnvironmentVariable("TZ", zone);
            TimeZoneInfo.ClearCachedData();
            TimeZoneInfo.Local.BaseUtcOffset.Should().Be(TimeSpan.FromHours(hours), $"the server must be in {zone} for this test to mean anything");
            read();
        }
        finally
        {
            Environment.SetEnvironmentVariable("TZ", before);
            TimeZoneInfo.ClearCachedData();
        }
    }

    [Theory]
    [MemberData(nameof(Zones))]
    public void A_stored_value_and_a_stored_fire_without_an_offset_are_the_same_instant_in_every_zone(string zone, int hours)
    {
        InZone(zone, hours, () =>
        {
            var type = Term("DateTime");
            type.ToJson(PersistedValueCodec.Read(type, Json("\"2026-01-02T03:04:05\""), "outputs", "n", "at"))!.Value.GetString()
                .Should().Be("2026-01-02T03:04:05+00:00");

            var (_, envelope) = PersistedValueCodec.ReadTriggerEnvelope("{\"firedAt\":\"2026-01-02T03:04:05\"}", _ => null);
            envelope!.FiredAtUtc.Should().Be(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero));
        });
    }
}
