using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Tests.TestSupport;
using Xunit;

namespace ReeveWorkflow.Core.Tests.Execution;

public sealed class WorkflowScriptingGateTests
{
    private const string Privileged = "test.privileged";

    private static readonly Guid Owner = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");

    private static readonly DateTimeOffset Created = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("test.plain")]
    [InlineData("test.unregistered")]
    public async Task A_version_with_no_registered_privileged_block_asks_no_one(string blockTypeId)
    {
        var host = new Host(may: false);

        (await host.PermitsAsync(Definition(blockTypeId))).Should().BeTrue();

        host.Asked.Should().BeEmpty();
        host.Audits.Should().BeEmpty();
    }

    [Theory]
    [InlineData("nodes")]
    [InlineData("Nodes")]
    [InlineData("NODES")]
    public async Task A_privileged_block_is_found_whatever_the_casing_of_the_document(string nodes)
    {
        var host = new Host(may: false);

        (await host.PermitsAsync($$"""{"{{nodes}}":[{"id":"a","blockTypeId":"{{Privileged}}"}],"edges":[]}""")).Should().BeFalse();
    }

    [Fact]
    public async Task An_owner_who_may_script_is_permitted_and_nothing_is_audited()
    {
        var host = new Host(may: true);

        (await host.PermitsAsync(Definition(Privileged))).Should().BeTrue();

        host.Asked.Should().Equal((Owner, WorkflowCapabilities.Scripting));
        host.Audits.Should().BeEmpty();
    }

    [Theory]
    [InlineData(WorkflowScriptingGate.AtAdmission)]
    [InlineData(WorkflowScriptingGate.AtResume)]
    public async Task An_owner_who_may_not_script_is_denied_and_the_denial_is_audited(string reason)
    {
        var host = new Host(may: false);
        var subject = Guid.NewGuid();

        (await host.PermitsAsync(Definition(Privileged), reason, subject)).Should().BeFalse();

        var audit = host.Audits.Should().ContainSingle().Subject;
        (audit.Kind, audit.ActorId, audit.SubjectId).Should().Be((WorkflowAuditEventKinds.ScriptingDenied, Owner, subject));
        var data = JsonSerializer.SerializeToElement(audit.Data);
        data.GetProperty("Reason").GetString().Should().Be(reason);
        data.GetProperty("WorkflowId").GetGuid().Should().Be(host.WorkflowId);
        data.GetProperty("WorkflowVersionId").GetGuid().Should().Be(host.VersionId);
    }

    [Fact]
    public async Task A_denial_stands_when_its_audit_cannot_be_written()
    {
        var host = new Host(may: false) { AuditFails = true };

        (await host.PermitsAsync(Definition(Privileged))).Should().BeFalse();
    }

    [Theory]
    [InlineData("""{"nodes":[{"id":"a","blockTypeId":"test.privileged","errorPolicy":{"policy":"Nope"}}],"edges":[]}""")]
    [InlineData("""{"nodes":[{"id":"a","blockTypeId":"test.plain","subCanvases":{"Body":{"nodes":[{"id":"b","blockTypeId":"test.privileged","errorPolicy":1}],"edges":[]}}}],"edges":7}""")]
    public async Task A_privileged_block_is_found_in_a_definition_that_does_not_bind(string definition)
    {
        var host = new Host(may: false);
        var bind = () => JsonSerializer.Deserialize<WorkflowDefinition>(definition, WorkflowGraphHelpers.JsonOptions);
        bind.Should().Throw<JsonException>();

        (await host.PermitsAsync(definition)).Should().BeFalse();
    }

    [Fact]
    public async Task A_block_no_longer_registered_as_privileged_is_judged_again()
    {
        var host = new Host(may: false);
        var version = host.Version(Definition("test.later"));
        host.Blocks = new UncheckedWorkflowBlocks([new Block("test.later", privileged: true)]);
        (await host.PermitsAsync(version)).Should().BeFalse();

        host.Blocks = new UncheckedWorkflowBlocks([new Block("test.later", privileged: false)]);

        (await host.PermitsAsync(version)).Should().BeTrue();
    }

    [Fact]
    public async Task A_block_registered_as_privileged_after_a_version_was_judged_is_judged_again()
    {
        var host = new Host(may: false);
        var version = host.Version(Definition("test.later"));
        host.Blocks = new UncheckedWorkflowBlocks([new Block("test.later", privileged: false)]);
        (await host.PermitsAsync(version)).Should().BeTrue();

        host.Blocks = new UncheckedWorkflowBlocks([new Block("test.later", privileged: true)]);

        (await host.PermitsAsync(version)).Should().BeFalse();
    }

    private static string Definition(string blockTypeId) => $$"""{"nodes":[{"id":"a","blockTypeId":"{{blockTypeId}}"}],"edges":[]}""";

    private sealed class Block(string id, bool privileged) : IWorkflowBlockFactory
    {
        public string BlockTypeId => id;
        public string DisplayName => id;
        public string Description => "";
        public string Category => "test";
        public bool IsPrivileged => privileged;
        public IReadOnlyCollection<BlockPortDefinition> Inputs => [];
        public IReadOnlyCollection<BlockPortDefinition> Outputs => [];
        public IWorkflowBlockPlugin Create() => throw new InvalidOperationException("the gate creates no block");
    }

    private sealed class Host(bool may) : IWorkflowAuthorization, IWorkflowAuditSink
    {
        public Guid WorkflowId { get; } = Guid.NewGuid();

        public Guid VersionId { get; } = Guid.NewGuid();

        public IWorkflowBlocks Blocks { get; set; } =
            new UncheckedWorkflowBlocks([new Block(Privileged, privileged: true), new Block("test.plain", privileged: false)]);

        public bool AuditFails { get; init; }

        public List<(Guid Principal, string Capability)> Asked { get; } = [];

        public List<WorkflowAuditEvent> Audits { get; } = [];

        public WorkflowVersion Version(string definition) => new(VersionId, WorkflowId, 1, definition, null, null, Owner, Created);

        public Task<bool> PermitsAsync(string definition, string reason = WorkflowScriptingGate.AtAdmission, Guid? subject = null) =>
            PermitsAsync(Version(definition), reason, subject);

        public Task<bool> PermitsAsync(WorkflowVersion version, string reason = WorkflowScriptingGate.AtAdmission, Guid? subject = null) =>
            WorkflowScriptingGate.PermitsAsync(
                Blocks, this, this, NullLogger.Instance, new Workflow(WorkflowId, "w", null, Owner, Created), version, reason,
                subject ?? WorkflowId, TestContext.Current.CancellationToken);

        public Task<bool> HasCapabilityAsync(Guid principalId, string capability, CancellationToken cancellationToken = default)
        {
            Asked.Add((principalId, capability));
            return Task.FromResult(may);
        }

        public Task WriteAsync(WorkflowAuditEvent auditEvent, CancellationToken cancellationToken = default)
        {
            if (AuditFails)
                throw new InvalidOperationException("the audit store is down");
            Audits.Add(auditEvent);
            return Task.CompletedTask;
        }
    }
}
