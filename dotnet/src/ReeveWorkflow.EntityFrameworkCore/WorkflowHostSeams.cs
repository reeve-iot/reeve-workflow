using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Catalog;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Hosting.Defaults;
using ReeveWorkflow.DependencyInjection;

namespace ReeveWorkflow.EntityFrameworkCore;

/// <summary>Every seam the library reaches its host through, as a named slot filled where the library is
/// configured. A slot left alone keeps the library's own answer.</summary>
/// <remarks>The whole point is that a host stops describing itself in two places. Registering a seam elsewhere
/// in the container still works, but then which of the two lines runs first decides which implementation the
/// library gets — and the answer for an unfilled authorization slot is to grant nothing, which is not a thing to
/// leave to the order two blocks of code happen to sit in.</remarks>
public sealed class WorkflowHostSeams
{
    private readonly WorkflowHostDefaultsOptions defaults;
    private IReadOnlyList<WorkflowExpressionNamespace> expressionNamespaceSnapshot = [];

    internal WorkflowHostSeams(WorkflowHostDefaultsOptions defaults)
    {
        this.defaults = defaults;

        Store = new WorkflowSeam<IWorkflowStore>(ServiceDescriptor.Scoped<IWorkflowStore>(
            sp => new EfWorkflowStore(sp.GetRequiredService<WorkflowDbContext>())), ServiceLifetime.Scoped);

        Catalog = new WorkflowSeam<IWorkflowCatalog>(
            ServiceDescriptor.Scoped<IWorkflowCatalog, WorkflowCatalog>());

        RunJournal = new WorkflowSeam<IWorkflowRunJournal>(ServiceDescriptor.Scoped<IWorkflowRunJournal>(
            sp => new EfWorkflowRunJournal(
                sp.GetRequiredService<WorkflowDbContext>(),
                sp.GetService<IEnumerable<IWorkflowRunLogContributor>>())), ServiceLifetime.Scoped);

        RunScopeFactory = new WorkflowSeam<IWorkflowRunScopeFactory>(
            ServiceDescriptor.Singleton<IWorkflowRunScopeFactory>(sp =>
            {
                sp.GetService<SingletonJournalRefusal>()?.ThrowIfASingletonAnswers();
                return new EfWorkflowRunScopeFactory(sp.GetRequiredService<IServiceScopeFactory>());
            }));

        Metrics = new WorkflowSeam<IWorkflowMetrics>(
            ServiceDescriptor.Singleton<IWorkflowMetrics>(_ => new MeterWorkflowMetrics(this.defaults.Metrics)));

        StartAdmission = new WorkflowSeam<IWorkflowStartAdmission>();

        NodeValidator = new WorkflowSeam<IWorkflowNodeValidator>();
        StartArgumentValidator = new WorkflowSeam<IWorkflowStartArgumentValidator>();

        AuditSink = new WorkflowSeam<IWorkflowAuditSink>(
            ServiceDescriptor.Singleton<IWorkflowAuditSink, LoggingWorkflowAuditSink>());

        Authorization = new WorkflowSeam<IWorkflowAuthorization>(
            ServiceDescriptor.Singleton<IWorkflowAuthorization>(sp => new ConfiguredWorkflowAuthorization(
                this.defaults.GrantedCapabilities,
                sp.GetRequiredService<ILogger<ConfiguredWorkflowAuthorization>>())));

        Blocks = new WorkflowSeam<IWorkflowBlocks>(
            ServiceDescriptor.Singleton<IWorkflowBlocks>(
                sp => sp.GetRequiredService<RegisteredWorkflowBlocks>()));

        CompilationStore = new WorkflowSeam<IWorkflowCompilationStore>(
            ServiceDescriptor.Singleton<IWorkflowCompilationStore>(
                sp => new EfWorkflowCompilationStore(
                    sp.GetRequiredService<IServiceScopeFactory>(), sp.GetService<ILogger<EfWorkflowCompilationStore>>(),
                    sp.GetService<TimeProvider>())));

        BlockSandbox = new WorkflowSeam<IWorkflowBlockSandbox>();

    }

    internal IReadOnlyList<WorkflowExpressionNamespace> ExpressionNamespaceSnapshot => expressionNamespaceSnapshot;
    internal void CaptureExpressionNamespaces() => expressionNamespaceSnapshot = defaults.ExpressionNamespaces.ToArray();

    /// <summary>What to run, and which version of it. Reads only. Each run scope reads it, so admission
    /// and the compiler both read what fills it.</summary>
    /// <remarks><c>Use&lt;T&gt;()</c> and <c>Use(factory)</c> register it scoped when no lifetime is named. A
    /// singleton, named explicitly or with <c>UseInstance</c>, is allowed, and is read by every concurrent run, so it
    /// must be safe for that.</remarks>
    public WorkflowSeam<IWorkflowStore> Store { get; }

    /// <summary>Every read a request makes of a workflow, its runs and its versions.</summary>
    public WorkflowSeam<IWorkflowCatalog> Catalog { get; }

    /// <summary>Where a run's own record, steps and log entries go. Each run scope reads it.</summary>
    /// <remarks>A journal holds the run it opened or loaded, since <c>SaveRunAsync</c> names no row, so it is
    /// scoped: <c>Use&lt;T&gt;()</c> and <c>Use(factory)</c> register it scoped when no lifetime is named. A
    /// singleton is refused, whether it fills this slot or is registered in the container: at <c>AddWorkflows</c>
    /// when it is registered by then, and otherwise when the run scope factory or a run scope is first built.</remarks>
    public WorkflowSeam<IWorkflowRunJournal> RunJournal { get; }

    /// <summary>Opens the per-run world a run is read and written in.</summary>
    public WorkflowSeam<IWorkflowRunScopeFactory> RunScopeFactory { get; }

    /// <summary>Every moment of a run worth counting.</summary>
    public WorkflowSeam<IWorkflowMetrics> Metrics { get; }

    /// <summary>Whether a new run may start, for a host to ask once per start attempt before it admits the run. Left alone,
    /// there is nothing to ask.</summary>
    public WorkflowSeam<IWorkflowStartAdmission> StartAdmission { get; }

    /// <summary>The host's check of the nodes of a version, against facts only it knows: asked by the editor on every save and
    /// publish, and by a host at each admission. A finding refuses the start or stops the publish; a throw blocks the publish with
    /// <c>host-validator-faulted</c>. Left alone, finds nothing.</summary>
    public WorkflowSeam<IWorkflowNodeValidator> NodeValidator { get; }

    /// <summary>The host's check of the start arguments whose type holds one of its own atoms or constructors, asked once per
    /// start after each argument has been read as its parameter's type. A finding refuses the start with
    /// <c>start-arguments-invalid</c>; a throw refuses it with <c>start-admission-faulted</c>. Left alone, finds nothing.</summary>
    public WorkflowSeam<IWorkflowStartArgumentValidator> StartArgumentValidator { get; }

    /// <summary>What a run records for an operator to read later.</summary>
    public WorkflowSeam<IWorkflowAuditSink> AuditSink { get; }

    /// <summary>Whether a principal may do a thing. Scoped in most hosts, because the answer is a query.</summary>
    public WorkflowSeam<IWorkflowAuthorization> Authorization { get; }

    /// <summary>The blocks this host has, for running them and for any reader that offers them. One slot,
    /// because the lookup and the enumeration are two questions about one collection.</summary>
    public WorkflowSeam<IWorkflowBlocks> Blocks { get; }

    /// <summary>Where a compiled verdict is remembered between calls and between restarts. Filled by this
    /// package, over its own table, with a singleton that opens a scope of its own for every call.</summary>
    public WorkflowSeam<IWorkflowCompilationStore> CompilationStore { get; }

    /// <summary>The port types the host registers: one record per atom and one per constructor. Applied onto the
    /// library's built-ins when <c>AddWorkflows</c> runs, into the one <see cref="IWorkflowTypeRegistry"/> it
    /// registers; a record the vocabulary refuses stops startup there.</summary>
    public WorkflowPortTypeRegistrations PortTypes { get; } = new();

    /// <summary>Registers each host namespace's compile check and runtime resolver together. A namespace named <c>trigger</c> with one
    /// key segment also converts a fire's payload at admission; without one, the payload's keys are dropped.</summary>
    public IList<WorkflowExpressionNamespace> ExpressionNamespaces => defaults.ExpressionNamespaces;

    /// <summary>What a block the host did not write is allowed to reach. No library default, and the library does not read it: the host
    /// resolves <see cref="IWorkflowBlockSandbox"/> from its services and passes it to the machine leaf runner it builds.</summary>
    public WorkflowSeam<IWorkflowBlockSandbox> BlockSandbox { get; }

    internal void Register(IServiceCollection services)
    {
        services.TryAddSingleton(sp => new RegisteredWorkflowBlocks(sp.GetServices<IWorkflowBlockFactory>()));
        services.TryAddScoped<IWorkflowDefinitionSecrets>(sp =>
            new WorkflowDefinitionSecrets(sp.GetRequiredService<IWorkflowBlocks>(), sp.GetService<IWorkflowSecretCodec>()));

        Store.Register(services);
        Catalog.Register(services);
        RunJournal.Register(services);
        RunScopeFactory.Register(services);
        CompilationStore.Register(services);
        Metrics.Register(services);
        StartAdmission.Register(services);
        NodeValidator.Register(services);
        StartArgumentValidator.Register(services);
        AuditSink.Register(services);
        Authorization.Register(services);
        Blocks.Register(services);
        BlockSandbox.Register(services);
        RegisterTheCompiler(services);
        SingletonJournalRefusal.ThrowIfASingletonAnswers(services);
        services.TryAddSingleton(new SingletonJournalRefusal(services));
    }

    private void RegisterTheCompiler(IServiceCollection services)
    {
        var types = new WorkflowTypeRegistry(PortTypes.ListRecords());
        services.AddSingleton<IWorkflowTypeRegistry>(types);
        var namespaces = ExpressionNamespaceSnapshot;
        _ = new CompilationOptions { TypeRegistry = types, NamespaceRegistrations = namespaces };
        services.AddSingleton(sp => new CompilationOptions
        {
            TypeRegistry = types,
            NamespaceRegistrations = namespaces,
            HelperResolver = sp.GetService<IHelperResolver>() ?? NullHelperResolver.Instance,
        });

        services.TryAddSingleton(sp => new WorkflowCompilationService(
            sp.GetRequiredService<IWorkflowBlocks>(),
            sp.GetRequiredService<IWorkflowRunScopeFactory>(),
            sp.GetRequiredService<CompilationOptions>(),
            sp.GetService<ILogger<WorkflowCompilationService>>(),
            sp.GetService<TimeProvider>()));
    }
}
