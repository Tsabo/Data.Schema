using Tsabo.Data.Schema.Abstractions;

namespace Tsabo.Data.Schema.Sqlite;

public sealed class SqliteSchemaComparer : ISchemaComparer
{
    public SchemaDiff Compare(SchemaDefinition current, SchemaDefinition target, SchemaOptions? options = null)
    {
        options ??= new SchemaOptions();
        var diff = new SchemaDiff();

        var currentTables = current.Tables.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);

        foreach (var table in target.Tables)
        {
            if (!currentTables.TryGetValue(table.Name, out var currentTable))
            {
                diff.Operations.Add(new MigrationOperation
                {
                    Type = MigrationOperationType.CreateTable,
                    TableName = table.Name,
                    Sql = GenerateCreateTableSql(table),
                    IsIgnored = options.IgnoredTables.Contains(table.Name, StringComparer.OrdinalIgnoreCase)
                });

                foreach (var item in table.Indexes)
                {
                    diff.Operations.Add(new MigrationOperation
                    {
                        Type = MigrationOperationType.CreateIndex,
                        TableName = table.Name,
                        IndexName = item.Name,
                        Sql = GenerateCreateIndexSql(table.Name, item),
                        IsIgnored = options.IgnoredTables.Contains(table.Name, StringComparer.OrdinalIgnoreCase)
                    });
                }
            }
            else
            {
                var currentColumns = currentTable.Columns.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
                foreach (var item in table.Columns)
                {
                    if (!currentColumns.TryGetValue(item.Name, out var currentCol))
                    {
                        diff.Operations.Add(new MigrationOperation
                        {
                            Type = MigrationOperationType.AddColumn,
                            TableName = table.Name,
                            ColumnName = item.Name,
                            Sql = GenerateAddColumnSql(table.Name, item),
                            IsIgnored = options.IgnoredTables.Contains(table.Name, StringComparer.OrdinalIgnoreCase)
                                        || options.IgnoredColumns.Contains(item.Name, StringComparer.OrdinalIgnoreCase)
                        });
                    }
                    else if (!string.Equals(currentCol.Type, item.Type, StringComparison.OrdinalIgnoreCase))
                    {
                        diff.Operations.Add(new MigrationOperation
                        {
                            Type = MigrationOperationType.ModifyColumn,
                            TableName = table.Name,
                            ColumnName = item.Name,
                            Sql = string.Empty,
                            Warning = $"SQLite does not support ALTER COLUMN. Column '{table.Name}.{item.Name}' type change from '{currentCol.Type}' to '{item.Type}' requires a table rebuild.",
                            IsIgnored = options.IgnoredTables.Contains(table.Name, StringComparer.OrdinalIgnoreCase)
                                        || options.IgnoredColumns.Contains(item.Name, StringComparer.OrdinalIgnoreCase)
                        });
                    }
                }

                var tableIgnored = options.IgnoredTables.Contains(table.Name, StringComparer.OrdinalIgnoreCase);

                var currentIndexes = DefinitionComparison.ByName(currentTable.Indexes, p => p.Name);
                foreach (var item in table.Indexes)
                {
                    if (currentIndexes.TryGetValue(item.Name, out var currentIndex))
                    {
                        if (DefinitionComparison.IndexesEquivalent(currentIndex, item))
                            continue;

                        // Columns, uniqueness or filter changed: an index holds no data of its own,
                        // so it is safe to drop and recreate.
                        diff.Operations.Add(new MigrationOperation
                        {
                            Type = MigrationOperationType.DropIndex,
                            TableName = table.Name,
                            IndexName = item.Name,
                            Sql = $"DROP INDEX IF EXISTS \"{item.Name}\";",
                            IsIgnored = tableIgnored
                        });
                    }

                    diff.Operations.Add(new MigrationOperation
                    {
                        Type = MigrationOperationType.CreateIndex,
                        TableName = table.Name,
                        IndexName = item.Name,
                        Sql = GenerateCreateIndexSql(table.Name, item),
                        IsIgnored = tableIgnored
                    });
                }

                foreach (var item in table.ForeignKeys)
                {
                    // SQLite's catalog does not expose foreign key names, so match on the referenced
                    // columns rather than on the name.
                    var currentForeignKey = currentTable.ForeignKeys.FirstOrDefault(p => DefinitionComparison.ForeignKeysReferenceSame(p, item));

                    if (currentForeignKey is null)
                    {
                        diff.Operations.Add(new MigrationOperation
                        {
                            Type = MigrationOperationType.AddForeignKey,
                            TableName = table.Name,
                            Sql = string.Empty,
                            Warning = $"SQLite does not support ADD CONSTRAINT. Foreign key '{item.Name}' on '{table.Name}' requires a table rebuild.",
                            IsIgnored = tableIgnored
                        });
                    }
                    else if (currentForeignKey.OnDelete != item.OnDelete)
                    {
                        diff.Operations.Add(new MigrationOperation
                        {
                            Type = MigrationOperationType.AddForeignKey,
                            TableName = table.Name,
                            Sql = string.Empty,
                            Warning = $"SQLite cannot alter a foreign key. Changing ON DELETE of '{item.Name}' on '{table.Name}' from {currentForeignKey.OnDelete.ToSql()} to {item.OnDelete.ToSql()} requires a table rebuild.",
                            IsIgnored = tableIgnored
                        });
                    }
                }
            }
        }

        CompareVirtualTables(current, target, options, diff);

        return diff;
    }

    private static void CompareVirtualTables(SchemaDefinition current, SchemaDefinition target, SchemaOptions options, SchemaDiff diff)
    {
        // Added after the ordinary tables: an external-content FTS5 table names its content table.
        var currentVirtualTables = DefinitionComparison.ByName(current.VirtualTables, p => p.Name);

        foreach (var table in target.VirtualTables)
        {
            var isIgnored = options.IgnoredTables.Contains(table.Name, StringComparer.OrdinalIgnoreCase);

            if (currentVirtualTables.TryGetValue(table.Name, out var currentTable))
            {
                if (SqliteVirtualTableSql.AreEquivalent(currentTable, table))
                    continue;

                if (!table.RecreateOnChange)
                {
                    diff.Operations.Add(new MigrationOperation
                    {
                        Type = MigrationOperationType.ModifyVirtualTable,
                        TableName = table.Name,
                        Sql = string.Empty,
                        Warning = $"SQLite cannot alter a virtual table. Virtual table '{table.Name}' changed and must be dropped and recreated; set RecreateOnChange to do this automatically.",
                        IsIgnored = isIgnored
                    });

                    continue;
                }

                diff.Operations.Add(new MigrationOperation
                {
                    Type = MigrationOperationType.DropVirtualTable,
                    TableName = table.Name,
                    Sql = $"DROP TABLE IF EXISTS \"{table.Name}\";",
                    Warning = $"Virtual table '{table.Name}' is dropped and recreated because its definition changed. Any data it stores itself is lost.",
                    IsIgnored = isIgnored
                });
            }

            diff.Operations.Add(new MigrationOperation
            {
                Type = MigrationOperationType.CreateVirtualTable,
                TableName = table.Name,
                Sql = SqliteVirtualTableSql.GenerateCreate(table),
                IsIgnored = isIgnored
            });
        }
    }

    private static string GenerateCreateTableSql(TableDefinition table)
    {
        var lines = new List<string>();
        var pkCols = table.Columns.Where(p => p.IsPrimaryKey).ToList();

        foreach (var item in table.Columns)
        {
            var colDef = $"    \"{item.Name}\" {item.Type}";

            if (item.IsPrimaryKey && pkCols.Count == 1)
            {
                colDef += " PRIMARY KEY";
                if (item.IsAutoIncrement && item.Type.Equals("INTEGER", StringComparison.OrdinalIgnoreCase))
                    colDef += " AUTOINCREMENT";
            }

            if (item is { IsNullable: false, IsPrimaryKey: false })
                colDef += " NOT NULL";

            if (item.DefaultValue is not null)
                colDef += $" DEFAULT {item.DefaultValue}";

            lines.Add(colDef);
        }

        if (pkCols.Count > 1)
            lines.Add($"    PRIMARY KEY ({string.Join(", ", pkCols.Select(p => $"\"{p.Name}\""))})");

        foreach (var item in table.ForeignKeys)
        {
            var constraint = string.IsNullOrWhiteSpace(item.Name)
                ? string.Empty
                : $"CONSTRAINT \"{item.Name}\" ";

            lines.Add($"    {constraint}FOREIGN KEY (\"{item.Column}\") REFERENCES \"{item.ReferencedTable}\" (\"{item.ReferencedColumn}\"){item.OnDelete.ToOnDeleteClause()}");
        }

        return $"CREATE TABLE \"{table.Name}\" (\n{string.Join(",\n", lines)}\n);";
    }

    private static string GenerateAddColumnSql(string tableName, ColumnDefinition col)
    {
        var colDef = $"\"{col.Name}\" {col.Type}";

        if (!col.IsNullable)
        {
            var defaultVal = col.DefaultValue ?? GetDefaultValueForType(col.Type);
            colDef += $" NOT NULL DEFAULT {defaultVal}";
        }
        else if (col.DefaultValue is not null)
            colDef += $" DEFAULT {col.DefaultValue}";

        return $"ALTER TABLE \"{tableName}\" ADD COLUMN {colDef};";
    }

    private static string GenerateCreateIndexSql(string tableName, IndexDefinition index)
    {
        var unique = index.IsUnique
            ? "UNIQUE "
            : string.Empty;

        var cols = string.Join(", ", index.Columns.Select(p => $"\"{p}\""));
        var where = string.IsNullOrWhiteSpace(index.Filter)
            ? string.Empty
            : $" WHERE {index.Filter}";

        return $"CREATE {unique}INDEX IF NOT EXISTS \"{index.Name}\" ON \"{tableName}\" ({cols}){where};";
    }

    private static string GetDefaultValueForType(string type)
    {
        return type.ToUpperInvariant() switch
        {
            "INTEGER" or "INT" or "BIGINT" or "SMALLINT" => "0",
            "REAL" or "FLOAT" or "DOUBLE" or "NUMERIC" => "0.0",
            "BOOLEAN" => "0",
            _ => "''"
        };
    }
}
