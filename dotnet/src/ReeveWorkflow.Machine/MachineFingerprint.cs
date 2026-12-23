using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Machine;

internal static class MachineFingerprint
{
    private const string Format = "reeve.machine-program/1";

    public static string Of(
        IReadOnlyList<MachineProgramVersion> versions, IReadOnlyList<MachineInstruction> instructions,
        IReadOnlyList<MachineLiveness> liveness)
    {
        var builder = new StringBuilder().Text(Format).Count(versions.Count);
        foreach (var version in versions)
        {
            builder.Text(version.WorkflowId.ToString("D", CultureInfo.InvariantCulture))
                .Text(version.VersionId.ToString("D", CultureInfo.InvariantCulture))
                .Text(version.DefinitionDigest)
                .Text(version.DependencyHash);
        }

        builder.Count(instructions.Count);
        for (var index = 0; index < instructions.Count; index++)
        {
            Instruction(builder, instructions[index]);
            Keys(builder, liveness[index].LiveIn);
            Keys(builder, liveness[index].LiveOut);
        }

        return DependencyFingerprint.HashHex(builder);
    }

    private static void Instruction(StringBuilder builder, MachineInstruction instruction)
    {
        builder.Text(instruction.Kind);
        Path(builder, instruction.Node);
        builder.Count(instruction.Targets.Count);
        foreach (var target in instruction.Targets)
            builder.Count(target);
        builder.Flag(instruction.FallsThrough);
        Keys(builder, instruction.Reads);
        builder.Count(instruction.Writes.Count);
        foreach (var written in instruction.Writes)
            Path(builder, written);

        switch (instruction)
        {
            case MachineLeaf leaf:
                builder.Text(leaf.BlockTypeId).Text(DependencyFingerprint.RenderShape(leaf.Compiled.Shape)).Flag(leaf.Evaluates);
                builder.Count(leaf.ContinueAt ?? -1);
                Bindings(builder, leaf.Compiled);
                builder.Count(leaf.Downstream.Count);
                foreach (var downstream in leaf.Downstream)
                    Path(builder, downstream);
                Canvas(builder, leaf.Canvas);
                break;
            case MachineEnd end:
                builder.Count(end.OutputNodes.Count);
                foreach (var output in end.OutputNodes)
                    Bindings(builder, output);
                break;
            case MachineJumpIf jumpIf:
                Key(builder, jumpIf.Condition);
                builder.Text(jumpIf.Test.ToString());
                break;
            case MachineRegionEnter region:
                builder.Count(region.ExitIndex).Flag(region.CanRetry);
                break;
            case MachineLoopEnter loopEnter:
                builder.Text(loopEnter.ContainerKind.ToString());
                Body(builder, loopEnter.Body);
                break;
            case MachineLoopNext loopNext:
                builder.Text(loopNext.ContainerKind.ToString());
                Body(builder, loopNext.Body);
                break;
            case MachineBranchEnter branchEnter:
                Body(builder, branchEnter.Body);
                break;
            case MachineBranchExit branchExit:
                Body(builder, branchExit.Body);
                break;
            case MachineTryEnter tryEnter:
                builder.Text(tryEnter.Part.ToString()).Count(tryEnter.CatchTarget ?? -1).Count(tryEnter.FinallyTarget ?? -1).Count(tryEnter.ExitIndex ?? -1);
                Body(builder, tryEnter.Body);
                break;
            case MachineTryExit tryExit:
                builder.Text(tryExit.Part.ToString());
                Body(builder, tryExit.Body);
                break;
            case MachineCall call:
                Target(builder, call.Target);
                builder.Count(call.Entry);
                Bindings(builder, call.Compiled);
                Callee(builder, call.Callee);
                break;
            case MachineReturn ret:
                Target(builder, ret.Callee.Target);
                builder.Count(ret.ReturnSites.Count);
                foreach (var site in ret.ReturnSites)
                    builder.Count(site);
                Callee(builder, ret.Callee);
                break;
        }
    }

    private static void Target(StringBuilder builder, MachineCallTarget target) =>
        builder.Text(target.WorkflowId.ToString("D", CultureInfo.InvariantCulture)).Text(target.VersionId.ToString("D", CultureInfo.InvariantCulture))
            .Text(target.OwnerId.ToString("D", CultureInfo.InvariantCulture));

    private static void Callee(StringBuilder builder, MachineCalleeBlock callee)
    {
        Path(builder, callee.Path);
        builder.Count(callee.InputNodes.Count);
        foreach (var node in callee.InputNodes)
            Path(builder, node);
        builder.Count(callee.Canvas.InputTypes.Count);
        foreach (var (name, type) in callee.Canvas.InputTypes.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            builder.Text(name).Text(type?.Term.ToString());
        builder.Count(callee.Canvas.OutputTypes.Count);
        foreach (var (name, type) in callee.Canvas.OutputTypes.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            builder.Text(name).Text(type?.Term.ToString());
        builder.Count(callee.OutputNodes.Count);
        foreach (var output in callee.OutputNodes)
            Bindings(builder, output);
        Canvas(builder, callee.Context);
    }

    private static void Canvas(StringBuilder builder, MachineCanvasContext canvas)
    {
        builder.Count(canvas.Path.Segments.Count);
        foreach (var segment in canvas.Path.Segments)
            builder.Text(segment.NodeId).Text(segment.BranchName);
        Path(builder, canvas.Container);
        builder.Text(canvas.Branch);
        Path(builder, canvas.InputNode);
        builder.Flag(canvas.Callee is not null);
        if (canvas.Callee is { } callee)
        {
            builder.Text(callee.WorkflowId.ToString("D", CultureInfo.InvariantCulture)).Text(callee.VersionId.ToString("D", CultureInfo.InvariantCulture))
                .Text(callee.OwnerId.ToString("D", CultureInfo.InvariantCulture));
        }
    }

    private static void Body(StringBuilder builder, MachineBody body)
    {
        builder.Text(body.Branch).Flag(body.CircularId).Count(body.Depth);
        builder.Count(body.InputNodes.Count);
        foreach (var node in body.InputNodes)
            Path(builder, node);
        builder.Count(body.Canvas.InputTypes.Count);
        foreach (var (name, type) in body.Canvas.InputTypes.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            builder.Text(name).Text(type?.Term.ToString());
        builder.Count(body.Canvas.OutputTypes.Count);
        foreach (var (name, type) in body.Canvas.OutputTypes.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            builder.Text(name).Text(type?.Term.ToString());
        builder.Count(body.OutputNodes.Count);
        foreach (var output in body.OutputNodes)
            Bindings(builder, output);
        Canvas(builder, body.Context);
        Bindings(builder, body.ContainerNode);
    }

    private static void Path(StringBuilder builder, MachineNodePath? path)
    {
        if (path is null)
        {
            builder.Text(null);
            return;
        }

        builder.Count(path.Segments.Count);
        foreach (var segment in path.Segments)
            builder.Text(segment.NodeId).Text(segment.Branch);
    }

    private static void Key(StringBuilder builder, MachineValueKey key)
    {
        Path(builder, key.Node);
        builder.Text(key.Output);
    }

    private static void Keys(StringBuilder builder, IReadOnlyList<MachineValueKey> keys)
    {
        builder.Count(keys.Count);
        foreach (var key in keys)
            Key(builder, key);
    }

    private static void Bindings(StringBuilder builder, CompiledNode node)
    {
        builder.Text(node.NodeId);

        var inputs = node.Inputs.OrderBy(entry => entry.Key, StringComparer.Ordinal).ToList();
        builder.Count(inputs.Count);
        foreach (var (name, value) in inputs)
        {
            builder.Text(name);
            Value(builder, value);
        }

        var expressions = node.Expressions.OrderBy(entry => entry.Key, StringComparer.Ordinal).ToList();
        builder.Count(expressions.Count);
        foreach (var (name, expression) in expressions)
            builder.Text(name).Text(expression.Text).Text(expression.Tree.Term.ToString());

        builder.Count(node.Incoming.Count);
        foreach (var edge in node.Incoming)
        {
            builder.Text(edge.SourceNodeId).Count(edge.Mappings.Count);
            foreach (var mapping in edge.Mappings.OrderBy(mapping => mapping.TargetInput, StringComparer.Ordinal))
            {
                builder.Text(mapping.TargetInput).Flag(mapping.IsLiteral).Text(mapping.SourceOutput);
                Value(builder, mapping.LiteralValue);
                builder.Flag(mapping.Projection is not null);
                if (mapping.Projection is { } projection)
                    builder.Text(projection.Path).Text(projection.Mode).Text(projection.Type);
            }
        }

        builder.Count(node.SubCanvases.Count);
        foreach (var name in node.SubCanvases.Keys.Order(StringComparer.Ordinal))
            builder.Text(name);

        builder.Text(node.Resilience.TimeoutSeconds?.ToString(CultureInfo.InvariantCulture))
            .Text(node.Resilience.RetryEnabled?.ToString())
            .Text(node.Resilience.RetryCount?.ToString(CultureInfo.InvariantCulture))
            .Text(node.Resilience.RetryBackoffSeconds?.ToString("R", CultureInfo.InvariantCulture));
        builder.Text(node.ErrorPolicy.Policy.ToString()).Text(node.ErrorPolicy.DefaultOutputJson).Flag(node.ErrorPolicy.RouteToErrorPort);

        Texts(builder, node.Passthrough);
        builder.Count(node.OutputPorts.Count);
        foreach (var port in node.OutputPorts)
        {
            builder.Text(port.Name).Count(port.Sources.Count);
            foreach (var (branch, output) in port.Sources.OrderBy(entry => entry.Key, StringComparer.Ordinal))
                builder.Text(branch).Text(output);
        }

        Texts(builder, node.RequiredInputs);
        Texts(builder, node.OutputNames.Order(StringComparer.Ordinal).ToList());
        Texts(builder, node.DroppedOutputs);
        builder.Flag(node.DefaultOutputs is not null);
        if (node.DefaultOutputs is { } defaults)
        {
            builder.Count(defaults.Count);
            foreach (var (name, value) in defaults.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            {
                builder.Text(name);
                Value(builder, value);
            }
        }
    }

    private static void Texts(StringBuilder builder, IReadOnlyList<string> texts)
    {
        builder.Count(texts.Count);
        foreach (var text in texts)
            builder.Text(text);
    }

    private static void Value(StringBuilder builder, object? value)
    {
        switch (value)
        {
            case null:
                builder.Append('n');
                break;
            case string text:
                builder.Append('s').Text(text);
                break;
            case bool flag:
                builder.Append('b').Flag(flag);
                break;
            case double number:
                builder.Append('d').Text(number.ToString("R", CultureInfo.InvariantCulture));
                break;
            case float number:
                builder.Append('f').Text(number.ToString("R", CultureInfo.InvariantCulture));
                break;
            case DateTimeOffset moment:
                builder.Append('o').Text(moment.ToString("O", CultureInfo.InvariantCulture));
                break;
            case DateTime moment:
                builder.Append('t').Text(moment.ToString("O", CultureInfo.InvariantCulture));
                break;
            case JsonElement element:
                builder.Append('j').Text(element.GetRawText());
                break;
            case IDictionary dictionary:
                Dictionary(builder, dictionary);
                break;
            case IPortMap map:
                PortMap(builder, map);
                break;
            case IEnumerable sequence:
                var items = sequence.Cast<object?>().ToList();
                builder.Append('l').Count(items.Count);
                foreach (var item in items)
                    Value(builder, item);
                break;
            default:
                builder.Append('x').Text(value.GetType().ToString()).Text(Json(value));
                break;
        }
    }

    internal static void PortMap(StringBuilder builder, IPortMap map)
    {
        var entries = map.Entries.ToList();
        builder.Append('l').Count(entries.Count);
        foreach (var (key, value) in entries)
            builder.Append('x').Text(map.EntryType.ToString()).Text($"{{\"Key\":{Json(key)},\"Value\":{Json(value, map.ValueType)}}}");
    }

    private static string Json(object? value) => Json(value, typeof(object));

    private static string Json(object? value, Type declared)
    {
        try
        {
            return declared != typeof(object) && (CoreJson.Options.TryGetTypeInfo(declared, out var info) || HostJsonTypes.TryGet(declared, out info))
                ? JsonSerializer.Serialize(value, info)
                : JsonSerializer.Serialize(value, CoreJson.Any);
        }
        catch (Exception exception) when (exception is NotSupportedException or JsonException or InvalidOperationException)
        {
            throw new MachineLoweringException(MachineLoweringRules.ValueNotFingerprintable, null,
                $"A value of type '{value?.GetType().FullName}' in a node's configuration has no JSON form, so the program cannot be fingerprinted. "
                + "Register the type with the workflow type registry.");
        }
    }

    private static void Dictionary(StringBuilder builder, IDictionary dictionary)
    {
        var entries = new List<(string Key, object? Value)>(dictionary.Count);
        foreach (DictionaryEntry entry in dictionary)
            entries.Add((Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty, entry.Value));
        entries.Sort((left, right) => string.CompareOrdinal(left.Key, right.Key));
        builder.Append('m').Count(entries.Count);
        foreach (var (key, value) in entries)
        {
            builder.Text(key);
            Value(builder, value);
        }
    }
}
