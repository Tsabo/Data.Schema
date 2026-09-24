using Tsabo.Data.Schema;
using Tsabo.Data.Schema.SqlServer;

namespace Tsabo.Tests.Unit.Schema.SqlServer;

public class SqlServerSchemaFeatureComparerTests
{
    private static SchemaDefinition Schema(ReferentialAction onDelete, string? filter)
    {
        var parent = new TableDefinition { Name = "Parent", Columns = [new ColumnDefinition { Name = "Id", Type = "uniqueidentifier", IsPrimaryKey = true }] };
        var child = new TableDefinition
        {
            Name = "Child",
            Columns =
            [
                new ColumnDefinition { Name = "Id", Type = "uniqueidentifier", IsPrimaryKey = true },
                new ColumnDefinition { Name = "ParentId", Type = "uniqueidentifier", IsNullable = true }
            ],
            Indexes = [new IndexDefinition { Name = "IX_Child_ParentId", Columns = ["ParentId"], IsUnique = true, Filter = filter }],
            ForeignKeys = [new ForeignKeyDefinition { Name = "FK_Child_Parent", Column = "ParentId", ReferencedTable = "Parent", ReferencedColumn = "Id", OnDelete = onDelete }]
        };

        return new SchemaDefinition { Tables = [parent, child] };
    }

    [Test]
    public async Task Compare_NewTables_EmitOnDeleteAndIndexFilter()
    {
        var diff = new SqlServerSchemaComparer().Compare(new SchemaDefinition(), Schema(ReferentialAction.SetNull, "[ParentId] IS NOT NULL"));

        await Assert.That(diff.Operations.Single(p => p.Type == MigrationOperationType.AddForeignKey).Sql).EndsWith("ON DELETE SET NULL;");
        await Assert.That(diff.Operations.Single(p => p.Type == MigrationOperationType.CreateIndex).Sql).EndsWith("WHERE [ParentId] IS NOT NULL;");
    }

    [Test]
    public async Task Compare_CatalogFormOfFilter_HasNoChanges()
    {
        // sys.indexes.filter_definition is stored bracketed and parenthesised.
        var diff = new SqlServerSchemaComparer().Compare(Schema(ReferentialAction.Cascade, "([ParentId] IS NOT NULL)"), Schema(ReferentialAction.Cascade, "[ParentId] IS NOT NULL"));

        await Assert.That(diff.HasChanges).IsFalse();
    }

    [Test]
    public async Task Compare_DeleteActionChanged_DropsAndReAddsConstraint()
    {
        var diff = new SqlServerSchemaComparer().Compare(Schema(ReferentialAction.NoAction, null), Schema(ReferentialAction.Cascade, null));

        await Assert.That(diff.Operations.Select(p => p.Type)).IsEquivalentTo([MigrationOperationType.DropForeignKey, MigrationOperationType.AddForeignKey]);
        await Assert.That(diff.Operations[1].Sql).Contains("ON DELETE CASCADE");
    }
}
