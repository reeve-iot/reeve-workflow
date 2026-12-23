using AwesomeAssertions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;
using static ReeveWorkflow.Machine.Tests.Core.CoreWorld;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class MachineCoreCanonicalOutputTests
{
    private static readonly MachineNodePath E = MachineNodePath.Of("e");

    [Fact]
    public async Task A_leaf_output_that_passes_the_output_gate_and_cannot_be_written_fails_the_leaf_as_not_canonical_without_a_retry_and_without_escaping_the_policy()
    {
        var world = LibraryPrograms.BoomWorld(NodeErrorPolicy.FailWorkflow);
        var image = MachineCore.Start(world.Linked, world.Policy, world.Begin(), Start).Image;
        var invoke = (InvokeLeaf)MachineCore.Decide(world.Program, world.Policy, image, Start);
        image = MachineCore.Apply(world.Program, world.Policy, image, new LeafStarted(invoke.Node), Start).Image;

        var answer = await world.Runner.RunAsync(world.Program, image, invoke, world.NewServices(), CancellationToken.None);

        var error = answer.Should().BeOfType<LeafFailed>().Subject.Error;
        (error.Code, error.Retryable, error.EscapesPolicy, error.ExceptionType).Should().Be((RunImageRules.OutputNotCanonical, false, false, nameof(RunImageException)));
        error.Message.Should().Contain("'Out'").And.Contain("'e'");
    }

    [Fact]
    public async Task Under_FailWorkflow_a_non_canonical_output_ends_the_run_failed_at_the_node()
    {
        var world = LibraryPrograms.BoomWorld(NodeErrorPolicy.FailWorkflow);

        var run = await new MachineReferenceDriver(world.World).RunAsync(world.Begin());

        var failure = run.Outcome.Should().BeOfType<MachineOutcome.Failed>().Subject.Failure;
        (failure.Code, failure.NodeId, failure.BlockTypeId).Should().Be((RunImageRules.OutputNotCanonical, "e", EmitBlock.Id));
        run.Events.OfType<NodeFinished>().Single().Status.Should().Be(WorkflowExecutionStepStatus.Failed);
    }

    [Fact]
    public async Task Under_EmitError_a_non_canonical_output_becomes_the_error_output_and_the_run_goes_on()
    {
        var world = LibraryPrograms.BoomWorld(NodeErrorPolicy.EmitError);

        var run = await new MachineReferenceDriver(world.World).RunAsync(world.Begin());

        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        var step = run.Events.OfType<NodeFinished>().Single();
        step.Status.Should().Be(WorkflowExecutionStepStatus.Succeeded);
        step.Outputs!["_error"].GetProperty("code").GetString().Should().Be(RunImageRules.OutputNotCanonical);
    }

    [Fact]
    public async Task Under_Skip_a_non_canonical_output_skips_the_node_and_the_run_goes_on()
    {
        var world = LibraryPrograms.BoomWorld(NodeErrorPolicy.Skip);

        var run = await new MachineReferenceDriver(world.World).RunAsync(world.Begin());

        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        run.Events.OfType<NodeFinished>().Single().Status.Should().Be(WorkflowExecutionStepStatus.Skipped);
    }

    [Fact]
    public async Task Under_ContinueWithDefault_a_non_canonical_output_takes_the_default_and_the_run_goes_on()
    {
        var world = LibraryPrograms.BoomWorld(NodeErrorPolicy.ContinueWithDefault, "{}");

        var run = await new MachineReferenceDriver(world.World).RunAsync(world.Begin());

        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        var step = run.Events.OfType<NodeFinished>().Single();
        step.Status.Should().Be(WorkflowExecutionStepStatus.Succeeded);
        step.Error!.ErrorJson.Should().Contain("RunImageException");
    }
}
