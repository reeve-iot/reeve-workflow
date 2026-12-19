using System.Buffers;
using System.Text;
using System.Text.Json;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;

namespace ReeveWorkflow.Machine;

internal sealed partial class MachineTransition
{
    private const char NotedScopeSeparator = '\u0001';

    private int HandlerBase() => Image.Frames.OfType<RunImageCallFrame>().Sum(frame => program.HandlersAt(frame.Return - 1).Count);

    private IEnumerable<RunImageRegionFrame> LocalRegions()
    {
        var last = Image.Frames.ToList().FindLastIndex(frame => frame is RunImageCallFrame);
        return Image.Frames.Skip(last + 1).OfType<RunImageRegionFrame>();
    }

    private int SegmentOf(MachineNodePath path)
    {
        if (path.CalleeId is not { } id)
            return 0;
        var segment = 0;
        foreach (var frame in Image.Frames.OfType<RunImageCallFrame>())
        {
            segment++;
            if (frame.Callee == id)
                return segment;
        }

        return int.MaxValue;
    }

    private void DropFrames(int keep)
    {
        var dropped = Image.Frames.Skip(keep).OfType<RunImageCallFrame>().ToList();
        Image = Image with { Frames = [.. Image.Frames.Take(keep)] };
        foreach (var call in dropped)
            DiscardScope(call.Callee);
    }

    private void DiscardScope(Guid callee)
    {
        ClearBodyScope(MachineNodePath.OfWorkflow(callee));
        var prefix = NotedScope(callee);
        Image = Image with { Noted = [.. Image.Noted.Where(key => !key.StartsWith(prefix, StringComparison.Ordinal))] };
    }

    private static string NotedScope(Guid callee) => MachineNodePath.WorkflowPrefix + callee.ToString("N") + NotedScopeSeparator;

    private static string NotedKey(MachineLeaf leaf, string message) =>
        (leaf.Canvas.Callee is { } callee ? NotedScope(callee.WorkflowId) : string.Empty) + $"{leaf.Node.NodeId}\0{message}";

    private MachineNodePath Dyn(MachineNodePath path)
    {
        var calls = Image.Frames.OfType<RunImageCallFrame>().ToList();
        return DynOf(path, calls, calls.Count);
    }

    private static MachineNodePath DynOf(MachineNodePath path, List<RunImageCallFrame> calls, int below)
    {
        if (path.CalleeId is not { } id)
            return path;
        var index = calls.FindIndex(0, below, frame => frame.Callee == id);
        return index < 0 ? path : path.WithSite(DynOf(calls[index].Node.ToMachine(), calls, index));
    }

    private string? CallStackJson()
    {
        var calls = Image.Frames.OfType<RunImageCallFrame>().ToList();
        if (calls.Count == 0)
            return null;
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            for (var index = 0; index < calls.Count; index++)
            {
                writer.WriteStartObject();
                writer.WriteString("node", DynOf(calls[index].Node.ToMachine(), calls, index).ToString());
                writer.WriteString("workflowId", calls[index].Callee);
                writer.WriteString("versionId", program.Versions.First(version => version.WorkflowId == calls[index].Callee).VersionId);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private void EnterCall(MachineCall call)
    {
        var chain = Image.Frames.OfType<RunImageCallFrame>().Select(frame => frame.Callee).ToList();
        if (SubWorkflowCallChain.Refusal(chain, call.Target.WorkflowId) is { } refused)
            throw new MachineRuleFailure(refused);
        DiscardScope(call.Target.WorkflowId);
        var arguments = new Dictionary<string, object?>(ReadInputs(call.Node), StringComparer.Ordinal);
        arguments.Remove("WorkflowId");
        foreach (var input in call.Callee.InputNodes)
            Write(input, Rule(() => RunImageValues.Canonicalize(program, input, arguments)).Json);
        var retry = RegionFrameOf(call.Node).RetryAttempt;
        events.Add(new CallEntered(now, Attempt, Dyn(call.Node), call.Target.WorkflowId, call.Target.VersionId, retry));
        Image = Image with
        {
            Frames = [.. Image.Frames, new RunImageCallFrame(RunImageNodePath.Of(call.Node), call.Target.WorkflowId, Image.Ip + 1)],
            Ip = call.Entry,
        };
    }

    private void ReturnFromCall(MachineReturn ret)
    {
        if (Image.Frames.Count == 0 || Image.Frames[^1] is not RunImageCallFrame frame || frame.Callee != ret.Callee.Target.WorkflowId)
            throw new RunImageException(MachineRules.ImageFrameMismatch, $"A return of workflow {ret.Callee.Target.WorkflowId} ran with no call frame of it on top of the stack. Apply inputs only to images the machine wrote.");
        var call = (MachineCall)program.Instructions[frame.Return - 1];
        var all = RunImageValues.ReadCanvas(Image, program, ret.Callee.Path, MachineNodePath.CalleeBranch);
        Dictionary<string, object?> outputs;
        try
        {
            outputs = WorkflowExecutionHelpers.BuildResultOutputs(all, ret.Callee.OutputNodes);
        }
        catch (WorkflowNodeExecutionException ex)
        {
            throw new MachineRuleFailure(ex);
        }

        WriteContainerOutputs(call.Node, call.Compiled, WorkflowCallAnswer.Materialise(outputs, call.Compiled.OutputTypes));
        DropFrames(Image.Frames.Count - 1);
        Image = Image with { Ip = frame.Return };
    }
}
