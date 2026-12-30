using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReeveWorkflow.Machine.Tests.Support;
using static ReeveWorkflow.Machine.Tests.Support.MachineFixtures;
using static ReeveWorkflow.Machine.Tests.Support.RunImageFixtures;

namespace ReeveWorkflow.Machine.Tests;

public class RunImageSerializerTests
{
    private static RunImage FullImage(MachineProgram program)
    {
        var path = RunImageNodePath.Of(MachineNodePath.Of(new MachineNodeSegment("loop", null), new MachineNodeSegment("body", "Body")));
        return ImageOf(program, 1, RunImageLiveValue.Of(Path("a"), "Out", Json("\"x\""))) with
        {
            Parameters = new Dictionary<string, JsonElement> { ["Name"] = Json("\"Ada\"") },
            Trigger = new RunImageTrigger(
                Json("""{"triggerId":"44444444-4444-4444-4444-444444444444","firedAt":"2026-12-17T09:15:00+00:00","payload":{"Topic":"door"}}"""),
                new Dictionary<string, string> { ["Topic"] = "String" }),
            Clock = new RunImageClock(StartedAt, StartedAt.AddHours(1), 2, 1),
            Frames =
            [
                new RunImageLoopFrame(path, 3, Json("0.30000000000000004"),
                    new Dictionary<string, IReadOnlyList<JsonElement>> { ["Squares"] = [Json("1"), Json("null"), Json("{\"k\":[true]}")] }),
                new RunImageRegionFrame(RunImageNodePath.Of(Path("region")), StartedAt.AddMinutes(10), StartedAt.AddMinutes(30), 1, StartedAt.AddMinutes(11)),
            ],
            Handlers = [new RunImageHandler(RunImageNodePath.Of(Path("try")), RunImageHandlerPhase.Finally, new RunImageCaughtError("block-failed", null, "boom", "InvalidOperationException", "t", "count"), new RunImageCatchRethrew("passed up", "r", "Rethrow"))],
            Skipped = [RunImageNodePath.Of(Path("b"))],
            Pending = new RunImageStarted(RunImageNodePath.Of(Path("b")), StartedAt.AddSeconds(5)),
            LeafStates = [new RunImageLeafState(RunImageNodePath.Of(Path("b")), 2, StartedAt.AddSeconds(30), StartedAt.AddMinutes(2), StartedAt.AddSeconds(1))],
        };
    }

    [Fact]
    public void Every_field_of_an_image_round_trips()
    {
        var program = FixedProgram();
        var image = FullImage(program);

        var serialized = RunImageSerializer.Serialize(image);
        var read = RunImageSerializer.Deserialize(serialized.Utf8Json);

        RunImageSerializer.Serialize(read).Utf8Json.Should().Equal(serialized.Utf8Json);
        read.Format.Should().Be("reeve.run-image/1");
        read.ExecutionId.Should().Be(image.ExecutionId);
        read.UserId.Should().Be(image.UserId);
        read.UserId.Should().NotBe(Guid.Empty);
        read.WorkflowId.Should().Be(image.WorkflowId);
        read.RootVersionId.Should().Be(image.RootVersionId);
        read.PinnedVersions.Should().Equal(image.PinnedVersions);
        read.ProgramFingerprint.Should().Be(program.Fingerprint);
        read.Parameters["Name"].GetString().Should().Be("Ada");
        read.Trigger!.Envelope.GetProperty("payload").GetProperty("Topic").GetString().Should().Be("door");
        read.Clock.Should().Be(image.Clock);
        read.Ip.Should().Be(1);
        read.LiveValues.Single().Value.GetString().Should().Be("x");
        read.Skipped.Single().ToMachine().Should().Be(Path("b"));
        read.Pending.Should().Be(image.Pending);
        read.Handlers.Should().Equal(image.Handlers);
        read.LeafStates.Should().Equal(image.LeafStates);
        var loop = read.Frames[0].Should().BeOfType<RunImageLoopFrame>().Subject;
        loop.Node.ToMachine().Segments.Should().Equal(new MachineNodeSegment("loop", null), new MachineNodeSegment("body", "Body"));
        loop.Index.Should().Be(3);
        loop.Current!.Value.GetDouble().Should().Be(0.30000000000000004);
        loop.Collected["Squares"].Select(item => item.GetRawText()).Should().Equal("1", "null", "{\"k\":[true]}");
        read.Frames[1].Should().Be(image.Frames[1]);
    }

    public static TheoryData<RunImagePending> PendingKinds() => new()
    {
        new RunImageNotPending(),
        new RunImageStarted(RunImageNodePath.Of(MachineNodePath.Of("b")), StartedAt),
        Waiting(new RunImageWaitTrigger(["door"], null, null)),
        Waiting(new RunImageWaitTrigger(["door", "gate"], null, TimeSpan.FromMinutes(5), """{"a":1}""")),
        Waiting(new RunImageWaitTrigger(["level"], new RunImageWaitCheck("Condition"), TimeSpan.FromMinutes(5))),
        Waiting(new RunImageWaitUntil(StartedAt.AddHours(2), 7_200_000)),
        Waiting(new RunImageWaitUntil(StartedAt.AddHours(2), 7_200_000, """{"host":true}""")),
        Waiting(new RunImageWaitRecheck(TimeSpan.FromSeconds(10), new RunImageWaitCheck("Condition"), [], null), StartedAt),
        Waiting(new RunImageWaitRecheck(TimeSpan.FromSeconds(10), new RunImageWaitCheck("Condition"), ["a", "b"], TimeSpan.FromHours(1)), StartedAt, """{"In":"x"}"""),
        Waiting(new RunImageWaitSleep(StartedAt.AddSeconds(5), 5000, """{"Completed":true,"DurationMs":5000}""")),
        new RunImageRestarting(new RunImageFailure("block-failed", null, "boom", "b", "script", "InvalidOperationException"), StartedAt.AddSeconds(5)),
    };

    private static RunImageWaiting Waiting(RunImageWaitSpec spec, DateTimeOffset? nextCheck = null, string observed = "{}") =>
        new(RunImageNodePath.Of(MachineNodePath.Of("b")), spec, StartedAt, spec is RunImageWaitRecheck ? nextCheck ?? StartedAt : null, observed);

    [Theory]
    [MemberData(nameof(PendingKinds))]
    public void Each_pending_kind_and_each_wait_spec_round_trips(RunImagePending pending)
    {
        var image = ImageOf(FixedProgram()) with { Pending = pending };

        var read = RunImageSerializer.Deserialize(RunImageSerializer.Serialize(image).Utf8Json);

        Encoding.UTF8.GetString(RunImageSerializer.Serialize(read).Utf8Json).Should().Be(Encoding.UTF8.GetString(RunImageSerializer.Serialize(image).Utf8Json));
        read.Pending.GetType().Should().Be(pending.GetType());
    }

    [Fact]
    public void Removing_the_values_leaves_an_image_that_reads_and_holds_no_parameter_trigger_value_or_run_state()
    {
        var image = FullImage(FixedProgram()) with
        {
            Run = RunImageRunPolicy.Once with { MaxAttempts = 2 },
            Restart = new RunImageRestartPoint(0, [], [], [RunImageLiveValue.Of(Path("a"), "Out", Json("\"restart-value\""))], [], null),
            StartChain = [WorkflowId],
            Noted = [new RunImageNote(null, "b", default, "script", 1)],
        };

        var scrubbed = RunImageSerializer.Deserialize(RunImageScrubbing.WithoutValues(RunImageSerializer.Serialize(image).Utf8Json));

        scrubbed.Parameters.Should().BeEmpty();
        scrubbed.Trigger.Should().BeNull();
        scrubbed.LiveValues.Should().BeEmpty();
        scrubbed.Frames.Should().BeEmpty();
        scrubbed.Handlers.Should().BeEmpty();
        scrubbed.Skipped.Should().BeEmpty();
        scrubbed.LeafStates.Should().BeEmpty();
        scrubbed.Noted.Should().BeEmpty();
        scrubbed.Pending.Should().Be(new RunImageNotPending());
        scrubbed.Restart.Should().BeNull();
        scrubbed.ExecutionId.Should().Be(image.ExecutionId);
        scrubbed.RootVersionId.Should().Be(image.RootVersionId);
        scrubbed.StartChain.Should().Equal(image.StartChain);
        scrubbed.PinnedVersions.Should().Equal(image.PinnedVersions);
        scrubbed.ProgramFingerprint.Should().Be(image.ProgramFingerprint);
        scrubbed.Clock.Should().Be(image.Clock);
        scrubbed.Ip.Should().Be(image.Ip);
        scrubbed.Run.Should().Be(image.Run);
    }

    public static TheoryData<RunImageEnding> EndingsWithoutOutputs() => new()
    {
        new RunImageEnding(RunImageEndingKind.Failed, new RunImageFailure("block-failed", null, "boom", "b", "script", "InvalidOperationException")),
        new RunImageEnding(RunImageEndingKind.TimedOut),
        new RunImageEnding(RunImageEndingKind.Cancelled),
    };

    [Theory]
    [MemberData(nameof(EndingsWithoutOutputs))]
    public void A_run_that_did_not_complete_has_the_same_outcome_after_its_values_are_removed(RunImageEnding ending)
    {
        var program = FixedProgram();
        var image = FullImage(program) with { Ending = ending, Run = RunImageRunPolicy.Once with { TimeoutSeconds = 30 } };
        var policy = new MachineBlockPolicy(false, new Dictionary<string, MachineBlockFacts>(), null, 1 << 20, 1 << 10);

        var scrubbed = RunImageSerializer.Deserialize(RunImageScrubbing.WithoutValues(RunImageSerializer.Serialize(image).Utf8Json));

        MachineCore.Decide(program, policy, scrubbed, StartedAt).Should().Be(MachineCore.Decide(program, policy, image, StartedAt));
    }

    [Fact]
    public void Removing_the_values_of_bytes_that_are_not_an_image_is_refused_as_an_unknown_format()
    {
        var remove = () => RunImageScrubbing.WithoutValues("{"u8);

        remove.Should().Throw<RunImageException>().Which.Code.Should().Be(RunImageRules.FormatUnknown);
    }

    [Fact]
    public void The_format_tag_is_the_first_member_of_the_json()
    {
        var text = Encoding.UTF8.GetString(RunImageSerializer.Serialize(ImageOf(FixedProgram())).Utf8Json);

        text.Should().StartWith("{\"format\":\"reeve.run-image/1\"");
    }

    [Fact]
    public void The_same_image_serializes_to_the_same_bytes_every_time()
    {
        var image = FullImage(FixedProgram());

        RunImageSerializer.Serialize(image).Utf8Json.Should().Equal(RunImageSerializer.Serialize(image).Utf8Json);
    }

    [Fact]
    public void Live_values_parameters_and_skipped_nodes_inserted_in_another_order_serialize_to_the_same_bytes()
    {
        var program = FixedProgram();
        RunImageLiveValue[] live =
        [
            RunImageLiveValue.Of(Path("b"), "Out", Json("\"1\"")),
            RunImageLiveValue.Of(Path("a"), "Extra", Json("\"2\"")),
            RunImageLiveValue.Of(Path("a"), "Out", Json("\"3\"")),
            RunImageLiveValue.Of(MachineNodePath.Of(new MachineNodeSegment("a", "Body")), "Out", Json("\"4\"")),
        ];
        var forward = ImageOf(program, null, live) with
        {
            Parameters = new Dictionary<string, JsonElement> { ["x"] = Json("1"), ["y"] = Json("2") },
            Skipped = [RunImageNodePath.Of(Path("a")), RunImageNodePath.Of(Path("b"))],
            LeafStates = [new RunImageLeafState(RunImageNodePath.Of(Path("a")), 1, null, null, null), new RunImageLeafState(RunImageNodePath.Of(Path("b")), 2, null, null, null)],
        };
        var backward = ImageOf(program, null, [.. live.Reverse()]) with
        {
            Parameters = new Dictionary<string, JsonElement> { ["y"] = Json("2"), ["x"] = Json("1") },
            Skipped = [RunImageNodePath.Of(Path("b")), RunImageNodePath.Of(Path("a"))],
            LeafStates = [.. forward.LeafStates.Reverse()],
        };

        RunImageSerializer.Serialize(backward).Utf8Json.Should().Equal(RunImageSerializer.Serialize(forward).Utf8Json);
    }

    [Fact]
    public void An_image_that_holds_a_live_value_twice_is_refused_at_writing()
    {
        var value = RunImageLiveValue.Of(Path("a"), "Out", Json("\"x\""));
        var image = ImageOf(FixedProgram(), null, value, value);

        var refused = () => RunImageSerializer.Serialize(image);

        refused.Should().Throw<RunImageException>().Which.Code.Should().Be("run_image_entry_repeated");
    }

    [Fact]
    public void The_size_is_the_number_of_bytes_and_grows_with_what_the_image_holds_without_any_cap()
    {
        var program = FixedProgram();
        var small = RunImageSerializer.Serialize(ImageOf(program));
        var large = RunImageSerializer.Serialize(ImageOf(program, null,
            RunImageLiveValue.Of(Path("a"), "Out", Json($"\"{new string('x', 4_000_000)}\""))));

        small.SizeInBytes.Should().Be(small.Utf8Json.Length);
        large.SizeInBytes.Should().Be(large.Utf8Json.Length).And.BeGreaterThan(small.SizeInBytes + 4_000_000);
        RunImageSerializer.Deserialize(large.Utf8Json).LiveValues.Single().Value.GetString()!.Length.Should().Be(4_000_000);
    }

    [Fact]
    public void A_value_nested_as_deep_as_a_port_value_may_be_still_round_trips_in_an_image()
    {
        var depth = 60;
        var nested = Json(new string('[', depth) + new string(']', depth));
        var image = ImageOf(FixedProgram(), null, RunImageLiveValue.Of(Path("a"), "Out", nested));

        var read = RunImageSerializer.Deserialize(RunImageSerializer.Serialize(image).Utf8Json);

        read.LiveValues.Single().Value.GetRawText().Should().Be(nested.GetRawText());
    }

    [Fact]
    public void An_unknown_format_tag_is_refused_with_the_format_code_naming_the_tag()
    {
        var json = Encoding.UTF8.GetString(RunImageSerializer.Serialize(ImageOf(FixedProgram())).Utf8Json)
            .Replace("reeve.run-image/1", "reeve.run-image/2");

        var refused = () => RunImageSerializer.Deserialize(json);

        refused.Should().Throw<RunImageException>().Which.Should()
            .Match<RunImageException>(e => e.Code == "run_image_format_unknown" && e.Message.Contains("reeve.run-image/2"));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"format":3}""")]
    [InlineData("""{"executionId":"33333333-3333-3333-3333-333333333333"}""")]
    [InlineData("[1,2]")]
    [InlineData("\"reeve.run-image/1\"")]
    [InlineData("not json")]
    [InlineData("{\"format\":\"reeve.run-image/1\"")]
    [InlineData("")]
    public void A_missing_tag_or_text_that_is_not_an_image_is_refused_with_the_format_code(string json)
    {
        var refused = () => RunImageSerializer.Deserialize(json);

        refused.Should().Throw<RunImageException>().Which.Code.Should().Be("run_image_format_unknown");
    }

    [Fact]
    public void A_tagged_image_with_a_missing_member_is_refused_with_the_format_code()
    {
        var refused = () => RunImageSerializer.Deserialize("""{"format":"reeve.run-image/1","ip":0}""");

        refused.Should().Throw<RunImageException>().Which.Code.Should().Be("run_image_format_unknown");
    }

    [Fact]
    public void An_image_without_its_user_is_refused_with_the_format_code()
    {
        var written = System.Text.Encoding.UTF8.GetString(RunImageSerializer.Serialize(ImageOf(FixedProgram())).Utf8Json);
        var withoutUser = System.Text.RegularExpressions.Regex.Replace(written, "\"userId\":\"[^\"]+\",", "");

        withoutUser.Should().NotBe(written);
        var refused = () => RunImageSerializer.Deserialize(withoutUser);

        refused.Should().Throw<RunImageException>().Which.Code.Should().Be("run_image_format_unknown");
    }

    [Fact]
    public void An_image_tagged_with_another_format_is_not_written()
    {
        var image = ImageOf(FixedProgram()) with { Format = "reeve.run-image/9" };

        var refused = () => RunImageSerializer.Serialize(image);

        refused.Should().Throw<RunImageException>().Which.Code.Should().Be(RunImageRules.FormatUnknown);
    }

    [Fact]
    public void A_node_path_with_no_segment_is_refused_with_the_format_code_when_it_is_used()
    {
        var image = ImageOf(FixedProgram(), null, new RunImageLiveValue(new RunImageNodePath([]), "Out", Json("\"x\"")));

        var refused = () => RunImageSerializer.Serialize(image);

        refused.Should().Throw<RunImageException>().Which.Code.Should().Be(RunImageRules.FormatUnknown);
    }

    private static string Tampered(Action<JsonObject> change)
    {
        var node = JsonNode.Parse(RunImageSerializer.Serialize(FullImage(FixedProgram())).Utf8Json)!.AsObject();
        change(node);
        return node.ToJsonString();
    }

    [Fact]
    public void A_misspelled_member_is_refused_instead_of_read_as_its_default()
    {
        var json = Tampered(root => root["skipped"]![0]![0]!.AsObject().Add("brnch", "x"));

        var refused = () => RunImageSerializer.Deserialize(json);

        refused.Should().Throw<RunImageException>().Which.Code.Should().Be("run_image_format_unknown");
    }

    [Fact]
    public void A_misspelled_wait_timeout_is_refused_instead_of_a_wait_that_never_times_out()
    {
        var image = ImageOf(FixedProgram()) with { Pending = Waiting(new RunImageWaitTrigger(["door"], null, TimeSpan.FromMinutes(5))) };
        var json = Encoding.UTF8.GetString(RunImageSerializer.Serialize(image).Utf8Json).Replace("\"timeout\"", "\"timout\"");

        var refused = () => RunImageSerializer.Deserialize(json);

        refused.Should().Throw<RunImageException>().Which.Code.Should().Be("run_image_format_unknown");
    }

    [Fact]
    public void A_repeated_property_is_refused_instead_of_keeping_the_last_value()
    {
        var json = Encoding.UTF8.GetString(RunImageSerializer.Serialize(ImageOf(FixedProgram())).Utf8Json).Replace("\"ip\":", "\"ip\":0,\"ip\":");

        var refused = () => RunImageSerializer.Deserialize(json);

        refused.Should().Throw<RunImageException>().Which.Code.Should().Be("run_image_format_unknown");
    }

    [Theory]
    [InlineData("liveValues")]
    [InlineData("skipped")]
    [InlineData("leafStates")]
    [InlineData("pinnedVersions")]
    [InlineData("frames")]
    [InlineData("handlers")]
    public void A_null_entry_in_a_list_is_refused_with_the_format_code(string list)
    {
        var json = Tampered(root => root[list]!.AsArray().Add(null));

        var refused = () => RunImageSerializer.Deserialize(json);

        refused.Should().Throw<RunImageException>().Which.Code.Should().Be("run_image_format_unknown");
    }

    [Theory]
    [InlineData("liveValues")]
    [InlineData("skipped")]
    [InlineData("leafStates")]
    [InlineData("pinnedVersions")]
    public void An_entry_read_in_twice_is_refused_with_the_repeated_code(string list)
    {
        var json = Tampered(root => root[list]!.AsArray().Add(root[list]![0]!.DeepClone()));

        var refused = () => RunImageSerializer.Deserialize(json);

        refused.Should().Throw<RunImageException>().Which.Code.Should().Be("run_image_entry_repeated");
    }

    [Fact]
    public void A_node_path_with_no_segment_read_in_is_refused_with_the_format_code()
    {
        var json = Tampered(root => root["skipped"]![0] = new JsonArray());

        var refused = () => RunImageSerializer.Deserialize(json);

        refused.Should().Throw<RunImageException>().Which.Code.Should().Be("run_image_format_unknown");
    }

    [Fact]
    public void An_entry_repeated_in_an_image_is_refused_at_writing_with_the_repeated_code()
    {
        var node = RunImageNodePath.Of(Path("b"));
        var version = new RunImagePinnedVersion(WorkflowId, VersionId);
        var state = new RunImageLeafState(node, 1, null, null, null);
        var image = ImageOf(FixedProgram());
        var repeats = new[]
        {
            image with { Skipped = [node, node] },
            image with { LeafStates = [state, state] },
            image with { PinnedVersions = [version, version] },
        };

        foreach (var repeated in repeats)
        {
            var refused = () => RunImageSerializer.Serialize(repeated);
            refused.Should().Throw<RunImageException>().Which.Code.Should().Be(RunImageRules.EntryRepeated);
        }
    }

    [Fact]
    public void Pinned_versions_given_in_another_order_serialize_to_the_same_bytes()
    {
        var first = new RunImagePinnedVersion(Guid.Parse("00000000-0000-0000-0000-000000000001"), Guid.Parse("00000000-0000-0000-0000-0000000000a1"));
        var second = new RunImagePinnedVersion(Guid.Parse("00000000-0000-0000-0000-000000000002"), Guid.Parse("00000000-0000-0000-0000-0000000000a2"));
        var image = ImageOf(FixedProgram());

        var forward = RunImageSerializer.Serialize(image with { PinnedVersions = [first, second] });
        var backward = RunImageSerializer.Serialize(image with { PinnedVersions = [second, first] });

        backward.Utf8Json.Should().Equal(forward.Utf8Json);
    }

    [Fact]
    public void An_integer_for_a_handler_phase_is_refused_with_the_format_code()
    {
        var json = Tampered(root => root["handlers"]![0]!.AsObject()["phase"] = 7);

        var refused = () => RunImageSerializer.Deserialize(json);

        refused.Should().Throw<RunImageException>().Which.Code.Should().Be("run_image_format_unknown");
    }

    [Fact]
    public void A_trigger_with_no_terms_or_no_envelope_is_refused_at_writing()
    {
        var image = ImageOf(FixedProgram());
        var bad = new[]
        {
            image with { Trigger = new RunImageTrigger(Json("{}"), null!) },
            image with { Trigger = new RunImageTrigger(default, new Dictionary<string, string>()) },
        };

        foreach (var broken in bad)
        {
            var refused = () => RunImageSerializer.Serialize(broken);
            refused.Should().Throw<RunImageException>().Which.Code.Should().Be(RunImageRules.FormatUnknown);
        }
    }

    [Fact]
    public void An_image_with_no_start_chain_or_a_note_with_no_ids_or_an_unreadable_trigger_id_is_refused_when_it_is_written()
    {
        var image = ImageOf(FixedProgram());
        var bad = new (RunImage Image, string Code)[]
        {
            (image with { StartChain = null! }, RunImageRules.FormatUnknown),
            (image with { Noted = [new RunImageNote(null, null!, RunImageNoteRule.RetryCountIgnored, "block", 1)] }, RunImageRules.FormatUnknown),
            (image with { Noted = [new RunImageNote(null, "node", RunImageNoteRule.RetryCountIgnored, null!, 1)] }, RunImageRules.FormatUnknown),
            (image with { Trigger = new RunImageTrigger(Json("""{"triggerId":"not a guid"}"""), new Dictionary<string, string>()) }, RunImageRules.ValueUnreadable),
        };

        foreach (var (broken, code) in bad)
        {
            var refused = () => RunImageSerializer.Serialize(broken);
            refused.Should().Throw<RunImageException>().Which.Code.Should().Be(code);
        }
    }

    [Fact]
    public void A_handler_with_a_missing_slot_or_a_repeated_handler_is_refused()
    {
        var image = FullImage(FixedProgram());
        var json = System.Text.Json.Nodes.JsonNode.Parse(RunImageSerializer.Serialize(image).Utf8Json)!.AsObject();
        json["handlers"]!.AsArray()[0]!.AsObject().Remove("caught");

        var missing = () => RunImageSerializer.Deserialize(json.ToJsonString());
        var twice = () => RunImageSerializer.Serialize(image with { Handlers = [image.Handlers[0], image.Handlers[0]] });

        missing.Should().Throw<RunImageException>().Which.Code.Should().Be(RunImageRules.FormatUnknown);
        twice.Should().Throw<RunImageException>().Which.Code.Should().Be(RunImageRules.EntryRepeated);
    }

    public static TheoryData<string> MalformedWaits() => new()
    {
        "blank key", "repeated key", "interval", "timeout", "host", "recheck host", "next check missing", "next check on a trigger", "observed", "sleep outputs", "restart without a retry", "restarting at no time", "restarting with no failure",
    };

    [Theory]
    [MemberData(nameof(MalformedWaits))]
    public void A_wait_or_restart_point_that_is_not_canonical_is_refused_when_the_image_is_read(string flaw)
    {
        var node = RunImageNodePath.Of(MachineNodePath.Of("b"));
        RunImageWaiting Of(RunImageWaitSpec spec, DateTimeOffset? next = null, string observed = "{}") => new(node, spec, StartedAt, next, observed);
        var image = ImageOf(FixedProgram());
        image = flaw switch
        {
            "blank key" => image with { Pending = Of(new RunImageWaitTrigger([" "], null, null)) },
            "repeated key" => image with { Pending = Of(new RunImageWaitTrigger(["a", "a"], null, null)) },
            "interval" => image with { Pending = Of(new RunImageWaitRecheck(TimeSpan.Zero, new RunImageWaitCheck("c"), [], null), StartedAt) },
            "timeout" => image with { Pending = Of(new RunImageWaitTrigger(["a"], null, TimeSpan.FromSeconds(-1))) },
            "host" => image with { Pending = Of(new RunImageWaitUntil(StartedAt, 0, """{ "a": 1 }""")) },
            "recheck host" => image with { Pending = Of(new RunImageWaitRecheck(TimeSpan.FromSeconds(1), new RunImageWaitCheck("c"), [], null, """{ "a": 1 }"""), StartedAt) },
            "next check missing" => image with { Pending = Of(new RunImageWaitRecheck(TimeSpan.FromSeconds(1), new RunImageWaitCheck("c"), [], null)) },
            "next check on a trigger" => image with { Pending = Of(new RunImageWaitTrigger(["a"], null, null), StartedAt) },
            "observed" => image with { Pending = Of(new RunImageWaitTrigger(["a"], null, null), null, "[1]") },
            "sleep outputs" => image with { Pending = Of(new RunImageWaitSleep(StartedAt, 0, """{"b": 1}""")) },
            "restarting at no time" => image with { Pending = new RunImageRestarting(new RunImageFailure("block-failed", null, "boom", null, null, null), default) },
            "restarting with no failure" => image with { Pending = new RunImageRestarting(null!, StartedAt) },
            _ => image with { Restart = new RunImageRestartPoint(0, [], [], [], [], null), Run = RunImageRunPolicy.Once },
        };

        var refused = () => RunImageSerializer.Deserialize(RunImageSerializer.Serialize(image).Utf8Json);

        refused.Should().Throw<RunImageException>().Which.Code.Should().Be("run_image_format_unknown");
    }

    public static TheoryData<string, RunImageRestartPoint> MalformedRestartPoints()
    {
        var node = RunImageNodePath.Of(MachineNodePath.Of("b"));
        var loop = new RunImageLoopFrame(node, 1, Json("0"), new Dictionary<string, IReadOnlyList<JsonElement>>());
        var handler = new RunImageHandler(node, RunImageHandlerPhase.Body, null, null);
        var value = RunImageLiveValue.Of(Path("a"), "Out", Json("\"x\""));
        return new()
        {
            { "loop without collected", new RunImageRestartPoint(0, [loop with { Collected = null! }], [], [], [], null) },
            { "catch failed without error", new RunImageRestartPoint(0, [], [handler with { CatchResult = new RunImageCatchFailed(null!) }], [], [], null) },
            { "live value twice", new RunImageRestartPoint(0, [], [], [value, value], [], null) },
            { "skipped twice", new RunImageRestartPoint(0, [], [], [], [node, node], null) },
            { "handler twice", new RunImageRestartPoint(0, [], [handler, handler], [], [], null) },
            { "frame twice", new RunImageRestartPoint(0, [loop, loop], [], [], [], null) },
            { "null frame", new RunImageRestartPoint(0, [null!], [], [], [], null) },
            { "null live value list", new RunImageRestartPoint(0, [], [], null!, [], null) },
        };
    }

    [Theory]
    [MemberData(nameof(MalformedRestartPoints))]
    public void A_restart_point_is_checked_like_the_live_lists_and_refused_with_a_named_error_never_a_null_reference(string flaw, RunImageRestartPoint point)
    {
        var image = ImageOf(FixedProgram()) with { Restart = point, Run = RunImageRunPolicy.Once with { MaxAttempts = 2 } };

        var refused = () => RunImageSerializer.Serialize(image);

        refused.Should().Throw<RunImageException>(flaw).Which.Code.Should().BeOneOf(RunImageRules.EntryRepeated, RunImageRules.FormatUnknown);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(3, false)]
    [InlineData(0, true)]
    [InlineData(3, true)]
    public void The_first_attempt_of_a_segment_outside_the_attempts_of_the_run_is_refused_with_or_without_a_restart_point(int first, bool restart)
    {
        var image = ImageOf(FixedProgram());
        if (restart)
            image = image with { Restart = new RunImageRestartPoint(0, [], [], [], [], null), Run = RunImageRunPolicy.Once with { MaxAttempts = 2 } };
        image = image with { Clock = image.Clock with { SegmentFirstAttempt = first, Attempt = 2 } };

        var refused = () => RunImageSerializer.Serialize(image);

        refused.Should().Throw<RunImageException>().Which.Code.Should().Be(RunImageRules.FormatUnknown);
    }

    [Fact]
    public void The_notes_of_a_run_round_trip_in_a_fixed_order_with_the_facts_their_message_is_made_of()
    {
        var callee = Guid.Parse("55555555-5555-5555-5555-555555555555");
        var root = new RunImageNote(null, "c", RunImageNoteRule.RetryCountIgnored, "count", 2);
        var sameId = new RunImageNote(null, "c", RunImageNoteRule.RetryCountIgnored, "ForLoop", 2);
        var called = new RunImageNote(callee, "c", RunImageNoteRule.RetryCountIgnored, "count", 3);
        var image = ImageOf(FixedProgram()) with { Noted = [called, sameId, root] };

        var first = RunImageSerializer.Serialize(image);
        var read = RunImageSerializer.Deserialize(first.Utf8Json);

        read.Noted.Should().Equal(sameId, root, called);
        RunImageSerializer.Serialize(read).Utf8Json.Should().Equal(first.Utf8Json);
    }

    [Fact]
    public void A_note_the_image_holds_twice_is_refused_by_name()
    {
        var note = new RunImageNote(null, "c", RunImageNoteRule.RetryCountIgnored, "count", 2);
        var image = ImageOf(FixedProgram()) with { Noted = [note, note with { }] };

        var refused = () => RunImageSerializer.Serialize(image);

        refused.Should().Throw<RunImageException>().Which.Code.Should().Be(RunImageRules.EntryRepeated);
    }

    [Fact]
    public void A_run_policy_with_an_exponential_backoff_round_trips()
    {
        var image = ImageOf(FixedProgram()) with { Run = new RunImageRunPolicy(30, 3, 100, RunImageBackoff.Exponential) };

        var read = RunImageSerializer.Deserialize(RunImageSerializer.Serialize(image).Utf8Json);

        read.Run.Should().Be(image.Run);
    }

    private static RunImageRestartFault Fault() => new("block-failed", null, "boom", "InvalidOperationException", null, """{"In":"x"}""");

    [Fact]
    public void A_restart_point_that_carries_a_fault_round_trips_with_it()
    {
        var image = ImageOf(FixedProgram()) with
        {
            Restart = new RunImageRestartPoint(0, [], [], [], [], Fault()),
            Run = RunImageRunPolicy.Once with { MaxAttempts = 2 },
        };

        var read = RunImageSerializer.Deserialize(RunImageSerializer.Serialize(image).Utf8Json);

        read.Restart!.Fault.Should().BeEquivalentTo(Fault());
    }

    [Theory]
    [InlineData("no code")]
    [InlineData("no exception type")]
    [InlineData("observed not an object")]
    [InlineData("observed not canonical")]
    public void A_fault_of_a_restart_point_that_does_not_hold_together_is_refused_by_name(string flaw)
    {
        var fault = flaw switch
        {
            "no code" => Fault() with { Code = " " },
            "no exception type" => Fault() with { ExceptionType = "" },
            "observed not an object" => Fault() with { ObservedJson = "[1]" },
            _ => Fault() with { ObservedJson = """{"b":1,"a":2}""" },
        };
        var image = ImageOf(FixedProgram()) with
        {
            Restart = new RunImageRestartPoint(0, [], [], [], [], fault),
            Run = RunImageRunPolicy.Once with { MaxAttempts = 2 },
        };

        var refused = () => RunImageSerializer.Serialize(image);

        refused.Should().Throw<RunImageException>().Which.Code.Should().Be(RunImageRules.FormatUnknown);
    }

    [Fact]
    public void A_node_path_in_an_event_is_written_exactly_as_the_image_writes_its_segments()
    {
        var path = MachineNodePath.Of(new MachineNodeSegment("loop", null), new MachineNodeSegment("body", "Body"));
        var image = ImageOf(FixedProgram()) with { Skipped = [RunImageNodePath.Of(path)] };
        var inImage = JsonNode.Parse(RunImageSerializer.Serialize(image).Utf8Json)!["skipped"]![0]!.ToJsonString();
        var started = new NodeStarted(StartedAt, 1, path, "block", "Name", 0, false);

        var inEvent = JsonNode.Parse(JsonSerializer.Serialize(started))!["Node"]!.ToJsonString();

        inEvent.Should().Be(inImage);
        JsonSerializer.Deserialize<NodeStarted>(JsonSerializer.Serialize(started))!.Node.Should().Be(path);
    }

    [Fact]
    public void A_node_path_that_holds_a_null_segment_is_refused_as_a_json_error()
    {
        var read = () => JsonSerializer.Deserialize<NodeStarted>(
            """{"At":"2026-12-17T08:00:00+00:00","Attempt":1,"Node":[null],"BlockTypeId":"b","DisplayName":"n","RetryAttempt":0,"Recovered":false}""");

        read.Should().Throw<JsonException>();
    }
}
