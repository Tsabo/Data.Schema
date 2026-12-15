using Tsabo.Data.Schema.Abstractions;

namespace Tsabo.Data.Schema.Postgres;

public sealed class PostgresSchemaValidator : ISchemaValidator
{
    private static readonly HashSet<string> _validTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "BIGINT", "INT8", "BIGSERIAL", "SERIAL8",
        "BIT", "VARBIT", "BOOLEAN", "BOOL",
        "BYTEA", "CHARACTER", "CHAR", "VARCHAR", "TEXT",
        "CIDR", "INET", "MACADDR", "MACADDR8",
        "DATE", "FLOAT4", "FLOAT8", "DOUBLE PRECISION", "REAL",
        "INTEGER", "INT", "INT4", "INTERVAL",
        "JSON", "JSONB",
        "MONEY", "NUMERIC", "DECIMAL",
        "OID", "PATH", "POINT", "POLYGON",
        "SERIAL", "SERIAL4", "SMALLINT", "INT2", "SMALLSERIAL", "SERIAL2",
        "TEXT", "TIME", "TIMETZ", "TIMESTAMP", "TIMESTAMPTZ",
        "UUID", "XML"
    };

    public ValidationResult Validate(SchemaDefinition schema)
    {
        var result = new ValidationResult();

        if (schema.VirtualTables.Count > 0)
            result.Warnings.Add("Virtual tables are SQLite-only and are ignored by the PostgreSQL provider.");

        if (schema.Tables.Count == 0)
            return result;

        var tableNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var table in schema.Tables)
        {
            if (!tableNames.Add(table.Name))
                result.Errors.Add($"Duplicate table name: '{table.Name}'.");

            if (!IsValidIdentifier(table.Name))
                result.Errors.Add($"Invalid table name: '{table.Name}'.");

            var hasPrimaryKey = table.Columns.Any(p => p.IsPrimaryKey);
            if (!hasPrimaryKey)
                result.Errors.Add($"Table '{table.Name}' has no primary key.");

            var colNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in table.Columns)
            {
                if (!colNames.Add(item.Name))
                    result.Errors.Add($"Duplicate column name '{item.Name}' in table '{table.Name}'.");

                if (!IsValidIdentifier(item.Name))
                    result.Errors.Add($"Invalid column name '{item.Name}' in table '{table.Name}'.");

                var baseType = item.Type.Split('(')[0].Trim();
                if (!_validTypes.Contains(baseType))
                    result.Errors.Add($"Unsupported PostgreSQL type '{item.Type}' for column '{table.Name}.{item.Name}'.");
            }

            var indexNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in table.Indexes)
            {
                if (!indexNames.Add(item.Name))
                    result.Errors.Add($"Duplicate index name '{item.Name}' in table '{table.Name}'.");
            }
        }

        var allTableNames = new HashSet<string>(schema.Tables.Select(p => p.Name), StringComparer.OrdinalIgnoreCase);

        foreach (var table in schema.Tables)
        {
            foreach (var item in table.ForeignKeys)
            {
                if (item.ReferencedTable.Equals(table.Name, StringComparison.OrdinalIgnoreCase))
                {
                    result.Errors.Add($"Table '{table.Name}' has a self-referencing foreign key '{item.Name}'.");

                    continue;
                }

                if (!allTableNames.Contains(item.ReferencedTable))
                    result.Errors.Add($"Foreign key '{item.Name}' in table '{table.Name}' references non-existent table '{item.ReferencedTable}'.");

                var column = table.Columns.FirstOrDefault(p => p.Name.Equals(item.Column, StringComparison.OrdinalIgnoreCase));
                if (column is null)
                    result.Errors.Add($"Foreign key '{item.Name}' in table '{table.Name}' uses non-existent column '{item.Column}'.");
                else if (item.OnDelete == ReferentialAction.SetNull && !column.IsNullable)
                    result.Errors.Add($"Foreign key '{item.Name}' in table '{table.Name}' is ON DELETE SET NULL but column '{item.Column}' is not nullable.");
            }
        }

        return result;
    }

    private static bool IsValidIdentifier(string name)
    {
        return !string.IsNullOrWhiteSpace(name) && name.All(p => char.IsLetterOrDigit(p) || p == '_');
    }
}
