using System.Text.Json;
using AwesomeAssertions;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace ReeveWorkflow.Machine.Tests.Helpers;

public sealed class WorkflowNodeErrorNoteWireTests
{
    [Fact]
    public void A_nodes_error_note_is_written_under_its_stored_names()
    {
        var note = WorkflowNodeFailureRules.ErrorNote(
            "TimeoutException", "Too slow.", "HttpRequest", "call", NodeErrorPolicy.Skip, true,
            new DateTimeOffset(2026, 9, 17, 8, 0, 0, TimeSpan.Zero));

        JsonSerializer.Serialize(note, MachineNoteJsonContext.Default.WorkflowNodeErrorNote).Should().Be(
            """{"type":"TimeoutException","message":"Too slow.","blockTypeId":"HttpRequest","nodeId":"call","caughtBy":"errorPolicy","policy":"Skip","timestampUtc":"2026-09-17T08:00:00\u002B00:00"}""");
    }
}
