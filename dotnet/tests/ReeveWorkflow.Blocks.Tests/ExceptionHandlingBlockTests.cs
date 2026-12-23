using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Blocks;
using ReeveWorkflow.Abstractions;

namespace ReeveWorkflow.Blocks.Tests;

public sealed class ExceptionHandlingBlockTests
{
    private static WorkflowBlockContext MakeContext() => new()
    {
        ExecutionId = Guid.NewGuid(),
        UserId = Guid.NewGuid(),
        Logger = Substitute.For<ILogger>(),
        Services = Substitute.For<IServiceProvider>()
    };

    [Fact]
    public async Task Rethrow_throws_SubCanvasRethrowException()
    {
        var block = new RethrowBlock();
        var act = async () => await block.ExecuteAsync(
            new Dictionary<string, object?> { ["Message"] = "custom message" },
            MakeContext(), CancellationToken.None);

        await act.Should().ThrowAsync<SubCanvasRethrowException>()
            .WithMessage("custom message");
    }

    [Theory]
    [InlineData(5, "Input 'Message' cannot be read as String: the value is a Number, not text.")]
    [InlineData(null, "Input 'Message' cannot be read as String.")]
    public async Task Rethrow_fails_on_a_present_message_that_is_not_text(object? message, string expected)
    {
        var act = async () => await new RethrowBlock().ExecuteAsync(
            new Dictionary<string, object?> { ["Message"] = message }, MakeContext(), CancellationToken.None);

        (await act.Should().ThrowAsync<ArgumentException>()).Which.Message.Should().Be(expected);
    }

    [Fact]
    public async Task Rethrow_without_a_message_uses_the_default_text()
    {
        var act = async () => await new RethrowBlock().ExecuteAsync(
            new Dictionary<string, object?>(), MakeContext(), CancellationToken.None);

        await act.Should().ThrowAsync<SubCanvasRethrowException>().WithMessage("Rethrown from workflow");
    }
}
