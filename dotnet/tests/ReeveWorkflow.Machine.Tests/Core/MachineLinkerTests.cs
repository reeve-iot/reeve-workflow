using System.Reflection;
using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;
using static ReeveWorkflow.Core.Tests.Compilation.CompilerTestGraphs;
using static ReeveWorkflow.Machine.Tests.Core.CallPrograms;
using static ReeveWorkflow.Machine.Tests.Core.ContainerPrograms;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineLinkerTests
{
    private static readonly Guid D = Guid.Parse("0d0d0d0d-0000-0000-0000-00000000000d");

    private static WorkflowDefinition Calling(Guid callee) =>
        Graph([StartNode(), Call("c", callee), Output()], [Edge("e0", "start", "c", ("Name", "Name")), Edge("o", "c", "out", ("Result", "Result"))]);

    private static MachineCompiledWorkflow Diamond(Func<MachineCompiledWorkflow, MachineCompiledWorkflow>? tune = null)
    {
        var d = CalleeOf(D, Callee());
        var b = CalleeOf(B, Calling(D), [d]);
        var c = CalleeOf(C, Calling(D), [d]);
        tune ??= workflow => workflow;
        var root = MachineCompiledWorkflow.CompileCalling(
            Graph([StartNode(), Call("b", B), Call("c", C), Output()],
                [Edge("e0", "start", "b", ("Name", "Name")), Edge("e1", "start", "c", ("Name", "Name")), Edge("o", "c", "out", ("Result", "Result"))]),
            Shapes(), Sig, [b, c, d]);
        return root with { Callees = root.Callees.ToDictionary(entry => entry.Key, entry => tune(entry.Value)) };
    }

    private static MachineCompiledWorkflow Single(Func<MachineCompiledWorkflow, MachineCompiledWorkflow>? tune = null)
    {
        var a = CalleeOf(A, Callee());
        var root = MachineCompiledWorkflow.CompileCalling(Root(Call("call", A)), Shapes(), Sig, [a]);
        return root with { Callees = new Dictionary<Guid, MachineCompiledWorkflow> { [A] = (tune ?? (workflow => workflow))(a) } };
    }

    private sealed class Gate(Func<MachineLinkGateRequest, MachineLinkVerdict?>? answer = null) : ILinkGate
    {
        public List<MachineLinkGateRequest> Asked { get; } = [];

        public ValueTask<MachineLinkVerdict> DecideAsync(MachineLinkGateRequest request, CancellationToken cancellationToken)
        {
            Asked.Add(request);
            return ValueTask.FromResult(answer is null ? MachineLinkVerdict.Allowed : answer(request)!);
        }
    }

    private sealed class ThrowingGate : ILinkGate
    {
        public ValueTask<MachineLinkVerdict> DecideAsync(MachineLinkGateRequest request, CancellationToken cancellationToken) =>
            throw new TimeoutException("the host did not answer");
    }

    [Fact]
    public async Task Each_distinct_callee_is_lowered_once_however_many_sites_call_it()
    {
        var program = await Diamond().LinkAsync(MachineLinkPhase.Start, null, CancellationToken.None);

        program.Instructions.OfType<MachineReturn>().Select(ret => ret.Callee.Target.WorkflowId).Should().BeEquivalentTo([B, C, D]);
        program.Instructions.OfType<MachineCall>().Count(call => call.Target.WorkflowId == D).Should().Be(2);
        program.Versions.Select(version => version.WorkflowId).Skip(1).Should().Equal(new[] { B, C, D }.OrderBy(id => id.ToString("N"), StringComparer.Ordinal));
        program.Instructions.OfType<MachineReturn>().Single(ret => ret.Callee.Target.WorkflowId == D).ReturnSites.Should().HaveCount(2);
    }

    [Fact]
    public async Task The_gate_is_asked_once_per_callee_with_every_caller_and_after_the_program_is_lowered()
    {
        var gate = new Gate();

        await Diamond().LinkAsync(MachineLinkPhase.Start, gate, CancellationToken.None, Checks());

        gate.Asked.Select(asked => asked.CalleeWorkflowId).Should().Equal(B, C, D);
        gate.Asked.Single(asked => asked.CalleeWorkflowId == D).Callers.Select(caller => caller.WorkflowId).Should().BeEquivalentTo([B, C]);
        gate.Asked.Single(asked => asked.CalleeWorkflowId == D).Callers.Select(caller => caller.Site.ToString()).Should().AllBe("c");
        gate.Asked.Should().AllSatisfy(asked => asked.RootWorkflowId.Should().Be(Guid.Parse("11111111-1111-1111-1111-111111111111")));
    }

    [Fact]
    public async Task A_gate_refusal_stops_linking_with_the_reason_of_the_gate_and_asks_no_more()
    {
        var gate = new Gate(request => request.CalleeWorkflowId == C ? MachineLinkVerdict.Refused("Workflow C is disabled.") : MachineLinkVerdict.Allowed);

        var refused = await Record.ExceptionAsync(() => Diamond().LinkAsync(MachineLinkPhase.Start, gate, CancellationToken.None, Checks()));

        refused.Should().BeOfType<MachineLinkException>().Which.Should().Match<MachineLinkException>(ex =>
            ex.Code == MachineLinkRules.GateRefused && ex.Message == "Workflow C is disabled." && ex.Callee == C);
        gate.Asked.Select(asked => asked.CalleeWorkflowId).Should().Equal(B, C);
    }

    [Fact]
    public async Task A_gate_that_answers_nothing_or_throws_refuses_by_name()
    {
        var nothing = await Record.ExceptionAsync(() => Single().LinkAsync(MachineLinkPhase.Start, new Gate(_ => null), CancellationToken.None, Checks()));
        var thrown = await Record.ExceptionAsync(() => Single().LinkAsync(MachineLinkPhase.Start, new ThrowingGate(), CancellationToken.None, Checks()));

        nothing.Should().BeOfType<MachineLinkException>().Which.Message.Should().Be(
            $"The link gate gave no answer for workflow {A} (it returned nothing), so it is not known whether that workflow may be called. Try again, or check the host's link gate.");
        thrown.Should().BeOfType<MachineLinkException>().Which.Should().Match<MachineLinkException>(ex =>
            ex.Code == MachineLinkRules.GateUnanswered && ex.Message.Contains("it threw TimeoutException"));
    }

    [Fact]
    public async Task A_resumed_run_asks_no_gate_and_checks_no_run_policy()
    {
        var gate = new Gate(_ => MachineLinkVerdict.Refused("disabled since"));
        var policy = Single(workflow => workflow with { RunPolicy = new MachineCalleeRunPolicy(5, null) });

        var resumed = await policy.LinkAsync(MachineLinkPhase.Resume, gate, CancellationToken.None);

        resumed.Fingerprint.Should().Be((await Single().LinkAsync(MachineLinkPhase.Start, null, CancellationToken.None)).Fingerprint);
        gate.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task A_callee_that_sets_a_run_policy_is_refused_at_start_with_the_named_code_and_text()
    {
        var timeout = await Record.ExceptionAsync(() => Single(w => w with { RunPolicy = new(30, null) }).LinkAsync(MachineLinkPhase.Start, null, CancellationToken.None));
        var retry = await Record.ExceptionAsync(() => Single(w => w with { RunPolicy = new(null, """{"maxAttempts":3,"initialDelayMs":10,"backoffStrategy":"fixed"}""") }).LinkAsync(MachineLinkPhase.Start, null, CancellationToken.None));
        var both = await Record.ExceptionAsync(() => Single(w => w with { RunPolicy = new(30, """{"maxAttempts":2}""") }).LinkAsync(MachineLinkPhase.Start, null, CancellationToken.None));

        var version = VersionOf(A);
        timeout.Should().BeOfType<MachineLinkException>().Which.Should().Match<MachineLinkException>(ex => ex.Code == MachineLinkRules.CalleeRunPolicy && ex.Message ==
            $"Workflow {A} (version {version}) sets an execution timeout of 30 seconds, which does not apply when another workflow calls it. Remove the setting from the callee, or set 'timeoutSeconds', 'retryCount' and 'retryEnabled' on the call node 'call' of workflow 11111111-1111-1111-1111-111111111111 instead.");
        retry.Should().BeOfType<MachineLinkException>().Which.Message.Should().Contain("sets a run retry policy of 3 attempts, which");
        both.Should().BeOfType<MachineLinkException>().Which.Message.Should().Contain("sets an execution timeout of 30 seconds and a run retry policy of 2 attempts, which");
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(null, """{"maxAttempts":1}""")]
    [InlineData(null, "this is not json")]
    [InlineData(null, "")]
    public async Task A_timeout_of_zero_one_attempt_and_a_malformed_policy_are_no_run_policy(int? seconds, string? retry)
    {
        var program = await Single(w => w with { RunPolicy = new(seconds, retry) }).LinkAsync(MachineLinkPhase.Start, null, CancellationToken.None);

        program.Instructions.OfType<MachineCall>().Should().HaveCount(1);
    }

    [Fact]
    public async Task The_run_policy_is_refused_before_the_gate_is_asked()
    {
        var gate = new Gate();

        var refused = await Record.ExceptionAsync(() => Diamond(w => w.WorkflowId == D ? w with { RunPolicy = new(30, null) } : w).LinkAsync(MachineLinkPhase.Start, gate, CancellationToken.None, Checks()));

        refused.Should().BeOfType<MachineLinkException>().Which.Code.Should().Be(MachineLinkRules.CalleeRunPolicy);
        gate.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task A_root_that_calls_itself_is_a_callee_of_itself_and_its_own_run_policy_then_refuses_the_start()
    {
        var self = MachineCompiledWorkflow.CompileCalling(
            Graph([StartNode(), Call("call", Guid.Parse("11111111-1111-1111-1111-111111111111")), Output()],
                [Edge("e0", "start", "call", ("Name", "Name")), Edge("o", "call", "out", ("Result", "Result"))]),
            Shapes(), Sig, [], callsItself: true);
        var gate = new Gate();

        var program = await self.LinkAsync(MachineLinkPhase.Start, gate, CancellationToken.None, Checks());
        var refused = await Record.ExceptionAsync(() => (self with { RunPolicy = new(10, null) }).LinkAsync(MachineLinkPhase.Start, null, CancellationToken.None));

        program.Instructions.OfType<MachineReturn>().Should().ContainSingle().Which.Callee.Target.WorkflowId.Should().Be(self.WorkflowId);
        gate.Asked.Should().ContainSingle().Which.CalleeWorkflowId.Should().Be(self.WorkflowId);
        refused.Should().BeOfType<MachineLinkException>().Which.Code.Should().Be(MachineLinkRules.CalleeRunPolicy);
    }

    [Fact]
    public async Task A_callee_the_source_cannot_answer_for_is_refused_by_name_in_each_form()
    {
        var root = Single();
        var unpinned = await Record.ExceptionAsync(() => MachineLinker.LinkAsync(Request(root, new Dictionary<Guid, Guid>(), root.Callees), CancellationToken.None));
        var missing = await Record.ExceptionAsync(() => MachineLinker.LinkAsync(Request(root, Pins(root), new Dictionary<Guid, MachineCompiledWorkflow>()), CancellationToken.None));
        var other = await Record.ExceptionAsync(() => MachineLinker.LinkAsync(Request(root, Pins(root, [A]), root.Callees), CancellationToken.None));
        var invalid = await Record.ExceptionAsync(() => MachineLinker.LinkAsync(
            Request(root, Pins(root), new Dictionary<Guid, MachineCompiledWorkflow> { [A] = root.Callees[A] with { Verdict = root.Callees[A].Verdict with { IsValid = false } } }), CancellationToken.None));

        unpinned.Should().BeOfType<MachineLinkException>().Which.Message.Should().Be(
            $"Node 'call' calls workflow {A}, which the run's pinned versions do not hold. Start the run again, so that the versions are pinned.");
        missing.Should().BeOfType<MachineLinkException>().Which.Message.Should().Be(
            $"The callee source holds no version {VersionOf(A)} of workflow {A}, which node 'call' calls. Restore the version, or start the run again.");
        other.Should().BeOfType<MachineLinkException>().Which.Message.Should().StartWith($"The callee source answered version {VersionOf(A)} of workflow {A}");
        invalid.Should().BeOfType<MachineLinkException>().Which.Message.Should().Be(
            $"The callee source answered workflow {A} version {VersionOf(A)} as not compiling. Fix the callee, or start the run again.");
        new[] { unpinned, missing, other, invalid }.Should().AllSatisfy(ex => ((MachineLinkException)ex!).Code.Should().Be(MachineLinkRules.CalleeUnavailable));
    }

    [Fact]
    public async Task A_callee_changed_after_the_start_does_not_change_a_resumed_program_and_a_changed_compile_is_a_mismatch()
    {
        var started = await Single().LinkAsync(MachineLinkPhase.Start, null, CancellationToken.None);
        var gate = new Gate(_ => MachineLinkVerdict.Refused("the callee is disabled now"));
        var later = Single(workflow => workflow with { RunPolicy = new(5, """{"maxAttempts":4}"""), OwnerId = workflow.OwnerId });

        var resumed = await later.LinkAsync(MachineLinkPhase.Resume, gate, CancellationToken.None);
        var recompiled = Single(workflow => workflow with { Verdict = workflow.Verdict with { DependencyHash = "another-hash" } });
        var mismatch = await recompiled.LinkAsync(MachineLinkPhase.Resume, null, CancellationToken.None);

        resumed.Fingerprint.Should().Be(started.Fingerprint);
        gate.Asked.Should().BeEmpty();
        mismatch.Fingerprint.Should().NotBe(started.Fingerprint);
    }

    [Fact]
    public async Task The_fingerprint_follows_the_callee_version_and_owner_and_not_the_order_callees_are_given_in()
    {
        var program = await Diamond().LinkAsync(MachineLinkPhase.Resume, null, CancellationToken.None);
        var d = CalleeOf(D, Callee());
        var b = CalleeOf(B, Calling(D), [d]);
        var c = CalleeOf(C, Calling(D), [d]);
        var swapped = MachineCompiledWorkflow.CompileCalling(
            Graph([StartNode(), Call("c", C), Call("b", B), Output()],
                [Edge("e0", "start", "b", ("Name", "Name")), Edge("e1", "start", "c", ("Name", "Name")), Edge("ecb", "c", "b"), Edge("o", "b", "out", ("Result", "Result"))]),
            Shapes(), Sig, [b, c, d]);
        var otherOwner = Diamond(w => w.WorkflowId == D ? w with { OwnerId = Guid.NewGuid() } : w);
        var otherDigest = Diamond(w => w.WorkflowId == D ? w with { Verdict = w.Verdict with { DefinitionDigest = "digest" } } : w);

        var swappedProgram = await swapped.LinkAsync(MachineLinkPhase.Resume, null, CancellationToken.None);
        swappedProgram.Versions.Select(version => version.WorkflowId).Should().Equal(program.Versions.Select(version => version.WorkflowId), "the order the callees are found in does not move them");
        swappedProgram.Instructions.OfType<MachineReturn>().Select(ret => ret.Callee.Target.WorkflowId).Should().Equal(program.Instructions.OfType<MachineReturn>().Select(ret => ret.Callee.Target.WorkflowId));
        swappedProgram.Instructions.OfType<MachineCall>().Take(2).Select(call => call.Node.ToString()).Should().Equal("c", "b");
        (await otherOwner.LinkAsync(MachineLinkPhase.Resume, null, CancellationToken.None)).Fingerprint.Should().NotBe(program.Fingerprint);
        (await otherDigest.LinkAsync(MachineLinkPhase.Resume, null, CancellationToken.None)).Fingerprint.Should().NotBe(program.Fingerprint);
    }

    private sealed class NotTheStandardCall : IWorkflowBlockFactory, IWorkflowBlockPlugin
    {
        public string BlockTypeId => "SubWorkflow";
        public string DisplayName => "Not the standard call";
        public string Description => "";
        public string Category => "test";
        public IReadOnlyCollection<BlockPortDefinition> Inputs => [new("WorkflowId", "WorkflowId", PortValueType.String, true)];
        public IReadOnlyCollection<BlockPortDefinition> Outputs => [];

        public IWorkflowBlockPlugin Create() => this;

        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>());
    }

    private static MachineLinkStartChecks Checks(IWorkflowBlocks? blocks = null, WorkflowGraphExecutorOptions? options = null) => new(
        blocks ?? ReeveWorkflow.Machine.Tests.Leaf.LeafWorld.BlocksWith(new CountBlock(new RecordingLedger()), new ReeveWorkflow.Machine.Tests.Leaf.SourceBlock()),
        options ?? new WorkflowGraphExecutorOptions(), CoreWorld.Start);

    [Fact]
    public async Task The_start_refusals_apply_to_the_linked_program_before_the_gate_is_asked()
    {
        var withoutCount = ReeveWorkflow.Machine.Tests.Leaf.LeafWorld.BlocksWith(new ReeveWorkflow.Machine.Tests.Leaf.SourceBlock());
        var notStandard = ReeveWorkflow.Machine.Tests.Leaf.LeafWorld.BlocksWith(new CountBlock(new RecordingLedger()), new NotTheStandardCall());
        var unappliable = Single(workflow => workflow with
        {
            Program = CalleeOf(A, Graph([StartNode(), Lib("c", CountBlock.Id, ("retryCount", 60), ("retryEnabled", true), ("retryBackoffSeconds", 1)), Output()],
                [Edge("e0", "start", "c", ("Name", "In")), Edge("o", "c", "out", ("Out", "Result"))])).Program,
        });
        var cases = new (string Label, MachineCompiledWorkflow Root, MachineLinkStartChecks Checks, string Code)[]
        {
            ("a callee block that is not registered", Single(), Checks(withoutCount), MachineRules.BlockNotRegistered),
            ("a durable sleep in a callee", Single(), Checks(options: new WorkflowGraphExecutorOptions { DurableSleepBlockTypeIds = [CountBlock.Id] }), MachineRules.DurableSleepNotLowered),
            ("a call factory that is not the standard one", Single(), Checks(notStandard), MachineRules.CallFactoryNotStandard),
            ("a retry delay that cannot be applied in a callee", unappliable, Checks(), MachineRules.ResilienceNotApplicable),
        };

        foreach (var (label, root, checks, code) in cases)
        {
            var gate = new Gate();
            var refused = await Record.ExceptionAsync(() => root.LinkAsync(MachineLinkPhase.Start, gate, CancellationToken.None, checks));

            refused.Should().BeOfType<MachineStepException>(label).Which.Code.Should().Be(code, label);
            gate.Asked.Should().BeEmpty(label);
        }
    }

    [Fact]
    public async Task A_start_request_with_a_gate_and_no_start_checks_is_refused_before_anything_is_asked()
    {
        var gate = new Gate();

        var refused = await Record.ExceptionAsync(() => Single().LinkAsync(MachineLinkPhase.Start, gate, CancellationToken.None));
        var resumed = await Single().LinkAsync(MachineLinkPhase.Resume, gate, CancellationToken.None);
        var withoutGate = await Single().LinkAsync(MachineLinkPhase.Start, null, CancellationToken.None);

        refused.Should().BeOfType<MachineLinkException>().Which.Code.Should().Be(MachineLinkRules.StartChecksMissing);
        gate.Asked.Should().BeEmpty();
        resumed.Fingerprint.Should().Be(withoutGate.Fingerprint);
    }

    [Fact]
    public async Task A_program_that_passes_the_start_refusals_reaches_the_gate()
    {
        var gate = new Gate();

        await Single().LinkAsync(MachineLinkPhase.Start, gate, CancellationToken.None, Checks());

        gate.Asked.Should().ContainSingle();
    }

    [Fact]
    public async Task A_callee_whose_declared_outputs_differ_from_the_ports_the_call_was_compiled_against_is_refused()
    {
        var changed = Single(workflow => workflow with
        {
            Program = CalleeOf(A, Graph([StartNode(), Lib("src", ReeveWorkflow.Machine.Tests.Leaf.SourceBlock.Id), Output()], [Edge("e0", "start", "src"), Edge("o", "src", "out", ("Num", "Result"))]),
                signature: Signature(inputs: [("Name", PortValueType.String, false)], outputs: [("Result", PortValueType.Number, false)])).Program,
        });

        var refused = await Record.ExceptionAsync(() => changed.LinkAsync(MachineLinkPhase.Start, null, CancellationToken.None));

        refused.Should().BeOfType<MachineLinkException>().Which.Message.Should().StartWith("Node 'call' was compiled against output 'Result' of type String");
    }

    [Fact]
    public async Task A_passthrough_input_the_callee_does_not_return_is_linked_and_one_the_callee_returns_is_checked_against_it()
    {
        static MachineCompiledWorkflow Passing(MachineCompiledWorkflow compiledAgainst, MachineCompiledWorkflow linked)
        {
            var call = Call("call", A);
            call.Passthrough = ["Name"];
            var root = MachineCompiledWorkflow.CompileCalling(
                Graph([StartNode(), call, Output()], [Edge("e0", "start", "call", ("Name", "Name")), Edge("o", "call", "out", ("Name", "Result"))]), Shapes(), Sig, [compiledAgainst]);
            return root with { Callees = new Dictionary<Guid, MachineCompiledWorkflow> { [A] = linked } };
        }

        static CanvasSignature Returning(PortValueType name) =>
            Signature(inputs: [("Name", PortValueType.String, false)], outputs: [("Result", PortValueType.String, false), ("Name", name, false)]);
        var plain = CalleeOf(A, Callee());

        var linked = await Passing(plain, plain).LinkAsync(MachineLinkPhase.Start, null, CancellationToken.None);
        var refused = await Record.ExceptionAsync(() => Passing(CalleeOf(A, Callee(), signature: Returning(PortValueType.String)), CalleeOf(A, Callee(), signature: Returning(PortValueType.Number)))
            .LinkAsync(MachineLinkPhase.Start, null, CancellationToken.None));

        linked.Instructions.OfType<MachineCall>().Should().ContainSingle().Which.Target.WorkflowId.Should().Be(A);
        refused.Should().BeOfType<MachineLinkException>().Which.Message.Should().StartWith("Node 'call' was compiled against output 'Name' of type String");
    }

    [Fact]
    public void A_call_node_with_outputs_of_its_own_does_not_compile()
    {
        var call = Call("call", A);
        call.OutputPorts = [new SubCanvasOutputPortDefinition { Name = "Own", DisplayName = "Own", Type = "String" }];

        var refused = Record.Exception(() => MachineCompiledWorkflow.CompileCalling(Root(call), Shapes(), Sig, [CalleeOf(A, Callee())]));

        refused.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Contain(CompilationRules.DeclaredOutputsUnsupported);
    }

    [Fact]
    public async Task Every_call_site_of_a_known_callee_is_checked_and_the_exception_names_the_callee()
    {
        var current = CalleeOf(D, Callee());
        var declaredMore = CalleeOf(D, Callee(), signature: Signature(inputs: [("Name", PortValueType.String, false)], outputs: [("Result", PortValueType.String, false), ("Extra", PortValueType.String, false)]));
        var declaredOtherType = CalleeOf(D, Graph([StartNode(), Lib("src", ReeveWorkflow.Machine.Tests.Leaf.SourceBlock.Id), Output()], [Edge("e0", "start", "src"), Edge("o", "src", "out", ("Num", "Result"))]), signature: Signature(inputs: [("Name", PortValueType.String, false)], outputs: [("Result", PortValueType.Number, false)]));
        var cases = new[]
        {
            ("an output the callee no longer declares", declaredMore, PortValueType.String, "declares no such output"),
            ("an output of another type", declaredOtherType, PortValueType.Number, "declares"),
        };

        foreach (var (label, compiledAgainst, resultType, text) in cases)
        {
            var b = CalleeOf(B, Calling(D), [current]);
            var c = CalleeOf(C, Calling(D), [compiledAgainst], Signature(inputs: [("Name", PortValueType.String, false)], outputs: [("Result", resultType, false)]));
            var root = MachineCompiledWorkflow.CompileCalling(
                Graph([StartNode(), Call("b", B), Call("c", C), Output()], [Edge("e0", "start", "b", ("Name", "Name")), Edge("e1", "start", "c", ("Name", "Name")), Edge("o", "b", "out", ("Result", "Result"))]),
                Shapes(), Sig, [b, c, current]);

            var refused = await Record.ExceptionAsync(() => root.LinkAsync(MachineLinkPhase.Start, null, CancellationToken.None));

            var link = refused.Should().BeOfType<MachineLinkException>(label).Subject;
            link.Message.Should().Contain(text, label).And.Contain(D.ToString(), label);
            link.Callee.Should().Be(D, label);
            link.Node!.ToString().Should().Contain("c", label);
        }
    }

    [Fact]
    public void Every_public_type_of_the_machine_is_experimental()
    {
        var offenders = typeof(MachineProgram).Assembly.GetExportedTypes()
            .Where(type => type.GetCustomAttributes<System.Diagnostics.CodeAnalysis.ExperimentalAttribute>().All(attribute => attribute.DiagnosticId != "RWMACHINE001"))
            .Select(type => type.FullName)
            .ToList();

        offenders.Should().BeEmpty();
    }

    private static Dictionary<Guid, Guid> Pins(MachineCompiledWorkflow root, IEnumerable<Guid>? skip = null) =>
        root.Callees.Values.Where(callee => skip is null || !skip.Contains(callee.WorkflowId)).ToDictionary(callee => callee.WorkflowId, callee => callee.Verdict.WorkflowVersionId)
            .Concat(skip?.ToDictionary(id => id, _ => Guid.NewGuid()) ?? [])
            .ToDictionary(entry => entry.Key, entry => entry.Value);

    private static MachineLinkRequest Request(MachineCompiledWorkflow root, IReadOnlyDictionary<Guid, Guid> pins, IReadOnlyDictionary<Guid, MachineCompiledWorkflow> callees) =>
        new(root.Program, root.Verdict, root.WorkflowId, root.OwnerId, root.RunPolicy, pins, new Table(callees), MachineLinkPhase.Start);

    private sealed class Table(IReadOnlyDictionary<Guid, MachineCompiledWorkflow> callees) : IMachineCalleeSource
    {
        public ValueTask<MachineCallee?> LoadAsync(Guid workflowId, Guid versionId, CancellationToken cancellationToken) =>
            ValueTask.FromResult(callees.TryGetValue(workflowId, out var callee) ? new MachineCallee(callee.Program, callee.Verdict, callee.OwnerId, callee.RunPolicy) : null);
    }
}
