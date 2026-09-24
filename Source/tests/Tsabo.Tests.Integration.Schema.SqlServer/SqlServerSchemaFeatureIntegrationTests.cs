using Tsabo.Data.Schema;
using Tsabo.Data.Schema.SqlServer;

namespace Tsabo.Tests.Integration.Schema.SqlServer;

/// <summary>
/// Round-trip coverage for ON DELETE actions and filtered indexes: migrate, read back, and confirm
/// a second compare is empty.
/// </summary>
[ClassDataSource<SqlServerDatabaseFixture>(Shared = SharedType.PerTestSession)]
public class SqlServerSchemaFeatureIntegrationTests(SqlServerDatabaseFixture db)
{
    private static SchemaDefinition FeatureSchema()
    {
        return new SchemaDefinition
        {
            Tables =
            [
                new TableDefinition
                {
                    Name = "Feat_Child",
                    Columns =
                    [
                        new ColumnDefinition { Name = "Id", Type = "uniqueidentifier", IsPrimaryKey = true },
                        new ColumnDefinition { Name = "ParentId", Type = "uniqueidentifier", IsNullable = false },
                        new ColumnDefinition { Name = "OwnerId", Type = "uniqueidentifier", IsNullable = true }
                    ],
                    Indexes = [new IndexDefinition { Name = "UX_Feat_Child_OwnerId", Columns = ["OwnerId"], IsUnique = true, Filter = "[OwnerId] IS NOT NULL" }],
                    ForeignKeys =
                    [
                        new ForeignKeyDefinition { Name = "FK_Feat_Child_Parent", Column = "ParentId", ReferencedTable = "Feat_Parent", ReferencedColumn = "Id", OnDelete = ReferentialAction.Cascade },
                        new ForeignKeyDefinition { Name = "FK_Feat_Child_Owner", Column = "OwnerId", ReferencedTable = "Feat_Owner", ReferencedColumn = "Id", OnDelete = ReferentialAction.SetNull }
                    ]
                },
                new TableDefinition { Name = "Feat_Parent", Columns = [new ColumnDefinition { Name = "Id", Type = "uniqueidentifier", IsPrimaryKey = true }] },
                new TableDefinition { Name = "Feat_Owner", Columns = [new ColumnDefinition { Name = "Id", Type = "uniqueidentifier", IsPrimaryKey = true }] }
            ]
        };
    }

    [Test]
    public async Task Migrate_ThenReadBack_HasDeleteActionsFiltersAndNoChanges()
    {
        var target = FeatureSchema();
        var reader = new SqlServerSchemaReader(db.ConnectionString, new SchemaOptions { CacheSchema = false });

        var result = await new SqlServerSchemaMigrator(db.ConnectionString).MigrateAsync(new SqlServerSchemaComparer().Compare(await reader.ReadAsync(), target));
        await Assert.That(result.Error).IsNull();

        var schema = await reader.ReadAsync();
        var child = schema.Tables.Single(p => p.Name == "Feat_Child");

        await Assert.That(child.ForeignKeys.Single(p => p.Name == "FK_Feat_Child_Parent").OnDelete).IsEqualTo(ReferentialAction.Cascade);
        await Assert.That(child.ForeignKeys.Single(p => p.Name == "FK_Feat_Child_Owner").OnDelete).IsEqualTo(ReferentialAction.SetNull);
        await Assert.That(SqlExpression.AreEquivalent(child.Indexes.Single().Filter, "OwnerId IS NOT NULL")).IsTrue();
        await Assert.That(new SqlServerSchemaComparer().Compare(schema, target).HasChanges).IsFalse();
    }
}
