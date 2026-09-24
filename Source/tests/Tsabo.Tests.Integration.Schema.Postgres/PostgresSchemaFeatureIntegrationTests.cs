using Npgsql;
using Tsabo.Data.Schema;
using Tsabo.Data.Schema.Postgres;

namespace Tsabo.Tests.Integration.Schema.Postgres;

/// <summary>
/// Round-trip coverage for ON DELETE actions, filtered indexes, composite primary keys, index
/// column order and catalog type aliases: migrate, read back, and confirm a second compare is
/// empty. The database is shared by the whole session, so every test uses its own table prefix.
/// </summary>
[ClassDataSource<PostgresDatabaseFixture>(Shared = SharedType.PerTestSession)]
public class PostgresSchemaFeatureIntegrationTests(PostgresDatabaseFixture db)
{
    private static SchemaDefinition FeatureSchema(string prefix)
    {
        return new SchemaDefinition
        {
            Tables =
            [
                new TableDefinition
                {
                    Name = $"{prefix}_child",
                    Columns =
                    [
                        new ColumnDefinition { Name = "id", Type = "uuid", IsPrimaryKey = true },
                        new ColumnDefinition { Name = "parent_id", Type = "uuid", IsNullable = false },
                        new ColumnDefinition { Name = "owner_id", Type = "uuid", IsNullable = true },
                        new ColumnDefinition { Name = "counter", Type = "INTEGER", IsNullable = false },
                        new ColumnDefinition { Name = "ticks", Type = "BIGINT", IsNullable = true },
                        new ColumnDefinition { Name = "enabled", Type = "BOOLEAN", IsNullable = false },
                        new ColumnDefinition { Name = "payload", Type = "jsonb", IsNullable = true }
                    ],
                    Indexes =
                    [
                        // Declared in the opposite order to the table columns.
                        new IndexDefinition { Name = $"ix_{prefix}_child_owner_parent", Columns = ["owner_id", "parent_id"] }
                    ],
                    ForeignKeys =
                    [
                        new ForeignKeyDefinition { Name = $"fk_{prefix}_child_parent", Column = "parent_id", ReferencedTable = $"{prefix}_parent", ReferencedColumn = "id", OnDelete = ReferentialAction.Cascade },
                        new ForeignKeyDefinition { Name = $"fk_{prefix}_child_owner", Column = "owner_id", ReferencedTable = $"{prefix}_owner", ReferencedColumn = "id", OnDelete = ReferentialAction.SetNull }
                    ]
                },
                new TableDefinition
                {
                    Name = $"{prefix}_parent",
                    Columns = [new ColumnDefinition { Name = "id", Type = "uuid", IsPrimaryKey = true }]
                },
                new TableDefinition
                {
                    Name = $"{prefix}_owner",
                    Columns = [new ColumnDefinition { Name = "id", Type = "uuid", IsPrimaryKey = true }]
                },
                new TableDefinition
                {
                    Name = $"{prefix}_link",
                    Columns =
                    [
                        new ColumnDefinition { Name = "parent_id", Type = "uuid", IsPrimaryKey = true },
                        new ColumnDefinition { Name = "owner_id", Type = "uuid", IsPrimaryKey = true }
                    ],
                    ForeignKeys =
                    [
                        new ForeignKeyDefinition { Name = $"fk_{prefix}_link_parent", Column = "parent_id", ReferencedTable = $"{prefix}_parent", ReferencedColumn = "id", OnDelete = ReferentialAction.Cascade },
                        new ForeignKeyDefinition { Name = $"fk_{prefix}_link_owner", Column = "owner_id", ReferencedTable = $"{prefix}_owner", ReferencedColumn = "id" }
                    ]
                },
                new TableDefinition
                {
                    Name = $"{prefix}_meta",
                    Columns =
                    [
                        new ColumnDefinition { Name = "id", Type = "INTEGER", IsPrimaryKey = true, IsAutoIncrement = true },
                        new ColumnDefinition { Name = "provider_id", Type = "text", IsNullable = true },
                        new ColumnDefinition { Name = "key", Type = "text", IsNullable = false }
                    ],
                    Indexes =
                    [
                        new IndexDefinition { Name = $"ux_{prefix}_meta_provider_key", Columns = ["provider_id", "key"], IsUnique = true, Filter = "provider_id IS NOT NULL" },
                        new IndexDefinition { Name = $"ux_{prefix}_meta_key_global", Columns = ["key"], IsUnique = true, Filter = "provider_id IS NULL" }
                    ]
                }
            ]
        };
    }

    private async Task<SchemaDefinition> ReadAsync()
    {
        return await new PostgresSchemaReader(db.ConnectionString, new SchemaOptions { CacheSchema = false }).ReadAsync();
    }

    private async Task MigrateAsync(SchemaDefinition target)
    {
        var diff = new PostgresSchemaComparer().Compare(await ReadAsync(), target);
        var result = await new PostgresSchemaMigrator(db.ConnectionString).MigrateAsync(diff);

        await Assert.That(result.Error).IsNull();
        await Assert.That(result.Success).IsTrue();
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(db.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<long> ScalarAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(db.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;

        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    [Test]
    public async Task Validate_FeatureSchema_IsValid()
    {
        var result = new PostgresSchemaValidator().Validate(FeatureSchema("fv"));

        await Assert.That(result.IsValid).IsTrue();
    }

    [Test]
    public async Task Migrate_ThenCompareAgain_HasNoChanges()
    {
        var target = FeatureSchema("fi");
        await MigrateAsync(target);

        var diff = new PostgresSchemaComparer().Compare(await ReadAsync(), target);

        await Assert.That(diff.Operations.Where(p => !p.IsIgnored).Select(p => $"{p.Type} {p.TableName} {p.Sql}")).IsEmpty();
    }

    [Test]
    public async Task ReadAsync_AfterMigrate_ReturnsDeleteActions()
    {
        await MigrateAsync(FeatureSchema("fd"));

        var schema = await ReadAsync();
        var child = schema.Tables.Single(p => p.Name == "fd_child");
        var link = schema.Tables.Single(p => p.Name == "fd_link");

        await Assert.That(child.ForeignKeys.Single(p => p.Name == "fk_fd_child_parent").OnDelete).IsEqualTo(ReferentialAction.Cascade);
        await Assert.That(child.ForeignKeys.Single(p => p.Name == "fk_fd_child_owner").OnDelete).IsEqualTo(ReferentialAction.SetNull);
        await Assert.That(link.ForeignKeys.Single(p => p.Name == "fk_fd_link_owner").OnDelete).IsEqualTo(ReferentialAction.NoAction);
        await Assert.That(child.ForeignKeys).Count().IsEqualTo(2);
    }

    [Test]
    public async Task ReadAsync_AfterMigrate_ReturnsFiltersCompositeKeyAndIndexOrder()
    {
        await MigrateAsync(FeatureSchema("fr"));

        var schema = await ReadAsync();

        var meta = schema.Tables.Single(p => p.Name == "fr_meta");
        await Assert.That(SqlExpression.AreEquivalent(meta.Indexes.Single(p => p.Name == "ux_fr_meta_provider_key").Filter, "provider_id IS NOT NULL")).IsTrue();
        await Assert.That(SqlExpression.AreEquivalent(meta.Indexes.Single(p => p.Name == "ux_fr_meta_key_global").Filter, "provider_id IS NULL")).IsTrue();

        var link = schema.Tables.Single(p => p.Name == "fr_link");
        await Assert.That(link.Columns.Where(p => p.IsPrimaryKey).Select(p => p.Name)).IsEquivalentTo(["parent_id", "owner_id"]);

        var child = schema.Tables.Single(p => p.Name == "fr_child");
        await Assert.That(child.Indexes.Single(p => p.Name == "ix_fr_child_owner_parent").Columns).IsEquivalentTo(["owner_id", "parent_id"]);
    }

    [Test]
    public async Task Migrate_DeleteActions_AreEnforced()
    {
        await MigrateAsync(FeatureSchema("fe"));

        await ExecuteAsync("""
                           INSERT INTO fe_parent (id) VALUES ('00000000-0000-0000-0000-000000000001');
                           INSERT INTO fe_owner (id) VALUES ('00000000-0000-0000-0000-000000000002');
                           INSERT INTO fe_child (id, parent_id, owner_id, counter, enabled)
                               VALUES ('00000000-0000-0000-0000-000000000003', '00000000-0000-0000-0000-000000000001', '00000000-0000-0000-0000-000000000002', 0, TRUE);
                           """);

        await ExecuteAsync("DELETE FROM fe_owner;");
        await Assert.That(await ScalarAsync("SELECT COUNT(*) FROM fe_child WHERE owner_id IS NULL")).IsEqualTo(1);

        await ExecuteAsync("DELETE FROM fe_parent;");
        await Assert.That(await ScalarAsync("SELECT COUNT(*) FROM fe_child")).IsEqualTo(0);
    }

    [Test]
    public async Task Migrate_FilteredUniqueIndexes_ScopeUniqueness()
    {
        await MigrateAsync(FeatureSchema("fu"));

        await ExecuteAsync("""
                           INSERT INTO fu_meta (provider_id, key) VALUES (NULL, 'k');
                           INSERT INTO fu_meta (provider_id, key) VALUES ('a', 'k');
                           INSERT INTO fu_meta (provider_id, key) VALUES ('b', 'k');
                           """);

        await Assert.That(async () => await ExecuteAsync("INSERT INTO fu_meta (provider_id, key) VALUES (NULL, 'k');"))
            .Throws<PostgresException>();
    }

    [Test]
    public async Task Migrate_ForeignKeyDeleteActionChanged_ReplacesConstraint()
    {
        await MigrateAsync(FeatureSchema("fc"));

        var target = FeatureSchema("fc");
        target.Tables.Single(p => p.Name == "fc_link").ForeignKeys.Single(p => p.Name == "fk_fc_link_owner").OnDelete = ReferentialAction.Cascade;
        await MigrateAsync(target);

        var link = (await ReadAsync()).Tables.Single(p => p.Name == "fc_link");
        await Assert.That(link.ForeignKeys.Single(p => p.Name == "fk_fc_link_owner").OnDelete).IsEqualTo(ReferentialAction.Cascade);
        await Assert.That(new PostgresSchemaComparer().Compare(await ReadAsync(), target).HasChanges).IsFalse();
    }

    [Test]
    public async Task Migrate_IndexFilterChanged_ReplacesIndex()
    {
        await MigrateAsync(FeatureSchema("fx"));

        var target = FeatureSchema("fx");
        target.Tables.Single(p => p.Name == "fx_meta").Indexes.Single(p => p.Name == "ux_fx_meta_key_global").Filter = "(provider_id IS NULL) AND (key <> '')";
        await MigrateAsync(target);

        var meta = (await ReadAsync()).Tables.Single(p => p.Name == "fx_meta");
        await Assert.That(meta.Indexes.Single(p => p.Name == "ux_fx_meta_key_global").Filter).Contains("<>");
        await Assert.That(new PostgresSchemaComparer().Compare(await ReadAsync(), target).HasChanges).IsFalse();
    }
}
