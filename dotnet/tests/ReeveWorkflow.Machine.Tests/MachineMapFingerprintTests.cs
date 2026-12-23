using System.Text;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using ReeveWorkflow.Abstractions;

namespace ReeveWorkflow.Machine.Tests;

public class MachineMapFingerprintTests
{
    private record Reading(string Room);

    private sealed record Measured(string Room, double Degrees) : Reading(Room);

    [JsonPolymorphic]
    [JsonDerivedType(typeof(Door), "door")]
    private record Sensor(string Name);

    private sealed record Door(string Name, bool Open) : Sensor(Name);

    private static string Written<T>(T value)
    {
        var builder = new StringBuilder();
        MachineFingerprint.PortMap(
            builder, new MapValue<T>([new KeyValuePair<string, T>("hall", value)], new Dictionary<string, int> { ["hall"] = 0 }));
        return builder.ToString();
    }

    [Fact]
    public void A_derived_value_in_a_map_of_its_base_type_is_written_by_the_base_type()
    {
        Written<Reading>(new Measured("hall", 21.5)).Should().Be(
            """l1#x119:System.Collections.Generic.KeyValuePair`2[System.String,ReeveWorkflow.Machine.Tests.MachineMapFingerprintTests+Reading]38:{"Key":"hall","Value":{"Room":"hall"}}""");
    }

    [Fact]
    public void A_value_in_a_map_of_a_polymorphic_type_keeps_its_type_discriminator()
    {
        Written<Sensor>(new Door("front", true))
            .Should().Be(
                """l1#x118:System.Collections.Generic.KeyValuePair`2[System.String,ReeveWorkflow.Machine.Tests.MachineMapFingerprintTests+Sensor]66:{"Key":"hall","Value":{"$type":"door","Open":true,"Name":"front"}}""");
    }
}
