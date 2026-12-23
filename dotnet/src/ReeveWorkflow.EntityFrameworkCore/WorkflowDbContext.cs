using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.EntityFrameworkCore;

/// <summary>The workflow tables, mapped by the library rather than by its host. Same schema, same table and
/// column names as the host's own context; the two map the same rows and neither knows about the other.</summary>
public class WorkflowDbContext : DbContext
{
    /// <summary>Creates the context over the options the host composed.</summary>
    /// <remarks>EF Core runs a context under NativeAOT only with a compiled model and precompiled queries, which are
    /// bound to one provider. The workflow queries ship in provider-agnostic packages, so they are not precompiled:
    /// run the workflow persistence in a process that can generate code at run time.</remarks>
    [RequiresUnreferencedCode(WorkflowPersistenceRequirements.Reason)]
    [RequiresDynamicCode(WorkflowPersistenceRequirements.Reason)]
    public WorkflowDbContext(DbContextOptions<WorkflowDbContext> options)
        : base(options)
    {
    }

    public DbSet<Workflow> Workflows => Set<Workflow>();

    public DbSet<WorkflowVersion> WorkflowVersions => Set<WorkflowVersion>();

    public DbSet<WorkflowExecutionLog> WorkflowExecutionLogs => Set<WorkflowExecutionLog>();

    public DbSet<WorkflowExecutionLogEntry> WorkflowExecutionLogEntries => Set<WorkflowExecutionLogEntry>();

    public DbSet<WorkflowExecutionStep> WorkflowExecutionSteps => Set<WorkflowExecutionStep>();

    public DbSet<WorkflowCompilation> WorkflowCompilations => Set<WorkflowCompilation>();

    private static readonly ValueConverter<IReadOnlyDictionary<string, string>?, string> HostMetadataConverter = new(
        map => JsonSerializer.Serialize(map, PersistenceJsonContext.Default.IReadOnlyDictionaryStringString),
        json => JsonSerializer.Deserialize(json, PersistenceJsonContext.Default.DictionaryStringString)!);

    private static readonly ValueComparer<IReadOnlyDictionary<string, string>> HostMetadataComparer = new(
        (left, right) => SameMetadata(left, right),
        map => map.Aggregate(0, (hash, pair) => hash ^ HashCode.Combine(pair.Key, pair.Value)),
        map => new Dictionary<string, string>(map, StringComparer.Ordinal));

    private static bool SameMetadata(IReadOnlyDictionary<string, string>? left, IReadOnlyDictionary<string, string>? right) =>
        ReferenceEquals(left, right)
        || (left is not null && right is not null && left.Count == right.Count
            && left.All(pair => right.TryGetValue(pair.Key, out var value) && value == pair.Value));

    private static void MapMachineRuns(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<MachineRunEntity>(builder =>
        {
            builder.ToTable("machine_runs", "automation", table =>
            {
                table.HasCheckConstraint("ck_machine_runs_state", "state IN ('Admitted', 'Queued', 'RestartPending', 'Running', 'Parked', 'Finished')");
                table.HasCheckConstraint("ck_machine_runs_parked_kind", "parked_kind IN ('Sleep', 'Trigger', 'Recheck')");
                table.HasCheckConstraint("ck_machine_runs_outcome", "outcome IN ('Completed', 'Failed', 'Cancelled', 'TimedOut')");
                table.HasCheckConstraint("ck_machine_runs_parked_kind_matches_state", "(state = 'Parked') = (parked_kind IS NOT NULL)");
                table.HasCheckConstraint("ck_machine_runs_outcome_matches_state", "(state = 'Finished') = (outcome IS NOT NULL)");
            });
            builder.HasKey(entity => entity.ExecutionId);
            builder.Property(entity => entity.ExecutionId).HasColumnName("execution_id").ValueGeneratedNever();
            builder.Property(entity => entity.WorkflowId).HasColumnName("workflow_id").IsRequired();
            builder.Property(entity => entity.State).HasColumnName("state").HasColumnType("text").HasConversion<string>().IsRequired();
            builder.Property(entity => entity.ParkedKind).HasColumnName("parked_kind").HasColumnType("text").HasConversion<string>();
            builder.Property(entity => entity.Outcome).HasColumnName("outcome").HasColumnType("text").HasConversion<string>();
            builder.Property(entity => entity.Revision).HasColumnName("revision").IsRequired();
            builder.Property(entity => entity.WaitSequence).HasColumnName("wait_sequence").IsRequired().HasDefaultValue(0L);
            builder.Property(entity => entity.AdmissionOrder)
                .HasColumnName("admission_order")
                .ValueGeneratedOnAdd()
                .HasAnnotation(MachineRunColumns.IdentityAlways, true);
            builder.Property(entity => entity.Image).HasColumnName("image").HasColumnType("bytea").IsRequired();
            builder.Property(entity => entity.HistoryCursor).HasColumnName("history_cursor").HasColumnType("text").IsRequired();
            builder.Property(entity => entity.OwnerUserId).HasColumnName("owner_user_id").IsRequired();
            builder.Property(entity => entity.AutomationId).HasColumnName("automation_id");
            builder.Property(entity => entity.StartKind).HasColumnName("start_kind").HasConversion<int>().IsRequired();
            builder.Property(entity => entity.TraceMode).HasColumnName("trace_mode").HasConversion<int>().IsRequired();
            builder.Property(entity => entity.RecordLogEntries).HasColumnName("record_log_entries").IsRequired();
            builder.Property(entity => entity.AdmittedAt).HasColumnName("admitted_at").IsRequired();
            builder.Property(entity => entity.GrantedAt).HasColumnName("granted_at");
            builder.Property(entity => entity.FinishedAt).HasColumnName("finished_at");
            builder.Property(entity => entity.UpdatedAt).HasColumnName("updated_at").IsRequired();
            builder.Property(entity => entity.RootVersionId).HasColumnName("root_version_id");
            builder.HasOne<Workflow>().WithMany().HasForeignKey(entity => entity.WorkflowId).OnDelete(DeleteBehavior.Cascade);
            builder.HasIndex(entity => entity.AdmissionOrder).IsUnique();
            builder.HasIndex(entity => new { entity.WorkflowId, entity.AdmissionOrder })
                .HasFilter("state <> 'Finished'");
            builder.HasIndex(entity => entity.FinishedAt)
                .HasFilter("state = 'Finished'");
            builder.HasIndex(entity => new { entity.AdmittedAt, entity.ExecutionId });
            builder.HasIndex(entity => new { entity.WorkflowId, entity.AdmittedAt, entity.ExecutionId });
        });

        modelBuilder.Entity<MachineRunBudgetEntity>(builder =>
        {
            builder.ToTable("machine_run_budgets", "automation");
            builder.HasKey(entity => entity.WorkflowId);
            builder.Property(entity => entity.WorkflowId).HasColumnName("workflow_id").ValueGeneratedNever();
            builder.HasOne<Workflow>().WithMany().HasForeignKey(entity => entity.WorkflowId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<MachineRunWaitEntity>(builder =>
        {
            builder.ToTable("machine_run_waits", "automation");
            builder.HasKey(entity => new { entity.ExecutionId, entity.WaitSequence, entity.Key });
            builder.Property(entity => entity.ExecutionId).HasColumnName("execution_id");
            builder.Property(entity => entity.WaitSequence).HasColumnName("wait_sequence");
            builder.Property(entity => entity.Key).HasColumnName("key").HasColumnType("text");
            builder.HasOne<MachineRunEntity>().WithMany().HasForeignKey(entity => entity.ExecutionId).OnDelete(DeleteBehavior.Cascade);
            builder.HasIndex(entity => entity.Key);
        });

        modelBuilder.Entity<MachineRunPinEntity>(builder =>
        {
            builder.ToTable("machine_run_pins", "automation");
            builder.HasKey(entity => new { entity.ExecutionId, entity.WorkflowId, entity.VersionId });
            builder.Property(entity => entity.ExecutionId).HasColumnName("execution_id");
            builder.Property(entity => entity.WorkflowId).HasColumnName("workflow_id");
            builder.Property(entity => entity.VersionId).HasColumnName("version_id");
            builder.HasOne<MachineRunEntity>().WithMany().HasForeignKey(entity => entity.ExecutionId).OnDelete(DeleteBehavior.Cascade);
            builder.HasIndex(entity => entity.VersionId);
            builder.HasIndex(entity => entity.WorkflowId);
        });
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<Workflow>(builder =>
        {
            builder.ToTable("workflows", "automation");
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.Id).HasColumnName("id");
            builder.Property(entity => entity.Name).HasColumnName("name").HasColumnType("text").IsRequired();
            builder.Property(entity => entity.Description).HasColumnName("description").HasColumnType("text");
            builder.Property(entity => entity.ExecutionTimeoutSeconds).HasColumnName("execution_timeout_seconds");
            builder.Property(entity => entity.RetryPolicyJson).HasColumnName("retry_policy_json").HasColumnType("text");
            builder.Property(entity => entity.CheckpointPolicyJson)
                .HasColumnName("checkpoint_policy_json")
                .HasColumnType("text");
            builder.Property(entity => entity.Mode)
                .HasColumnName("mode")
                .HasConversion<int>()
                .IsRequired()
                .HasDefaultValue(WorkflowMode.Single);
            builder.Property(entity => entity.MaxConcurrentRuns)
                .HasColumnName("max_concurrent_runs")
                .IsRequired()
                .HasDefaultValue(1);
            builder.Property(entity => entity.MaxQueuedRuns)
                .HasColumnName("max_queued_runs")
                .IsRequired()
                .HasDefaultValue(10);
            builder.Property(entity => entity.OverflowBehavior)
                .HasColumnName("overflow_behavior")
                .HasConversion<int>()
                .IsRequired()
                .HasDefaultValue(WorkflowOverflowBehavior.Drop);
            builder.Property(entity => entity.WaitPollIntervalSeconds)
                .HasColumnName("wait_poll_interval_seconds");
            builder.Property(entity => entity.HasImportWarnings).HasColumnName("has_import_warnings").IsRequired().HasDefaultValue(false);
            builder.Property(entity => entity.ImportWarningsJson).HasColumnName("import_warnings_json").HasColumnType("jsonb");
            builder.Property(entity => entity.CreatedByUserId).HasColumnName("created_by_user_id").IsRequired();
            builder.Property(entity => entity.CreatedAtUtc).HasColumnName("created_at_utc").IsRequired();
            builder.Property(entity => entity.UpdatedAtUtc).HasColumnName("updated_at_utc").IsRequired();
            builder.Property(entity => entity.HostMetadata)
                .HasColumnName("host_metadata")
                .HasColumnType("jsonb")
                .HasConversion(HostMetadataConverter, HostMetadataComparer);
            builder.HasIndex(entity => entity.CreatedByUserId);
            builder.HasOne(entity => entity.CurrentVersion)
                .WithMany()
                .HasForeignKey(entity => entity.CurrentVersionId)
                .OnDelete(DeleteBehavior.SetNull);

            builder.Property(entity => entity.CurrentVersionId).HasColumnName("current_version_id");

            builder.HasOne(entity => entity.DraftVersion)
                .WithMany()
                .HasForeignKey(entity => entity.DraftVersionId)
                .OnDelete(DeleteBehavior.SetNull);

            builder.Property(entity => entity.DraftVersionId).HasColumnName("draft_version_id");

            builder.Property(entity => entity.Revision).HasColumnName("revision").IsRequired().HasDefaultValue(0);
        });

        modelBuilder.Entity<WorkflowVersion>(builder =>
        {
            builder.ToTable("workflow_versions", "automation");
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.Id).HasColumnName("id");
            builder.Property(entity => entity.WorkflowId).HasColumnName("workflow_id");
            builder.Property(entity => entity.VersionNumber).HasColumnName("version_number").IsRequired();
            builder.Property(entity => entity.DefinitionJson).HasColumnName("definition_json").HasColumnType("jsonb").IsRequired();
            builder.Property(entity => entity.InputParametersJson).HasColumnName("input_parameters_json").HasColumnType("jsonb");
            builder.Property(entity => entity.OutputParametersJson).HasColumnName("output_parameters_json").HasColumnType("jsonb");
            builder.Property(entity => entity.ChangeMessage).HasColumnName("change_message").HasColumnType("text");
            builder.Property(entity => entity.CreatedAtUtc).HasColumnName("created_at_utc").IsRequired();
            builder.Property(entity => entity.CreatedByUserId).HasColumnName("created_by_user_id").IsRequired();
            builder.Property(entity => entity.IsPublished).HasColumnName("is_published").IsRequired();
            builder.Property(entity => entity.PublishedAtUtc).HasColumnName("published_at_utc");

            builder.HasOne(entity => entity.Workflow)
                .WithMany()
                .HasForeignKey(entity => entity.WorkflowId)
                .OnDelete(DeleteBehavior.Cascade);

            builder.HasIndex(entity => entity.CreatedByUserId);
            builder.HasIndex(entity => new { entity.WorkflowId, entity.VersionNumber }).IsUnique();
        });

        modelBuilder.Entity<WorkflowExecutionLog>(builder =>
        {
            builder.ToTable("workflow_execution_logs", "automation");
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.Id).HasColumnName("id");
            builder.Property(entity => entity.Status).HasColumnName("status").IsRequired();
            builder.Property(entity => entity.StartedAtUtc).HasColumnName("started_at_utc").IsRequired();
            builder.Property(entity => entity.CompletedAtUtc).HasColumnName("completed_at_utc");
            builder.Property(entity => entity.AttemptNumber).HasColumnName("attempt_number").IsRequired().HasDefaultValue(1);
            builder.Property(entity => entity.ErrorMessage).HasColumnName("error_message").HasMaxLength(2000);
            builder.Property(entity => entity.OutputsJson).HasColumnName("outputs_json").HasColumnType("jsonb");
            builder.Property(entity => entity.FailureReason).HasColumnName("failure_reason").HasMaxLength(64);
            builder.Property(entity => entity.AutomationId).HasColumnName("automation_id");
#pragma warning disable RWMACHINE001
            builder.Property(entity => entity.OwnerUserId).HasColumnName("owner_user_id");
            builder.Property(entity => entity.StartChainJson).HasColumnName("start_chain").HasColumnType("jsonb");
            builder.Property(entity => entity.StartKind).HasColumnName("start_kind").HasConversion<int>();
#pragma warning restore RWMACHINE001

            builder.HasOne(entity => entity.Workflow)
                .WithMany()
                .HasForeignKey(entity => entity.WorkflowId)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Property(entity => entity.WorkflowId).HasColumnName("workflow_id");

            builder.HasOne(entity => entity.WorkflowVersion)
                .WithMany()
                .HasForeignKey(entity => entity.WorkflowVersionId)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Property(entity => entity.WorkflowVersionId).HasColumnName("workflow_version_id");

            builder.Property(entity => entity.TriggerId).HasColumnName("trigger_id");
            builder.HasIndex(entity => entity.TriggerId);
            builder.HasIndex(entity => new { entity.AutomationId, entity.StartedAtUtc });
        });

        modelBuilder.Entity<WorkflowExecutionLogEntry>(builder =>
        {
            builder.ToTable("workflow_execution_log_entries", "automation");
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.NodeId).HasColumnType("text").IsRequired();
            builder.Property(entity => entity.BlockTypeId).HasColumnType("text").IsRequired();
            builder.Property(entity => entity.Level).IsRequired();
            builder.Property(entity => entity.Message).HasMaxLength(4000).IsRequired();
            builder.Property(entity => entity.DataJson).HasColumnType("jsonb");
            builder.Property(entity => entity.CallStackJson).HasColumnType("jsonb");
            builder.Property(entity => entity.Timestamp).IsRequired();
#pragma warning disable RWMACHINE001
            builder.Property(entity => entity.AttemptNumber).IsRequired().HasDefaultValue(1);
#pragma warning restore RWMACHINE001
            builder.HasOne(entity => entity.ExecutionLog)
                .WithMany(entity => entity.Entries)
                .HasForeignKey(entity => entity.ExecutionLogId)
                .OnDelete(DeleteBehavior.Cascade);
            builder.HasIndex(entity => new { entity.ExecutionLogId, entity.Timestamp });
        });

        modelBuilder.Entity<WorkflowExecutionStep>(builder =>
        {
            builder.ToTable("execution_node_log", "automation");
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.NodeId).HasMaxLength(WorkflowGraphHelpers.NodeLogTextLimit).IsRequired();
            builder.Property(entity => entity.NodeType).HasMaxLength(WorkflowGraphHelpers.NodeLogTextLimit).IsRequired();
            builder.Property(entity => entity.StartedAt).IsRequired();
            builder.Property(entity => entity.EndedAt).IsRequired();
            builder.Property(entity => entity.DurationMs).IsRequired();
            builder.Property(entity => entity.Status).IsRequired();
            builder.Property(entity => entity.SortOrder).IsRequired();
            builder.Property(entity => entity.InputsJson).HasColumnType("jsonb");
            builder.Property(entity => entity.OutputsJson).HasColumnType("jsonb");
            builder.Property(entity => entity.ErrorMessage).HasMaxLength(2000);
            builder.Property(entity => entity.ErrorStackTrace).HasMaxLength(8000);
            builder.Property(entity => entity.ErrorJson).HasColumnType("jsonb");
#pragma warning disable RWMACHINE001
            builder.Property(entity => entity.CallStackJson).HasColumnType("jsonb");
            builder.Property(entity => entity.AttemptNumber).IsRequired().HasDefaultValue(1);
#pragma warning restore RWMACHINE001
            builder.HasOne(entity => entity.ExecutionLog)
                .WithMany(entity => entity.Steps)
                .HasForeignKey(entity => entity.ExecutionLogId)
                .OnDelete(DeleteBehavior.Cascade);
            builder.HasIndex(entity => new { entity.ExecutionLogId, entity.SortOrder });
        });

        MapMachineRuns(modelBuilder);

        modelBuilder.Entity<WorkflowCompilation>(builder =>
        {
            builder.ToTable("workflow_compilations", "automation");
            builder.HasKey(entity => new { entity.WorkflowVersionId, entity.DefinitionDigest, entity.DependencyHash });
            builder.Property(entity => entity.WorkflowVersionId).HasColumnName("workflow_version_id");
            builder.Property(entity => entity.DefinitionDigest).HasColumnName("definition_digest").HasMaxLength(64);
            builder.Property(entity => entity.DependencyHash).HasColumnName("dependency_hash").HasMaxLength(64);
            builder.Property(entity => entity.IsValid).HasColumnName("is_valid").IsRequired();
            builder.Property(entity => entity.DiagnosticsJson).HasColumnName("diagnostics_json").HasColumnType("jsonb").IsRequired();
            builder.Property(entity => entity.BlockSourcesJson).HasColumnName("block_sources_json").HasColumnType("jsonb").IsRequired();
            builder.Property(entity => entity.CompilerVersion).HasColumnName("compiler_version").HasMaxLength(100).IsRequired();
            builder.Property(entity => entity.CompiledAtUtc).HasColumnName("compiled_at_utc").IsRequired()
                .HasConversion(
                    instant => instant.UtcDateTime,
                    stored => new DateTimeOffset(DateTime.SpecifyKind(stored, DateTimeKind.Utc)));
        });
    }
}
