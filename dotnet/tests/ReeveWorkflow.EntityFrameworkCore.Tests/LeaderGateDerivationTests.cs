using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Hosting.Defaults;

namespace ReeveWorkflow.EntityFrameworkCore.Tests;

public class LeaderGateDerivationTests
{
    [Fact]
    public void A_host_that_named_a_run_lock_provider_leads_by_holding_it()
    {
        using var provider = Build(options => options.Seams.RunLockProvider.UseInstance(new ClusterRunLockProvider()));

        WorkflowLeaderGates.DerivedFrom(provider).Should().BeOfType<LockedLeaderGate>();
    }

    [Fact]
    public void A_host_with_no_lock_provider_at_all_still_sweeps()
    {
        using var provider = new ServiceCollection().BuildServiceProvider();

        WorkflowLeaderGates.DerivedFrom(provider).Should().BeOfType<SingleReplicaLeaderGate>();
    }

    [Fact]
    public void A_host_that_left_the_run_lock_slot_empty_sweeps_on_every_replica()
    {
        using var provider = Build(_ => { });

        WorkflowLeaderGates.DerivedFrom(provider).Should().BeOfType<SingleReplicaLeaderGate>();
    }

    [Fact]
    public async Task The_derived_gate_over_the_single_replica_provider_still_runs_the_sweep()
    {
        using var provider = Build(options => options.Seams.RunLockProvider.Use<SingleReplicaRunLockProvider>());
        var gate = WorkflowLeaderGates.DerivedFrom(provider);
        var ran = 0;

        await gate.RunUnderLeaderAsync(
            "workflow-retention", _ => { ran++; return Task.CompletedTask; }, CancellationToken.None);

        gate.Should().BeOfType<LockedLeaderGate>();
        ran.Should().Be(1);
    }

    [Fact]
    public void A_run_lock_provider_the_host_made_scoped_is_refused_with_the_slot_it_came_from()
    {
        using var provider = Build(
            options => options.Seams.RunLockProvider.Use<ClusterRunLockProvider>(ServiceLifetime.Scoped),
            validateScopes: true);

        var deriving = () => WorkflowLeaderGates.DerivedFrom(provider);

        deriving.Should().Throw<InvalidOperationException>().WithMessage("*Seams.RunLockProvider*");
    }

    private static ServiceProvider Build(Action<WorkflowPersistenceOptions> configure, bool validateScopes = false)
    {
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Warning));
        services.AddWorkflows(options =>
        {
            options.ConfigureDbContext(builder => builder.UseSqlite(new SqliteConnection("Filename=:memory:")));
            configure(options);
        });
        return services.BuildServiceProvider(validateScopes);
    }

    private sealed class ClusterRunLockProvider : IWorkflowRunLockProvider
    {
        public Task<IWorkflowRunLock?> TryAcquireAsync(string lockKey, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
