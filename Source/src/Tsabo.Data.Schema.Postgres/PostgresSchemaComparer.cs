using System.Text;
using Tsabo.Data.Schema.Abstractions;

namespace Tsabo.Data.Schema.Postgres;

public sealed class PostgresSchemaComparer : ISchemaComparer
{
    public SchemaDiff Compare(SchemaDefinition current, SchemaDefinition target, SchemaOptions? options = null)
    {
        options ??= new SchemaOptions();
        var diff = new SchemaDiff();

        var currentTables = current.Tables.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
        var pendingForeignKeys = new List<MigrationOperation>();

        foreach (var table in target.Tables)
        {
            if (!currentTables.TryGetValue(table.Name, out var currentTable))
            {
                var isIgnored = options.IgnoredTables.Contains(table.Name, StringComparer.OrdinalIgnoreCase);

                diff.Operations.Add(new MigrationOperation
                {
                    Type = MigrationOperationType.CreateTable,
                    TableName = table.Name,
                    Sql = GenerateCreateTableSql(table),
                    IsIgnored = isIgnored
                });

                foreach (var item in table.Indexes)
                {
                    diff.Operations.Add(new MigrationOperation
                    {
                        Type = MigrationOperationType.CreateIndex,
                        TableName = table.Name,
                        IndexName = item.Name,
                        Sql = GenerateCreateIndexSql(table.Name, item),
                        IsIgnored = isIgnored
                    });
                }

                foreach (var item in table.ForeignKeys)
                {
                    pendingForeignKeys.Add(new MigrationOperation
                    {
                        Type = MigrationOperationType.AddForeignKey,
                        TableName = table.Name,
                        Sql = GenerateAddForeignKeySql(table.Name, item),
                        IsIgnored = isIgnored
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
                    else if (!string.Equals(NormalizeType(currentCol.Type), NormalizeType(item.Type), StringComparison.Ordinal)
                             || !item.IsPrimaryKey && currentCol.IsNullable != item.IsNullable)
                    {
                        diff.Operations.Add(new MigrationOperation
                        {
                            Type = MigrationOperationType.ModifyColumn,
                            TableName = table.Name,
                            ColumnName = item.Name,
                            Sql = GenerateAlterColumnSql(table.Name, item),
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

                var currentForeignKeys = DefinitionComparison.ByName(currentTable.ForeignKeys, p => p.Name);
                foreach (var item in table.ForeignKeys)
                {
                    if (currentForeignKeys.TryGetValue(item.Name, out var currentForeignKey))
                    {
                        if (DefinitionComparison.ForeignKeysReferenceSame(currentForeignKey, item) && currentForeignKey.OnDelete == item.OnDelete)
                            continue;

                        // The referenced columns or ON DELETE action changed: a constraint cannot be
                        // altered in place, so drop it and add it back with the new definition.
                        pendingForeignKeys.Add(new MigrationOperation
                        {
                            Type = MigrationOperationType.DropForeignKey,
                            TableName = table.Name,
                            Sql = $"ALTER TABLE \"{table.Name}\" DROP CONSTRAINT IF EXISTS \"{item.Name}\";",
                            IsIgnored = tableIgnored
                        });
                    }

                    pendingForeignKeys.Add(new MigrationOperation
                    {
                        Type = MigrationOperationType.AddForeignKey,
                        TableName = table.Name,
                        Sql = GenerateAddForeignKeySql(table.Name, item),
                        IsIgnored = tableIgnored
                    });
                }
            }
        }

        diff.Operations.AddRange(pendingForeignKeys);

        return diff;
    }

    private static string GenerateCreateTableSql(TableDefinition table)
    {
        var lines = new List<string>();
        var pkCols = table.Columns.Where(p => p.IsPrimaryKey).ToList();

        foreach (var item in table.Columns)
        {
            var pgType = MapToPostgresType(item);
            var colDef = $"    \"{item.Name}\" {pgType}";

            if (item.IsPrimaryKey && pkCols.Count == 1)
                colDef += " PRIMARY KEY";

            if (item is { IsNullable: false, IsPrimaryKey: false })
                colDef += " NOT NULL";

            if (item is { IsAutoIncrement: false, DefaultValue: not null })
                colDef += $" DEFAULT {item.DefaultValue}";

            lines.Add(colDef);
        }

        if (pkCols.Count > 1)
            lines.Add($"    PRIMARY KEY ({string.Join(", ", pkCols.Select(p => $"\"{p.Name}\""))})");

        return $"CREATE TABLE \"{table.Name}\" (\n{string.Join(",\n", lines)}\n);";
    }

    private static string GenerateAddColumnSql(string tableName, ColumnDefinition col)
    {
        var pgType = MapToPostgresType(col);
        var colDef = $"\"{col.Name}\" {pgType}";

        if (!col.IsNullable)
        {
            var defaultVal = col.DefaultValue ?? GetDefaultValueForType(col.Type);
            colDef += $" NOT NULL DEFAULT {defaultVal}";
        }
        else if (col.DefaultValue is not null)
            colDef += $" DEFAULT {col.DefaultValue}";

        return $"ALTER TABLE \"{tableName}\" ADD COLUMN {colDef};";
    }

    private static string GenerateAlterColumnSql(string tableName, ColumnDefinition col)
    {
        var nullability = col.IsNullable
            ? "DROP NOT NULL"
            : "SET NOT NULL";

        return $"ALTER TABLE \"{tableName}\" ALTER COLUMN \"{col.Name}\" TYPE {col.Type}, ALTER COLUMN \"{col.Name}\" {nullability};";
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

    private static string GenerateAddForeignKeySql(string tableName, ForeignKeyDefinition fk)
    {
        return $"ALTER TABLE \"{tableName}\" ADD CONSTRAINT \"{fk.Name}\" FOREIGN KEY (\"{fk.Column}\") REFERENCES \"{fk.ReferencedTable}\" (\"{fk.ReferencedColumn}\"){fk.OnDelete.ToOnDeleteClause()};";
    }

    private static string MapToPostgresType(ColumnDefinition col)
    {
        if (col.IsAutoIncrement)
        {
            return col.Type.ToUpperInvariant() switch
            {
                "INTEGER" or "INT" or "INT4" => "SERIAL",
                "BIGINT" or "INT8" => "BIGSERIAL",
                "SMALLINT" or "INT2" => "SMALLSERIAL",
                _ => col.Type
            };
        }

        return col.Type;
    }

    private static string GetDefaultValueForType(string type)
    {
        var baseType = type.Split('(')[0].Trim().ToUpperInvariant();

        return baseType switch
        {
            "INTEGER" or "INT" or "INT4" or "BIGINT" or "INT8" or "SMALLINT" or "INT2" => "0",
            "NUMERIC" or "DECIMAL" or "FLOAT" or "FLOAT4" or "FLOAT8" or "REAL" or "DOUBLE PRECISION" => "0",
            "BOOLEAN" or "BOOL" => "false",
            "TIMESTAMP" or "TIMESTAMPTZ" or "DATE" => "NOW()",
            "UUID" => "gen_random_uuid()",
            _ => "''"
        };
    }

    /// <summary>
    /// Reduces a type to the name PostgreSQL reports in <c>udt_name</c>, so a declared type and the
    /// type read back from the catalog compare equal: <c>INTEGER</c>/<c>SERIAL</c> and <c>int4</c>,
    /// <c>BOOLEAN</c> and <c>bool</c>, <c>timestamp with time zone</c> and <c>timestamptz</c>,
    /// <c>text[]</c> and <c>_text</c>. Length, precision and scale modifiers are ignored.
    /// </summary>
    private static string NormalizeType(string type)
    {
        var text = type.Trim().ToUpperInvariant();

        if (text.EndsWith("[]", StringComparison.Ordinal))
            return "_" + NormalizeType(text[..^2]);

        // Drop modifiers wherever they appear: "varchar(50)", "timestamp(3) with time zone".
        var withoutModifiers = new StringBuilder(text.Length);
        var depth = 0;
        foreach (var ch in text)
        {
            if (ch == '(')
                depth++;
            else if (ch == ')')
                depth = Math.Max(0, depth - 1);
            else if (depth == 0)
                withoutModifiers.Append(ch);
        }

        var baseType = string.Join(' ', withoutModifiers.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));

        return baseType switch
        {
            "INTEGER" or "INT" or "SERIAL" or "SERIAL4" => "INT4",
            "BIGINT" or "BIGSERIAL" or "SERIAL8" => "INT8",
            "SMALLINT" or "SMALLSERIAL" or "SERIAL2" => "INT2",
            "BOOLEAN" => "BOOL",
            "REAL" => "FLOAT4",
            "DOUBLE PRECISION" => "FLOAT8",
            "DECIMAL" => "NUMERIC",
            "CHARACTER VARYING" => "VARCHAR",
            "CHARACTER" or "CHAR" => "BPCHAR",
            "BIT VARYING" => "VARBIT",
            "TIMESTAMP WITH TIME ZONE" => "TIMESTAMPTZ",
            "TIMESTAMP WITHOUT TIME ZONE" => "TIMESTAMP",
            "TIME WITH TIME ZONE" => "TIMETZ",
            "TIME WITHOUT TIME ZONE" => "TIME",
            var other => other
        };
    }
}
