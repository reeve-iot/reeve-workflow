using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.EntityFrameworkCore;

namespace ReeveWorkflow.EntityFrameworkCore.PostgreSql.Tests;

public sealed class WorkflowCompositionTests
{
    [Fact]
    public void A_host_resolves_the_verdict_store_from_its_root_provider_with_scopes_validated()
    {
        using var host = EditorHost.Build("Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none", "--environment=Development");

        host.Services.GetRequiredService<IWorkflowCompilationStore>().Should().BeOfType<EfWorkflowCompilationStore>();
    }
}
