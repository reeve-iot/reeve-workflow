using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;
using ReeveWorkflow.Machine.Tests.Leaf;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;
using static ReeveWorkflow.Machine.Tests.Core.CallPrograms;
using static ReeveWorkflow.Machine.Tests.Core.ContainerPrograms;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineCallArgumentTests
{
    public sealed record Color(int R, int G, int B);

    private static readonly CanvasSignature ColorSig = Signature(inputs: [("P", PortValueType.OfDeclaration("Color"), false)], outputs: [("Result", PortValueType.String, false)]);

    private static readonly IWorkflowTypeRegistry Registry = new WorkflowTypeRegistry([new WorkflowTypeRecord("Color", typeof(Color))
    {
        Claims = new HashSet<WorkflowCapability> { WorkflowCapability.JsonSerializable },
        JsonTypeInfo = new System.Text.Json.JsonSerializerOptions { TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(), AllowDuplicateProperties = false }.GetTypeInfo(typeof(Color)),
    }]);

    private static CompilationOptions Compilation => new() { TypeRegistry = Registry };

    internal static CompilationOptions HostCompilation => Compilation;

    internal static CoreWorld HostWorldFor(IWorkflowStartArgumentValidator validator, params (string Key, object Value)[] config) => HostWorld(validator, null, false, config);

    private sealed class Validator(Func<WorkflowStartArgumentsRequest, IReadOnlyList<WorkflowValidationFinding>?> answer) : IWorkflowStartArgumentValidator
    {
        public List<WorkflowStartArgumentsRequest> Asked { get; } = [];

        public ValueTask<IReadOnlyList<WorkflowValidationFinding>> ValidateAsync(WorkflowStartArgumentsRequest request, CancellationToken cancellationToken)
        {
            Asked.Add(request);
            return ValueTask.FromResult(answer(request)!);
        }
    }

    private sealed class ThrowingValidator : IWorkflowStartArgumentValidator
    {
        public ValueTask<IReadOnlyList<WorkflowValidationFinding>> ValidateAsync(WorkflowStartArgumentsRequest request, CancellationToken cancellationToken) =>
            throw new TimeoutException("the host did not answer");
    }

    private static CoreWorld HostWorld(IWorkflowStartArgumentValidator validator, NodeErrorConfig? policy = null, bool cyclic = false, params (string Key, object Value)[] config)
    {
        var ledger = new RecordingLedger();
        var emit = new EmitBlock(PortValueType.OfDeclaration("Color"), _ => new Color(1, 2, 3), "emitc");
        var blocks = LeafWorld.BlocksWith(new CountBlock(ledger), emit, new SourceBlock());
        var shapes = new CatalogueBlockShapeSource(blocks);
        var inner = cyclic
            ? Graph([StartNode(), Lib("e", "emitc"), Call("s", A, Policy(NodeErrorPolicy.EmitError)), Lib("c", CountBlock.Id), Output()],
                [Edge("e0", "start", "e"), Edge("e1", "e", "s", ("Out", "P")), Edge("es", "s", "c"), Edge("o", "c", "out", ("Out", "Result"))])
            : Graph([StartNode(), Lib("c", CountBlock.Id), Output()], [Edge("e0", "start", "c"), Edge("o", "c", "out", ("Out", "Result"))]);
        var callee = cyclic
            ? MachineCompiledWorkflow.CompileCalling(inner, shapes, ColorSig, [], Compilation, null, A, VersionOf(A), callsItself: true)
            : MachineCompiledWorkflow.Compile(inner, shapes, ColorSig, Compilation, null, A, VersionOf(A));
        var call = Call("call", A, policy, config);
        return CoreWorld.Custom(
            Graph([StartNode(), Lib("e", "emitc"), call, Output()],
                [Edge("e0", "start", "e"), Edge("e1", "e", "call", ("Out", "P")), Edge("o", "call", "out", ("Result", "Result"))]),
            Sig, ledger, [new CountBlock(ledger), emit, new SourceBlock()], services: () => new ServiceCollection().AddSingleton(Compilation).AddSingleton(validator).BuildServiceProvider(),
            compilation: Compilation, callees: [callee]);
    }

    private static Task<MachineDriveResult> DriveAsync(CoreWorld world) =>
        new MachineReferenceDriver(world.World.WithStart(world.Begin())).RunAsync();

    private const string Emitted = """e|emitc|Succeeded||-|-|{"Out":{"B":3,"G":2,"R":1}}""";

    private const string Inputs = """{"P":{"B":3,"G":2,"R":1},"WorkflowId":"aaaaaaaa-0000-0000-0000-00000000000a"}""";

    private const string CalleeRan = $$"""call|SubWorkflow|Succeeded||-|{{Inputs}}|{"Result":"c#1"}""";

    private static IReadOnlyList<string> Steps(MachineDriveResult driven) => MachineHistory.Steps(MachineCallHistory.Project(driven.Events, 1).Root, 1);

    [Fact]
    public async Task The_validator_is_asked_for_an_argument_of_a_host_type_with_the_start_it_belongs_to()
    {
        var validator = new Validator(_ => []);

        var driven = await DriveAsync(HostWorld(validator));

        driven.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        var asked = validator.Asked.Should().ContainSingle().Subject;
        (asked.Start.WorkflowId, asked.Start.VersionId, asked.Start.Kind, asked.Start.CallDepth, asked.Start.ParentExecutionId)
            .Should().Be((A, VersionOf(A), WorkflowStartKind.SubWorkflow, 1, CoreWorld.ExecutionId));
        asked.Arguments.Should().ContainSingle().Which.Should().Be(new WorkflowStartArgument("P", "Color", new Color(1, 2, 3)));
        Steps(driven).Should().Equal(Emitted, CalleeRan);
    }

    [Theory]
    [InlineData("FailWorkflow", "Failed", "null", "Error", "", "-")]
    [InlineData("ContinueWithDefault", "Succeeded", "\"errorPolicy\"", "Warning", ". Using default output.", "{\"Result\":\"fallback\"}")]
    [InlineData("EmitError", "Succeeded", "\"errorPolicy\"", "Warning", ". Emitting error output.", null)]
    [InlineData("Skip", "Skipped", "\"errorPolicy\"", "Warning", ". Skipping node and downstream nodes.", "-")]
    public async Task Findings_of_the_validator_fail_the_call_node_under_its_policy_and_are_not_retried(
        string policyName, string status, string caughtBy, string level, string logTail, string? outputs)
    {
        var policy = Enum.Parse<NodeErrorPolicy>(policyName);
        var config = policy == NodeErrorPolicy.ContinueWithDefault ? "{\"Result\":\"fallback\"}" : null;
        var validator = new Validator(_ => [new WorkflowValidationFinding("host-says-no", "that is not a light.") { Parameter = "P" }]);

        var driven = await DriveAsync(HostWorld(validator, new NodeErrorConfig(policy, config), false, ("retryCount", 2), ("retryEnabled", true), ("retryBackoffSeconds", 1)));

        const string message = "The start was refused (start-arguments-invalid): 1 problem(s), the first is host-says-no: that is not a light.";
        validator.Asked.Should().HaveCount(1, "a refused start is not retried");
        var shown = status == "Succeeded" ? string.Empty : message;
        outputs ??= $$$"""{"_error":{"blockTypeId":"SubWorkflow","code":"block-failed","exceptionType":"WorkflowStartFindingsException","message":"{{{message}}}","nodeId":"call","timestampUtc":"2026-12-17T10:30:00\u002B00:00"}}""";
        Steps(driven).Should().Equal(
            Emitted,
            $$$"""call|SubWorkflow|{{{status}}}|{{{shown}}}|{"blockTypeId":"SubWorkflow","caughtBy":{{{caughtBy}}},"message":"{{{message}}}","nodeId":"call","policy":"{{{policyName}}}","timestampUtc":"2026-12-17T10:30:00\u002B00:00","type":"WorkflowStartFindingsException"}|{{{Inputs}}}|{{{outputs}}}""");
        MachineHistory.Log(MachineCallHistory.Project(driven.Events, 1).Root, 1).Should().Equal(
            $"call|{level}|Block 'Run Sub-Workflow' failed with error ({policyName} policy): {message}{logTail}");
        if (policy == NodeErrorPolicy.FailWorkflow)
            driven.Outcome.Should().BeOfType<MachineOutcome.Failed>().Which.Failure.Message.Should().Be(message);
    }

    [Fact]
    public async Task A_validator_that_answers_nothing_or_throws_fails_the_call_with_admission_faulted()
    {
        const string message = "Whether this workflow may start could not be answered.";
        var nothing = await DriveAsync(HostWorld(new Validator(_ => null)));
        var thrown = await DriveAsync(HostWorld(new ThrowingValidator()));

        foreach (var driven in new[] { nothing, thrown })
        {
            driven.Outcome.Should().BeOfType<MachineOutcome.Failed>().Which.Failure.Message.Should().Be(message);
            Steps(driven).Should().Equal(
                Emitted,
                $$$"""call|SubWorkflow|Failed|{{{message}}}|{"blockTypeId":"SubWorkflow","caughtBy":null,"message":"{{{message}}}","nodeId":"call","policy":"FailWorkflow","timestampUtc":"2026-12-17T10:30:00\u002B00:00","type":"WorkflowStartRefusedException"}|{{{Inputs}}}|-""");
        }
    }

    [Fact]
    public async Task The_validator_is_not_asked_when_no_argument_holds_a_host_type()
    {
        var validator = new Validator(_ => throw new InvalidOperationException("asked"));
        var ledger = new RecordingLedger();
        var world = CoreWorld.Custom(
            Root(Call("call", A)), Sig, ledger, [new SourceBlock(), new CountBlock(ledger)],
            services: () => new ServiceCollection().AddSingleton<IWorkflowStartArgumentValidator>(validator).BuildServiceProvider(), callees: [CalleeOf(A, Callee())]);

        var driven = await new MachineReferenceDriver(world.World.WithStart(world.Begin())).RunAsync();

        driven.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        validator.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task A_call_that_the_chain_refuses_is_not_checked_and_reports_the_cycle()
    {
        var validator = new Validator(_ => []);

        var driven = await DriveAsync(HostWorld(validator, null, cyclic: true));

        validator.Asked.Should().HaveCount(1, "only the first call is checked; the call on the chain is refused first");
        Steps(driven).Should().Equal(Emitted, CalleeRan);
        const string cycle = """Sub-workflow cycle detected: workflow \u0027aaaaaaaa-0000-0000-0000-00000000000a\u0027 is already running on this execution chain.""";
        var call = MachineCallHistory.Project(driven.Events, 1).Calls.Should().ContainSingle().Subject;
        MachineHistory.Steps(call.Events, 1).Should().Equal(
            Emitted,
            $$$"""s|SubWorkflow|Succeeded||{"blockTypeId":"SubWorkflow","caughtBy":"errorPolicy","message":"{{{cycle}}}","nodeId":"s","policy":"EmitError","timestampUtc":"2026-12-17T10:30:00\u002B00:00","type":"InvalidOperationException"}|{{{Inputs}}}|{"_error":{"blockTypeId":"SubWorkflow","code":"block-failed","exceptionType":"InvalidOperationException","message":"{{{cycle}}}","nodeId":"s","timestampUtc":"2026-12-17T10:30:00\u002B00:00"}}""",
            """c|count|Succeeded||-|-|{"Continue":true,"N":1,"Out":"c#1"}""");
    }

    [Fact]
    public async Task A_required_parameter_the_call_does_not_pass_fails_the_call_with_the_finding_of_the_parameter_check()
    {
        var world = HostWorld(new Validator(_ => []));
        var required = Signature(inputs: [("P", PortValueType.OfDeclaration("Color"), false), ("Q", PortValueType.String, true)], outputs: [("Result", PortValueType.String, false)]);
        var linked = MachineCompiledWorkflow.Compile(
            Graph([StartNode(), Lib("c", CountBlock.Id), Output()], [Edge("e0", "start", "c"), Edge("o", "c", "out", ("Out", "Result"))]),
            new CatalogueBlockShapeSource(world.Blocks), required, Compilation, null, A, VersionOf(A));
        var changed = world.World.WithCompiled(world.Root with { Callees = new Dictionary<Guid, MachineCompiledWorkflow> { [A] = linked } });

        var driven = await new MachineReferenceDriver(changed).RunAsync();

        var finding = ReeveWorkflow.Core.Execution.WorkflowStartArguments.Check(required, new Dictionary<string, object?> { ["P"] = new Color(1, 2, 3) }, Registry.Current).Findings.Should().ContainSingle().Subject;
        driven.Outcome.Should().BeOfType<MachineOutcome.Failed>().Which.Failure.Message.Should().Be(
            $"The start was refused (start-arguments-invalid): 1 problem(s), the first is {finding.Code}: {finding.Message}");
    }

    [Theory]
    [InlineData("FailWorkflow")]
    [InlineData("ContinueWithDefault")]
    [InlineData("EmitError")]
    [InlineData("Skip")]
    public async Task A_leaf_runner_built_without_the_hosts_compilation_options_refuses_a_program_with_a_call_before_the_run_starts_under_any_policy(string policyName)
    {
        var policy = Enum.Parse<NodeErrorPolicy>(policyName);
        var world = HostWorld(new Validator(_ => []), new NodeErrorConfig(policy, policy == NodeErrorPolicy.ContinueWithDefault ? "{\"Result\":\"fallback\"}" : null));
        var bare = world.World.WithCompiled(world.Root with { Compilation = null });

        var runner = new MachineLeafRunner(world.Blocks, NullLoggerFactory.Instance, NullHelperResolver.Instance, world.Options, TimeSpan.FromSeconds(5), null);

        var refusedAtPolicy = Record.Exception(() => runner.PolicyFor(world.Program));
        var refused = await Record.ExceptionAsync(() => new MachineReferenceDriver(bare).RunAsync());

        refusedAtPolicy.Should().BeOfType<MachineStepException>().Which.Code.Should().Be(MachineRules.CallVocabularyMissing);
        refused.Should().BeOfType<MachineStepException>().Which.Code.Should().Be(MachineRules.CallVocabularyMissing);
        refused!.Message.Should().Be(
            $"Node 'call' calls workflow {A}, and its arguments are read in the type vocabulary of the host's compilation options, which this leaf runner was built without. Build the runner with the CompilationOptions the host compiles with.");
        world.State.CallLog().Should().BeEmpty();
    }

    [Fact]
    public async Task A_leaf_runner_built_without_compilation_options_runs_a_program_with_no_call()
    {
        var ledger = new RecordingLedger();
        var world = CoreWorld.Custom(
            Graph([StartNode(), Lib("c", CountBlock.Id), Output()], [Edge("e0", "start", "c"), Edge("o", "c", "out", ("Out", "Result"))]),
            Signature(outputs: [("Result", PortValueType.String, false)]), ledger, [new CountBlock(ledger)]);
        var bare = world.World.WithCompiled(world.Root with { Compilation = null }).WithStart(world.BeginWith(new Dictionary<string, object?>()));

        var driven = await new MachineReferenceDriver(bare).RunAsync();

        driven.Outcome.Should().BeOfType<MachineOutcome.Completed>();
    }
}
