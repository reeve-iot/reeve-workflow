#pragma warning disable RWMACHINE001

using AwesomeAssertions;
using ReeveWorkflow.Core.Hosting;

namespace ReeveWorkflow.EntityFrameworkCore.Tests;

public sealed class MachineRunTransitionsTests
{
    private static readonly MachineRunTarget Run = new MachineRunTarget.Running();

    private static readonly MachineRunTarget Done = new MachineRunTarget.Finished(MachineRunOutcome.Completed);

    private static MachineRunTarget Park(MachineRunParkedKind kind, params string[] keys) => new MachineRunTarget.Parked(kind, keys);

    [Fact]
    public void A_running_run_may_go_anywhere()
    {
        MachineRunTransitions.Allows(MachineRunState.Running, null, Run).Should().BeTrue();
        MachineRunTransitions.Allows(MachineRunState.Running, null, Done).Should().BeTrue();
        foreach (var kind in Enum.GetValues<MachineRunParkedKind>())
            MachineRunTransitions.Allows(MachineRunState.Running, null, Park(kind, "a")).Should().BeTrue();
    }

    [Theory]
    [InlineData(MachineRunParkedKind.Sleep)]
    [InlineData(MachineRunParkedKind.Trigger)]
    [InlineData(MachineRunParkedKind.Recheck)]
    public void A_parked_run_may_wake_finish_or_park_again_in_the_same_kind_only(MachineRunParkedKind current)
    {
        MachineRunTransitions.Allows(MachineRunState.Parked, current, Run).Should().BeTrue();
        MachineRunTransitions.Allows(MachineRunState.Parked, current, Done).Should().BeTrue();
        foreach (var kind in Enum.GetValues<MachineRunParkedKind>())
            MachineRunTransitions.Allows(MachineRunState.Parked, current, Park(kind)).Should().Be(kind == current);
    }

    [Theory]
    [InlineData(MachineRunState.Admitted)]
    [InlineData(MachineRunState.Queued)]
    [InlineData(MachineRunState.RestartPending)]
    [InlineData(MachineRunState.Finished)]
    public void A_run_that_is_not_running_or_parked_goes_nowhere_by_commit(MachineRunState state)
    {
        MachineRunTransitions.Allows(state, null, Run).Should().BeFalse();
        MachineRunTransitions.Allows(state, null, Done).Should().BeFalse();
        MachineRunTransitions.Allows(state, null, Park(MachineRunParkedKind.Sleep)).Should().BeFalse();
    }

    [Fact]
    public void A_place_is_released_by_a_trigger_or_recheck_park_a_finish_from_running_and_a_finish_from_a_sleep()
    {
        MachineRunTransitions.ReleasesPlace(MachineRunState.Running, null, Park(MachineRunParkedKind.Trigger, "a")).Should().BeTrue();
        MachineRunTransitions.ReleasesPlace(MachineRunState.Running, null, Park(MachineRunParkedKind.Recheck)).Should().BeTrue();
        MachineRunTransitions.ReleasesPlace(MachineRunState.Running, null, Done).Should().BeTrue();
        MachineRunTransitions.ReleasesPlace(MachineRunState.Parked, MachineRunParkedKind.Sleep, Done).Should().BeTrue();
    }

    [Fact]
    public void A_place_is_kept_by_a_sleep_a_walk_and_everything_that_held_none()
    {
        MachineRunTransitions.ReleasesPlace(MachineRunState.Running, null, Park(MachineRunParkedKind.Sleep)).Should().BeFalse();
        MachineRunTransitions.ReleasesPlace(MachineRunState.Running, null, Run).Should().BeFalse();
        MachineRunTransitions.ReleasesPlace(MachineRunState.Parked, MachineRunParkedKind.Sleep, Run).Should().BeFalse();
        MachineRunTransitions.ReleasesPlace(MachineRunState.Parked, MachineRunParkedKind.Trigger, Done).Should().BeFalse();
        MachineRunTransitions.ReleasesPlace(MachineRunState.Parked, MachineRunParkedKind.Recheck, Run).Should().BeFalse();
    }

    [Fact]
    public void Only_a_trigger_or_recheck_run_going_to_running_is_a_wake()
    {
        MachineRunTransitions.IsWake(MachineRunState.Parked, MachineRunParkedKind.Trigger, Run).Should().BeTrue();
        MachineRunTransitions.IsWake(MachineRunState.Parked, MachineRunParkedKind.Recheck, Run).Should().BeTrue();
        MachineRunTransitions.IsWake(MachineRunState.Parked, MachineRunParkedKind.Sleep, Run).Should().BeFalse();
        MachineRunTransitions.IsWake(MachineRunState.Parked, MachineRunParkedKind.Trigger, Done).Should().BeFalse();
        MachineRunTransitions.IsWake(MachineRunState.Running, null, Run).Should().BeFalse();
    }

    [Fact]
    public void A_sleep_park_takes_no_key_and_a_trigger_park_takes_at_least_one()
    {
        MachineRunTransitions.KeysAreValid(Park(MachineRunParkedKind.Sleep)).Should().BeTrue();
        MachineRunTransitions.KeysAreValid(Park(MachineRunParkedKind.Sleep, "a")).Should().BeFalse();
        MachineRunTransitions.KeysAreValid(Park(MachineRunParkedKind.Trigger)).Should().BeFalse();
        MachineRunTransitions.KeysAreValid(Park(MachineRunParkedKind.Trigger, "a", "b")).Should().BeTrue();
    }

    [Fact]
    public void A_recheck_park_may_take_no_key_but_never_a_blank_or_repeated_one()
    {
        MachineRunTransitions.KeysAreValid(Park(MachineRunParkedKind.Recheck)).Should().BeTrue();
        MachineRunTransitions.KeysAreValid(Park(MachineRunParkedKind.Recheck, "a")).Should().BeTrue();
        MachineRunTransitions.KeysAreValid(Park(MachineRunParkedKind.Recheck, "a", "a")).Should().BeFalse();
        MachineRunTransitions.KeysAreValid(Park(MachineRunParkedKind.Trigger, "a", " ")).Should().BeFalse();
        MachineRunTransitions.KeysAreValid(Park(MachineRunParkedKind.Trigger, "")).Should().BeFalse();
        MachineRunTransitions.KeysAreValid(Park(MachineRunParkedKind.Trigger, "a", "A")).Should().BeTrue();
    }

    [Fact]
    public void Keys_matter_only_to_a_park()
    {
        MachineRunTransitions.KeysAreValid(Run).Should().BeTrue();
        MachineRunTransitions.KeysAreValid(Done).Should().BeTrue();
    }
}
