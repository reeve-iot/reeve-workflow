using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;
using Polly.Timeout;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;

namespace ReeveWorkflow.Machine;

/// <summary>Runs one leaf for a driver: resolves its inputs from the run image, runs the block, canonicalizes its outputs and answers
/// the input to apply. It is impure and async; the pure core never calls it.</summary>
[Experimental("RWMACHINE001")]
public sealed class MachineLeafRunner
{
    private const string BlockLoggerCategory = "Workflow.Block";

    private static readonly IReadOnlySet<string> NoWiredInputs = new HashSet<string>(StringComparer.Ordinal);

    private readonly MachineLeafHost host;
    private readonly IWorkflowBlocks blocks;
    private readonly WorkflowGraphExecutorOptions options;

    public MachineLeafRunner(
        IWorkflowBlocks blocks, ILoggerFactory loggers, IHelperResolver helpers, WorkflowGraphExecutorOptions options,
        IWorkflowBlockSandbox? sandbox = null)
    {
        ArgumentNullException.ThrowIfNull(blocks);
        ArgumentNullException.ThrowIfNull(loggers);
        ArgumentNullException.ThrowIfNull(helpers);
        ArgumentNullException.ThrowIfNull(options);
        this.blocks = blocks;
        this.options = options;
        host = new MachineLeafHost(blocks, loggers.CreateLogger(BlockLoggerCategory), options, sandbox, helpers);
    }

    /// <summary>The host facts <see cref="MachineCore"/> reads for <paramref name="program"/>.</summary>
    public MachineBlockPolicy PolicyFor(MachineProgram program) => MachineBlockPolicy.For(program, blocks, options);

    /// <summary>Runs the leaf <paramref name="invoke"/> names against <paramref name="image"/> and answers <see cref="LeafCompleted"/>,
    /// <see cref="LeafFailed"/> or <see cref="LeafTimedOut"/>. The timeout starts when the block does.</summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled; the driver applies <see cref="Cancel"/>.</exception>
    public async Task<MachineInput> RunAsync(
        MachineProgram program, RunImage image, InvokeLeaf invoke, IServiceProvider services, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(invoke);
        ArgumentNullException.ThrowIfNull(services);

        MachineLeafScope scope;
        try
        {
            scope = await MachineLeafScope.CreateAsync(program, image, invoke.Node, host, services, cancellationToken).ConfigureAwait(false);
        }
        catch (MachineLeafContextException ex) when (ex.Code == MachineLeafContextRules.BlockNotRegistered)
        {
            var unavailable = new InvalidBlockTypeException(program.LeafOf(invoke.Node)?.BlockTypeId ?? invoke.BlockTypeId);
            return new LeafFailed(ErrorOf(unavailable, retryable: false, escapes: true));
        }
        catch (MachineLeafContextException ex)
        {
            return new LeafFailed(new MachineLeafError(ex.Code, null, ex.Message, nameof(MachineLeafContextException), null, false, true, false));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return ex is OperationCanceledException
                ? new LeafFailed(ErrorOf(ex, retryable: true))
                : new LeafFailed(ErrorOf(ex, retryable: false, escapes: true));
        }

        var node = scope.Node;
        var inputs = await WorkflowNodeInputs.BindAsync(
            node, scope.Factory, scope.Previous, scope.Expressions, host.HelperResolver, null, cancellationToken,
            refuseQuietCancellationOfHelperRead: true).ConfigureAwait(false);

        var observed = WorkflowGraphExecutor.MaskedInputs(services, node, inputs.Bound);
        if (inputs.Refusal is { } refusal)
            return new LeafFailed(ErrorOf(refusal, retryable: refusal.InnerException is OperationCanceledException), observed);

        if (scope.Leaf.Evaluates)
        {
            try
            {
                return new LeafCompleted(RunImageValues.Canonicalize(program, invoke.Node.InputsOf(), inputs.Bound), observed);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new LeafFailed(ErrorOf(ex, retryable: false), observed);
            }
        }

        var now = host.Clock.GetUtcNow();
        TimeSpan? limit = invoke.Timeout == Timeout.InfiniteTimeSpan ? null : invoke.Timeout;
        foreach (var deadline in image.Frames.OfType<RunImageRegionFrame>().Select(frame => frame.Deadline).Append(image.Clock.Deadline))
        {
            if (deadline is { } at && (limit is null || at - now < limit))
                limit = at - now;
        }

        if (limit is { } left && left <= TimeSpan.Zero)
            return new LeafTimedOut(observed);

        using var timeout = limit is { } remaining ? new CancellationTokenSource(remaining, host.Clock) : null;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout?.Token ?? CancellationToken.None);
        IReadOnlyDictionary<string, object?> outputs;
        try
        {
            var context = MachineLeafContext.Build(scope, inputs.HelperValues, inputs.Bound, inputs.Wired ?? NoWiredInputs);
            outputs = await scope.Factory.Create().ExecuteAsync(inputs.Bound, context, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (timeout?.IsCancellationRequested == true)
        {
            return new LeafTimedOut(observed);
        }
        catch (Exception ex)
        {
            return new LeafFailed(ErrorOf(ex, retryable: ex is TimeoutRejectedException or HttpRequestException or OperationCanceledException), observed);
        }

        try
        {
            var gated = ValueGate.Outputs(node, WorkflowNodeRun.WithPassthrough(node, inputs.Bound, outputs));
            WorkflowOutputSize.EnsureWithin(node.NodeId, gated, options.MaxNodeOutputBytes);
            return new LeafCompleted(RunImageValues.Canonicalize(program, invoke.Node, gated), observed);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new LeafFailed(ErrorOf(ex, retryable: false), observed);
        }
    }

    private static MachineLeafError ErrorOf(Exception ex, bool retryable, bool escapes = false) => MachineErrors.Of(ex, retryable, escapes);
}
