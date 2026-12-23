using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using ReeveWorkflow.Abstractions;

namespace ReeveWorkflow.Blocks.Tests;

public sealed class NotExecutableBlockTests
{
    [Theory]
    [InlineData("IfElse")]
    [InlineData("WhileLoop")]
    [InlineData("ForLoop")]
    [InlineData("IterateOver")]
    [InlineData("IfPresent")]
    [InlineData("TryCatch")]
    [InlineData("SubWorkflow")]
    public async Task A_block_the_machine_lowers_refuses_to_be_executed(string blockTypeId)
    {
        IWorkflowBlockFactory[] factories =
        [
            new IfElseBlockFactory(), new WhileLoopBlockFactory(), new ForLoopBlockFactory(), new IterateOverBlockFactory(),
            new IfPresentBlockFactory(), new TryCatchBlockFactory(), new SubWorkflowBlockFactory(),
        ];
        var block = factories.Single(factory => factory.BlockTypeId == blockTypeId).Create();

        var execute = () => block.ExecuteAsync(
            new Dictionary<string, object?>(),
            new WorkflowBlockContext
            {
                ExecutionId = Guid.NewGuid(), UserId = Guid.NewGuid(), Logger = NullLogger.Instance,
                Services = Substitute.For<IServiceProvider>(),
            },
            CancellationToken.None);

        (await execute.Should().ThrowExactlyAsync<WorkflowBlockNotExecutableException>()).Which.BlockTypeId.Should().Be(blockTypeId);
    }
}
