using System.Collections;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using Xunit;

namespace ReeveWorkflow.Core.Tests;

public sealed class ValueTypeRegistrationTests
{
    private static readonly PortTerm Reading = PortTerm.Atom("Reading");

    [Fact]
    public void A_value_type_atom_registered_with_For_has_its_collection_map_and_nullable_forms()
    {
        var vocabulary = new WorkflowTypeRegistry([WorkflowTypeRecord.For<ReadingValue>("Reading")]).Current;

        vocabulary.ClrTypeOf(PortTerm.CollectionOf(Reading)).Should().Be<IReadOnlyList<ReadingValue>>();
        vocabulary.ClrTypeOf(PortTerm.MapOf(Reading)).Should().Be<IReadOnlyDictionary<string, ReadingValue>>();
        vocabulary.ClrTypeOf(PortTerm.Atom("Reading", isNullable: true)).Should().Be<ReadingValue?>();
        vocabulary.ClrTypeOf(PortTerm.CollectionOf(PortTerm.CollectionOf(Reading))).Should().Be<IReadOnlyList<IReadOnlyList<ReadingValue>>>();
    }

    [Fact]
    public void A_value_type_atom_registered_with_For_builds_its_lists_and_maps()
    {
        var vocabulary = new WorkflowTypeRegistry([WorkflowTypeRecord.For<ReadingValue>("Reading")]).Current;
        var list = vocabulary.ClosedTypeOf(PortTerm.CollectionOf(Reading))!;
        var map = vocabulary.ClosedTypeOf(PortTerm.MapOf(Reading))!;

        list.CreateList([new ReadingValue(1), new ReadingValue(2)]).Should().BeAssignableTo<IReadOnlyList<ReadingValue>>()
            .Which.Should().Equal(new ReadingValue(1), new ReadingValue(2));
        var built = map.CreateMap([new("kitchen", new ReadingValue(3))]);
        built.Should().BeAssignableTo<IReadOnlyDictionary<string, ReadingValue>>()
            .Which["kitchen"].Should().Be(new ReadingValue(3));
        PortMaps.TryEntries(built, map.ValueType!, out var entries).Should().BeTrue();
        entries!.Select(e => (e.Key, e.Value)).Should().Equal(("kitchen", (object?)new ReadingValue(3)));
    }

    [Fact]
    public void A_collection_of_a_value_type_atom_is_written_and_read_through_the_atoms_json_metadata()
    {
        var vocabulary = new WorkflowTypeRegistry([WorkflowTypeRecord.For<ReadingValue>("Reading") with { JsonTypeInfo = ReadingJson, Claims = new HashSet<WorkflowCapability> { WorkflowCapability.JsonSerializable } }]).Current;
        var collection = vocabulary.ClosedTypeOf(PortTerm.CollectionOf(Reading))!;
        var info = collection.JsonTypeInfo!;

        var written = JsonSerializer.Serialize(collection.CreateList([new ReadingValue(1.5), new ReadingValue(-2)]), info);
        var read = JsonSerializer.Deserialize(written, info);

        written.Should().Be("""[{"Degrees":1.5},{"Degrees":-2}]""");
        read.Should().BeAssignableTo<IReadOnlyList<ReadingValue>>().Which.Should().Equal(new ReadingValue(1.5), new ReadingValue(-2));
        JsonSerializer.Serialize((object?)null, info).Should().Be("null");
    }

    [Fact]
    public void A_persisted_collection_that_does_not_read_as_its_term_is_refused_by_term()
    {
        var vocabulary = new WorkflowTypeRegistry([WorkflowTypeRecord.For<ReadingValue>("Reading") with { JsonTypeInfo = ReadingJson, Claims = new HashSet<WorkflowCapability> { WorkflowCapability.JsonSerializable } }]).Current;
        var info = vocabulary.ClosedTypeOf(PortTerm.CollectionOf(Reading))!.JsonTypeInfo!;

        var read = () => JsonSerializer.Deserialize("""{"Degrees":1}""", info);

        read.Should().Throw<JsonException>().WithMessage("A persisted value does not read as 'Collection<Reading>'*");
    }

    [Fact]
    public void A_value_type_constructor_registered_with_For_erases_every_argument_to_its_type()
    {
        var vocabulary = new WorkflowTypeRegistry(
            [WorkflowTypeConstructorRecord.For<GaugeValue>("Gauge") with { AllowedArguments = ["Int"] }]).Current;
        var gauge = PortTerm.Constructor("Gauge", PortTerm.Atom("Int"));

        vocabulary.ClrTypeOf(gauge).Should().Be<GaugeValue>();
        vocabulary.ClrTypeOf(PortTerm.CollectionOf(gauge)).Should().Be<IReadOnlyList<GaugeValue>>();
        vocabulary.ClrTypeOf(PortTerm.MapOf(gauge)).Should().Be<IReadOnlyDictionary<string, GaugeValue>>();
    }

    [Fact]
    public void A_map_that_reads_only_as_a_read_only_dictionary_is_read_through_its_value_type()
    {
        var vocabulary = WorkflowTypeVocabulary.Builtin;
        var valueType = vocabulary.ClosedTypeOf(PortTerm.Atom("Int"))!;
        var map = new ReadOnlyOnlyMap(new Dictionary<string, long> { ["a"] = 1, ["b"] = 2 });

        PortMaps.TryEntries(map, valueType, out var entries).Should().BeTrue();
        entries!.Select(e => (e.Key, e.Value)).Should().Equal(("a", (object?)1L), ("b", (object?)2L));
        PortMaps.TryEntries(map, out _).Should().BeFalse("without its value type a read-only dictionary of a value type is not known as a map");
    }

    [Fact]
    public void A_dictionary_of_any_value_type_is_read_as_a_map_without_its_value_type()
    {
        var map = new Dictionary<string, ReadingValue> { ["kitchen"] = new(21) };

        PortMaps.TryEntries(map, out var entries).Should().BeTrue();
        entries!.Select(e => (e.Key, e.Value)).Should().Equal(("kitchen", (object?)new ReadingValue(21)));
    }

    private static JsonTypeInfo ReadingJson { get; } =
        new JsonSerializerOptions { AllowDuplicateProperties = false, TypeInfoResolver = new DefaultJsonTypeInfoResolver() }
            .GetTypeInfo(typeof(ReadingValue));

    private readonly record struct ReadingValue(double Degrees);

    private readonly record struct GaugeValue(double Level);

    private sealed class ReadOnlyOnlyMap(Dictionary<string, long> inner) : IReadOnlyDictionary<string, long>
    {
        public long this[string key] => inner[key];

        public IEnumerable<string> Keys => inner.Keys;

        public IEnumerable<long> Values => inner.Values;

        public int Count => inner.Count;

        public bool ContainsKey(string key) => inner.ContainsKey(key);

        public bool TryGetValue(string key, out long value) => inner.TryGetValue(key, out value);

        public IEnumerator<KeyValuePair<string, long>> GetEnumerator() => inner.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
