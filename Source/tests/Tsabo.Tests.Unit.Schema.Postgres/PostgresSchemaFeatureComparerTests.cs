using Tsabo.Data.Schema;
using Tsabo.Data.Schema.Postgres;

namespace Tsabo.Tests.Unit.Schema.Postgres;

public class PostgresSchemaFeatureComparerTests
{
    private static TableDefinition Table(string name, params ColumnDefinition[] columns)
    {
        return new TableDefinition { Name = name, Columns = [.. columns] };
    }

    [Test]
    [Arguments("INTEGER", "int4")]
    [Arguments("INT", "int4")]
    [Arguments("BIGINT", "int8")]
    [Arguments("SMALLINT", "int2")]
    [Arguments("BOOLEAN", "bool")]
    [Arguments("DOUBLE PRECISION", "float8")]
    [Arguments("REAL", "float4")]
    [Arguments("character varying(50)", "varchar(50)")]
    [Arguments("timestamp with time zone", "timestamptz")]
    [Arguments("timestamp(3) with time zone", "timestamptz")]
    [Arguments("text[]", "_text")]
    [Arguments("uuid", "uuid")]
    [Arguments("jsonb", "jsonb")]
    public async Task Compare_DeclaredTypeAndCatalogAlias_HasNoChanges(string declared, string readBack)
    {
        var current = new SchemaDefinition { Tables = [Table("t", new ColumnDefinition { Name = "Id", Type = "uuid", IsPrimaryKey = true }, new ColumnDefinition { Name = "Value", Type = readBack, IsNullable = true })] };
        var target = new SchemaDefinition { Tables = [Table("t", new ColumnDefinition { Name = "Id", Type = "uuid", IsPrimaryKey = true }, new ColumnDefinition { Name = "Value", Type = declared, IsNullable = true })] };

        var diff = new PostgresSchemaComparer().Compare(current, target);

        await Assert.That(diff.HasChanges).IsFalse();
    }

    [Test]
    public async Task Compare_SerialPrimaryKeyReadBackAsInt4_HasNoChanges()
    {
        var current = new SchemaDefinition { Tables = [Table("t", new ColumnDefinition { Name = "Id", Type = "int4", IsPrimaryKey = true, IsAutoIncrement = true })] };
        var target = new SchemaDefinition { Tables = [Table("t", new ColumnDefinition { Name = "Id", Type = "INTEGER", IsPrimaryKey = true, IsAutoIncrement = true })] };

        var diff = new PostgresSchemaComparer().Compare(current, target);

        await Assert.That(diff.HasChanges).IsFalse();
    }

    [Test]
    public async Task Compare_NullabilityChanged_GeneratesModifyColumn()
    {
        var current = new SchemaDefinition { Tables = [Table("t", new ColumnDefinition { Name = "Id", Type = "uuid", IsPrimaryKey = true }, new ColumnDefinition { Name = "Name", Type = "text", IsNullable = true })] };
        var target = new SchemaDefinition { Tables = [Table("t", new ColumnDefinition { Name = "Id", Type = "uuid", IsPrimaryKey = true }, new ColumnDefinition { Name = "Name", Type = "text", IsNullable = false })] };

        var diff = new PostgresSchemaComparer().Compare(current, target);

        await Assert.That(diff.Operations).Count().IsEqualTo(1);
        await Assert.That(diff.Operations[0].Type).IsEqualTo(MigrationOperationType.ModifyColumn);
        await Assert.That(diff.Operations[0].Sql).Contains("SET NOT NULL");
    }

    [Test]
    public async Task Compare_NewForeignKeyWithDeleteAction_EmitsOnDelete()
    {
        var parent = Table("parent", new ColumnDefinition { Name = "Id", Type = "uuid", IsPrimaryKey = true });
        var child = Table("child", new ColumnDefinition { Name = "Id", Type = "uuid", IsPrimaryKey = true }, new ColumnDefinition { Name = "ParentId", Type = "uuid", IsNullable = true });
        child.ForeignKeys.Add(new ForeignKeyDefinition { Name = "fk_child_parent", Column = "ParentId", ReferencedTable = "parent", ReferencedColumn = "Id", OnDelete = ReferentialAction.SetNull });

        var diff = new PostgresSchemaComparer().Compare(new SchemaDefinition(), new SchemaDefinition { Tables = [parent, child] });

        var fk = diff.Operations.Single(p => p.Type == MigrationOperationType.AddForeignKey);
        await Assert.That(fk.Sql).EndsWith("ON DELETE SET NULL;");
    }

    [Test]
    public async Task Compare_ForeignKeyDeleteActionChanged_DropsAndReAddsConstraint()
    {
        SchemaDefinition Schema(ReferentialAction onDelete)
        {
            var parent = Table("parent", new ColumnDefinition { Name = "Id", Type = "uuid", IsPrimaryKey = true });
            var child = Table("child", new ColumnDefinition { Name = "Id", Type = "uuid", IsPrimaryKey = true }, new ColumnDefinition { Name = "ParentId", Type = "uuid" });
            child.ForeignKeys.Add(new ForeignKeyDefinition { Name = "fk_child_parent", Column = "ParentId", ReferencedTable = "parent", ReferencedColumn = "Id", OnDelete = onDelete });

            return new SchemaDefinition { Tables = [parent, child] };
        }

        var diff = new PostgresSchemaComparer().Compare(Schema(ReferentialAction.NoAction), Schema(ReferentialAction.Cascade));

        await Assert.That(diff.Operations.Select(p => p.Type)).IsEquivalentTo([MigrationOperationType.DropForeignKey, MigrationOperationType.AddForeignKey]);
        await Assert.That(diff.Operations[0].Sql).Contains("DROP CONSTRAINT IF EXISTS \"fk_child_parent\"");
        await Assert.That(diff.Operations[1].Sql).Contains("ON DELETE CASCADE");
    }

    [Test]
    public async Task Compare_ForeignKeyUnchanged_HasNoChanges()
    {
        SchemaDefinition Schema()
        {
            var parent = Table("parent", new ColumnDefinition { Name = "Id", Type = "uuid", IsPrimaryKey = true });
            var child = Table("child", new ColumnDefinition { Name = "Id", Type = "uuid", IsPrimaryKey = true }, new ColumnDefinition { Name = "ParentId", Type = "uuid" });
            child.ForeignKeys.Add(new ForeignKeyDefinition { Name = "fk_child_parent", Column = "ParentId", ReferencedTable = "parent", ReferencedColumn = "Id", OnDelete = ReferentialAction.Cascade });

            return new SchemaDefinition { Tables = [parent, child] };
        }

        var diff = new PostgresSchemaComparer().Compare(Schema(), Schema());

        await Assert.That(diff.HasChanges).IsFalse();
    }

    [Test]
    public async Task Compare_FilteredIndex_EmitsWhereClause()
    {
        var table = Table("meta", new ColumnDefinition { Name = "Id", Type = "uuid", IsPrimaryKey = true }, new ColumnDefinition { Name = "ProviderId", Type = "text", IsNullable = true });
        table.Indexes.Add(new IndexDefinition { Name = "ux_meta", Columns = ["ProviderId"], IsUnique = true, Filter = "\"ProviderId\" IS NOT NULL" });

        var diff = new PostgresSchemaComparer().Compare(new SchemaDefinition(), new SchemaDefinition { Tables = [table] });

        var index = diff.Operations.Single(p => p.Type == MigrationOperationType.CreateIndex);
        await Assert.That(index.Sql).IsEqualTo("CREATE UNIQUE INDEX IF NOT EXISTS \"ux_meta\" ON \"meta\" (\"ProviderId\") WHERE \"ProviderId\" IS NOT NULL;");
    }

    [Test]
    public async Task Compare_FilterRewrittenByCatalog_HasNoChanges()
    {
        TableDefinition Meta(string filter)
        {
            var table = Table("meta", new ColumnDefinition { Name = "Id", Type = "uuid", IsPrimaryKey = true }, new ColumnDefinition { Name = "ProviderId", Type = "text", IsNullable = true });
            table.Indexes.Add(new IndexDefinition { Name = "ux_meta", Columns = ["ProviderId"], IsUnique = true, Filter = filter });

            return table;
        }

        // pg_get_expr returns the predicate parenthesised and without identifier quotes.
        var diff = new PostgresSchemaComparer().Compare(
            new SchemaDefinition { Tables = [Meta("(\"ProviderId\" IS NOT NULL)")] },
            new SchemaDefinition { Tables = [Meta("\"ProviderId\" IS NOT NULL")] });

        await Assert.That(diff.HasChanges).IsFalse();
    }

    [Test]
    public async Task Compare_IndexColumnsChanged_DropsAndRecreatesIndex()
    {
        TableDefinition Meta(params string[] columns)
        {
            var table = Table("meta", new ColumnDefinition { Name = "Id", Type = "uuid", IsPrimaryKey = true }, new ColumnDefinition { Name = "A", Type = "text" }, new ColumnDefinition { Name = "B", Type = "text" });
            table.Indexes.Add(new IndexDefinition { Name = "ix_meta", Columns = [.. columns] });

            return table;
        }

        var diff = new PostgresSchemaComparer().Compare(
            new SchemaDefinition { Tables = [Meta("A", "B")] },
            new SchemaDefinition { Tables = [Meta("B", "A")] });

        await Assert.That(diff.Operations.Select(p => p.Type)).IsEquivalentTo([MigrationOperationType.DropIndex, MigrationOperationType.CreateIndex]);
    }

    [Test]
    public async Task Compare_CompositePrimaryKey_EmitsTableLevelKey()
    {
        var table = Table(
            "link",
            new ColumnDefinition { Name = "ParentId", Type = "uuid", IsPrimaryKey = true },
            new ColumnDefinition { Name = "OwnerId", Type = "uuid", IsPrimaryKey = true });

        var diff = new PostgresSchemaComparer().Compare(new SchemaDefinition(), new SchemaDefinition { Tables = [table] });

        await Assert.That(diff.Operations[0].Sql).Contains("PRIMARY KEY (\"ParentId\", \"OwnerId\")");
        await Assert.That(new PostgresSchemaValidator().Validate(new SchemaDefinition { Tables = [table] }).IsValid).IsTrue();
    }
}

public class SqlExpressionTests
{
    [Test]
    [Arguments("\"ProviderId\" IS NULL", "(provider_id IS NULL)", false)]
    [Arguments("\"provider_id\" IS NULL", "(provider_id IS NULL)", true)]
    [Arguments("[ProviderId] IS NOT NULL", "(\"ProviderId\"   IS  NOT NULL)", true)]
    [Arguments("(a IS NULL) AND (b <> '')", "((a IS NULL) AND (b <> ''::text))", true)]
    [Arguments("(a)::character varying = 'x'", "(a = 'x'::character varying)", false)]
    [Arguments("(a IS NULL) OR (b IS NULL)", "(a IS NULL) AND (b IS NULL)", false)]
    [Arguments("(a) AND (b)", "a) AND (b", false)]
    [Arguments(null, "", true)]
    public async Task AreEquivalent_ReturnsExpected(string? left, string? right, bool expected)
    {
        await Assert.That(SqlExpression.AreEquivalent(left, right)).IsEqualTo(expected);
    }
}
