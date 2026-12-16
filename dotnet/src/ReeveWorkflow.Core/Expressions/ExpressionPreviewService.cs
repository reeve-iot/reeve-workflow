using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;

namespace ReeveWorkflow.Core.Expressions;

/// <summary>Result envelope for the preview endpoint and any other ad-hoc callers. <see cref="Type"/> is the closed term the typer
/// inferred for the expression and <see cref="Value"/> the value the typed evaluator answered, in the CLR type of that term.</summary>
public sealed record ExpressionPreviewResult(
    bool Ok,
    object? Value,
    string? Type,
    ExpressionPreviewError? Error,
    long ElapsedMicroseconds);

/// <summary>Why a preview has no value. <see cref="RuleId"/> is the compiler rule the expression breaks, or <c>expression-runtime-error</c>
/// when it is well typed and its evaluation failed; null for a failure with neither.</summary>
public sealed record ExpressionPreviewError(
    string Message,
    int Position,
    string? Suggestion,
    string? RuleId = null);

/// <summary>Caches pre-built contexts by scope so the preview endpoint need not rebuild a device-state
/// snapshot on every keystroke.</summary>
public sealed class ExpressionPreviewService
{
    /// <summary>The service key the library registers its own instance under, so that the unkeyed service
    /// type stays the host's to claim.</summary>
    /// <remarks>A library default registered unkeyed would be added where <c>AddWorkflows</c> is called and
    /// would beat a host's own <c>TryAdd</c> written after it — and a host that mounted the preview endpoint earlier registers this type itself, so that is a shape adopters are in. Keyed, the
    /// library's instance answers only where the endpoint asks for it by name, and it asks for it second.</remarks>
    public const string LibraryServiceKey = "ReeveWorkflow.ExpressionPreviewService.Library";

    private readonly IHelperResolver _helperResolver;
    private readonly IReadOnlyList<WorkflowExpressionNamespace> _namespaceRegistrations;
    private readonly bool _readsHostZone;
    private readonly TimeZoneInfo? _timeZone;
    private readonly Func<IServiceProvider, CancellationToken, Task<TimeZoneInfo>>? _resolveTimeZone;
    private readonly TimeProvider _clock = TimeProvider.System;
    private readonly ConcurrentDictionary<string, CachedContext> _cache = new(StringComparer.Ordinal);

    public ExpressionPreviewService(IHelperResolver? helperResolver = null)
        : this(helperResolver, [])
    {
    }

    /// <summary>Creates the preview service with host namespaces for the library's preview endpoint.</summary>
    public ExpressionPreviewService(
        IHelperResolver? helperResolver,
        IReadOnlyList<WorkflowExpressionNamespace> namespaceRegistrations)
    {
        _helperResolver = helperResolver ?? NullHelperResolver.Instance;
        _namespaceRegistrations = namespaceRegistrations ?? throw new ArgumentNullException(nameof(namespaceRegistrations));
    }

    /// <summary>Creates the preview service with host namespaces and the zone its local-time fields
    /// (<c>now.localHour</c> etc.) are read in, resolved the way a workflow run resolves it: through
    /// <paramref name="resolveTimeZone"/>, from the service scope passed to <see cref="PreviewAsync"/>, when it is set,
    /// and as <paramref name="timeZone"/> otherwise. Pass the zone and the lookup the host gives its runs, so a preview
    /// reads the wall clock a run would.</summary>
    /// <remarks>A context pinned with <see cref="SetContext"/> that sets its own <see cref="ExpressionContext.LocalNow"/>
    /// keeps it, and the zone is not resolved for it. A null zone, given here or answered by the lookup, fails a preview
    /// that reads local time with a preview error, as it fails a run. The other constructors read the local-time fields
    /// from the scope's <see cref="ExpressionContext.LocalNow"/>, which is UTC unless a pinned context sets it.</remarks>
    public ExpressionPreviewService(
        IHelperResolver? helperResolver,
        IReadOnlyList<WorkflowExpressionNamespace> namespaceRegistrations,
        TimeZoneInfo timeZone,
        Func<IServiceProvider, CancellationToken, Task<TimeZoneInfo>>? resolveTimeZone = null)
        : this(helperResolver, namespaceRegistrations)
    {
        _readsHostZone = true;
        _timeZone = timeZone;
        _resolveTimeZone = resolveTimeZone;
    }

    /// <summary>Creates the preview service as the zone-reading constructor does, with the clock a preview's <c>now</c>
    /// is read from. Pass the <see cref="TimeProvider"/> the host gives its runs, so a preview reads the instant a run
    /// would.</summary>
    public ExpressionPreviewService(
        IHelperResolver? helperResolver,
        IReadOnlyList<WorkflowExpressionNamespace> namespaceRegistrations,
        TimeZoneInfo timeZone,
        Func<IServiceProvider, CancellationToken, Task<TimeZoneInfo>>? resolveTimeZone,
        TimeProvider clock)
        : this(helperResolver, namespaceRegistrations, timeZone, resolveTimeZone)
    {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    private sealed record CachedContext(ExpressionContext Context, DateTimeOffset CachedAt);

    private static ExpressionPreviewResult Evaluate(string expression, ExpressionContext ctx, DateTimeOffset localNow,
        IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer> checks, IReadOnlyDictionary<HelperPath, object?> helpers)
    {
        var sw = Stopwatch.StartNew();
        var body = expression ?? string.Empty;
        if (ExpressionSource.IsExpression(body))
            body = ExpressionSource.Strip(body);

        ExpressionPreviewError? error = null;
        object? value = null;
        string? type = null;
        try
        {
            var typed = ExpressionTyper.Type(ExpressionSyntaxCache.ParseCached(body), TypingScope(ctx, checks));
            if (typed.Tree is { } tree)
            {
                value = TypedExpressionEvaluator.Evaluate(tree, EvaluationScope(ctx, localNow, helpers));
                type = tree.Term.ToString();
            }
            else
            {
                var refusal = typed.Refusal;
                error = refusal is null
                    ? new ExpressionPreviewError("a value the expression reads has no term in this preview", 0, null)
                    : new ExpressionPreviewError(refusal.Message, refusal.Position, null, refusal.RuleId);
            }
        }
        catch (ExpressionSyntaxException ex)
        {
            error = new ExpressionPreviewError(ex.Message, ex.Position, ex.Suggestion, CompilationRules.ExpressionSyntax);
        }
        catch (ExpressionEvaluationException ex)
        {
            error = new ExpressionPreviewError(ex.Message, ex.Position, ex.Suggestion, ex.Code);
        }

        sw.Stop();
        return new ExpressionPreviewResult(
            Ok: error is null, Value: error is null ? value : null, Type: type, Error: error,
            ElapsedMicroseconds: sw.Elapsed.Ticks / (TimeSpan.TicksPerMillisecond / 1000));
    }

    private static ExpressionTypingScope TypingScope(ExpressionContext ctx, IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer> checks)
    {
        var builder = new ExpressionTypingScope.Builder().Vocabulary(ctx.TypeVocabulary).Helper(checks);
        foreach (var binding in ctx.Hosts)
            builder.Namespace(binding);
        return builder.Build();
    }

    private static ExpressionEvaluationScope EvaluationScope(
        ExpressionContext ctx, DateTimeOffset localNow, IReadOnlyDictionary<HelperPath, object?> helpers)
    {
        var builder = new ExpressionEvaluationScope.Builder()
            .Vocabulary(ctx.TypeVocabulary)
            .Now(ctx.Now, localNow)
            .Helper(helpers);
        foreach (var binding in ctx.Hosts)
            builder.Namespace(binding);
        return builder.Build();
    }

    /// <summary>Evaluates a preview with the registered host namespaces and the caller's service scope.</summary>
    public async Task<ExpressionPreviewResult> PreviewAsync(
        string expression, string contextScope, IServiceProvider services, CancellationToken cancellationToken = default)
    {
        var typeVocabulary = ExpressionNamespaceValues.VocabularyOf(services);
        var baseContext = ResolveContext(contextScope);
        var referencedNamespaces = ReferencedNamespaces(expression);
        var resolved = await ResolveHostNamespacesAsync(referencedNamespaces, services, cancellationToken).ConfigureAwait(false);
        if (resolved.Failure is { } resolveFailure)
            return resolveFailure;
        var resolvers = resolved.Value!;
        if (SharedNamespaceFailure(baseContext, resolvers) is { } sharedFailure)
            return sharedFailure;
        var context = baseContext.WithNamespaces(resolvers, typeVocabulary);
        var body = expression ?? string.Empty;
        if (ExpressionSource.IsExpression(body)) body = ExpressionSource.Strip(body);
        if (SyntaxFailure(body) is { } syntaxFailure)
            return syntaxFailure;
        var localNow = context.LocalNow;
        if (_readsHostZone && !context.LocalNowPinned && referencedNamespaces.Contains("now"))
        {
            var zoned = await ConvertToHostZoneAsync(context, services, cancellationToken).ConfigureAwait(false);
            if (zoned.Failure is { } zoneFailure)
                return zoneFailure;
            localNow = zoned.Value;
        }
        return await TypeAndEvaluateAsync(body, context, localNow, cancellationToken).ConfigureAwait(false);
    }

    private readonly record struct Step<T>(T? Value, ExpressionPreviewResult? Failure);

    private static ExpressionPreviewResult Failed(ExpressionPreviewError error) => new(false, null, null, error, 0);

    private async Task<Step<IReadOnlyCollection<ExpressionNamespaceBinding>>> ResolveHostNamespacesAsync(
        HashSet<string> referencedNamespaces, IServiceProvider services, CancellationToken cancellationToken)
    {
        var relevant = _namespaceRegistrations.Where(registration => referencedNamespaces.Contains(registration.Namespace)).ToArray();
        try
        {
            var resolvers = await WorkflowExpressionNamespaces.MergeResolversAsync(
                relevant, new ExpressionNamespaceScope(services, null, null, null), cancellationToken).ConfigureAwait(false);
            return new(resolvers, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new(null, Failed(new ExpressionPreviewError($"Could not resolve host expression namespaces: {ex.Message}", 0, null)));
        }
    }

    private static ExpressionPreviewResult? SharedNamespaceFailure(
        ExpressionContext baseContext, IReadOnlyCollection<ExpressionNamespaceBinding> resolvers)
    {
        var shared = resolvers.Select(r => r.Resolver.Namespace).FirstOrDefault(name => baseContext.Namespaces.Contains(name));
        return shared is null
            ? null
            : Failed(new ExpressionPreviewError(
                $"Namespace '{shared}' is both set on this scope's preview context and registered by the host; keep one.",
                0, null));
    }

    private static ExpressionPreviewResult? SyntaxFailure(string body)
    {
        try
        {
            _ = ExpressionSyntaxCache.ParseCached(body);
            return null;
        }
        catch (ExpressionSyntaxException ex)
        {
            return Failed(new ExpressionPreviewError(ex.Message, ex.Position, ex.Suggestion, CompilationRules.ExpressionSyntax));
        }
    }

    private async Task<Step<DateTimeOffset>> ConvertToHostZoneAsync(
        ExpressionContext context, IServiceProvider services, CancellationToken cancellationToken)
    {
        TimeZoneInfo? zone;
        try
        {
            zone = await WorkflowHomeTimeZone.ResolveAsync(_timeZone!, _resolveTimeZone, services, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new(default, Failed(new ExpressionPreviewError($"Could not resolve the host's time zone: {ex.Message}", 0, null)));
        }
        if (zone is null)
            return new(default, Failed(new ExpressionPreviewError("The host has no time zone to read local time in.", 0, null)));
        return new(TimeZoneInfo.ConvertTime(context.Now, zone), null);
    }

    private HashSet<HelperPath> HelperPathsIn(string body)
    {
        var paths = new HashSet<HelperPath>();
        try
        {
            foreach (var token in new ExpressionLexer(body).Tokenize().Where(t => t.Kind == TokenKind.Variable))
                if (ExpressionPath.TrySplit(token.Text, ExpressionKeyShapes.For(_namespaceRegistrations), out var parts, out _) && parts.Namespace == "helper")
                    paths.Add(new HelperPath(parts.Key));
        }
        catch (ExpressionSyntaxException)
        {
            return paths;
        }
        return paths;
    }

    private async Task<ExpressionPreviewResult> TypeAndEvaluateAsync(
        string body, ExpressionContext context, DateTimeOffset localNow, CancellationToken cancellationToken)
    {
        var paths = HelperPathsIn(body);
        try
        {
            var checks = paths.Count == 0 ? new Dictionary<HelperPath, NamespacePathCheckAnswer>()
                : await context.Helper.CheckAsync(paths, cancellationToken).ConfigureAwait(false);
            var typed = ExpressionTyper.Type(ExpressionSyntaxCache.ParseCached(body), TypingScope(context, checks));
            var helpers = await ReadHelperValuesAsync(typed.Tree, context, cancellationToken).ConfigureAwait(false);
            if (helpers.Failure is { } helperFailure)
                return helperFailure;
            return Evaluate(body, context, localNow, checks, helpers.Value!);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Failed(new ExpressionPreviewError($"Could not resolve helper values: {ex.Message}", 0, null));
        }
    }

    private static async Task<Step<IReadOnlyDictionary<HelperPath, object?>>> ReadHelperValuesAsync(
        TypedExpression? tree, ExpressionContext context, CancellationToken cancellationToken)
    {
        if (tree is null || tree.HelperPaths.Count == 0)
            return new(new Dictionary<HelperPath, object?>(), null);
        try
        {
            return new(await context.Helper.ReadAsync(tree.HelperPaths, cancellationToken).ConfigureAwait(false), null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new(null, Failed(new ExpressionPreviewError(
                $"Reading helper values failed: {ex.Message}", 0, null, WorkflowErrorCodes.ExpressionRuntimeError)));
        }
    }

    private static HashSet<string> ReferencedNamespaces(string? expression)
    {
        var body = expression ?? string.Empty;
        if (ExpressionSource.IsExpression(body))
            body = ExpressionSource.Strip(body);
        try
        {
            return new ExpressionLexer(body).Tokenize()
                .Where(token => token.Kind == TokenKind.Variable)
                .Select(token => ExpressionPath.NamespaceOf(token.Text))
                .ToHashSet(StringComparer.Ordinal);
        }
        catch (ExpressionSyntaxException)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }
    }

    /// <summary>Pin a pre-built context for a scope, for five minutes. Purely a latency optimisation.</summary>
    public void SetContext(string scope, ExpressionContext context)
    {
        _cache[scope] = new CachedContext(context, DateTimeOffset.UtcNow);
    }

    private ExpressionContext ResolveContext(string? scope)
    {
        if (string.IsNullOrEmpty(scope) || scope == "global")
            return new ExpressionContext(now: _clock.GetUtcNow(), helperResolver: _helperResolver);

        if (_cache.TryGetValue(scope, out var cached))
        {
            if (DateTimeOffset.UtcNow - cached.CachedAt < TimeSpan.FromMinutes(5))
                return cached.Context.NowPinned ? cached.Context : cached.Context.At(_clock.GetUtcNow());
            _cache.TryRemove(scope, out _);
        }
        return new ExpressionContext(now: _clock.GetUtcNow(), helperResolver: _helperResolver);
    }
}
