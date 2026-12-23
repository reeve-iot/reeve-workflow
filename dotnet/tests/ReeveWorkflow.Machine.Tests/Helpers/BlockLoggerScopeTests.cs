using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Tests.TestSupport;
using ReeveWorkflow.Machine;
using Xunit;

namespace ReeveWorkflow.Machine.Tests.Helpers;

public sealed class BlockLoggerScopeTests
{
    [Fact]
    public void Each_line_of_a_block_is_logged_under_a_scope_naming_its_run_and_its_node()
    {
        var recording = new RecordingLoggerFactory();
        var run = Guid.Parse("66666666-6666-6666-6666-666666666666");
        var logger = new WorkflowBlockLogger(recording.CreateLogger("category"), run, "a");

        logger.LogInformation("echo");

        var (scope, text) = recording.Scopes.Should().ContainSingle().Subject;
        scope.Should().Equal(new Dictionary<string, object?> { ["WorkflowExecutionId"] = run, ["WorkflowNodeId"] = "a" });
        text.Should().Be($"WorkflowExecutionId:{run} WorkflowNodeId:a");
    }

    [Fact]
    public void A_leaf_runner_names_one_logger_category_for_the_blocks_and_none_per_run()
    {
        var recording = new RecordingLoggerFactory();

        _ = new MachineLeafRunner(
            new NoBlocks(), recording, NullHelperResolver.Instance,
            new WorkflowGraphExecutorOptions { TimeProvider = TimeProvider.System }, TimeSpan.FromSeconds(5), null);

        recording.Categories.Should().Equal("Workflow.Block");
    }

    private sealed class NoBlocks : IWorkflowBlocks
    {
        public ReeveWorkflow.Abstractions.IWorkflowBlockFactory? Find(string blockTypeId) => null;
        public bool ContainsPrivilegedBlock(string? definitionJson) => false;
        public IReadOnlyCollection<ReeveWorkflow.Abstractions.IWorkflowBlockFactory> GetAll() => [];
    }

    private sealed class RecordingLoggerFactory : ILoggerFactory, ILogger
    {
        private IEnumerable<KeyValuePair<string, object?>>? current;

        public List<string> Categories { get; } = [];

        public List<(Dictionary<string, object?> Scope, string? Text)> Scopes { get; } = [];

        public ILogger CreateLogger(string categoryName)
        {
            Categories.Add(categoryName);
            return this;
        }

        public void AddProvider(ILoggerProvider provider) { }

        public void Dispose() { }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            current = (IEnumerable<KeyValuePair<string, object?>>)state;
            return null;
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Scopes.Add((current!.ToDictionary(pair => pair.Key, pair => pair.Value), current!.ToString()));
    }
}
