using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;
using static ReeveWorkflow.Machine.Tests.Core.ContainerPrograms;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineStartAdmissionTests
{
    private const string Unanswered = "Whether this workflow may start could not be answered.";

    private static readonly Guid TriggerId = Guid.Parse("66666666-6666-6666-6666-666666666666");

    private static readonly IReadOnlyDictionary<string, object?> ColorArguments = new Dictionary<string, object?> { ["P"] = new MachineCallArgumentTests.Color(1, 2, 3) };

    private sealed class TriggerCheck : IExpressionNamespaceStaticCheck
    {
        public string Namespace => "trigger";

        public NamespacePathCheckAnswer CheckWithKeyType(IReadOnlyList<string> segments) =>
            segments is ["k"] ? new(NamespacePathCheck.Yes, "String") : NamespacePathCheckAnswer.No;
    }

    private sealed class Validator(Func<WorkflowStartArgumentsRequest, CancellationToken, IReadOnlyList<WorkflowValidationFinding>?> answer) : IWorkflowStartArgumentValidator
    {
        public List<WorkflowStartArgumentsRequest> Asked { get; } = [];

        public ValueTask<IReadOnlyList<WorkflowValidationFinding>> ValidateAsync(WorkflowStartArgumentsRequest request, CancellationToken cancellationToken)
        {
            Asked.Add(request);
            return ValueTask.FromResult(answer(request, cancellationToken)!);
        }
    }

    private static CompilationOptions Compilation(bool withTrigger = false) => withTrigger
        ? new CompilationOptions
        {
            TypeRegistry = MachineCallArgumentTests.HostCompilation.TypeRegistry,
            NamespaceRegistrations = [new("trigger", 1, new TriggerCheck(), (_, _) => throw new InvalidOperationException("no resolver"))],
        }
        : MachineCallArgumentTests.HostCompilation;

    private static CoreWorld RootWorld(CanvasSignature? signature = null, bool withTrigger = false)
    {
        var ledger = new RecordingLedger();
        return CoreWorld.Custom(
            Graph([StartNode(), Lib("c", CountBlock.Id), Output()], [Edge("e0", "start", "c"), Edge("o", "c", "out", ("Out", "Result"))]),
            signature ?? Signature(inputs: [("P", PortValueType.OfDeclaration("Color"), false)], outputs: [("Result", PortValueType.String, false)]),
            ledger, [new CountBlock(ledger)], compilation: Compilation(withTrigger));
    }

    private static WorkflowStartRequest RequestFor(CoreWorld world, Guid? triggerId = null) =>
        new(world.Root.WorkflowId, world.Root.Verdict.WorkflowVersionId, triggerId is null ? WorkflowStartKind.Manual : WorkflowStartKind.Trigger) { TriggerId = triggerId };

    private static IServiceProvider Services(IWorkflowStartArgumentValidator? validator)
    {
        var services = new ServiceCollection();
        if (validator is not null)
            services.AddSingleton(validator);
        return services.BuildServiceProvider();
    }

    private static Task Ask(
        CoreWorld world, MachineRunStart start, IWorkflowStartArgumentValidator? validator, WorkflowStartRequest? request = null,
        CancellationToken cancellationToken = default, MachineLeafRunner? runner = null) =>
        MachineStartAdmission.AdmitArgumentsAsync(
            runner ?? world.Runner, world.Root.Root(), start, request ?? RequestFor(world, start.TriggerId), Services(validator), cancellationToken);

    private static MachineRunStart Fired(CoreWorld world, string key) =>
        world.BeginWith(ColorArguments, TriggerId, new TriggerEnvelope(CoreWorld.Start, new Dictionary<string, object?> { [key] = "door" }));

    private static WorkflowValidationFinding Refusal() => new("host-says-no", "that is not a light.") { Parameter = "P" };

    private static Validator Unasked() => new((_, _) => throw new InvalidOperationException("asked"));

    private static Task<MachineOneXEngineRuns> RunOneX(CoreWorld world, IWorkflowStartArgumentValidator validator) =>
        MachineOneXEngine.RunAsync(world.Root, world.Blocks, ColorArguments,
            new MachineOneXEngineOptions { Clock = world.World.Tracking, Ledger = world.State, Compilation = Compilation(), Validator = validator });

    [Fact]
    public async Task The_validator_is_asked_once_with_the_request_given_and_the_arguments_1x_asks_it_at_a_root_start()
    {
        var world = RootWorld();
        var validator = new Validator((_, _) => []);
        var oneXValidator = new Validator((_, _) => []);
        var request = RequestFor(world);

        await Ask(world, world.BeginWith(ColorArguments), validator, request);
        var oneX = await RunOneX(RootWorld(), oneXValidator);

        oneX.Failure.Should().BeNull();
        var asked = validator.Asked.Should().ContainSingle().Subject;
        asked.Start.Should().BeSameAs(request);
        asked.Arguments.Should().ContainSingle().Which.Should().Be(new WorkflowStartArgument("P", "Color", new MachineCallArgumentTests.Color(1, 2, 3)));
        oneXValidator.Asked.Should().ContainSingle().Which.Arguments.Should().BeEquivalentTo(asked.Arguments);
        oneXValidator.Asked[0].Start.Should().Be(request);
    }

    [Fact]
    public async Task A_start_with_a_trigger_and_a_valid_payload_asks_the_validator_what_1x_asks_with_the_trigger_id_in_the_request()
    {
        var world = RootWorld(withTrigger: true);
        var oneXWorld = RootWorld(withTrigger: true);
        var validator = new Validator((_, _) => []);
        var oneXValidator = new Validator((_, _) => []);
        var oneXEngine = MachineOneXEngine.Create(
            oneXWorld.Root, oneXWorld.Blocks, oneXWorld.World.Tracking, compilation: Compilation(true),
            wiring: new MachineOneXWiring { Validator = oneXValidator, Ledger = oneXWorld.State });
        var fire = new WorkflowFire { TriggerId = TriggerId, FiredAtUtc = CoreWorld.Start, Payload = new Dictionary<string, object?> { ["k"] = "door" } };

        await Ask(world, Fired(world, "k"), validator);
        await oneXEngine.PumpAsync(oneXEngine.StartAsync(ColorArguments, fire: fire));

        var asked = validator.Asked.Should().ContainSingle().Subject;
        asked.Start.TriggerId.Should().Be(TriggerId);
        var oneXAsked = oneXValidator.Asked.Should().ContainSingle().Subject;
        oneXAsked.Start.TriggerId.Should().Be(TriggerId);
        oneXAsked.Arguments.Should().BeEquivalentTo(asked.Arguments);
    }

    [Fact]
    public async Task Findings_of_the_validator_refuse_the_start_as_1x_refuses_it()
    {
        var world = RootWorld();

        var refused = await Record.ExceptionAsync(() => Ask(world, world.BeginWith(ColorArguments), new Validator((_, _) => [Refusal()])));
        var oneX = await RunOneX(RootWorld(), new Validator((_, _) => [Refusal()]));

        var findings = refused.Should().BeOfType<WorkflowStartFindingsException>().Subject;
        findings.Reason.Should().Be(WorkflowFailureReasons.StartArgumentsInvalid);
        findings.Findings.Should().Equal(Refusal());
        findings.WorkflowId.Should().Be(world.Root.WorkflowId);
        findings.WorkflowVersionId.Should().Be(world.Root.Verdict.WorkflowVersionId);
        var oneXFindings = oneX.Failure.Should().BeOfType<WorkflowStartFindingsException>().Subject;
        (oneXFindings.Reason, oneXFindings.Message).Should().Be((findings.Reason, findings.Message));
        oneXFindings.Findings.Should().Equal(findings.Findings);
    }

    [Fact]
    public async Task A_validator_that_throws_refuses_with_admission_faulted_and_keeps_the_fault()
    {
        var world = RootWorld();
        var fault = new TimeoutException("the host did not answer");

        var refused = await Record.ExceptionAsync(() => Ask(world, world.BeginWith(ColorArguments), new Validator((_, _) => throw fault)));

        var refusal = refused.Should().BeOfType<WorkflowStartRefusedException>().Subject;
        refusal.Code.Should().Be(WorkflowStartRefusalCodes.AdmissionFaulted);
        refusal.Message.Should().Be(Unanswered);
        refusal.InnerException.Should().BeSameAs(fault);
    }

    [Fact]
    public async Task A_validator_that_answers_nothing_refuses_with_admission_faulted_and_no_fault()
    {
        var world = RootWorld();

        var refused = await Record.ExceptionAsync(() => Ask(world, world.BeginWith(ColorArguments), new Validator((_, _) => null)));

        var refusal = refused.Should().BeOfType<WorkflowStartRefusedException>().Subject;
        refusal.Code.Should().Be(WorkflowStartRefusalCodes.AdmissionFaulted);
        refusal.Message.Should().Be(Unanswered);
        refusal.InnerException.Should().BeNull();
    }

    [Fact]
    public async Task The_token_of_the_caller_reaches_the_validator_and_its_cancellation_propagates()
    {
        var world = RootWorld();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var validator = new Validator((_, token) =>
        {
            token.ThrowIfCancellationRequested();
            return [];
        });

        var asking = () => Ask(world, world.BeginWith(ColorArguments), validator, cancellationToken: cancelled.Token);

        await asking.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_cancellation_the_caller_did_not_ask_for_is_a_fault_of_the_validator()
    {
        var world = RootWorld();
        var fault = new OperationCanceledException("the host gave up");

        var refused = await Record.ExceptionAsync(() => Ask(world, world.BeginWith(ColorArguments), new Validator((_, _) => throw fault)));

        var refusal = refused.Should().BeOfType<WorkflowStartRefusedException>().Subject;
        refusal.Code.Should().Be(WorkflowStartRefusalCodes.AdmissionFaulted);
        refusal.InnerException.Should().BeSameAs(fault);
    }

    [Fact]
    public async Task A_missing_parameter_is_refused_with_the_finding_of_the_1x_check_and_the_validator_is_not_asked()
    {
        var signature = Signature(
            inputs: [("P", PortValueType.OfDeclaration("Color"), false), ("Q", PortValueType.String, true)], outputs: [("Result", PortValueType.String, false)]);
        var world = RootWorld(signature);
        var validator = Unasked();

        var refused = await Record.ExceptionAsync(() => Ask(world, world.BeginWith(ColorArguments), validator));

        var finding = refused.Should().BeOfType<WorkflowStartFindingsException>().Which.Findings.Should().ContainSingle().Subject;
        (finding.Code, finding.Parameter).Should().Be((WorkflowStartArgumentCodes.Missing, "Q"));
        validator.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task A_parameter_that_does_not_read_as_its_type_is_refused_and_the_validator_is_not_asked()
    {
        var world = RootWorld();
        var validator = Unasked();

        var refused = await Record.ExceptionAsync(() => Ask(world, world.BeginWith(new Dictionary<string, object?> { ["P"] = "not a color" }), validator));

        refused.Should().BeOfType<WorkflowStartFindingsException>().Which.Findings.Should().ContainSingle()
            .Which.Code.Should().Be(WorkflowStartArgumentCodes.TypeMismatch);
        validator.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task A_payload_field_that_does_not_read_as_its_term_is_refused_and_the_validator_is_not_asked()
    {
        var world = RootWorld(withTrigger: true);
        var validator = Unasked();
        var start = world.BeginWith(ColorArguments, TriggerId, new TriggerEnvelope(CoreWorld.Start, new Dictionary<string, object?> { ["k"] = 5 }));

        var refused = await Record.ExceptionAsync(() => Ask(world, start, validator));

        var finding = refused.Should().BeOfType<WorkflowStartFindingsException>().Which.Findings.Should().ContainSingle().Subject;
        (finding.Code, finding.Parameter).Should().Be((WorkflowStartArgumentCodes.TypeMismatch, "trigger.k"));
        validator.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task The_validator_is_not_asked_when_no_argument_holds_a_host_type()
    {
        var world = RootWorld(Signature(inputs: [("S", PortValueType.String, false)], outputs: [("Result", PortValueType.String, false)]));
        var validator = Unasked();

        await Ask(world, world.BeginWith(new Dictionary<string, object?> { ["S"] = "x" }), validator);

        validator.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task A_host_without_a_validator_asks_no_one()
    {
        var world = RootWorld();

        var asking = () => Ask(world, world.BeginWith(ColorArguments), null);

        await asking.Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_runner_without_compilation_options_refuses_a_workflow_with_parameters_as_Start_does()
    {
        var world = RootWorld();
        var bare = world.World.WithCompiled(world.Root with { Compilation = null }).BootForStart();
        var start = world.BeginWith(ColorArguments);
        var validator = Unasked();

        var refused = await Record.ExceptionAsync(() => Ask(world, start, validator, runner: bare.Runner));
        var started = Record.Exception(() => MachineCore.Start(bare.Linked!, bare.Policy, start, CoreWorld.Start));

        refused.Should().BeOfType<RunImageException>().Which.Code.Should().Be(RunImageRules.ConstantNotCanonical);
        started.Should().BeOfType<RunImageException>().Which.Code.Should().Be(RunImageRules.ConstantNotCanonical);
        refused.Message.Should().Be(started!.Message);
        validator.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task A_runner_without_compilation_options_asks_no_one_for_a_start_that_has_nothing_to_read()
    {
        var world = RootWorld(Signature(outputs: [("Result", PortValueType.String, false)]));
        var bare = world.World.WithCompiled(world.Root with { Compilation = null }).BootForStart();
        var validator = Unasked();

        var asking = () => Ask(world, world.BeginWith(new Dictionary<string, object?>()), validator, runner: bare.Runner);

        await asking.Should().NotThrowAsync();
        validator.Asked.Should().BeEmpty();
    }

    [Theory]
    [InlineData("WorkflowId")]
    [InlineData("VersionId")]
    [InlineData("TriggerId")]
    public async Task A_request_that_describes_another_start_is_refused_by_the_field_that_differs(string field)
    {
        var world = RootWorld();
        var validator = Unasked();
        var request = RequestFor(world) with
        {
            WorkflowId = field == "WorkflowId" ? Guid.NewGuid() : world.Root.WorkflowId,
            VersionId = field == "VersionId" ? Guid.NewGuid() : world.Root.Verdict.WorkflowVersionId,
            TriggerId = field == "TriggerId" ? TriggerId : null,
        };

        var refused = await Record.ExceptionAsync(() => Ask(world, world.BeginWith(ColorArguments), validator, request));

        var refusal = refused.Should().BeOfType<ArgumentException>().Subject;
        refusal.ParamName.Should().Be("request");
        refusal.Message.Should().Contain(field).And.Contain("the request must describe this start");
        validator.Asked.Should().BeEmpty();
    }
}
