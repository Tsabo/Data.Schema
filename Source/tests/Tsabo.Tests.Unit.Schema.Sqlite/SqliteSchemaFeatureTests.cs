using Microsoft.Data.Sqlite;
using Tsabo.Data.Schema;
using Tsabo.Data.Schema.Sqlite;

namespace Tsabo.Tests.Unit.Schema.Sqlite;

/// <summary>
/// Round-trip coverage for ON DELETE actions, filtered indexes and composite primary keys against a
/// real (in-memory) SQLite database: migrate, read back, and confirm a second compare is empty.
/// </summary>
public class SqliteSchemaFeatureTests
{
    private static SqliteConnection CreateConnection()
    {
        var name = Guid.NewGuid().ToString("N");
        var connection = new SqliteConnection($"Data Source={name};Mode=Memory;Cache=Shared;Foreign Keys=True");
        connection.Open();

        return connection;
    }

    private static SchemaDefinition FeatureSchema()
    {
        return new SchemaDefinition
        {
            Tables =
            [
                new TableDefinition
                {
                    Name = "Child",
                    Columns =
                    [
                        new ColumnDefinition { Name = "Id", Type = "TEXT", IsPrimaryKey = true },
                        new ColumnDefinition { Name = "ParentId", Type = "TEXT", IsNullable = false },
                        new ColumnDefinition { Name = "OwnerId", Type = "TEXT", IsNullable = true }
                    ],
                    Indexes =
                    [
                        // Declared in the opposite order to the table columns.
                        new IndexDefinition { Name = "ix_child_owner_parent", Columns = ["OwnerId", "ParentId"] }
                    ],
                    ForeignKeys =
                    [
                        new ForeignKeyDefinition { Name = "fk_child_parent", Column = "ParentId", ReferencedTable = "Parent", ReferencedColumn = "Id", OnDelete = ReferentialAction.Cascade },
                        new ForeignKeyDefinition { Name = "fk_child_owner", Column = "OwnerId", ReferencedTable = "Owner", ReferencedColumn = "Id", OnDelete = ReferentialAction.SetNull }
                    ]
                },
                new TableDefinition
                {
                    Name = "Parent",
                    Columns = [new ColumnDefinition { Name = "Id", Type = "TEXT", IsPrimaryKey = true }]
                },
                new TableDefinition
                {
                    Name = "Owner",
                    Columns = [new ColumnDefinition { Name = "Id", Type = "TEXT", IsPrimaryKey = true }]
                },
                new TableDefinition
                {
                    Name = "Link",
                    Columns =
                    [
                        new ColumnDefinition { Name = "ParentId", Type = "TEXT", IsPrimaryKey = true },
                        new ColumnDefinition { Name = "OwnerId", Type = "TEXT", IsPrimaryKey = true }
                    ],
                    ForeignKeys =
                    [
                        new ForeignKeyDefinition { Name = "fk_link_parent", Column = "ParentId", ReferencedTable = "Parent", ReferencedColumn = "Id", OnDelete = ReferentialAction.Cascade },
                        new ForeignKeyDefinition { Name = "fk_link_owner", Column = "OwnerId", ReferencedTable = "Owner", ReferencedColumn = "Id" }
                    ]
                },
                new TableDefinition
                {
                    Name = "Meta",
                    Columns =
                    [
                        new ColumnDefinition { Name = "Id", Type = "INTEGER", IsPrimaryKey = true, IsAutoIncrement = true },
                        new ColumnDefinition { Name = "ProviderId", Type = "TEXT", IsNullable = true },
                        new ColumnDefinition { Name = "Key", Type = "TEXT", IsNullable = false }
                    ],
                    Indexes =
                    [
                        new IndexDefinition { Name = "ux_meta_provider_key", Columns = ["ProviderId", "Key"], IsUnique = true, Filter = "\"ProviderId\" IS NOT NULL" },
                        new IndexDefinition { Name = "ux_meta_key_global", Columns = ["Key"], IsUnique = true, Filter = "\"ProviderId\" IS NULL" }
                    ]
                }
            ]
        };
    }

    private static async Task MigrateAsync(string connectionString, SchemaDefinition target)
    {
        var current = await new SqliteSchemaReader(connectionString, new SchemaOptions { CacheSchema = false }).ReadAsync();
        var diff = new SqliteSchemaComparer().Compare(current, target);
        var result = await new SqliteSchemaMigrator(connectionString).MigrateAsync(diff);

        await Assert.That(result.Error).IsNull();
        await Assert.That(result.Success).IsTrue();
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<long> ScalarAsync(SqliteConnection connection, string sql)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;

        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    [Test]
    public async Task Validate_FeatureSchema_IsValid()
    {
        var result = new SqliteSchemaValidator().Validate(FeatureSchema());

        await Assert.That(result.IsValid).IsTrue();
    }

    [Test]
    public async Task Migrate_ThenCompareAgain_HasNoChanges()
    {
        await using var connection = CreateConnection();
        await MigrateAsync(connection.ConnectionString, FeatureSchema());

        var current = await new SqliteSchemaReader(connection.ConnectionString, new SchemaOptions { CacheSchema = false }).ReadAsync();
        var diff = new SqliteSchemaComparer().Compare(current, FeatureSchema());

        await Assert.That(diff.HasChanges).IsFalse();
    }

    [Test]
    public async Task ReadAsync_AfterMigrate_ReturnsDeleteActionsAndConstraintNames()
    {
        await using var connection = CreateConnection();
        await MigrateAsync(connection.ConnectionString, FeatureSchema());

        var schema = await new SqliteSchemaReader(connection.ConnectionString, new SchemaOptions { CacheSchema = false }).ReadAsync();
        var child = schema.Tables.Single(p => p.Name == "Child");

        var parentFk = child.ForeignKeys.Single(p => p.Column == "ParentId");
        var ownerFk = child.ForeignKeys.Single(p => p.Column == "OwnerId");

        await Assert.That(parentFk.Name).IsEqualTo("fk_child_parent");
        await Assert.That(parentFk.OnDelete).IsEqualTo(ReferentialAction.Cascade);
        await Assert.That(ownerFk.Name).IsEqualTo("fk_child_owner");
        await Assert.That(ownerFk.OnDelete).IsEqualTo(ReferentialAction.SetNull);

        var link = schema.Tables.Single(p => p.Name == "Link");
        await Assert.That(link.ForeignKeys.Single(p => p.Column == "OwnerId").OnDelete).IsEqualTo(ReferentialAction.NoAction);
    }

    [Test]
    public async Task ReadAsync_AfterMigrate_ReturnsFiltersCompositeKeyAndIndexOrder()
    {
        await using var connection = CreateConnection();
        await MigrateAsync(connection.ConnectionString, FeatureSchema());

        var schema = await new SqliteSchemaReader(connection.ConnectionString, new SchemaOptions { CacheSchema = false }).ReadAsync();

        var meta = schema.Tables.Single(p => p.Name == "Meta");
        var scoped = meta.Indexes.Single(p => p.Name == "ux_meta_provider_key");
        var global = meta.Indexes.Single(p => p.Name == "ux_meta_key_global");
        await Assert.That(SqlExpression.AreEquivalent(scoped.Filter, "ProviderId IS NOT NULL")).IsTrue();
        await Assert.That(SqlExpression.AreEquivalent(global.Filter, "ProviderId IS NULL")).IsTrue();

        var link = schema.Tables.Single(p => p.Name == "Link");
        await Assert.That(link.Columns.Where(p => p.IsPrimaryKey).Select(p => p.Name)).IsEquivalentTo(["ParentId", "OwnerId"]);

        var child = schema.Tables.Single(p => p.Name == "Child");
        await Assert.That(child.Indexes.Single(p => p.Name == "ix_child_owner_parent").Columns).IsEquivalentTo(["OwnerId", "ParentId"]);
    }

    [Test]
    public async Task Migrate_DeleteActions_AreEnforced()
    {
        await using var connection = CreateConnection();
        await MigrateAsync(connection.ConnectionString, FeatureSchema());

        await ExecuteAsync(connection, """
                                       INSERT INTO "Parent" ("Id") VALUES ('p1');
                                       INSERT INTO "Owner" ("Id") VALUES ('o1');
                                       INSERT INTO "Child" ("Id", "ParentId", "OwnerId") VALUES ('c1', 'p1', 'o1');
                                       INSERT INTO "Link" ("ParentId", "OwnerId") VALUES ('p1', 'o1');
                                       """);

        // SET NULL: deleting the owner is blocked by Link (NO ACTION), so remove that link first.
        await ExecuteAsync(connection, "DELETE FROM \"Link\"; DELETE FROM \"Owner\" WHERE \"Id\" = 'o1';");
        await Assert.That(await ScalarAsync(connection, "SELECT COUNT(*) FROM \"Child\" WHERE \"OwnerId\" IS NULL")).IsEqualTo(1);

        // CASCADE: deleting the parent removes the child.
        await ExecuteAsync(connection, "DELETE FROM \"Parent\" WHERE \"Id\" = 'p1';");
        await Assert.That(await ScalarAsync(connection, "SELECT COUNT(*) FROM \"Child\"")).IsEqualTo(0);
    }

    [Test]
    public async Task Migrate_FilteredUniqueIndexes_ScopeUniqueness()
    {
        await using var connection = CreateConnection();
        await MigrateAsync(connection.ConnectionString, FeatureSchema());

        // The same key is allowed once globally (ProviderId NULL) and once per provider.
        await ExecuteAsync(connection, """
                                       INSERT INTO "Meta" ("ProviderId", "Key") VALUES (NULL, 'k');
                                       INSERT INTO "Meta" ("ProviderId", "Key") VALUES ('a', 'k');
                                       INSERT INTO "Meta" ("ProviderId", "Key") VALUES ('b', 'k');
                                       """);

        await Assert.That(async () => await ExecuteAsync(connection, "INSERT INTO \"Meta\" (\"ProviderId\", \"Key\") VALUES (NULL, 'k');"))
            .Throws<SqliteException>();
    }

    [Test]
    public async Task Compare_IndexFilterChanged_DropsAndRecreatesIndex()
    {
        await using var connection = CreateConnection();
        await MigrateAsync(connection.ConnectionString, FeatureSchema());

        var target = FeatureSchema();
        target.Tables.Single(p => p.Name == "Meta").Indexes.Single(p => p.Name == "ux_meta_key_global").Filter = "\"Key\" <> ''";

        var current = await new SqliteSchemaReader(connection.ConnectionString, new SchemaOptions { CacheSchema = false }).ReadAsync();
        var diff = new SqliteSchemaComparer().Compare(current, target);

        await Assert.That(diff.Operations.Select(p => p.Type)).IsEquivalentTo([MigrationOperationType.DropIndex, MigrationOperationType.CreateIndex]);
        await Assert.That(diff.Operations[1].Sql).Contains("WHERE \"Key\" <> ''");

        await MigrateAsync(connection.ConnectionString, target);

        var afterwards = await new SqliteSchemaReader(connection.ConnectionString, new SchemaOptions { CacheSchema = false }).ReadAsync();
        await Assert.That(new SqliteSchemaComparer().Compare(afterwards, target).HasChanges).IsFalse();
    }

    [Test]
    public async Task Compare_ForeignKeyDeleteActionChanged_WarnsThatARebuildIsNeeded()
    {
        await using var connection = CreateConnection();
        await MigrateAsync(connection.ConnectionString, FeatureSchema());

        var target = FeatureSchema();
        target.Tables.Single(p => p.Name == "Child").ForeignKeys.Single(p => p.Name == "fk_child_parent").OnDelete = ReferentialAction.NoAction;

        var current = await new SqliteSchemaReader(connection.ConnectionString, new SchemaOptions { CacheSchema = false }).ReadAsync();
        var diff = new SqliteSchemaComparer().Compare(current, target);

        await Assert.That(diff.Operations).Count().IsEqualTo(1);
        await Assert.That(diff.Operations[0].Warning).Contains("requires a table rebuild");
    }

    [Test]
    public async Task Validate_SetNullOnNonNullableColumn_IsInvalid()
    {
        var schema = FeatureSchema();
        schema.Tables.Single(p => p.Name == "Child").Columns.Single(p => p.Name == "OwnerId").IsNullable = false;

        var result = new SqliteSchemaValidator().Validate(schema);

        await Assert.That(result.IsValid).IsFalse();
        await Assert.That(result.Errors.Single()).Contains("SET NULL");
    }
}
