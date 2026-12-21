using System.Text.Json;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.Core.Compilation;

internal sealed class BindingChecks(CompilationContext context, BindingTerms terms, BindingGrades grades)
{
    public void ReportSecretKeys(NodeBinding binding)
    {
        if (!binding.Checks)
            return;
        foreach (var name in binding.Shape.Inputs.Where(p => p.SecretValues).Select(p => p.Name))
        {
            foreach (var row in binding.SitesOf(name).Where(s => s.Kind is SiteKind.Config or SiteKind.Literal).Select(s => InvalidKeyRow(s.Value)).OfType<(string Key, int Row)>())
            {
                context.Diagnostics.Add(binding.Diagnostic(CompilationRules.SecretInputKeyInvalid,
                    $"Input '{name}' of node {terms.Named(binding.Frame, binding.Node.Id)} has {FieldNames.Naming(row.Key, row.Row)} that is not a field name; a name is a token.",
                    name));
            }
        }
    }

    public void GradeInputs(NodeBinding binding)
    {
        if (!binding.Checks)
            return;
        foreach (var decl in binding.Decls)
            GradeInput(binding, decl);
    }

    private void GradeInput(NodeBinding binding, InputDecl decl)
    {
        var port = binding.Inputs.First(p => p.Name == decl.Name);
        var own = binding.SitesOf(decl.Name)
            .Where(s => s.Kind == SiteKind.Config ? binding.ConfigSites.GradedAsSite(decl.Name) : !binding.Unresolved).ToList();
        if (decl.Deferred is not null)
        {
            var frame = binding.Frame;
            binding.FrameTypes.Deferred.AddRange(own.Select(site => new DeferredSite(frame.Path, binding.Node.Id, decl.Name, site, binding.Shape.Source)));
            if (binding.WireRefused.Contains(decl.Name))
                binding.FrameTypes.Deferred.Add(new DeferredSite(frame.Path, binding.Node.Id, decl.Name, new BindingSite(SiteKind.Wire), binding.Shape.Source));
            return;
        }

        var field = binding.Shape.ConfigurationFields.FirstOrDefault(f => f.Name == decl.Name);
        if (decl.ExpressionResult is { } evaluated)
        {
            grades.GradeExpressionInput(binding, decl.Name, evaluated, own);
            return;
        }

        if (port.State == PortState.Typed)
        {
            foreach (var site in own)
                grades.Grade(binding.Frame.Path, binding.Node.Id, decl.Name, port, site, binding.Shape.Source, field);
        }
        else if (port.State == PortState.Unbound)
        {
            GradeUnbound(binding, decl, port, own);
        }
    }

    private void GradeUnbound(NodeBinding binding, InputDecl decl, EffectivePort port, List<BindingSite> own)
    {
        var awaiting = false;
        foreach (var site in own.Where(BindingGrades.NeedsBinding))
        {
            if (grades.AwaitsBinding(decl.Declared!, site))
                awaiting = true;
            else
                grades.ReportShapeMismatch(binding, decl.Name, decl.Declared!, site);
        }

        if (awaiting)
        {
            context.Diagnostics.Add(binding.Diagnostic(CompilationRules.TypeParameterUnbound,
                $"Input '{decl.Name}' of {terms.Named(binding.Frame, binding.Node.Id)} needs the type parameter '{port.UnboundParameters[0]}', which nothing binds; "
                + "a type argument binds it.",
                decl.Name));
        }
    }

    public void GradeUndeclared(NodeBinding binding)
    {
        if (!binding.Checks || binding.Unresolved)
            return;
        foreach (var port in UndeclaredTyped(binding))
        {
            foreach (var site in binding.SitesOf(port.Name).Where(s => s.Kind == SiteKind.Projection))
                grades.Grade(binding.Frame.Path, binding.Node.Id, port.Name, port, site, binding.Shape.Source, configField: null);
        }

        foreach (var (_, mapping) in binding.Mappings.Where(m => binding.Inputs.All(p => p.Name != m.Mapping.TargetInput)))
        {
            context.Diagnostics.Add(binding.Diagnostic(CompilationRules.WirePortUnknown,
                $"Node {terms.Named(binding.Frame, binding.Node.Id)} has no input '{mapping.TargetInput}'.", mapping.TargetInput));
        }

        ReportDefaultOutputs(binding, binding.Outputs!);
    }

    public void GradeAfterTypes(NodeBinding binding, NodeTypes types)
    {
        if (!binding.Checks)
            return;
        GradeConfigExpressions(binding);
        GradePassthroughConfig(binding);
        ReportUnfed(binding, types);
        ReportWaitBound(binding);
    }

    private static IEnumerable<EffectivePort> UndeclaredTyped(NodeBinding binding) =>
        binding.Inputs.Where(p => p.State == PortState.Typed && binding.Decls.All(d => d.Name != p.Name));

    private void ReportDefaultOutputs(NodeBinding binding, List<EffectivePort> outputs)
    {
        if (binding.Node.ErrorPolicy is not { Policy: NodeErrorPolicy.ContinueWithDefault, DefaultOutputJson: { } json }
            || string.IsNullOrWhiteSpace(json))
            return;
        var keys = DefaultOutputKeys(json, out var unreadable);
        if (unreadable is not null)
        {
            context.Diagnostics.Add(binding.Diagnostic(CompilationRules.LiteralPortValueInvalid,
                $"The default output text of {terms.Named(binding.Frame, binding.Node.Id)} cannot be read: {unreadable}.", null));
            return;
        }

        foreach (var (name, value) in keys)
            GradeDefaultOutput(binding, outputs, name, value);
    }

    private static Dictionary<string, JsonElement> DefaultOutputKeys(string json, out string? unreadable)
    {
        unreadable = null;
        try
        {
            using var document = JsonMembers.Parse(System.Text.Encoding.UTF8.GetBytes(json));
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                unreadable = "it is not a JSON object";
                return [];
            }

            return document.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
        }
        catch (JsonRepeatException repeat)
        {
            unreadable = repeat.Repeat.ToString();
            return [];
        }
        catch (JsonException)
        {
            unreadable = "it is not JSON";
            return [];
        }
    }

    private void GradeDefaultOutput(NodeBinding binding, List<EffectivePort> outputs, string name, JsonElement value)
    {
        if (outputs.All(p => p.Name != name))
        {
            context.Diagnostics.Add(binding.Diagnostic(CompilationRules.WirePortUnknown,
                $"Node {terms.Named(binding.Frame, binding.Node.Id)} has no output '{name}' for its default output to give", name));
        }
        else if (outputs.FirstOrDefault(p => p.Name == name) is { State: PortState.Unbound } port)
        {
            context.Diagnostics.Add(binding.Diagnostic(CompilationRules.TypeParameterUnbound,
                $"The default output '{name}' of node {terms.Named(binding.Frame, binding.Node.Id)} has a type naming the type parameter '{port.UnboundParameters[0]}', which nothing binds.",
                name));
        }
        else if (outputs.FirstOrDefault(p => p.Name == name) is { State: PortState.Typed } typed && !terms.Vocabulary.IsLiteralOf(value, typed.Type))
        {
            context.Diagnostics.Add(binding.Diagnostic(CompilationRules.LiteralPortValueInvalid,
                $"Default output '{name}' of {terms.Named(binding.Frame, binding.Node.Id)} cannot be read as {typed.Term}.", name));
        }
    }

    private void GradeConfigExpressions(NodeBinding binding)
    {
        foreach (var (key, tree) in binding.Expressions)
        {
            if (tree is null || binding.Inputs.Any(p => p.Name == key)
                || binding.Shape.ConfigurationFields.FirstOrDefault(f => f.Name == key) is not { } field)
                continue;
            var term = PortTerm.Atom(field.Type switch
            {
                ConfigFieldType.Int => "Int",
                ConfigFieldType.Number => "Number",
                ConfigFieldType.Boolean => "Boolean",
                _ => "String",
            });
            if (!grades.ResultFits(tree.Term, term))
            {
                context.Diagnostics.Add(binding.Diagnostic(CompilationRules.ExpressionResultTypeMismatch,
                    $"Expression for configuration field '{key}' of {terms.Named(binding.Frame, binding.Node.Id)} yields {tree.Term}, which the field cannot take ({term}).",
                    key));
            }
        }
    }

    private void GradePassthroughConfig(NodeBinding binding)
    {
        foreach (var port in UndeclaredTyped(binding).Where(p => binding.ConfigSites.GradedAsSite(p.Name)))
        {
            var field = binding.Shape.ConfigurationFields.FirstOrDefault(f => f.Name == port.Name);
            if (binding.ConfigValue(port.Name) is { } config)
                grades.Grade(binding.Frame.Path, binding.Node.Id, port.Name, port, new BindingSite(SiteKind.Config, Value: config), binding.Shape.Source, field);
            else if (binding.Expressions.GetValueOrDefault(port.Name) is { } tree)
                grades.Grade(binding.Frame.Path, binding.Node.Id, port.Name, port, new BindingSite(SiteKind.Expression, tree.Term), binding.Shape.Source, field);
        }
    }

    private void ReportUnfed(NodeBinding binding, NodeTypes types)
    {
        var unresolved = context.PortsUnresolved.Contains(binding.Key);
        var wired = WorkflowCompiler.WiredInputNames(binding.Frame.Canvas, binding.Node.Id, binding.NodesById);
        foreach (var name in types.RequiredInputs.Select(p => p.Name))
        {
            if (unresolved && name == binding.Shape.RunsWorkflowFrom)
                continue;
            if (name == binding.Shape.WaitBoundFrom)
                continue;
            if (wired.Contains(name) || binding.ConfigSites.Feeds(name))
                continue;
            context.Diagnostics.Add(binding.Diagnostic(CompilationRules.RequiredInputUnfed,
                $"Input '{name}' of node {terms.Named(binding.Frame, binding.Node.Id)} is fed by neither a connection nor a configuration value.",
                name));
        }
    }

    private void ReportWaitBound(NodeBinding binding)
    {
        if (binding.Shape.WaitBoundFrom is not { } name)
            return;
        var label = terms.Named(binding.Frame, binding.Node.Id);
        var feeds = EffectivePorts.MappingsInto(binding.Frame.Canvas, binding.Node.Id)
            .Where(entry => entry.Mapping.TargetInput == name && (entry.Mapping.IsLiteral || binding.NodesById.ContainsKey(entry.SourceNodeId)))
            .ToList();
        var message = feeds.Count == 0 && !binding.ConfigSites.Feeds(name)
            ? $"Input '{name}' of node {label} is its wait bound and is fed by neither a connection nor a configuration value; set a timeout on the node, a number greater than zero."
            : UnusableBound(binding, name, feeds.Select(entry => entry.Mapping).ToList()) is { } written
                ? $"Input '{name}' of node {label} is its wait bound and is set to {written}; a bound is greater than zero, so set a timeout above zero on the node."
                : null;
        if (message is not null)
            context.Diagnostics.Add(binding.Diagnostic(CompilationRules.WaitBoundRequired, message, name));
    }

    private string? UnusableBound(NodeBinding binding, string name, List<WorkflowMappingDefinition> mappings)
    {
        if (mappings.Any(mapping => !mapping.IsLiteral)
            || binding.Inputs.FirstOrDefault(p => p.Name == name) is not { State: PortState.Typed } port)
            return null;
        var value = mappings.Count > 0 ? mappings[0].LiteralValue : binding.ConfigValue(name);
        return value is not null && terms.Vocabulary.IsLiteralOf(value, port.Type) && NumberOf(value) is { } number && number <= 0
            ? (value is JsonElement element ? element.GetRawText() : Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture))
            : null;
    }

    private static double? NumberOf(object value) => value switch
    {
        JsonElement { ValueKind: JsonValueKind.Number } element => element.GetDouble(),
        JsonElement => null,
        sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal => Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture),
        _ => null,
    };

    private static (string Key, int Row)? InvalidKeyRow(object? value)
    {
        var element = value as JsonElement? ?? JsonSerializer.SerializeToElement(value, CoreJson.PlainAny);
        if (element.ValueKind != JsonValueKind.Object)
            return null;

        var row = 0;
        foreach (var name in element.EnumerateObject().Select(member => member.Name))
        {
            row++;
            if (FieldNames.FirstNonToken(name) >= 0)
                return (name, row);
        }

        return null;
    }
}
