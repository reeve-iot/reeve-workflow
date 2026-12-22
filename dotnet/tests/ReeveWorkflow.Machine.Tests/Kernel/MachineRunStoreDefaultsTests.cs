#pragma warning disable RWMACHINE001

using AwesomeAssertions;
using ReeveWorkflow.Core.Hosting;

namespace ReeveWorkflow.Machine.Tests.Kernel;

public sealed class MachineRunStoreDefaultsTests
{
    [Fact]
    public async Task A_store_that_does_not_implement_the_list_refuses_it_and_names_the_member()
    {
        IMachineRunStore store = new FakeRunStore();

        var list = async () => await store.ListAsync(new MachineRunQuery());

        await list.Should().ThrowAsync<NotSupportedException>().WithMessage("*IMachineRunStore.ListAsync*");
    }
}
