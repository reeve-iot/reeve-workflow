#pragma warning disable RWMACHINE001

using System.Text.Json;
using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Core.Tests.Execution;

public sealed class WorkflowStartRefusalEntriesTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 22, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_finding_becomes_an_error_entry_of_its_node_that_names_the_refused_version()
    {
        var (row, workflow, version) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var finding = new WorkflowValidationFinding("device-gone", "The device is gone.") { NodeId = "n", Port = "In" };

        var entry = WorkflowStartRefusalEntries.For(row, finding, workflow, version, At);

        entry.ExecutionLogId.Should().Be(row);
        entry.NodeId.Should().Be("n");
        entry.Level.Should().Be(LogEntryLevel.Error);
        entry.Message.Should().Be("device-gone: The device is gone.");
        entry.Timestamp.Should().Be(At);
        var data = JsonElement.Parse(entry.DataJson!);
        data.GetProperty("ruleId").GetString().Should().Be("device-gone");
        data.GetProperty("portName").GetString().Should().Be("In");
        data.GetProperty("workflowId").GetGuid().Should().Be(workflow);
        data.GetProperty("workflowVersionId").GetGuid().Should().Be(version);
    }

    [Fact]
    public void A_diagnostic_becomes_an_error_entry_of_its_node_that_names_the_refused_version()
    {
        var (row, workflow, version) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var diagnostic = new CompilationDiagnostic(CompilationRules.BlockTypeUnknown, "No such block.", "n");

        var entry = WorkflowStartRefusalEntries.For(row, diagnostic, workflow, version, At);

        entry.ExecutionLogId.Should().Be(row);
        entry.NodeId.Should().Be("n");
        entry.Level.Should().Be(LogEntryLevel.Error);
        entry.Message.Should().Be($"{CompilationRules.BlockTypeUnknown}: No such block.");
        entry.Timestamp.Should().Be(At);
        var data = JsonElement.Parse(entry.DataJson!);
        data.GetProperty("ruleId").GetString().Should().Be(CompilationRules.BlockTypeUnknown);
        data.GetProperty("workflowId").GetGuid().Should().Be(workflow);
        data.GetProperty("workflowVersionId").GetGuid().Should().Be(version);
    }

    [Fact]
    public void A_compile_that_could_not_be_answered_becomes_an_entry_that_names_the_fault_type_and_not_its_message()
    {
        var row = Guid.NewGuid();
        var refusal = new WorkflowCompilationUnansweredException(
            Guid.NewGuid(), Guid.NewGuid(), new InvalidOperationException("secret detail"));

        var entry = WorkflowStartRefusalEntries.For(row, refusal, At);

        entry.ExecutionLogId.Should().Be(row);
        entry.NodeId.Should().BeEmpty();
        entry.Level.Should().Be(LogEntryLevel.Error);
        entry.Message.Should().Be(
            $"{refusal.Message} The fault was a System.InvalidOperationException; this host's log has it.");
        entry.DataJson.Should().BeNull();
        entry.Timestamp.Should().Be(At);
    }
}
