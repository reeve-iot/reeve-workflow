#pragma warning disable RWMACHINE001

using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;

namespace ReeveWorkflow.EntityFrameworkCore.Tests;

public sealed class WorkflowEngineRegistrationTests
{
    [Theory]
    [InlineData(172_800)]
    [InlineData(0)]
    public void A_container_ceiling_the_engine_could_never_apply_is_refused_at_the_call_that_states_it(int seconds)
    {
        var build = () => Build(engine: options => options.DefaultContainerTimeoutSeconds = seconds);

        build.Should().Throw<ArgumentOutOfRangeException>().WithMessage("*86400*");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void A_step_cap_that_records_nothing_is_refused(int steps)
    {
        var build = () => Build(engine: options => options.MaxRecordedSteps = steps);

        build.Should().Throw<ArgumentOutOfRangeException>().WithMessage("MaxRecordedSteps must be positive*");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void A_payload_cap_that_no_history_can_be_written_under_is_refused(int bytes)
    {
        var build = () => Build(engine: options => options.MaxPayloadValueBytes = bytes);

        build.Should().Throw<ArgumentOutOfRangeException>().WithMessage("MaxPayloadValueBytes must be positive*");
    }

    [Fact]
    public void No_block_sleeps_durably_until_a_host_names_one()
    {
        using var provider = Build();

        provider.GetRequiredService<WorkflowHostDefaultsOptions>().DurableSleepBlockTypeIds.Should().BeEmpty(
            "the library ships no blocks, so which of the host's blocks waits is the host's to say");
    }

    [Fact]
    public void The_walk_is_not_a_container_contract_so_nothing_can_be_put_in_its_place()
    {
        using var provider = Build();

        provider.GetService<WorkflowGraphExecutorOptions>().Should().BeNull(
            "a host that has one for its own executor must not be answering for the engine's walk");
    }

    [Fact]
    public void The_executor_options_a_host_asks_for_carry_what_the_registration_and_the_host_defaults_said()
    {
        var clock = new HostClock();
        using var provider = Build(
            configure: options =>
            {
                options.Defaults.TimeZone = TimeZoneInfo.CreateCustomTimeZone("depot", TimeSpan.FromHours(2), "depot", "depot");
                options.Defaults.DurableSleepBlockTypeIds.Add("depot.nap");
                options.Defaults.ExpressionNamespaces.Add(
                    new WorkflowExpressionNamespace("depot", 1, new DepotCheck(), (_, _) => throw new NotSupportedException()));
            },
            engine: options =>
            {
                options.MaxPayloadValueBytes = 1234;
                options.MaxRecordedSteps = 77;
                options.MaxNodeOutputBytes = 4321;
                options.RetryOnlyIdempotentBlocks = false;
                options.DefaultContainerTimeoutSeconds = 90;
            },
            after: services => services.AddSingleton<TimeProvider>(clock));

        var walk = provider.GetWorkflowExecutorOptions();

        walk.MaxPayloadValueBytes.Should().Be(1234);
        walk.MaxRecordedSteps.Should().Be(77);
        walk.MaxNodeOutputBytes.Should().Be(4321);
        walk.RetryOnlyIdempotentBlocks.Should().BeFalse();
        walk.DefaultContainerTimeoutSeconds.Should().Be(90);
        walk.TimeZone!.Id.Should().Be("depot");
        walk.DurableSleepBlockTypeIds.Should().Contain("depot.nap");
        walk.TimeProvider.Should().BeSameAs(clock);
        walk.ExpressionNamespaces.Should().ContainSingle().Which.Namespace.Should().Be("depot");
    }

    [Fact]
    public void The_executor_options_of_a_host_that_says_nothing_carry_the_system_clock_and_retry_only_idempotent_blocks()
    {
        using var provider = Build();

        var walk = provider.GetWorkflowExecutorOptions();

        walk.TimeProvider.Should().BeSameAs(TimeProvider.System);
        walk.RetryOnlyIdempotentBlocks.Should().BeTrue("a block that declares nothing is not repeated");
    }

    [Fact]
    public void Composing_the_engine_twice_answers_one_set_of_executor_options()
    {
        using var provider = Build(twice: true);

        provider.GetWorkflowExecutorOptions().Should().BeSameAs(provider.GetWorkflowExecutorOptions());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Options_a_host_registered_of_its_own_are_not_the_ones_answered_for_the_engine(bool registeredFirst)
    {
        Action<IServiceCollection> register = services =>
            services.AddSingleton(new WorkflowGraphExecutorOptions { MaxRecordedSteps = 5 });
        using var provider = Build(
            engine: options => options.MaxRecordedSteps = 77,
            before: registeredFirst ? register : null,
            after: registeredFirst ? null : register);

        provider.GetWorkflowExecutorOptions().MaxRecordedSteps.Should().Be(77);
    }

    [Fact]
    public void A_container_with_no_composed_engine_has_no_executor_options_to_answer()
    {
        using var provider = new ServiceCollection().BuildServiceProvider();

        var ask = () => provider.GetWorkflowExecutorOptions();

        ask.Should().Throw<InvalidOperationException>().WithMessage("*AddWorkflowEngine*");
    }

    private static ServiceProvider Build(
        Action<WorkflowPersistenceOptions>? configure = null,
        Action<WorkflowEngineOptions>? engine = null,
        Action<IServiceCollection>? after = null,
        bool twice = false,
        Action<IServiceCollection>? before = null)
    {
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Warning));
        before?.Invoke(services);

        var builder = services.AddWorkflows(options =>
        {
            options.ConfigureDbContext(context => context.UseSqlite(new SqliteConnection("Filename=:memory:")));
            configure?.Invoke(options);
        });

        builder.AddWorkflowEngine(engine);
        if (twice)
            builder.AddWorkflowEngine(engine);

        after?.Invoke(services);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private sealed class HostClock : TimeProvider;

    private sealed class DepotCheck : IExpressionNamespaceStaticCheck
    {
        public string Namespace => "depot";

        public NamespacePathCheckAnswer CheckWithKeyType(IReadOnlyList<string> segments) => new(NamespacePathCheck.Yes, "String");
    }
}
