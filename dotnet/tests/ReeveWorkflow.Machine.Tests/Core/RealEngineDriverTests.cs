using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using ReeveWorkflow.Machine.Testing;
using static ReeveWorkflow.Machine.Tests.Core.CallPrograms;

namespace ReeveWorkflow.Machine.Tests.Core;

public sealed class RealEngineDriverTests
{
    [Fact]
    public void A_move_of_the_clock_that_is_not_ahead_of_it_is_refused_instead_of_spinning()
    {
        var clock = new ParkingClock(new TrackingTimeProvider(new FakeTimeProvider(CoreWorld.Start)));

        var refused = Record.Exception(() => clock.AdvanceTo(CoreWorld.Start));

        refused.Should().BeOfType<MachineDriverException>().Which.Code.Should().Be(MachineDriverRules.LeftThePump);
        clock.Advances.Should().BeEmpty();
    }

    [Fact]
    public async Task Two_blocks_hanging_at_once_are_refused_by_name()
    {
        var world = World(Root(Call("call", A, null, ("timeoutSeconds", 4))), CalleeOf(A, Callee()));
        world.State.Behaviours["c"] = async call =>
        {
            await Task.WhenAll(world.State.HangUntilCancelledAsync(call.Token), world.State.HangUntilCancelledAsync(call.Token)).ConfigureAwait(false);
            return new Dictionary<string, object?>();
        };

        var refused = await Record.ExceptionAsync(() => MachineOneXEngine.RunAsync(
            world.Root, world.Blocks, world.Begin().Parameters, new MachineOneXEngineOptions { Clock = world.World.Tracking, Ledger = world.State }));

        refused.Should().BeOfType<MachineDriverException>().Which.Code.Should().Be(MachineDriverRules.OneXMoreThanOneHang);
    }
}
