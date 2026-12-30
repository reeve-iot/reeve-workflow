using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using Microsoft.EntityFrameworkCore.Metadata.Conventions.Infrastructure;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

namespace ReeveWorkflow.EntityFrameworkCore.PostgreSql;

internal sealed class WorkflowPostgreSqlConventionPlugin : IConventionSetPlugin
{
    public ConventionSet ModifyConventions(ConventionSet conventionSet)
    {
        conventionSet.ModelFinalizingConventions.Add(new WorkflowPostgreSqlConvention());
        return conventionSet;
    }
}

internal sealed class WorkflowPostgreSqlConvention : IModelFinalizingConvention
{
    private const string IdentityAlways = "ReeveWorkflow:IdentityAlways";

    public void ProcessModelFinalizing(
        IConventionModelBuilder modelBuilder, IConventionContext<IConventionModelBuilder> context)
    {
        PostgresExtension.GetOrAddPostgresExtension(modelBuilder.Metadata, null, "timescaledb", null);
        PostgresJsonFunctions.AddTo((IMutableModel)modelBuilder.Metadata);

        foreach (var entityType in modelBuilder.Metadata.GetEntityTypes())
        {
            foreach (var property in entityType.GetProperties().Where(property => property.FindAnnotation(IdentityAlways) is not null))
            {
                ((IMutableProperty)property).SetValueGenerationStrategy(NpgsqlValueGenerationStrategy.IdentityAlwaysColumn);
            }
        }
    }
}
