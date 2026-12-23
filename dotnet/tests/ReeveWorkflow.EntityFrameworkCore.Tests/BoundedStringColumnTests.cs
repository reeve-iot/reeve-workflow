using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace ReeveWorkflow.EntityFrameworkCore.Tests;

public sealed class BoundedStringColumnTests
{
    private static readonly Dictionary<string, (int Bound, string Why)> Contracts = new(StringComparer.Ordinal)
    {
        ["workflow_execution_logs.error_message"] =
            (2000, "cut to 2000 before it is written"),
        ["workflow_execution_logs.failure_reason"] =
            (64, "a code the library or a driver ends a run under, never a message"),
        ["workflow_execution_log_entries.Message"] =
            (4000, "cut to 4000 where it is written: the machine cuts every line it logs, and "
                + "WorkflowStartRefusalEntries every line of a refused start"),
        ["execution_node_log.NodeId"] =
            (WorkflowGraphHelpers.NodeLogTextLimit, "the node log is the table the Timescale add-on converts to a "
                + "compressed hypertable, which refuses the ALTER COLUMN TYPE a widening is — so the width cannot "
                + "move and WorkflowCompiler refuses a graph that does not fit it (node-id-too-long)"),
        ["execution_node_log.NodeType"] =
            (WorkflowGraphHelpers.NodeLogTextLimit, "the same table and the same width: the column holds a node's "
                + "block type id, and WorkflowCompiler refuses a block type whose own id does not fit it "
                + "(block-type-id-too-long)"),
        ["execution_node_log.ErrorMessage"] =
            (2000, "cut to 2000 before it is written"),
        ["execution_node_log.ErrorStackTrace"] =
            (8000, "cut to 8000 before it is written"),
        ["workflow_compilations.definition_digest"] =
            (64, "a SHA-256 digest, in hex"),
        ["workflow_compilations.dependency_hash"] =
            (64, "a SHA-256 digest, in hex"),
        ["workflow_compilations.compiler_version"] =
            (100, "built by the compiler from its own version and a hash of it")
    };

    [Fact]
    public void Every_bounded_string_column_is_an_allowed_contract()
    {
        using var database = new SqliteWorkflowDatabase();
        using var scope = database.Services.CreateScope();
        var model = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>().Model;

        var bounded = model.GetEntityTypes()
            .SelectMany(entity => entity.GetProperties()
                .Where(property => ProviderType(property) == typeof(string)
                    && property.GetMaxLength() is not null)
                .Select(property => new
                {
                    Column = $"{entity.GetTableName()}.{property.GetColumnName()}",
                    Bound = property.GetMaxLength()!.Value
                }))
            .ToDictionary(row => row.Column, row => row.Bound, StringComparer.Ordinal);

        bounded.Should().Equal(
            Contracts.ToDictionary(contract => contract.Key, contract => contract.Value.Bound, StringComparer.Ordinal),
            "a bound here that is none of these is a host's write failing on the day its data grows: widen the "
            + "column to text for the host data it carries, or add it above with the reason it is a contract");
    }

    private static Type ProviderType(IReadOnlyProperty property) =>
        property.GetTypeMapping().Converter?.ProviderClrType ?? property.ClrType;
}
