using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;

namespace ReeveWorkflow.Machine;

internal sealed partial class MachineTransition
{
    private abstract record FinallyOutcome
    {
        private FinallyOutcome()
        {
        }

        public sealed record Completed(MachineBody Body, IReadOnlyDictionary<string, object?> Result) : FinallyOutcome;

        public sealed record Failed(RunImageCaughtError Error) : FinallyOutcome;

        public sealed record Rethrew(RunImageCatchRethrew Rethrow) : FinallyOutcome;
    }

    private RunImageHandler? NearestHandler()
    {
        if (Image.Handlers.Count <= HandlerBase())
            return null;
        var handler = Image.Handlers[^1];
        var region = LocalRegions().LastOrDefault();
        return region is null || program.TryOf(handler.Node.ToMachine()).Enter > program.RegionEnterOf(region.Node.ToMachine()) ? handler : null;
    }

    private static bool IsRethrow(MachineLeafError error) => error.EscapesPolicy && error.ExceptionType == nameof(SubCanvasRethrowException);

    private MachineLeafError WithCurrentCause(MachineLeafError rethrow) =>
        Image.Handlers.LastOrDefault(handler => handler.Phase == RunImageHandlerPhase.Catch)?.Caught is { } cause
            ? rethrow with { Code = cause.Code, Category = cause.Category }
            : rethrow;

    private static RunImageCaughtError CaughtOf(MachineLeafError error) =>
        new(error.Code, error.Category, error.Message, error.ExceptionType, null, null);

    private static SubCanvasError SubCanvasErrorOf(RunImageCaughtError error) =>
        new(error.Message, error.ExceptionType, error.FailedNodeId, error.FailedBlockTypeId, error.Code, error.Category);

    private void Escape(string? nodeId, string? blockTypeId, MachineLeafError error)
    {
        if (IsRethrow(error) && Image.Handlers.Count > 0)
        {
            Capture(Image.Handlers[^1], CaughtOf(error), new RunImageCatchRethrew(error.Message, nodeId, blockTypeId, error.Code, error.Category));
            return;
        }

        FailRun(new MachineFailure(error.Code, error.Category, error.Message, nodeId, blockTypeId, error.ExceptionType), error.RunRetryable);
    }

    private void SetHandler(RunImageHandler old, RunImageHandler replacement) =>
        Image = Image with { Handlers = [.. Image.Handlers.Select(handler => ReferenceEquals(handler, old) ? replacement : handler)] };

    private RunImageHandler ReplaceLast(Func<RunImageHandler, RunImageHandler> change)
    {
        var last = Image.Handlers[^1];
        var changed = change(last);
        SetHandler(last, changed);
        return changed;
    }

    private void PopHandlersInside(RunImageRegionFrame frame)
    {
        var enter = program.RegionEnterOf(frame.Node.ToMachine());
        var segment = SegmentOf(frame.Node.ToMachine());
        Image = Image with
        {
            Handlers = [.. Image.Handlers.Where(handler =>
            {
                var own = SegmentOf(handler.Node.ToMachine());
                return own < segment || own == segment && program.TryOf(handler.Node.ToMachine()).Enter < enter;
            })],
        };
    }

    private void Capture(RunImageHandler handler, RunImageCaughtError caught, RunImageCatchRethrew? rethrew)
    {
        var node = handler.Node.ToMachine();
        var span = program.TryOf(node);
        var index = Image.Handlers.ToList().IndexOf(handler);
        var segment = SegmentOf(node);
        var keep = new List<RunImageFrame>();
        var current = 0;
        foreach (var frame in Image.Frames)
        {
            var kept = frame is RunImageCallFrame ? current < segment : current < segment || current == segment && program.RegionEnterOf(frame.Node.ToMachine()) < span.Enter;
            if (kept)
                keep.Add(frame);
            if (frame is RunImageCallFrame)
                current++;
        }

        var dropped = Image.Frames.Where(frame => frame is RunImageCallFrame && !keep.Contains(frame)).Cast<RunImageCallFrame>().ToList();
        Image = Image with
        {
            Frames = keep,
            Handlers = [.. Image.Handlers.Take(index + 1)],
            Pending = new RunImageNotPending(),
        };
        foreach (var call in dropped)
            DiscardScope(call.Callee);
        switch (handler.Phase)
        {
            case RunImageHandlerPhase.Body:
                SetHandler(handler, handler with { Caught = caught });
                Image = Image with { Ip = span.Catch };
                Settle();
                break;
            case RunImageHandlerPhase.Catch:
                SetHandler(handler, handler with { CatchResult = rethrew is not null ? rethrew : new RunImageCatchFailed(caught) });
                Image = Image with { Ip = span.Finally };
                Settle();
                break;
            case RunImageHandlerPhase.Finally:
                Conclude(handler, rethrew is not null ? new FinallyOutcome.Rethrew(rethrew) : new FinallyOutcome.Failed(caught));
                break;
            default:
                throw new InvalidOperationException($"The handler of '{node}' is in phase {handler.Phase}, which the machine does not write.");
        }
    }

    private void Conclude(RunImageHandler handler, FinallyOutcome outcome)
    {
        var node = handler.Node.ToMachine();
        var catchRethrow = handler.CatchResult as RunImageCatchRethrew;
        var finallyRethrow = (outcome as FinallyOutcome.Rethrew)?.Rethrow;
        var facts = new TryCatchFacts(
            handler.Caught is { } tried ? SubCanvasErrorOf(tried) : null,
            handler.CatchResult is RunImageCatchFailed catchFailed ? SubCanvasErrorOf(catchFailed.Error) : null,
            catchRethrow is null ? null : new SubCanvasRethrowException(catchRethrow.Message),
            outcome is FinallyOutcome.Failed finallyFailed ? SubCanvasErrorOf(finallyFailed.Error) : null,
            finallyRethrow is null ? null : new SubCanvasRethrowException(finallyRethrow.Message));
        var verdict = TryCatchRules.Decide(facts);
        Image = Image with { Handlers = [.. Image.Handlers.Take(Image.Handlers.Count - 1)] };
        switch (verdict)
        {
            case TryCatchVerdict.Completed completed when outcome is FinallyOutcome.Completed done:
            {
                var merged = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var (key, value) in RunImageValues.ReadNode(Image, program, node.ResultOf(MachineTryPart.Try)))
                    merged[key] = value;
                if (handler.CatchResult is RunImageCatchCompleted)
                {
                    foreach (var (key, value) in RunImageValues.ReadNode(Image, program, node.ResultOf(MachineTryPart.Catch)))
                        merged[key] = value;
                }

                foreach (var (key, value) in done.Result)
                    merged[key] = value;
                merged["CaughtError"] = completed.CaughtError;
                merged["ErrorMessage"] = completed.ErrorMessage;
                WriteContainerOutputs(node, done.Body.ContainerNode, merged);
                Image = Image with { Ip = Image.Ip + 1 };
                break;
            }

            case TryCatchVerdict.Rethrow rethrow:
            {
                var origin = ReferenceEquals(rethrow.Exception, facts.CatchRethrow) ? catchRethrow! : finallyRethrow!;
                ClearBodyScope(node);
                var rethrown = MachineErrors.Of(rethrow.Exception, false);
                Escape(origin.NodeId, origin.BlockTypeId, rethrown with { Code = origin.Code ?? rethrown.Code, Category = origin.Category });
                break;
            }

            case TryCatchVerdict.Unhandled unhandled:
            {
                var cause = facts.FinallyError ?? facts.CatchError ?? facts.Try!;
                var aggregate = MachineErrors.Of(TryCatchRules.Aggregate(unhandled.Parts), false);
                FailRegion(RegionFrameOf(node), aggregate with { Code = cause.Code, Category = cause.Category });
                break;
            }

            default:
                throw new InvalidOperationException($"The verdict of '{node}' is {verdict}, a completion that Finally did not complete.");
        }
    }

    private void EnterTry(MachineTryEnter enter)
    {
        switch (enter.Part)
        {
            case MachineTryPart.Try:
            {
                var results = new[] { enter.Node.ResultOf(MachineTryPart.Try), enter.Node.ResultOf(MachineTryPart.Catch) };
                Image = Image with
                {
                    LiveValues = [.. Image.LiveValues.Where(value => !results.Contains(value.Node.ToMachine()))],
                    Handlers = [.. Image.Handlers, new RunImageHandler(RunImageNodePath.Of(enter.Node), RunImageHandlerPhase.Body, null, null)],
                };
                EnterBody(enter.Body, new Dictionary<string, object?>());
                break;
            }

            case MachineTryPart.Catch:
            {
                var handler = ReplaceLast(last => last with { Phase = RunImageHandlerPhase.Catch });
                EnterBody(enter.Body, TryCatchRules.CatchInputs(new Dictionary<string, object?>(), SubCanvasErrorOf(handler.Caught!)));
                break;
            }

            case MachineTryPart.Finally:
                ReplaceLast(last => last with { Phase = RunImageHandlerPhase.Finally });
                EnterBody(enter.Body, new Dictionary<string, object?>());
                break;
            default:
                throw new InvalidOperationException($"The try part {enter.Part} is not one the machine lowers.");
        }

        Image = Image with { Ip = Image.Ip + 1 };
    }

    private void ExitTry(MachineTryExit exit)
    {
        if (exit.Part == MachineTryPart.Finally)
        {
            var handler = Image.Handlers[^1];
            IReadOnlyDictionary<string, object?> result;
            try
            {
                result = ResultOf(exit.Body);
            }
            catch (MachineRuleFailure failure)
            {
                Conclude(handler, new FinallyOutcome.Failed(CaughtOf(MachineErrors.Of(failure.InnerException!, false))));
                return;
            }

            Conclude(handler, new FinallyOutcome.Completed(exit.Body, result));
            return;
        }

        var path = exit.Node.ResultOf(exit.Part);
        Write(path, Rule(() => RunImageValues.Canonicalize(program, path, ResultOf(exit.Body))).Json);
        if (exit.Part == MachineTryPart.Catch)
            ReplaceLast(last => last with { CatchResult = new RunImageCatchCompleted() });
        Image = Image with { Ip = Image.Ip + 1 };
    }

    private RunImageHandler? OwnHandler(RunImageRegionFrame frame) =>
        Image.Handlers.FirstOrDefault(handler => handler.Phase == RunImageHandlerPhase.Body && handler.Node.ToMachine() == frame.Node.ToMachine());

    internal static void CheckHandlers(MachineProgram program, RunImage image)
    {
        var actual = image.Handlers;
        var points = image.Frames.OfType<RunImageCallFrame>().Select(frame => frame.Return - 1).Append(image.Ip).ToList();
        var offset = 0;
        foreach (var at in points)
        {
            var expected = program.HandlersAt(at);
            if (offset + expected.Count > actual.Count
                || expected.Where((span, index) => actual[offset + index].Node.ToMachine() != span.Node).Any())
                throw HandlersRefused($"The handlers of the run image are not the TryCatch nodes around instruction {at}.");
            for (var index = 0; index < expected.Count; index++)
            {
                var handler = actual[offset + index];
                var part = expected[index].PartAt(at);
                var fits = part switch
                {
                    MachineTryPart.Try => handler is { Phase: RunImageHandlerPhase.Body, Caught: null, CatchResult: null },
                    MachineTryPart.Catch => handler is { Phase: RunImageHandlerPhase.Catch, Caught: not null, CatchResult: null },
                    _ => handler.Phase == RunImageHandlerPhase.Finally && (handler.Caught is null) == (handler.CatchResult is null),
                };
                if (!fits)
                    throw HandlersRefused($"The handler of '{handler.Node.ToMachine()}' is in phase {handler.Phase} with slots that do not fit instruction {at}.");
            }

            offset += expected.Count;
        }

        if (offset != actual.Count)
            throw HandlersRefused($"The handlers of the run image are not the TryCatch nodes around instruction {image.Ip}.");
    }

    private static RunImageException HandlersRefused(string why) =>
        new(MachineRules.ImageHandlerMismatch, $"{why} Apply inputs only to images the machine wrote.");
}
