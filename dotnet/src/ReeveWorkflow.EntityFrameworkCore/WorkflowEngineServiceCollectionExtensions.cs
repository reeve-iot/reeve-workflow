using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.DependencyInjection;

namespace ReeveWorkflow.EntityFrameworkCore;

/// <summary>Registers the settings a host that drives runs is configured by.</summary>
public static class WorkflowEngineServiceCollectionExtensions
{
    /// <summary>Registers <see cref="WorkflowEngineOptions"/> and the executor options composed from them and from
    /// <c>Defaults</c>, which <see cref="GetWorkflowExecutorOptions"/> answers.</summary>
    /// <remarks>Read from the container when first asked for, so this may be written on either side of the seam
    /// declarations. It starts no service and drives no run.</remarks>
    public static IWorkflowBuilder AddWorkflowEngine(
        this IWorkflowBuilder builder, Action<WorkflowEngineOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var options = new WorkflowEngineOptions();
        configure?.Invoke(options);
        Validate(options);

        var services = builder.Services;
        services.TryAddSingleton(options);
        services.TryAddSingleton(sp => new ComposedExecutorOptions(ExecutorOptionsFrom(sp, options)));

        return builder;
    }

    /// <summary>The executor options <see cref="AddWorkflowEngine"/> composed, for a host that builds a leaf runner
    /// from them. Their <see cref="WorkflowGraphExecutorOptions.TimeProvider"/> is the registered
    /// <see cref="TimeProvider"/>, or the system clock. They are not a container registration: a
    /// <see cref="WorkflowGraphExecutorOptions"/> a host registers is not answered here.</summary>
    /// <param name="services">The container <see cref="AddWorkflowEngine"/> registered into.</param>
    /// <exception cref="InvalidOperationException">The container has no options composed by
    /// <see cref="AddWorkflowEngine"/>.</exception>
    [Experimental("RWMACHINE001")]
    public static WorkflowGraphExecutorOptions GetWorkflowExecutorOptions(this IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.GetService<ComposedExecutorOptions>()?.Options
            ?? throw new InvalidOperationException(
                "There are no executor options to answer: AddWorkflowEngine was not called for this container.");
    }

    private sealed record ComposedExecutorOptions(WorkflowGraphExecutorOptions Options);

    private static void Validate(WorkflowEngineOptions options)
    {
        if (options.MaxRecordedSteps <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.MaxRecordedSteps,
                "MaxRecordedSteps must be positive: at zero a run records none of its steps, not even the one that failed.");
        }

        if (options.MaxPayloadValueBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.MaxPayloadValueBytes,
                "MaxPayloadValueBytes must be positive: the history of a run is not written without it, so every run fails.");
        }

        if (options.MaxNodeOutputBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.MaxNodeOutputBytes,
                "MaxNodeOutputBytes must be positive: at zero every node that outputs anything fails.");
        }

        if (options.DefaultContainerTimeoutSeconds is { } ceiling
            && ceiling is <= 0 or > WorkflowGraphExecutorOptions.MaxResilienceSeconds)
        {
            throw new ArgumentOutOfRangeException(nameof(options), ceiling,
                "DefaultContainerTimeoutSeconds is a positive number of seconds, at most "
                + $"{WorkflowGraphExecutorOptions.MaxResilienceSeconds} (one day, the longest deadline). "
                + "Use null for no ceiling.");
        }
    }

    private static WorkflowGraphExecutorOptions ExecutorOptionsFrom(IServiceProvider sp, WorkflowEngineOptions options)
    {
        var defaults = sp.GetService<WorkflowHostDefaultsOptions>()
            ?? throw new InvalidOperationException(
                "AddWorkflowEngine reads what AddWorkflows registers, and this container has none of it. Call "
                + "services.AddWorkflows(...): AddWorkflowEngine hangs off the builder it returns.");

        return new WorkflowGraphExecutorOptions
        {
            MaxPayloadValueBytes = options.MaxPayloadValueBytes,
            MaxRecordedSteps = options.MaxRecordedSteps,
            TimeZone = defaults.TimeZone,
            ResolveTimeZone = defaults.ResolveTimeZoneAsync,
            ExpressionNamespaces = sp.GetRequiredService<WorkflowExpressionNamespaceSnapshot>().Registrations,
            DurableSleepBlockTypeIds = [.. defaults.DurableSleepBlockTypeIds],
            MaxNodeOutputBytes = options.MaxNodeOutputBytes,
            RetryOnlyIdempotentBlocks = options.RetryOnlyIdempotentBlocks,
            DefaultContainerTimeoutSeconds = options.DefaultContainerTimeoutSeconds,
            TimeProvider = sp.GetService<TimeProvider>() ?? TimeProvider.System,
        };
    }
}

/// <summary>What a host that drives runs records and limits.</summary>
public sealed class WorkflowEngineOptions
{
    /// <summary>How much of a run's steps to record.</summary>
    public WorkflowTraceMode TraceMode { get; set; }

    /// <summary>The cap on one serialised value in a persisted payload, past which it is replaced by a note
    /// saying so. Must be positive.</summary>
    public int MaxPayloadValueBytes { get; set; } = 8 * 1024;

    /// <summary>The most steps, and node log entries, a run records, 10 000 by default. A run executing more nodes keeps
    /// its first ones and records no later one, except those carrying an error, up to twice this; the run itself goes on.
    /// Bounds the memory a long loop holds. Must be positive.</summary>
    public int MaxRecordedSteps { get; set; } = 10_000;

    /// <summary>Whether a node that says nothing about retries inherits its block's answer to
    /// <see cref="IWorkflowBlockFactory.IsIdempotent"/> instead of being retried three times. On by default; a node's own <c>retryEnabled</c> wins either way.</summary>
    /// <remarks>A block that says it is not idempotent and is retried after a timeout runs its effect twice. A host whose
    /// factories have not been audited sets it false and does that first: <see cref="IWorkflowBlockFactory.IsIdempotent"/>
    /// answers false unless a factory says otherwise, so silence reads as "do not retry".</remarks>
    public bool RetryOnlyIdempotentBlocks { get; set; } = true;

    /// <summary>The ceiling a container runs under when its own node names none. Null, the run's own deadline and nothing
    /// else, because a guessed deadline kills a long loop. A number on the node still wins, and leaf blocks keep their own
    /// default either way.</summary>
    /// <remarks>The per-node number lives in a definition row this library owns, so a host with graphs it did not author has
    /// nowhere else to say this. A container nested in another gets the ceiling too, so an outer one has to cover everything
    /// its inner ones do. Non-positive is refused when the options are registered: "no ceiling" is null.</remarks>
    public int? DefaultContainerTimeoutSeconds { get; set; }

    /// <summary>The hard cap on what one node may output, in approximate JSON bytes; a node past it fails with
    /// <c>block-output-too-large</c>. 16 MiB by default. See <see cref="WorkflowGraphExecutorOptions.MaxNodeOutputBytes"/>.</summary>
    public long MaxNodeOutputBytes { get; set; } = WorkflowGraphExecutorOptions.DefaultMaxNodeOutputBytes;
}
