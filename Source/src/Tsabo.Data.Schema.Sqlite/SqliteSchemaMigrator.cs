using Microsoft.Data.Sqlite;
using Tsabo.Data.Schema.Abstractions;

namespace Tsabo.Data.Schema.Sqlite;

public sealed class SqliteSchemaMigrator : ISchemaMigrator
{
    private readonly string _connectionString;
    private readonly IEnumerable<IMigrationHook> _hooks;

    public SqliteSchemaMigrator(string connectionString, IEnumerable<IMigrationHook>? hooks = null)
    {
        _connectionString = connectionString;
        _hooks = hooks ?? [];
    }

    public SqliteSchemaMigrator(SqliteConnection connection, IEnumerable<IMigrationHook>? hooks = null)
    {
        _connectionString = connection.ConnectionString;
        _hooks = hooks ?? [];
    }

    /// <summary>
    /// Runs on the migrator's connection right after it opens, before any operation. Use it to load a
    /// module that is not compiled into SQLite, e.g. <c>connection =&gt; connection.LoadExtension("vec0")</c>.
    /// FTS5 and R*Tree are built into the SQLite that Microsoft.Data.Sqlite bundles and need nothing.
    /// </summary>
    public Action<SqliteConnection>? ConfigureConnection { get; init; }

    public async Task<MigrationResult> MigrateAsync(SchemaDiff diff, SchemaOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new SchemaOptions();

        if (!diff.HasChanges)
            return new MigrationResult(true, [], []);

        var context = new MigrationContext { Diff = diff, Options = options };
        var warnings = new List<string>();

        foreach (var item in diff.Operations.Where(p => p.Warning is not null && !p.IsIgnored))
            warnings.Add(item.Warning!);

        if (options.DryRun)
            return new MigrationResult(true, diff.Operations, warnings);

        foreach (var item in _hooks)
            await item.BeforeAsync(context, cancellationToken);

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        ConfigureConnection?.Invoke(connection);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        try
        {
            foreach (var item in diff.Operations.Where(p => !p.IsIgnored))
            {
                if (string.IsNullOrWhiteSpace(item.Sql))
                    continue;

                await using var cmd = connection.CreateCommand();
                cmd.Transaction = (SqliteTransaction)transaction;
                cmd.CommandText = item.Sql;
                await cmd.ExecuteNonQueryAsync(cancellationToken);
                context.CompletedOperations.Add(item);
            }

            await transaction.CommitAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            await transaction.RollbackAsync(cancellationToken);
            return new MigrationResult(false, context.CompletedOperations, warnings, ex);
        }

        foreach (var hook in _hooks)
            await hook.AfterAsync(context, cancellationToken);

        return new MigrationResult(true, diff.Operations, warnings);
    }
}
