using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Tsabo.Data.Schema.Abstractions;

namespace Tsabo.Data.Schema.Sqlite;

public sealed partial class SqliteSchemaReader : ISchemaReader
{
    private readonly string _connectionString;
    private readonly SchemaOptions _options;
    private SchemaDefinition? _cache;

    public SqliteSchemaReader(string connectionString, SchemaOptions? options = null)
    {
        _connectionString = connectionString;
        _options = options ?? new SchemaOptions();
    }

    public SqliteSchemaReader(SqliteConnection connection, SchemaOptions? options = null)
    {
        _connectionString = connection.ConnectionString;
        _options = options ?? new SchemaOptions();
    }

    public async Task<SchemaDefinition> ReadAsync(CancellationToken cancellationToken = default)
    {
        if (_options.CacheSchema && _cache is not null)
            return _cache;

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        var schema = new SchemaDefinition();
        var tableNames = await GetTableNamesAsync(connection, cancellationToken);

        foreach (var item in tableNames)
        {
            if (_options.IgnoredTables.Contains(item, StringComparer.OrdinalIgnoreCase))
                continue;

            var table = new TableDefinition { Name = item };
            table.Columns.AddRange(await GetColumnsAsync(connection, item, cancellationToken));
            table.Indexes.AddRange(await GetIndexesAsync(connection, item, cancellationToken));
            table.ForeignKeys.AddRange(await GetForeignKeysAsync(connection, item, cancellationToken));
            schema.Tables.Add(table);
        }

        schema.VirtualTables.AddRange(await GetVirtualTablesAsync(connection, cancellationToken));

        if (_options.CacheSchema)
            _cache = schema;

        return schema;
    }

    private static async Task<List<string>> GetTableNamesAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var tables = new List<string>();
        await using var cmd = connection.CreateCommand();
        // Virtual tables (FTS5, vec0, ...) and their shadow tables are not part of the model, and reading a
        // virtual table's columns needs its module loaded on this connection. Only ordinary tables are read.
        // Columns: schema, name, type, ncol, wr, strict.
        cmd.CommandText = "SELECT name FROM pragma_table_list WHERE schema = 'main' AND type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name";

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            tables.Add(reader.GetString(0));

        return tables;
    }

    private async Task<List<VirtualTableDefinition>> GetVirtualTablesAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        // Read from the stored DDL rather than PRAGMA table_info, which needs the module loaded on this
        // connection. Shadow tables are ordinary CREATE TABLE statements and are not matched.
        var tables = new List<VirtualTableDefinition>();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT name, sql FROM sqlite_master WHERE type = 'table' AND sql LIKE 'CREATE VIRTUAL TABLE%' ORDER BY name";

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var name = reader.GetString(0);

            if (_options.IgnoredTables.Contains(name, StringComparer.OrdinalIgnoreCase))
                continue;

            // A statement that cannot be parsed is skipped rather than failing the whole read.
            if (!SqliteVirtualTableSql.TryParse(reader.GetString(1), out var module, out var arguments))
                continue;

            tables.Add(new VirtualTableDefinition { Name = name, Module = module, Arguments = arguments });
        }

        return tables;
    }

    private async Task<List<ColumnDefinition>> GetColumnsAsync(SqliteConnection connection, string tableName, CancellationToken cancellationToken)
    {
        var columns = new List<ColumnDefinition>();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info(\"{tableName}\")";

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var name = reader.GetString(1);

            if (_options.IgnoredColumns.Contains(name, StringComparer.OrdinalIgnoreCase))
                continue;

            columns.Add(new ColumnDefinition
            {
                OrdinalPosition = reader.GetInt32(0),
                Name = name,
                Type = reader.GetString(2),
                IsNullable = reader.GetInt32(3) == 0,
                DefaultValue = reader.IsDBNull(4)
                    ? null
                    : reader.GetString(4),
                IsPrimaryKey = reader.GetInt32(5) > 0
            });
        }

        // Detect AUTOINCREMENT via sqlite_master
        await using var autoCmd = connection.CreateCommand();
        autoCmd.CommandText = "SELECT sql FROM sqlite_master WHERE type='table' AND name=@table";
        autoCmd.Parameters.AddWithValue("@table", tableName);
        var createSql = (string?)await autoCmd.ExecuteScalarAsync(cancellationToken) ?? string.Empty;

        foreach (var item in columns.Where(p => p.IsPrimaryKey && p.Type.Equals("INTEGER", StringComparison.OrdinalIgnoreCase)))
            item.IsAutoIncrement = createSql.Contains("AUTOINCREMENT", StringComparison.OrdinalIgnoreCase);

        return columns;
    }

    private static async Task<List<IndexDefinition>> GetIndexesAsync(SqliteConnection connection, string tableName, CancellationToken cancellationToken)
    {
        var indexes = new List<IndexDefinition>();
        await using var listCmd = connection.CreateCommand();
        listCmd.CommandText = $"PRAGMA index_list(\"{tableName}\")";

        var indexNames = new List<(string Name, bool IsUnique, bool IsPartial)>();
        await using (var reader = await listCmd.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var origin = reader.GetString(3);

                if (origin == "pk")
                    continue;

                indexNames.Add((reader.GetString(1), reader.GetInt32(2) == 1, reader.GetInt32(4) == 1));
            }
        }

        foreach (var (name, isUnique, isPartial) in indexNames)
        {
            var columns = new List<string>();
            await using (var infoCmd = connection.CreateCommand())
            {
                infoCmd.CommandText = $"PRAGMA index_info(\"{name}\")";
                await using var infoReader = await infoCmd.ExecuteReaderAsync(cancellationToken);
                while (await infoReader.ReadAsync(cancellationToken))
                    columns.Add(infoReader.GetString(2));
            }

            var filter = isPartial
                ? await GetIndexFilterAsync(connection, name, cancellationToken)
                : null;

            indexes.Add(new IndexDefinition { Name = name, IsUnique = isUnique, Columns = columns, Filter = filter });
        }

        return indexes;
    }

    private static async Task<string?> GetIndexFilterAsync(SqliteConnection connection, string indexName, CancellationToken cancellationToken)
    {
        // SQLite keeps no parsed form of a partial index predicate; recover it from the DDL text.
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT sql FROM sqlite_master WHERE type='index' AND name=@name";
        cmd.Parameters.AddWithValue("@name", indexName);
        var createSql = await cmd.ExecuteScalarAsync(cancellationToken) as string;

        if (createSql is null)
            return null;

        var match = IndexFilterRegex().Match(createSql);

        return match.Success
            ? match.Groups["filter"].Value.Trim().TrimEnd(';').Trim()
            : null;
    }

    private static async Task<List<ForeignKeyDefinition>> GetForeignKeysAsync(SqliteConnection connection, string tableName, CancellationToken cancellationToken)
    {
        // PRAGMA foreign_key_list does not report constraint names; recover any declared
        // "CONSTRAINT name FOREIGN KEY (column)" from the CREATE TABLE text.
        var declaredNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await using (var sqlCmd = connection.CreateCommand())
        {
            sqlCmd.CommandText = "SELECT sql FROM sqlite_master WHERE type='table' AND name=@table";
            sqlCmd.Parameters.AddWithValue("@table", tableName);
            if (await sqlCmd.ExecuteScalarAsync(cancellationToken) is string createSql)
            {
                foreach (Match match in NamedForeignKeyRegex().Matches(createSql))
                    declaredNames.TryAdd(match.Groups["column"].Value, match.Groups["name"].Value);
            }
        }

        var foreignKeys = new List<ForeignKeyDefinition>();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"PRAGMA foreign_key_list(\"{tableName}\")";

        // Columns: id, seq, table, from, to, on_update, on_delete, match.
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var referencedTable = reader.GetString(2);
            var column = reader.GetString(3);

            foreignKeys.Add(new ForeignKeyDefinition
            {
                Name = declaredNames.TryGetValue(column, out var declaredName)
                    ? declaredName
                    : $"FK_{tableName}_{referencedTable}_{column}",
                Column = column,
                ReferencedTable = referencedTable,
                ReferencedColumn = reader.GetString(4),
                OnDelete = ReferentialActionExtensions.ParseReferentialAction(reader.GetString(6))
            });
        }

        return foreignKeys;
    }

    [GeneratedRegex(@"\)\s*WHERE\s+(?<filter>.+)$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex IndexFilterRegex();

    [GeneratedRegex(@"CONSTRAINT\s+[""`\[]?(?<name>[^""`\]\s]+)[""`\]]?\s+FOREIGN\s+KEY\s*\(\s*[""`\[]?(?<column>[^""`\]\s,)]+)[""`\]]?\s*\)", RegexOptions.IgnoreCase)]
    private static partial Regex NamedForeignKeyRegex();
}
