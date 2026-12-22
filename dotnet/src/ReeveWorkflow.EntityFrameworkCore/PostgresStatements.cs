using System.Diagnostics.CodeAnalysis;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using ReeveWorkflow.Core.Model;

namespace ReeveWorkflow.EntityFrameworkCore;

internal enum WorkflowRowLock
{
    Update,
    NoKeyUpdate,
}

internal static class PostgresStatements
{
    private const string NpgsqlProviderName = "Npgsql.EntityFrameworkCore.PostgreSQL";

    private const DynamicallyAccessedMemberTypes Entities =
        DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.NonPublicConstructors
        | DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.NonPublicFields
        | DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.NonPublicProperties
        | DynamicallyAccessedMemberTypes.Interfaces;

    public static bool Applies(DatabaseFacade database) => database.ProviderName == NpgsqlProviderName;

    public static MappedTable Table<[DynamicallyAccessedMembers(Entities)] TEntity>(IModel model)
    {
        var entity = model.FindEntityType(typeof(TEntity))
            ?? throw new InvalidOperationException($"The workflow model does not map {typeof(TEntity).Name}.");
        return new MappedTable(entity, StoreObjectIdentifier.Table(entity.GetTableName()!, entity.GetSchema()));
    }

    public static async Task LockWorkflowRowAsync(
        DbContext db, Guid workflowId, WorkflowRowLock strength, CancellationToken cancellationToken)
    {
        if (!Applies(db.Database))
            return;

        var statement = LockWorkflowStatement(Table<Workflow>(db.Model), strength);
        await db.Database.ExecuteSqlRawAsync(statement, [workflowId], cancellationToken).ConfigureAwait(false);
    }

    private static string LockWorkflowStatement(MappedTable workflows, WorkflowRowLock strength) => strength switch
    {
        WorkflowRowLock.Update => $"SELECT 1 FROM {workflows.Name} WHERE {workflows.Column(nameof(Workflow.Id))} = {{0}} FOR UPDATE",
        WorkflowRowLock.NoKeyUpdate => $"SELECT 1 FROM {workflows.Name} WHERE {workflows.Column(nameof(Workflow.Id))} = {{0}} FOR NO KEY UPDATE",
        _ => throw new ArgumentOutOfRangeException(nameof(strength), strength, null),
    };

    public static async Task<T> RunAsync<T>(
        DatabaseFacade database, string sql, object?[] parameters, Func<DbCommand, CancellationToken, Task<T>> execute,
        CancellationToken cancellationToken)
    {
        await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = database.GetDbConnection().CreateCommand();
            command.CommandText = sql;
            command.Transaction = database.CurrentTransaction?.GetDbTransaction();
            if (database.GetCommandTimeout() is { } timeout)
                command.CommandTimeout = timeout;

            foreach (var value in parameters)
            {
                var parameter = command.CreateParameter();
                parameter.Value = value ?? DBNull.Value;
                command.Parameters.Add(parameter);
            }

            return await execute(command, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }

    public sealed class MappedTable(IEntityType entity, StoreObjectIdentifier table)
    {
        public string Name { get; } = (table.Schema is null ? "" : Quote(table.Schema) + ".") + Quote(table.Name);

        public string Column(string property) => Quote(Property(property).GetColumnName(table)!);

        public string StoreType(string property) => Property(property).GetRelationalTypeMapping().StoreType;

        public object? ToProvider(string property, object? value) =>
            Property(property).GetTypeMapping().Converter is { } converter && value is not null
                ? converter.ConvertToProvider(value)
                : value;

        public object? FromProvider(string property, object? value) =>
            Property(property).GetTypeMapping().Converter is { } converter && value is not null and not DBNull
                ? converter.ConvertFromProvider(value)
                : value;

        private static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"") + "\"";

        private IProperty Property(string name) =>
            entity.FindProperty(name) ?? throw new InvalidOperationException($"The workflow model does not map {name}.");
    }
}
