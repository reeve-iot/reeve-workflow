using System.Text.Json;
using Microsoft.Extensions.Logging;
using Polly.Timeout;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine;

/// <summary>Runs one leaf for a driver: resolves its inputs from the run image, runs the block, canonicalizes its outputs and answers
/// the input to apply. It is impure and async; the pure core never calls it. The runner stamps wake instants with the options' <see cref="WorkflowGraphExecutorOptions.TimeProvider"/>
/// and the driver applies them with its own clock, so the options must read the driver's clock: a runner built without a time provider is refused. A driver or a runner
/// that does not run a node (a container or a boundary node) is refused with <see cref="MachineRules.ContextNotALeaf"/>, and an image of another program with <see cref="RunImageRules.ProgramMismatch"/>.</summary>
public sealed partial class MachineLeafRunner
{
    private const string BlockLoggerCategory = "Workflow.Block";

    private static readonly IReadOnlySet<string> NoWiredInputs = new HashSet<string>(StringComparer.Ordinal);

    private readonly MachineLeafHost host;
    private readonly IWorkflowBlocks blocks;
    private readonly WorkflowGraphExecutorOptions options;
    private readonly TimeSpan recheckInterval;

    public MachineLeafRunner(
        IWorkflowBlocks blocks, ILoggerFactory loggers, IHelperResolver helpers, WorkflowGraphExecutorOptions options,
        TimeSpan recheckInterval, IWorkflowBlockSandbox? sandbox, CompilationOptions? compilation = null)
    {
        ArgumentNullException.ThrowIfNull(blocks);
        ArgumentNullException.ThrowIfNull(loggers);
        ArgumentNullException.ThrowIfNull(helpers);
        ArgumentNullException.ThrowIfNull(options);
        this.blocks = blocks;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(recheckInterval, TimeSpan.Zero);
        if (options.TimeProvider is null)
            throw new ArgumentException(
                "The runner stamps wake instants with the options' TimeProvider, and the driver applies them with its own clock. Set WorkflowGraphExecutorOptions.TimeProvider to the driver's clock.", nameof(options));
        if (options.MaxPayloadValueBytes < 1)
            throw new ArgumentOutOfRangeException(
                nameof(options), options.MaxPayloadValueBytes,
                "MaxPayloadValueBytes must be positive: set WorkflowGraphExecutorOptions.MaxPayloadValueBytes to 1 or more.");
        this.options = options;
        this.recheckInterval = recheckInterval;
        host = new MachineLeafHost(blocks, loggers.CreateLogger(BlockLoggerCategory), options, sandbox, helpers, compilation);
    }

    internal CompilationOptions? Compilation => host.Compilation;

    internal TimeProvider Clock => host.Clock;

    internal WorkflowGraphExecutorOptions Options => options;

    /// <summary>The host facts <see cref="MachineCore"/> reads for <paramref name="program"/>.</summary>
    /// <exception cref="MachineStepException"><see cref="MachineRules.CallVocabularyMissing"/>: <paramref name="program"/> calls another workflow and the runner was built without compilation options.</exception>
    public MachineBlockPolicy PolicyFor(MachineProgram program)
    {
        ArgumentNullException.ThrowIfNull(program);
        if (program.HasCalls && host.Compilation is null)
            throw VocabularyMissing(program.Instructions.OfType<MachineCall>().First());
        return MachineBlockPolicy.For(program, blocks, options) with { Compilation = host.Compilation };
    }

    private static MachineStepException VocabularyMissing(MachineCall call) => new(MachineRules.CallVocabularyMissing,
        $"Node '{call.Node}' calls workflow {call.Target.WorkflowId}, and its arguments are read in the type vocabulary of the host's compilation options, which this leaf runner was built without. Build the runner with the CompilationOptions the host compiles with.");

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

        RunImageValues.Verify(image, program);
        var leaf = program.LeafOf(invoke.Node) ?? throw new MachineStepException(MachineRules.ContextNotALeaf,
            $"The program has no leaf at '{invoke.Node}'. Only a node that runs a block has a context; ask Decide which leaf to run.");

        MachineLeafScope scope;
        try
        {
            scope = await MachineLeafScope.CreateAsync(program, image, leaf, host, services, cancellationToken).ConfigureAwait(false);
        }
        catch (MachineLeafContextException)
        {
            var unavailable = new InvalidBlockTypeException(leaf.BlockTypeId);
            return new LeafFailed(ErrorOf(unavailable, retryable: false, escapes: true), null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return ex is OperationCanceledException
                ? new LeafFailed(ErrorOf(ex, retryable: true), null)
                : new LeafFailed(ErrorOf(ex, retryable: false, escapes: true), null);
        }

        var node = scope.Node;
        var inputs = await WorkflowNodeInputs.BindAsync(
            node, scope.Factory, scope.Previous, scope.Expressions, host.HelperResolver, cancellationToken).ConfigureAwait(false);

        var observed = MachineObserved.Cut(RecordedNodeInputs.RecordedInputs(services, node, inputs.Bound, WorkflowTraceMode.Full), options.MaxPayloadValueBytes);
        if (inputs.Refusal is { } refusal)
            return new LeafFailed(ErrorOf(refusal, retryable: refusal.InnerException is OperationCanceledException), observed);

        if (scope.Leaf.Evaluates)
        {
            if (scope.Leaf.IsCall)
            {
                var refused = await RefuseArgumentsAsync(program, image, scope.Leaf, inputs.Bound, services, host.Compilation, cancellationToken).ConfigureAwait(false);
                if (refused is not null)
                    return new LeafFailed(ErrorOf(refused, retryable: false), observed);
            }

            try
            {
                return new LeafCompleted(RunImageValues.Canonicalize(program, invoke.Node.InputsOf(), inputs.Bound).Json, observed);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new LeafFailed(ErrorOf(ex, retryable: false), observed);
            }
        }

        if (host.Options.DurableSleepBlockTypeIds.Contains(invoke.BlockTypeId))
        {
            try
            {
                return SleepAnswer(program, node, invoke, inputs.Bound, observed);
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
        WorkflowWait? wait = null;
        IWorkflowBlockPlugin plugin;
        try
        {
            var context = MachineLeafContext.Build(scope, inputs.HelperValues, inputs.Bound, inputs.Wired ?? NoWiredInputs);
            plugin = scope.Factory.Create();
            if (plugin is IWorkflowLeafWaits waits)
            {
                var answer = await waits.ExecuteOrWaitAsync(inputs.Bound, context, linked.Token).ConfigureAwait(false);
                switch (answer)
                {
                    case WorkflowLeafAnswer.DoneAnswer done:
                        outputs = done.Outputs ?? throw new InvalidOperationException($"Block '{node.Shape.BlockTypeId}' answered done without outputs.");
                        break;
                    case WorkflowLeafAnswer.WaitAnswer { Request: not null } parks:
                        outputs = new Dictionary<string, object?>();
                        wait = parks.Request;
                        break;
                    default:
                        throw new InvalidOperationException($"Block '{node.Shape.BlockTypeId}' answered ExecuteOrWaitAsync with {(answer is null ? "nothing" : "an answer that neither completes nor waits")}.");
                }
            }
            else
            {
                outputs = await plugin.ExecuteAsync(inputs.Bound, context, linked.Token).ConfigureAwait(false);
            }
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

        if (wait is not null)
        {
            try
            {
                return new LeafWaits(SpecOf(node, plugin, wait), observed);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new LeafFailed(ErrorOf(ex, retryable: false), observed);
            }
        }

        try
        {
            var gated = ValueGate.Outputs(node, NodePassthrough.Merge(node, inputs.Bound, outputs));
            WorkflowOutputSize.EnsureWithin(node.NodeId, gated, options.MaxNodeOutputBytes);
            return new LeafCompleted(RunImageValues.Canonicalize(program, invoke.Node, gated).Json, observed);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new LeafFailed(ErrorOf(ex, retryable: false), observed);
        }
    }

    private const string StartUnanswered = "Whether this workflow may start could not be answered.";

    private static async Task<Exception?> RefuseArgumentsAsync(
        MachineProgram program, RunImage image, MachineLeaf leaf, IReadOnlyDictionary<string, object?> bound, IServiceProvider services,
        CompilationOptions? compilation, CancellationToken cancellationToken)
    {
        var call = program.CallOf(leaf.Node);
        var chain = image.Frames.OfType<RunImageCallFrame>().Select(frame => frame.Callee).ToList();
        if (SubWorkflowCallChain.Refusal(chain, call.Target.WorkflowId) is not null)
            return null;
        var vocabulary = (compilation ?? throw VocabularyMissing(call)).Vocabulary;
        var arguments = bound.Where(entry => entry.Key != "WorkflowId").ToDictionary(entry => entry.Key, entry => entry.Value);
        var read = WorkflowStartArguments.Check(call.Callee.Canvas.Signature, arguments, vocabulary);
        var findings = new List<WorkflowValidationFinding>(read.Findings);
        if (findings.Count == 0 && read.HostArguments.Count > 0 && services.GetService(typeof(IWorkflowStartArgumentValidator)) is IWorkflowStartArgumentValidator validator)
        {
            var asked = new WorkflowStartArgumentsRequest(
                new WorkflowStartRequest(call.Target.WorkflowId, call.Target.VersionId, WorkflowStartKind.SubWorkflow)
                {
                    ParentExecutionId = image.ExecutionId,
                    CallDepth = chain.Count + 1,
                }, read.HostArguments);
            try
            {
                var answer = await validator.ValidateAsync(asked, cancellationToken).ConfigureAwait(false);
                if (answer is null)
                    return new WorkflowStartRefusedException(call.Target.WorkflowId, WorkflowStartRefusalCodes.AdmissionFaulted, StartUnanswered);
                findings.AddRange(answer);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception fault)
            {
                return new WorkflowStartRefusedException(call.Target.WorkflowId, WorkflowStartRefusalCodes.AdmissionFaulted, StartUnanswered, fault);
            }
        }

        return findings.Count == 0
            ? null
            : new WorkflowStartFindingsException(call.Target.WorkflowId, call.Target.VersionId, WorkflowFailureReasons.StartArgumentsInvalid, findings);
    }

    private static MachineLeafError ErrorOf(Exception ex, bool retryable, bool escapes = false) => MachineErrors.Of(ex, retryable, escapes);
}
