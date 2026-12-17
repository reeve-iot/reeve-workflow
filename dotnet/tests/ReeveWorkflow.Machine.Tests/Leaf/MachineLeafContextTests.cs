using System.Net;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Blocks;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Hosting.Defaults;
using ReeveWorkflow.Machine.Tests.Support;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;
using static ReeveWorkflow.Machine.Tests.Support.MachineFixtures;

namespace ReeveWorkflow.Machine.Tests.Leaf;

public sealed class MachineLeafContextTests
{
    private sealed record LeafCase(
        string Block, Dictionary<string, object?> Config, (string From, string To)[] Wires, string Expected);

    private static readonly Dictionary<string, LeafCase> Cases = new()
    {
        ["Coalesce"] = new("Coalesce", [], [("Whole", "Default")], """{"Result":7}"""),
        ["Expression"] = new("Expression", new() { ["Expression"] = "expr:${previous.src.Whole} + 1" }, [], """{"Result":8}"""),
        ["Filter"] = new("Filter", new() { ["Predicate"] = "expr:${item} > 2" }, [("Items", "Collection")], """{"Filtered":[3,5,4]}"""),
        ["Math"] = new("Math", new() { ["Op"] = "Mul" }, [("Whole", "A"), ("Whole", "B")], """{"Result":49}"""),
        ["ParseJson"] = new("ParseJson", [], [("Doc", "Json")], """{"Success":true,"Value":{"a":[1,2]}}"""),
        ["WaitForDuration"] = new("WaitForDuration", new() { ["DurationMs"] = 0 }, [], """{"Completed":true,"DurationMs":0}"""),
        ["StringToInt"] = new("StringToInt", [], [("Text", "Value")], """{"Result":42}"""),
        ["IntToString"] = new("IntToString", [], [("Whole", "Value")], """{"Result":"7"}"""),
        ["StringToBool"] = new("StringToBool", [], [("BoolText", "Value")], """{"Result":true}"""),
        ["BoolToString"] = new("BoolToString", [], [("Flag", "Value")], """{"Result":"true"}"""),
        ["NumberToString"] = new("NumberToString", [], [("Num", "Value")], """{"Result":"2.5"}"""),
        ["StringToNumber"] = new("StringToNumber", [], [("Text", "Value")], """{"Result":42}"""),
        ["JsonToText"] = new("JsonToText", [], [("Items", "Value")], """{"Text":"[1,3,2,5,4]"}"""),
        ["TextToJson"] = new("TextToJson", [], [("Doc", "Text")], """{"Value":{"a":[1,2]}}"""),
        ["HttpRequest"] = new("HttpRequest", new() { ["Url"] = "https://example.test/ping", ["Method"] = "GET" }, [],
            """{"Body":"pong","StatusCode":200,"Success":true}"""),
    };

    public static TheoryData<string> LeafBlocks() => [.. Cases.Keys];

    private static readonly IReadOnlySet<string> NotLeaves = new HashSet<string>(StringComparer.Ordinal)
    {
        "IfElse", "WhileLoop", "ForLoop", "IterateOver", "IfPresent", "TryCatch", "SubWorkflow",
    };

    private static LeafWorld WorldOf(string name)
    {
        var testCase = Cases[name];
        var blocks = LeafWorld.BlocksWith(new SourceBlock(), new FakeHttpFactory());
        return LeafWorld.Of(testCase.Block, testCase.Config, testCase.Wires, blocks);
    }

    [Theory]
    [MemberData(nameof(LeafBlocks))]
    public async Task A_library_leaf_runs_with_the_machine_built_context_and_no_async_local_set_and_answers_as_the_1x_executor_does(string name)
    {
        var world = WorldOf(name);
        var clock = LeafWorld.Clock();
        var services = LeafWorld.Services();
        var host = LeafWorld.Host(world.Blocks, clock);
        var armed = new List<string>();

        var onTheMachine = await world.RunOnTheMachineAsync(services, host, beforeLeaf: _ => armed.AddRange(AsyncLocalProbe.Set()));
        var onOneX = await world.RunOnOneXAsync(services, clock);

        armed.Should().BeEmpty();
        AsyncLocalProbe.Set().Should().BeEmpty();
        LeafWorld.Canonical(world.Program, LeafWorld.Node, onTheMachine[LeafWorld.Node]).Should().Be(Cases[name].Expected);
        LeafWorld.Canonical(world.Program, LeafWorld.Node, onOneX[LeafWorld.Node])
            .Should().Be(LeafWorld.Canonical(world.Program, LeafWorld.Node, onTheMachine[LeafWorld.Node]));
    }

    [Fact]
    public void Every_standard_block_is_a_leaf_this_suite_runs_or_a_container_or_a_sub_workflow_named_here()
    {
        var factories = LeafWorld.StandardFactories();

        var leaves = factories.Where(factory => !NotLeaves.Contains(factory.BlockTypeId) && factory.BlockTypeId != "Rethrow")
            .Select(factory => factory.BlockTypeId);

        leaves.Should().BeEquivalentTo(Cases.Keys);
        factories.Where(factory => NotLeaves.Contains(factory.BlockTypeId) && factory.BlockTypeId != "SubWorkflow")
            .Should().OnlyContain(factory => factory.SubCanvasNames.Count > 0);
    }

    [Fact]
    public async Task Rethrow_throws_its_message_from_the_machine_built_context_as_it_does_on_the_1x_executor()
    {
        var world = LeafWorld.Of("Rethrow", new() { ["Message"] = "boom" });
        var host = LeafWorld.Host(world.Blocks, LeafWorld.Clock());

        var onTheMachine = () => world.RunOnTheMachineAsync(LeafWorld.Services(), host);

        (await onTheMachine.Should().ThrowAsync<SubCanvasRethrowException>()).Which.Message.Should().Be("boom");
        var onOneX = () => world.RunOnOneXAsync(LeafWorld.Services(), LeafWorld.Clock());
        (await onOneX.Should().ThrowAsync<SubCanvasRethrowException>()).Which.Message.Should().Be("boom");
    }

    [Fact]
    public async Task A_probe_block_reads_every_async_local_the_engine_sets_and_finds_each_unset_while_it_runs()
    {
        var probe = new ProbeBlock();
        var world = LeafWorld.Of(ProbeBlock.Id, new() { ["Prev"] = "expr:${previous.src.Text}", ["When"] = "expr:${now}" }, [],
            LeafWorld.BlocksWith(new SourceBlock(), probe));
        var host = LeafWorld.Host(world.Blocks, LeafWorld.Clock());

        await world.RunOnTheMachineAsync(LeafWorld.Services(), host);

        probe.Seen.Should().ContainSingle().Which.AsyncLocalsSet.Should().BeEmpty();
        probe.Seen[0].HasSubCanvasExecutor.Should().BeFalse();
    }

    public static TheoryData<string> AsyncLocalFields() => [.. AsyncLocalProbe.Fields.Select(field => field.Name)];

    [Theory]
    [MemberData(nameof(AsyncLocalFields))]
    public async Task The_async_local_probe_reports_exactly_the_async_local_that_is_set(string name)
    {
        var probe = new ProbeBlock();
        var world = LeafWorld.Of(ProbeBlock.Id, new() { ["Prev"] = "expr:${previous.src.Text}" }, [],
            LeafWorld.BlocksWith(new SourceBlock(), probe));
        var host = LeafWorld.Host(world.Blocks, LeafWorld.Clock());

        using (AsyncLocalProbe.Fields.Single(field => field.Name == name).Arm())
            await world.RunOnTheMachineAsync(LeafWorld.Services(), host);

        probe.Seen.Should().ContainSingle().Which.AsyncLocalsSet.Should().Equal(name);
        AsyncLocalProbe.Set().Should().BeEmpty();
    }

    [Fact]
    public async Task A_leaf_sees_the_same_context_after_its_image_is_serialized_and_read_in_a_fresh_service_provider()
    {
        var first = await ProbedContextAsync(world => Task.FromResult((image: world.ImageBefore(LeafWorld.Node, LeafWorld.SourceOutputs(world.Program),
            new Dictionary<string, object?> { ["Name"] = "Ada" }, TriggerFor(world.Program)), Namespaces: HostNamespaces())),
            roundTrip: false);
        var second = await ProbedContextAsync(world => Task.FromResult((image: world.ImageBefore(LeafWorld.Node, LeafWorld.SourceOutputs(world.Program),
            new Dictionary<string, object?> { ["Name"] = "Ada" }, TriggerFor(world.Program)), Namespaces: HostNamespaces())),
            roundTrip: true);

        second.Should().BeEquivalentTo(first);
        first.ExecutionId.Should().Be(LeafWorld.ExecutionId);
        first.UserId.Should().Be(LeafWorld.UserId);
        first.NodeId.Should().Be("n");
        first.Types.Should().ContainKey("Key").And.ContainKey("Done");
        first.OutputTypes.Should().ContainKey("Done");
        first.DeclaredOutputs.Should().BeEmpty();
        first.Evaluated.Should().Equal(new Dictionary<string, object?>
        {
            ["Prev"] = "42", ["Param"] = "Ada", ["Topic"] = "door", ["Exec"] = "33333333-3333-3333-3333-333333333333", ["When"] = LeafWorld.Now,
        });
        first.Revealed["k"].Should().Be("plain(AAA)@n/Key/k/");
        first.HasSubCanvasExecutor.Should().BeFalse();
    }

    [Fact]
    public async Task A_path_that_is_no_leaf_of_the_program_is_refused_with_its_code()
    {
        var world = LeafWorld.Of("Math", new() { ["Op"] = "Add" }, [("Whole", "A"), ("Whole", "B")]);
        var image = world.ImageBefore(LeafWorld.Node, LeafWorld.SourceOutputs(world.Program));
        var host = LeafWorld.Host(world.Blocks, LeafWorld.Clock());

        foreach (var path in new[] { "start", "missing" })
        {
            var refused = () => MachineLeafScope.CreateAsync(
                world.Program, image, MachineNodePath.Of(path), host, LeafWorld.Services(), CancellationToken.None);

            (await refused.Should().ThrowAsync<MachineLeafContextException>()).Which.Code.Should().Be("machine-context-not-a-leaf");
        }
    }

    [Fact]
    public async Task A_path_inside_a_container_is_refused_with_its_code()
    {
        var world = LeafWorld.Of("Math", new() { ["Op"] = "Add" }, [("Whole", "A"), ("Whole", "B")]);
        var image = world.ImageBefore(LeafWorld.Node, LeafWorld.SourceOutputs(world.Program));
        var host = LeafWorld.Host(world.Blocks, LeafWorld.Clock());
        var nested = MachineNodePath.Of(new MachineNodeSegment("box", null), new MachineNodeSegment(LeafWorld.Node, "Body"));

        var refused = () => MachineLeafScope.CreateAsync(world.Program, image, nested, host, LeafWorld.Services(), CancellationToken.None);

        (await refused.Should().ThrowAsync<MachineLeafContextException>()).Which.Code.Should().Be("machine-context-leaf-nested");
    }

    [Fact]
    public async Task An_image_of_another_program_is_refused_with_the_program_mismatch_code()
    {
        var world = LeafWorld.Of("Math", new() { ["Op"] = "Add" }, [("Whole", "A"), ("Whole", "B")]);
        var other = LeafWorld.Of("Math", new() { ["Op"] = "Sub" }, [("Whole", "A"), ("Whole", "B")]);
        var image = other.ImageBefore(LeafWorld.Node, LeafWorld.SourceOutputs(other.Program));
        var host = LeafWorld.Host(world.Blocks, LeafWorld.Clock());

        var refused = () => MachineLeafScope.CreateAsync(
            world.Program, image, world.Leaf(LeafWorld.Node), host, LeafWorld.Services(), CancellationToken.None);

        (await refused.Should().ThrowAsync<RunImageException>()).Which.Code.Should().Be("run_image_program_mismatch");
    }

    [Fact]
    public async Task A_leaf_whose_block_the_host_does_not_register_is_refused_with_its_code()
    {
        var world = LeafWorld.Of("Math", new() { ["Op"] = "Add" }, [("Whole", "A"), ("Whole", "B")]);
        var image = world.ImageBefore(LeafWorld.Node, LeafWorld.SourceOutputs(world.Program));
        var host = LeafWorld.Host(new RegisteredWorkflowBlocks([new SourceBlock()]), LeafWorld.Clock());

        var refused = () => MachineLeafScope.CreateAsync(
            world.Program, image, world.Leaf(LeafWorld.Node), host, LeafWorld.Services(), CancellationToken.None);

        (await refused.Should().ThrowAsync<MachineLeafContextException>()).Which.Code.Should().Be("machine-context-block-not-registered");
    }

    [Fact]
    public async Task A_host_namespace_is_resolved_once_per_leaf_for_binding_and_context_together()
    {
        var factoryCalls = 0;
        var world = LeafWorld.Of("Math", new() { ["Op"] = "Add" }, [("Whole", "A"), ("Whole", "B")]);
        IReadOnlyList<WorkflowExpressionNamespace> namespaces =
            [new("tally", 1, new TallyCheck(), (_, _) =>
            {
                factoryCalls++;
                return Task.FromResult<IExpressionNamespaceResolver>(new CountingNamespace(() => { }));
            })];
        var host = LeafWorld.Host(world.Blocks, LeafWorld.Clock(), namespaces);

        await world.RunOnTheMachineAsync(LeafWorld.Services(), host);

        factoryCalls.Should().Be(world.Program.Instructions.OfType<MachineLeaf>().Count());
    }

    [Fact]
    public async Task A_protected_header_is_revealed_by_the_machine_as_the_1x_executor_reveals_it()
    {
        var sent = new List<string>();
        var config = new Dictionary<string, object?>
        {
            ["Url"] = "https://example.test/ping",
            ["Headers"] = new Dictionary<string, string> { ["X-Token"] = "enc:AAA" },
        };
        var world = LeafWorld.Of("HttpRequest", config, [], LeafWorld.BlocksWith(new SourceBlock(), new FakeHttpFactory(sent)));
        var services = LeafWorld.Services(s => s.AddSingleton<IWorkflowSecretCodec>(new RevealingCodec()));
        var clock = LeafWorld.Clock();

        await world.RunOnTheMachineAsync(services, LeafWorld.Host(world.Blocks, clock));
        await world.RunOnOneXAsync(services, clock);

        sent.Should().HaveCount(2);
        sent[0].Should().Be(sent[1]).And.StartWith("plain(AAA)");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task The_machine_context_reads_what_the_1x_context_reads(bool withParameters, bool sandboxed)
    {
        var probe = new ProbeBlock();
        var config = new Dictionary<string, object?>
        {
            ["Prev"] = "expr:${previous.src.Text}",
            ["Param"] = "expr:${parameter.Name}",
            ["Topic"] = "expr:${ctx.topic}",
            ["Exec"] = "expr:${ctx.exec}",
            ["When"] = "expr:${now}",
            ["Key"] = new Dictionary<string, string> { ["k"] = "enc:AAA" },
        };
        if (withParameters)
            config["Start"] = "expr:${previous.start.Name}";
        var world = LeafWorld.Of(ProbeBlock.Id, config, [], LeafWorld.BlocksWith(new SourceBlock(), probe),
            new CompilationOptions { NamespaceRegistrations = HostNamespaces() });
        var parameters = withParameters ? new Dictionary<string, object?> { ["Name"] = "Ada" } : new Dictionary<string, object?>();
        var services = LeafWorld.Services(s => s.AddSingleton<IWorkflowSecretCodec>(new RevealingCodec()));
        var sandbox = sandboxed ? new FakeSandbox() : null;
        var triggerId = Guid.Parse("55555555-5555-5555-5555-555555555555");
        var text = ((MachineLeaf)world.Program.Instructions.Single(i => i is MachineLeaf leaf && leaf.Node.NodeId == "src")).Compiled.OutputTypes["Text"];
        var envelope = new TriggerEnvelope(LeafWorld.Now.AddMinutes(-5), new Dictionary<string, object?> { ["Topic"] = "door" })
        {
            Terms = new Dictionary<string, ClosedPortType> { ["Topic"] = text },
        };

        await world.RunOnOneXAsync(services, LeafWorld.Clock(), parameters, HostNamespaces(), triggerId, envelope, sandbox);
        var trigger = RunImageValues.CanonicalizeTrigger(triggerId, envelope).Trigger;
        await world.RunOnTheMachineAsync(services, LeafWorld.Host(world.Blocks, LeafWorld.Clock(), HostNamespaces(), sandbox), parameters, trigger);

        probe.Seen.Should().HaveCount(2);
        probe.Seen[1].Should().BeEquivalentTo(probe.Seen[0], options => options.Excluding(snapshot => snapshot.AsyncLocalsSet));
        probe.Seen[1].Sandboxed.Should().Be(sandboxed);
        probe.Seen[1].HasHostServices.Should().Be(sandboxed);
        if (!withParameters)
            probe.Seen[1].Evaluated["Param"].Should().BeNull();
        else
            probe.Seen[1].Evaluated["Start"].Should().Be(sandboxed ? "Ada!" : "Ada");
    }

    private static IReadOnlyList<ReeveWorkflow.Core.Expressions.WorkflowExpressionNamespace> HostNamespaces() =>
        [new("ctx", 1, new ContextCheck(), (scope, _) => Task.FromResult<IExpressionNamespaceResolver>(new ContextResolver(scope)))];

    private static RunImageTrigger TriggerFor(MachineProgram program)
    {
        var text = ((MachineLeaf)program.Instructions.Single(i => i is MachineLeaf leaf && leaf.Node.NodeId == "src")).Compiled.OutputTypes["Text"];
        var envelope = new TriggerEnvelope(LeafWorld.Now.AddMinutes(-5), new Dictionary<string, object?> { ["Topic"] = "door" })
        {
            Terms = new Dictionary<string, ClosedPortType> { ["Topic"] = text },
        };
        return RunImageValues.CanonicalizeTrigger(Guid.Parse("55555555-5555-5555-5555-555555555555"), envelope).Trigger!;
    }

    private static async Task<ContextSnapshot> ProbedContextAsync(
        Func<LeafWorld, Task<(RunImage image, IReadOnlyList<ReeveWorkflow.Core.Expressions.WorkflowExpressionNamespace> Namespaces)>> imageOf, bool roundTrip)
    {
        var probe = new ProbeBlock();
        var config = new Dictionary<string, object?>
        {
            ["Prev"] = "expr:${previous.src.Text}",
            ["Param"] = "expr:${parameter.Name}",
            ["Topic"] = "expr:${ctx.topic}",
            ["Exec"] = "expr:${ctx.exec}",
            ["When"] = "expr:${now}",
            ["Key"] = new Dictionary<string, string> { ["k"] = "enc:AAA" },
        };
        var world = LeafWorld.Of(ProbeBlock.Id, config, [], LeafWorld.BlocksWith(new SourceBlock(), probe),
            new CompilationOptions { NamespaceRegistrations = HostNamespaces() });
        var (image, namespaces) = await imageOf(world);
        var clock = LeafWorld.Clock();
        var services = LeafWorld.Services(s => s.AddSingleton<IWorkflowSecretCodec>(new RevealingCodec()));
        if (roundTrip)
        {
            image = RunImageSerializer.Deserialize(RunImageSerializer.Serialize(image).Utf8Json);
            world = LeafWorld.Of(ProbeBlock.Id, config, [], LeafWorld.BlocksWith(new SourceBlock(), probe),
                new CompilationOptions { NamespaceRegistrations = HostNamespaces() });
            clock = LeafWorld.Clock();
            services = LeafWorld.Services(s => s.AddSingleton<IWorkflowSecretCodec>(new RevealingCodec()));
            namespaces = HostNamespaces();
        }

        var host = LeafWorld.Host(world.Blocks, clock, namespaces);
        await world.RunLeafAsync(image, (MachineLeaf)world.Program.Instructions[world.Program.IndexOf(LeafWorld.Node)], host, services);
        return probe.Seen.Should().ContainSingle().Subject;
    }

    private sealed class ContextCheck : IExpressionNamespaceStaticCheck
    {
        public string Namespace => "ctx";

        public NamespacePathCheckAnswer CheckWithKeyType(IReadOnlyList<string> segments) =>
            segments is ["topic" or "exec"] ? new(NamespacePathCheck.Yes, "String") : NamespacePathCheckAnswer.No;
    }

    private sealed class ContextResolver(ExpressionNamespaceScope scope) : IExpressionNamespaceResolver
    {
        public string Namespace => "ctx";

        public ResolveResult Resolve(string[] segments) => segments[0] switch
        {
            "exec" => ResolveResult.Resolved(scope.ExecutionId.ToString()),
            "topic" when scope.TriggerEnvelope?.Payload.GetValueOrDefault("Topic") is string topic => ResolveResult.Resolved(topic),
            _ => ResolveResult.Failed(),
        };
    }

    private sealed class FakeHttpFactory(List<string> sent) : HttpRequestBlockFactory
    {
        public FakeHttpFactory() : this([])
        {
        }

        public override IWorkflowBlockPlugin Create() => new FakeHttpBlock(sent);
    }

    private sealed class FakeHttpBlock(List<string> sent) : HttpRequestBlock
    {
        protected override HttpClientLease ResolveHttpClient(WorkflowBlockContext context) =>
            new(new HttpClient(new Pong(sent)), CallerOwnsClient: true);
    }

    private sealed class Pong(List<string> sent) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            sent.Add(string.Join(",", request.Headers.TryGetValues("X-Token", out var values) ? values : []));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("pong") });
        }
    }

    private sealed class CountingNamespace(Action count) : IExpressionNamespaceResolver
    {
        public string Namespace => "tally";

        public ResolveResult Resolve(string[] segments)
        {
            count();
            return ResolveResult.Resolved("1");
        }
    }

    private sealed class TallyCheck : IExpressionNamespaceStaticCheck
    {
        public string Namespace => "tally";

        public NamespacePathCheckAnswer CheckWithKeyType(IReadOnlyList<string> segments) => new(NamespacePathCheck.Yes, "String");
    }
}
