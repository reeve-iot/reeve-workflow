using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Tests.TestSupport;
using Xunit;

namespace ReeveWorkflow.Core.Tests.Execution;

/// <summary>The scripting gate admission runs is asked again whenever a parked or recovering run is re-entered.</summary>
public sealed class ResumeScriptingGateTests
{
    [Fact]
    public async Task A_parked_run_whose_owner_lost_scripting_is_failed_on_wake_and_no_block_runs()
    {
        var world = new DurableSleepWorld();
        world.SuspensionSeam = world.Suspensions;
        world.Blocks.PrivilegedTypes.Add(DurableSleepWorld.AfterType);
        var workflowId = world.AddWorkflow(600_000);
        using var engine = world.Engine();
        await engine.ExecuteAsync(workflowId, null, null).WaitAsync(TimeSpan.FromSeconds(10));
        var row = world.Suspensions.SingleRow;

        world.OwnerMayScript = false;

        var context = (await world.Suspensions.TryResolveAsync(row.Id, WorkflowSuspensionStatus.Resumed,
            WorkflowDurableSleep.OutcomeJson(row.ConfigJson, row.SuspendedAtUtc, row.TimeoutAtUtc),
            world.Suspensions.Now, default))!;
        (await world.Resumer(engine).ResumeFromSuspensionAsync(context, default))
            .Should().Be(WorkflowResumeOutcome.Abandoned);

        var run = world.Journal.Runs.Values.Should().ContainSingle().Which;
        run.Status.Should().Be(WorkflowExecutionStatus.Failed);
        run.ErrorMessage.Should().StartWith($"{WorkflowAbandonmentReasons.ScriptingDenied}: {run.WorkflowVersionId}");
        world.Blocks.AfterInputs.Should().BeEmpty("the script after the sleep must not run once the owner lost scripting");
        world.Audit.Kinds.Should().Contain(WorkflowAuditEventKinds.ScriptingDenied);
    }

    [Fact]
    public async Task A_parked_run_whose_owner_still_scripts_resumes()
    {
        var world = new DurableSleepWorld();
        world.SuspensionSeam = world.Suspensions;
        world.Blocks.PrivilegedTypes.Add(DurableSleepWorld.AfterType);
        var workflowId = world.AddWorkflow(600_000);
        using var engine = world.Engine();
        await engine.ExecuteAsync(workflowId, null, null).WaitAsync(TimeSpan.FromSeconds(10));
        var row = world.Suspensions.SingleRow;

        var context = (await world.Suspensions.TryResolveAsync(row.Id, WorkflowSuspensionStatus.Resumed,
            WorkflowDurableSleep.OutcomeJson(row.ConfigJson, row.SuspendedAtUtc, row.TimeoutAtUtc),
            world.Suspensions.Now, default))!;
        (await world.Resumer(engine).ResumeFromSuspensionAsync(context, default))
            .Should().Be(WorkflowResumeOutcome.Resumed);

        world.Blocks.AfterInputs.Should().ContainSingle();
        world.Audit.Kinds.Should().NotContain(WorkflowAuditEventKinds.ScriptingDenied);
    }

    [Fact]
    public async Task A_recovered_run_whose_owner_lost_scripting_is_failed_instead_of_reentered()
    {
        var world = new RunLifecycleWorld(tickBeforeHold: true) { HoldIdempotent = true, OwnerMayScript = false };
        world.PrivilegedTypes.Add("Hold");
        world.Release.TrySetResult();
        var journal = Guid.NewGuid();
        world.Journal.Logs[journal] = new WorkflowExecutionLog(
            journal, null, world.WorkflowId, world.Version.Id, null, WorkflowExecutionStatus.Running, DateTimeOffset.UtcNow);
        var row = world.RunState.Seed(
            world.WorkflowId, WorkflowRunStateStatus.Running, "replica-dead", RunLifecycleWorld.HoldNodeId, null);
        var outputs = new Dictionary<string, IReadOnlyDictionary<string, object?>>
        {
            ["start"] = new Dictionary<string, object?>(),
            ["tick"] = new Dictionary<string, object?>()
        };
        world.RunState.Checkpointed(row, WorkflowRunCheckpoint.Build(
            outputs, TestPrograms.Untyped, RunLifecycleWorld.HoldNodeId, journal, row, "start", null, null,
            RunStateWriteMode.EveryBlock, null, 1 << 20));

        await new WorkflowRunRecoverySweep(world.Engine(), world.RunState,
                new WorkflowRunReentryTests.ClaimsEverythingRunning(world.RunState), new WorkflowRunRecoveryOptions(),
                RunLifecycleWorld.ReplicaId, NullLogger.Instance, world.Resumer(), null, world.Audit)
            .SweepAsync(CancellationToken.None);

        world.HoldEntries.Should().Be(0, "the privileged block the replica died in must not run again");
        world.Journal.Logs[journal].Status.Should().Be(WorkflowExecutionStatus.Failed);
        world.Journal.Logs[journal].ErrorMessage.Should().StartWith(WorkflowAbandonmentReasons.ScriptingDenied);
        world.RunState.Row(row).Status.Should().Be(WorkflowRunStateStatus.Failed);
        world.Audit.Events.Select(e => e.Kind).Should().Contain(WorkflowAuditEventKinds.ScriptingDenied);
    }
}
