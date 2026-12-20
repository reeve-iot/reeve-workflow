using System.Text.Json;
using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Machine.Tests.Support;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;
using static ReeveWorkflow.Machine.Tests.Support.MachineFixtures;
using static ReeveWorkflow.Machine.Tests.Support.RunImageFixtures;

namespace ReeveWorkflow.Machine.Tests;

internal sealed record HostReading(double Value, string Unit);

[System.Text.Json.Serialization.JsonSerializable(typeof(HostReading))]
internal sealed partial class HostReadingContext : System.Text.Json.Serialization.JsonSerializerContext;

internal static class HostReadingJson
{
    public static System.Text.Json.Serialization.Metadata.JsonTypeInfo<HostReading> Info { get; } =
        new HostReadingContext(new JsonSerializerOptions { AllowDuplicateProperties = false }).HostReading;
}

public class RunImageValuesTests
{
    public static TheoryData<string, Func<ClosedPortType, object?>> PortValues => new()
    {
        { "Int", _ => 42L },
        { "Number", _ => 1.5 },
        { "Number", _ => 3.0 },
        { "String", _ => "héllo \"quoted\" \\ \n" },
        { "Boolean", _ => true },
        { "DateTime", _ => new DateTimeOffset(2026, 12, 17, 10, 30, 0, TimeSpan.FromHours(2)) },
        { "Json", _ => Json("""{"a":[1,2.5,{"b":null}],"c":"d"}""") },
        { "Int?", _ => 7L },
        { "Int?", _ => null },
        { "String?", _ => null },
        { "Collection<Int>", type => type.CreateList([1L, 2L, 3L]) },
        { "Collection<String>", type => type.CreateList(["a", "b"]) },
        { "Collection<Number>", type => type.CreateList([1.5, 2.0]) },
        { "Collection<Int?>", type => type.CreateList([1L, null]) },
        { "Collection<DateTime>", type => type.CreateList([new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero)]) },
        { "Collection<Collection<Int>>", type => type.CreateList([type.ElementType!.CreateList([1L]), type.ElementType.CreateList([])]) },
        { "Map<String,Int>", type => type.CreateMap([new("x", 1L), new("y", 2L)]) },
        { "Map<String,Boolean>", type => type.CreateMap([new("on", true)]) },
        { "Map<String,Collection<Number>>", type => type.CreateMap([new("k", type.ValueType!.CreateList([0.5]))]) },
    };

    [Theory]
    [MemberData(nameof(PortValues))]
    public void A_value_written_to_an_image_reads_back_in_a_fresh_reader_equal_to_the_value_the_run_held(
        string term, Func<ClosedPortType, object?> make)
    {
        var program = CompileTyped(term).Lower();
        var type = OutputType(program, "t", "Out");
        var original = make(type);

        var canonical = RunImageValues.Canonicalize(program, Path("t"), new Dictionary<string, object?> { ["Out"] = original });
        var image = ImageOf(program, null, RunImageLiveValue.Of(Path("t"), "Out", canonical.Json["Out"]));
        var bytes = RunImageSerializer.Serialize(image).Utf8Json;

        var freshProgram = CompileTyped(term).Lower();
        var resumed = RunImageValues.ReadLiveValues(RunImageSerializer.Deserialize(bytes), freshProgram);

        var read = resumed[new MachineValueKey(Path("t"), "Out")];
        Rendered(type, read).Should().Be(Rendered(type, canonical.Values["Out"]));
        Rendered(type, read).Should().Be(Rendered(type, original));
        if (original is not System.Collections.IEnumerable and not JsonElement)
            read.Should().Be(original);
    }

    [Theory]
    [MemberData(nameof(PortValues))]
    public void Writing_the_value_a_run_holds_again_gives_the_json_the_image_holds(string term, Func<ClosedPortType, object?> make)
    {
        var program = CompileTyped(term).Lower();
        var type = OutputType(program, "t", "Out");
        var first = RunImageValues.Canonicalize(program, Path("t"), new Dictionary<string, object?> { ["Out"] = make(type) });

        var second = RunImageValues.Canonicalize(program, Path("t"), first.Values);

        second.Json["Out"].GetRawText().Should().Be(first.Json["Out"].GetRawText());
    }

    [Fact]
    public void A_host_registered_atom_round_trips_through_the_image()
    {
        var options = new CompilationOptions
        {
            TypeRegistry = new WorkflowTypeRegistry(
            [
                new WorkflowTypeRecord("Reading", typeof(HostReading))
                {
                    JsonTypeInfo = HostReadingJson.Info,
                    Claims = new HashSet<WorkflowCapability> { WorkflowCapability.JsonSerializable },
                },
            ]),
        };
        var program = CompileTyped("Reading", options).Lower();
        var reading = new HostReading(21.5, "C");

        var canonical = RunImageValues.Canonicalize(program, Path("t"), new Dictionary<string, object?> { ["Out"] = reading });
        var image = ImageOf(program, null, RunImageLiveValue.Of(Path("t"), "Out", canonical.Json["Out"]));
        var resumed = RunImageValues.ReadLiveValues(
            RunImageSerializer.Deserialize(RunImageSerializer.Serialize(image).Utf8Json), CompileTyped("Reading", options).Lower());

        resumed[new MachineValueKey(Path("t"), "Out")].Should().Be(reading);
        canonical.Values["Out"].Should().Be(reading);
    }

    [Fact]
    public void A_whole_number_written_to_a_number_port_comes_back_as_the_double_a_resumed_run_reads()
    {
        var program = CompileTyped("Number").Lower();

        var canonical = RunImageValues.Canonicalize(program, Path("t"), new Dictionary<string, object?> { ["Out"] = 3 });
        var image = ImageOf(program, null, RunImageLiveValue.Of(Path("t"), "Out", canonical.Json["Out"]));
        var resumed = RunImageValues.ReadLiveValues(RunImageSerializer.Deserialize(RunImageSerializer.Serialize(image).Utf8Json), program);

        canonical.Values["Out"].Should().BeOfType<double>().Which.Should().Be(3.0);
        resumed[new MachineValueKey(Path("t"), "Out")].Should().BeOfType<double>().Which.Should().Be(3.0);
    }

    [Fact]
    public void A_narrow_integer_written_to_an_int_port_comes_back_as_a_long()
    {
        var program = CompileTyped("Int").Lower();

        var canonical = RunImageValues.Canonicalize(program, Path("t"), new Dictionary<string, object?> { ["Out"] = (short)5 });

        canonical.Values["Out"].Should().BeOfType<long>().Which.Should().Be(5L);
        canonical.Json["Out"].GetRawText().Should().Be("5");
    }

    [Fact]
    public void A_date_time_with_an_offset_comes_back_as_the_instant_the_image_holds()
    {
        var program = CompileTyped("DateTime").Lower();
        var original = new DateTimeOffset(2026, 12, 17, 10, 30, 0, TimeSpan.FromHours(-5));

        var canonical = RunImageValues.Canonicalize(program, Path("t"), new Dictionary<string, object?> { ["Out"] = original });
        var image = ImageOf(program, null, RunImageLiveValue.Of(Path("t"), "Out", canonical.Json["Out"]));
        var resumed = RunImageValues.ReadLiveValues(RunImageSerializer.Deserialize(RunImageSerializer.Serialize(image).Utf8Json), program);

        var held = canonical.Values["Out"].Should().BeOfType<DateTimeOffset>().Subject;
        held.Should().Be(original);
        held.Offset.Should().Be(((DateTimeOffset)resumed[new MachineValueKey(Path("t"), "Out")]!).Offset);
    }

    [Fact]
    public void An_output_the_node_does_not_write_is_dropped_before_the_image_sees_it()
    {
        var program = FixedProgram();

        var canonical = RunImageValues.Canonicalize(program, Path("a"),
            new Dictionary<string, object?> { ["Out"] = "x", ["Stray"] = double.NaN });

        canonical.Json.Keys.Should().Equal("Out");
        canonical.Values.Keys.Should().Equal("Out");
    }

    public static TheoryData<string, Func<object?>> ValuesWithNoCanonicalForm() => new()
    {
        { "Number", () => double.NaN },
        { "Number", () => double.PositiveInfinity },
        { "Number", () => double.NegativeInfinity },
        { "Json", () => { var cycle = new List<object?>(); cycle.Add(cycle); return cycle; } },
        { "Json", () => { var cycle = new Dictionary<string, object?>(); cycle["me"] = cycle; return cycle; } },
        { "Int", () => "not a number" },
        { "Int", () => null },
    };

    [Theory]
    [MemberData(nameof(ValuesWithNoCanonicalForm))]
    public void An_output_with_no_canonical_form_is_refused_as_not_canonical_naming_node_and_port(string term, Func<object?> make)
    {
        var program = CompileTyped(term).Lower();

        var refused = () => RunImageValues.Canonicalize(program, Path("t"), new Dictionary<string, object?> { ["Out"] = make() });

        var exception = refused.Should().Throw<RunImageException>().Which;
        exception.Code.Should().Be("output_not_canonical");
        exception.Node.Should().Be(Path("t"));
        exception.Port.Should().Be("Out");
        exception.Message.Should().Contain("'Out'").And.Contain("'t'");
    }

    [Fact]
    public void A_value_in_a_collection_with_no_canonical_form_is_refused_as_not_canonical()
    {
        var program = CompileTyped("Collection<Int>").Lower();
        var cycle = new List<object?>();
        cycle.Add(cycle);

        var refused = () => RunImageValues.Canonicalize(program, Path("t"), new Dictionary<string, object?> { ["Out"] = new List<object?> { cycle } });

        refused.Should().Throw<RunImageException>().Which.Code.Should().Be(RunImageRules.OutputNotCanonical);
    }

    [Fact]
    public void Canonicalizing_the_outputs_of_a_node_that_is_no_leaf_is_refused()
    {
        var program = FixedProgram();

        var refused = () => RunImageValues.Canonicalize(program, Path("ghost"), new Dictionary<string, object?>());

        refused.Should().Throw<RunImageException>().Which.Code.Should().Be(RunImageRules.LiveValueUnknown);
    }

    [Fact]
    public void Parameters_round_trip_through_the_input_node_of_the_program()
    {
        var program = FixedProgram();

        var canonical = RunImageValues.CanonicalizeParameters(program, new Dictionary<string, object?> { ["Name"] = "Ada" });
        var image = ImageOf(program) with { Parameters = canonical.Json };
        var resumed = RunImageValues.ReadParameters(
            RunImageSerializer.Deserialize(RunImageSerializer.Serialize(image).Utf8Json), FixedProgram());

        canonical.Values["Name"].Should().Be("Ada");
        resumed.Should().Equal(new Dictionary<string, object?> { ["Name"] = "Ada" });
    }

    [Fact]
    public void A_parameter_with_no_canonical_form_is_refused_as_a_constant_not_canonical()
    {
        var program = CompileTyped("Number").Lower();

        var refused = () => RunImageValues.CanonicalizeParameters(program, new Dictionary<string, object?> { ["P"] = double.NaN });

        var exception = refused.Should().Throw<RunImageException>().Which;
        exception.Code.Should().Be("run_image_constant_not_canonical");
        exception.Port.Should().Be("P");
    }

    [Fact]
    public void A_trigger_envelope_with_a_payload_round_trips_with_its_id_and_time()
    {
        var program = FixedProgram();
        var text = OutputType(program, "a", "Out");
        var triggerId = Guid.Parse("44444444-4444-4444-4444-444444444444");
        var fired = new DateTimeOffset(2026, 12, 17, 9, 15, 0, TimeSpan.Zero);
        var envelope = new TriggerEnvelope(fired, new Dictionary<string, object?> { ["Topic"] = "door" })
        {
            Terms = new Dictionary<string, ClosedPortType> { ["Topic"] = text },
        };

        var (trigger, held) = RunImageValues.CanonicalizeTrigger(triggerId, envelope);
        var image = ImageOf(program) with { Trigger = trigger };
        var (readId, readEnvelope) = RunImageValues.ReadTrigger(
            RunImageSerializer.Deserialize(RunImageSerializer.Serialize(image).Utf8Json), WorkflowTypeVocabulary.Builtin);

        trigger!.Terms.Should().Equal(new Dictionary<string, string> { ["Topic"] = "String" });
        readId.Should().Be(triggerId);
        readEnvelope!.FiredAtUtc.Should().Be(fired);
        readEnvelope.Payload.Should().Equal(new Dictionary<string, object?> { ["Topic"] = "door" });
        held!.Payload.Should().Equal(readEnvelope.Payload);
    }

    [Fact]
    public void A_trigger_payload_with_no_canonical_form_is_refused_as_a_constant_not_canonical()
    {
        var number = OutputType(CompileTyped("Number").Lower(), "t", "Out");
        var envelope = new TriggerEnvelope(StartedAt, new Dictionary<string, object?> { ["Level"] = double.NaN })
        {
            Terms = new Dictionary<string, ClosedPortType> { ["Level"] = number },
        };

        var refused = () => RunImageValues.CanonicalizeTrigger(null, envelope);

        refused.Should().Throw<RunImageException>().Which.Code.Should().Be(RunImageRules.ConstantNotCanonical);
    }

    [Fact]
    public void A_run_no_trigger_started_has_no_trigger_in_its_image()
    {
        RunImageValues.CanonicalizeTrigger(null, null).Should().Be((null, null));
        RunImageValues.ReadTrigger(ImageOf(FixedProgram()), WorkflowTypeVocabulary.Builtin).Should().Be((null, null));
    }

    [Fact]
    public void An_image_whose_fingerprint_differs_from_its_program_is_refused()
    {
        var program = FixedProgram();
        var other = Compile(Chain(), digest: "another digest").Lower();
        other.Fingerprint.Should().NotBe(program.Fingerprint);
        var image = ImageOf(other);

        var readers = new Action[]
        {
            () => RunImageValues.Verify(image, program),
            () => RunImageValues.ReadLiveValues(image, program),
            () => RunImageValues.ReadParameters(image, program),
            () => RunImageValues.Trim(image, program),
        };

        foreach (var read in readers)
            read.Should().Throw<RunImageException>().Which.Code.Should().Be("run_image_program_mismatch");
    }

    [Fact]
    public void A_live_value_of_a_node_the_program_does_not_have_is_refused()
    {
        var program = FixedProgram();
        var image = ImageOf(program, null, RunImageLiveValue.Of(Path("ghost"), "Out", Json("\"x\"")));

        var refused = () => RunImageValues.ReadLiveValues(image, program);

        var exception = refused.Should().Throw<RunImageException>().Which;
        exception.Code.Should().Be("run_image_live_value_unknown");
        exception.Node.Should().Be(Path("ghost"));
    }

    [Fact]
    public void A_live_value_of_an_output_the_node_does_not_write_is_refused()
    {
        var program = FixedProgram();
        var image = ImageOf(program, null, RunImageLiveValue.Of(Path("a"), "Nope", Json("\"x\"")));

        var refused = () => RunImageValues.ReadLiveValues(image, program);

        refused.Should().Throw<RunImageException>().Which.Should().Match<RunImageException>(e => e.Code == RunImageRules.LiveValueUnknown && e.Port == "Nope");
    }

    [Fact]
    public void A_live_value_that_is_not_a_value_of_its_port_type_is_refused()
    {
        var program = CompileTyped("Int").Lower();
        var image = ImageOf(program, null, RunImageLiveValue.Of(Path("t"), "Out", Json("\"text\"")));

        var refused = () => RunImageValues.ReadLiveValues(image, program);

        refused.Should().Throw<RunImageException>().Which.Code.Should().Be("run_image_value_unreadable");
    }

    [Fact]
    public void Trimming_keeps_only_the_values_the_program_keeps_at_the_instruction_pointer()
    {
        var program = FixedProgram();
        var ip = program.IndexOf("c");
        program.LiveIn("c").Should().Equal("a.Out", "b.Extra", "b.Out");
        var values = new[] { ("a", "Out"), ("a", "Extra"), ("b", "Out"), ("b", "Extra"), ("c", "Out") }
            .Select(key => RunImageLiveValue.Of(Path(key.Item1), key.Item2, Json($"\"{key.Item1}{key.Item2}\""))).ToArray();
        var image = ImageOf(program, ip, values);

        var trimmed = RunImageValues.Trim(image, program);

        trimmed.LiveValues.Select(v => $"{v.Node.ToMachine()}.{v.Output}").Should().BeEquivalentTo("a.Out", "b.Out", "b.Extra");
        image.LiveValues.Should().HaveCount(5);
    }

    [Fact]
    public void Trimming_at_the_end_keeps_what_the_outputs_read_and_nothing_else()
    {
        var program = FixedProgram();
        var image = ImageOf(program, null,
            RunImageLiveValue.Of(Path("a"), "Out", Json("\"x\"")), RunImageLiveValue.Of(Path("c"), "Extra", Json("\"y\"")));

        var trimmed = RunImageValues.Trim(image, program);

        trimmed.LiveValues.Select(v => $"{v.Node.ToMachine()}.{v.Output}").Should().Equal("c.Extra");
    }

    [Fact]
    public void An_image_at_an_instruction_outside_the_program_is_refused_when_trimmed()
    {
        var program = FixedProgram();

        var refused = () => RunImageValues.Trim(ImageOf(program, program.Instructions.Count), program);

        refused.Should().Throw<RunImageException>().Which.Code.Should().Be("run_image_ip_outside_program");
    }

    [Fact]
    public void A_trigger_payload_serializes_the_same_whatever_the_order_of_the_callers_dictionary()
    {
        var text = OutputType(FixedProgram(), "a", "Out");
        var terms = new Dictionary<string, ClosedPortType> { ["A"] = text, ["B"] = text };
        var forward = new TriggerEnvelope(StartedAt, new Dictionary<string, object?> { ["A"] = "1", ["B"] = "2" }) { Terms = terms };
        var backward = new TriggerEnvelope(StartedAt, new Dictionary<string, object?> { ["B"] = "2", ["A"] = "1" }) { Terms = terms };

        var first = RunImageValues.CanonicalizeTrigger(null, forward).Trigger!;
        var second = RunImageValues.CanonicalizeTrigger(null, backward).Trigger!;

        second.Envelope.GetRawText().Should().Be(first.Envelope.GetRawText());
        second.Terms.Keys.Should().Equal("A", "B");
    }

    [Fact]
    public void A_trigger_term_spelling_the_vocabulary_does_not_resolve_is_refused()
    {
        var image = ImageOf(FixedProgram()) with
        {
            Trigger = new RunImageTrigger(Json("""{"firedAt":"2026-12-17T09:15:00+00:00","payload":{"Topic":"x"}}"""),
                new Dictionary<string, string> { ["Topic"] = "Nope" }),
        };

        var refused = () => RunImageValues.ReadTrigger(image, WorkflowTypeVocabulary.Builtin);

        refused.Should().Throw<RunImageException>().Which.Code.Should().Be("run_image_term_unresolvable");
    }

    [Fact]
    public void A_trigger_payload_key_with_no_term_is_refused()
    {
        var image = ImageOf(FixedProgram()) with
        {
            Trigger = new RunImageTrigger(Json("""{"firedAt":"2026-12-17T09:15:00+00:00","payload":{"Topic":"x"}}"""),
                new Dictionary<string, string>()),
        };

        var refused = () => RunImageValues.ReadTrigger(image, WorkflowTypeVocabulary.Builtin);

        refused.Should().Throw<RunImageException>().Which.Should()
            .Match<RunImageException>(e => e.Code == RunImageRules.TermUnresolvable && e.Port == "Topic");
    }

    [Fact]
    public void A_trigger_payload_that_is_not_a_value_of_its_term_is_refused_as_unreadable()
    {
        var image = ImageOf(FixedProgram()) with
        {
            Trigger = new RunImageTrigger(Json("""{"firedAt":"2026-12-17T09:15:00+00:00","payload":{"Level":"high"}}"""),
                new Dictionary<string, string> { ["Level"] = "Number" }),
        };

        var refused = () => RunImageValues.ReadTrigger(image, WorkflowTypeVocabulary.Builtin);

        refused.Should().Throw<RunImageException>().Which.Code.Should().Be("run_image_value_unreadable");
    }

    [Fact]
    public void A_parameter_the_input_node_does_not_declare_is_refused()
    {
        var program = FixedProgram();
        var image = ImageOf(program) with { Parameters = new Dictionary<string, JsonElement> { ["Stray"] = Json("1") } };

        var refused = () => RunImageValues.ReadParameters(image, program);

        refused.Should().Throw<RunImageException>().Which.Should()
            .Match<RunImageException>(e => e.Code == "run_image_parameter_unknown" && e.Port == "Stray");
    }

    [Fact]
    public void An_image_at_a_negative_instruction_is_refused_when_trimmed()
    {
        var program = FixedProgram();

        var refused = () => RunImageValues.Trim(ImageOf(program, -1), program);

        refused.Should().Throw<RunImageException>().Which.Code.Should().Be(RunImageRules.IpOutsideProgram);
    }

    public static TheoryData<string, Func<object?>> ValuesNotInCanonicalForm() => new()
    {
        { "Collection<Number>", () => new List<object?> { 1, 2.5 } },
        { "Map<String,Int>", () => new Dictionary<string, object?> { ["a"] = 1, ["b"] = 2 } },
        { "DateTime", () => new DateTime(2026, 12, 17, 10, 0, 0, DateTimeKind.Utc) },
    };

    [Theory]
    [MemberData(nameof(ValuesNotInCanonicalForm))]
    public void A_value_not_in_canonical_form_is_returned_in_it_and_equals_what_a_resumed_run_reads(string term, Func<object?> make)
    {
        var program = CompileTyped(term).Lower();
        var type = OutputType(program, "t", "Out");
        var original = make()!;

        var canonical = RunImageValues.Canonicalize(program, Path("t"), new Dictionary<string, object?> { ["Out"] = original });
        var image = ImageOf(program, null, RunImageLiveValue.Of(Path("t"), "Out", canonical.Json["Out"]));
        var resumed = RunImageValues.ReadLiveValues(
            RunImageSerializer.Deserialize(RunImageSerializer.Serialize(image).Utf8Json), CompileTyped(term).Lower())[new MachineValueKey(Path("t"), "Out")]!;

        var held = canonical.Values["Out"]!;
        held.Should().NotBeSameAs(original);
        held.GetType().Should().Be(resumed.GetType()).And.NotBe(original.GetType());
        type.ClrType.IsInstanceOfType(held).Should().BeTrue();
        Rendered(type, held).Should().Be(Rendered(type, resumed));
        if (held is not System.Collections.IEnumerable)
            held.Should().Be(resumed);
    }

    [Fact]
    public void A_port_with_no_closed_type_writes_and_reads_the_json_forms_of_a_run_without_a_term()
    {
        var program = FixedProgram();
        var leaf = program.Instructions.OfType<MachineLeaf>().Single(l => l.Node.NodeId == "a");
        var untyped = new MachineLeaf(leaf.Node, leaf.Compiled with { OutputTypes = new Dictionary<string, ClosedPortType>() }, leaf.Reads, MachineCanvasContext.Root(null), []);
        var instructions = program.Instructions.Select(i => ReferenceEquals(i, leaf) ? untyped : i).ToList();
        var bare = new MachineProgram(program.Versions, instructions, program.Liveness);
        var nested = new Dictionary<string, object?> { ["n"] = 1, ["f"] = 2.5, ["l"] = new List<object?> { "s", true, null } };

        var canonical = RunImageValues.Canonicalize(bare, Path("a"), new Dictionary<string, object?> { ["Out"] = nested });
        var image = ImageOf(bare, null, RunImageLiveValue.Of(Path("a"), "Out", canonical.Json["Out"]));
        var resumed = RunImageValues.ReadLiveValues(RunImageSerializer.Deserialize(RunImageSerializer.Serialize(image).Utf8Json), bare);

        var read = resumed[new MachineValueKey(Path("a"), "Out")].Should().BeAssignableTo<IDictionary<string, object?>>().Subject;
        read["n"].Should().Be(1L);
        read["f"].Should().Be(2.5);
        read["l"].Should().BeAssignableTo<IList<object?>>().Which.Should().Equal("s", true, null);
        canonical.Values["Out"].Should().BeAssignableTo<IDictionary<string, object?>>().Which["n"].Should().Be(1L);
    }

    [Fact]
    public void An_atom_whose_writer_throws_an_unexpected_exception_is_refused_as_not_canonical()
    {
        var options = new CompilationOptions
        {
            TypeRegistry = new WorkflowTypeRegistry(
            [
                new WorkflowTypeRecord("Boom", typeof(HostBoom))
                {
                    JsonTypeInfo = System.Text.Json.Serialization.Metadata.JsonMetadataServices.CreateValueInfo<HostBoom>(
                        new JsonSerializerOptions { AllowDuplicateProperties = false }, new ThrowingConverter()),
                    Claims = new HashSet<WorkflowCapability> { WorkflowCapability.JsonSerializable },
                },
            ]),
        };
        var program = CompileTyped("Boom", options).Lower();

        var refused = () => RunImageValues.Canonicalize(program, Path("t"), new Dictionary<string, object?> { ["Out"] = new HostBoom() });

        refused.Should().Throw<RunImageException>().Which.Code.Should().Be(RunImageRules.OutputNotCanonical);
    }

    [Theory]
    [MemberData(nameof(PortValues))]
    public void A_trigger_payload_of_each_port_type_round_trips_through_the_spelled_term(string term, Func<ClosedPortType, object?> make)
    {
        var program = CompileTyped(term).Lower();
        var type = OutputType(program, "t", "Out");
        var original = make(type);
        var envelope = new TriggerEnvelope(StartedAt, new Dictionary<string, object?> { ["Topic"] = original })
        {
            Terms = new Dictionary<string, ClosedPortType> { ["Topic"] = type },
        };

        var (trigger, held) = RunImageValues.CanonicalizeTrigger(null, envelope);
        var image = ImageOf(program) with { Trigger = trigger };
        var (_, read) = RunImageValues.ReadTrigger(
            RunImageSerializer.Deserialize(RunImageSerializer.Serialize(image).Utf8Json), WorkflowTypeVocabulary.Builtin);

        Rendered(type, read!.Payload["Topic"]).Should().Be(Rendered(type, original));
        Rendered(type, held!.Payload["Topic"]).Should().Be(Rendered(type, read.Payload["Topic"]));
    }

    [Fact]
    public void A_trigger_payload_of_a_host_atom_round_trips_through_the_registrys_vocabulary()
    {
        var registry = new WorkflowTypeRegistry(
        [
            new WorkflowTypeRecord("Reading", typeof(HostReading))
            {
                JsonTypeInfo = HostReadingJson.Info,
                Claims = new HashSet<WorkflowCapability> { WorkflowCapability.JsonSerializable },
            },
        ]);
        var program = CompileTyped("Reading", new CompilationOptions { TypeRegistry = registry }).Lower();
        var type = OutputType(program, "t", "Out");
        var reading = new HostReading(21.5, "C");
        var envelope = new TriggerEnvelope(StartedAt, new Dictionary<string, object?> { ["Topic"] = reading })
        {
            Terms = new Dictionary<string, ClosedPortType> { ["Topic"] = type },
        };

        var image = ImageOf(program) with { Trigger = RunImageValues.CanonicalizeTrigger(null, envelope).Trigger };
        var bytes = RunImageSerializer.Serialize(image).Utf8Json;

        RunImageValues.ReadTrigger(RunImageSerializer.Deserialize(bytes), registry.Current).Envelope!.Payload["Topic"].Should().Be(reading);
        var refused = () => RunImageValues.ReadTrigger(RunImageSerializer.Deserialize(bytes), WorkflowTypeVocabulary.Builtin);
        refused.Should().Throw<RunImageException>().Which.Code.Should().Be(RunImageRules.TermUnresolvable);
    }

    [Fact]
    public void A_term_spelled_for_a_key_the_stored_payload_does_not_hold_is_refused()
    {
        var image = ImageOf(FixedProgram()) with
        {
            Trigger = new RunImageTrigger(Json("""{"firedAt":"2026-12-17T09:15:00+00:00","payload":{"Topic":"x"}}"""),
                new Dictionary<string, string> { ["Topic"] = "String", ["Ghost"] = "String" }),
        };

        var refused = () => RunImageValues.ReadTrigger(image, WorkflowTypeVocabulary.Builtin);

        refused.Should().Throw<RunImageException>().Which.Should()
            .Match<RunImageException>(e => e.Code == RunImageRules.TermUnresolvable && e.Port == "Ghost");
    }
    [Theory]
    [InlineData("""{"triggerId":"not a guid"}""")]
    [InlineData("""{"triggerId":"cccccccc-3333-3333-3333-333333333333","firedAt":"yesterday","payload":{}}""")]
    public void A_trigger_envelope_that_does_not_read_is_refused_when_the_trigger_id_is_asked_for(string envelope)
    {
        var image = ImageOf(FixedProgram()) with
        {
            Trigger = new RunImageTrigger(Json(envelope), new Dictionary<string, string>()),
        };

        var refused = () => RunImageValues.TriggerIdOf(image);

        refused.Should().Throw<RunImageException>().Which.Code.Should().Be(RunImageRules.ValueUnreadable);
    }

    [Fact]
    public void The_trigger_id_is_read_from_the_envelope_without_the_vocabulary_and_a_run_with_no_trigger_has_none()
    {
        var id = Guid.Parse("cccccccc-3333-3333-3333-333333333333");
        var started = RunImageValues.CanonicalizeTrigger(id, new TriggerEnvelope(StartedAt, new Dictionary<string, object?>())).Trigger;
        var image = ImageOf(FixedProgram());

        RunImageValues.TriggerIdOf(image with { Trigger = started }).Should().Be(id);
        RunImageValues.TriggerIdOf(image).Should().BeNull();
    }
}

internal sealed class HostBoom;

internal sealed class ThrowingConverter : System.Text.Json.Serialization.JsonConverter<HostBoom>
{
    public override HostBoom Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => new();

    public override void Write(Utf8JsonWriter writer, HostBoom value, JsonSerializerOptions options) => throw new InvalidCastException("boom");
}