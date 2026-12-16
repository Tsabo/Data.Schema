using Microsoft.Data.Sqlite;
using Tsabo.Data.Schema;
using Tsabo.Data.Schema.Serialization;
using Tsabo.Data.Schema.Sqlite;

namespace Tsabo.Tests.Unit.Schema.Sqlite;

public class SqliteVirtualTableTests
{
    private const string ChunksFtsSql = """
                                        CREATE VIRTUAL TABLE IF NOT EXISTS chunks_fts USING fts5(
                                            text, headings, doc_set UNINDEXED, tokenize = "porter unicode61 tokenchars '_.'")
                                        """;

    private static SqliteConnection CreateConnection()
    {
        var name = Guid.NewGuid().ToString("N");
        var connection = new SqliteConnection($"Data Source={name};Mode=Memory;Cache=Shared");
        connection.Open();
        return connection;
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private static Task<SchemaDefinition> ReadAsync(SqliteConnection connection, SchemaOptions? options = null)
    {
        options ??= new SchemaOptions();
        options.CacheSchema = false;

        return new SqliteSchemaReader(connection.ConnectionString, options).ReadAsync();
    }

    private static VirtualTableDefinition ChunksFts(params string[] extraArguments)
    {
        return new VirtualTableDefinition
        {
            Name = "chunks_fts",
            Module = "fts5",
            Arguments = ["text", "headings", "doc_set UNINDEXED", "tokenize = \"porter unicode61 tokenchars '_.'\"", .. extraArguments],
        };
    }

    // Reader

    [Test]
    public async Task ReadAsync_Fts5Table_ReturnsModuleAndArguments()
    {
        await using var connection = CreateConnection();
        await ExecuteAsync(connection, ChunksFtsSql);

        var schema = await ReadAsync(connection);

        await Assert.That(schema.Tables).IsEmpty();
        await Assert.That(schema.VirtualTables).Count().IsEqualTo(1);

        var table = schema.VirtualTables[0];
        await Assert.That(table.Name).IsEqualTo("chunks_fts");
        await Assert.That(table.Module).IsEqualTo("fts5");
        await Assert.That(table.Arguments).IsEquivalentTo(ChunksFts().Arguments);
    }

    [Test]
    [Arguments("CREATE VIRTUAL TABLE \"Quoted Name\" USING fts5(a, b)", "Quoted Name", "fts5", new[] { "a", "b" })]
    [Arguments("CREATE VIRTUAL TABLE [Bracketed] USING fts5(a)", "Bracketed", "fts5", new[] { "a" })]
    [Arguments("create virtual table main.lower_case using FTS5 ( a , b )", "lower_case", "FTS5", new[] { "a", "b" })]
    [Arguments("CREATE VIRTUAL TABLE ext USING fts5(body, content='docs', content_rowid='id')", "ext", "fts5", new[] { "body", "content='docs'", "content_rowid='id'" })]
    [Arguments("CREATE VIRTUAL TABLE commas USING fts5(body, tokenize = 'unicode61 separators '',()''')", "commas", "fts5", new[] { "body", "tokenize = 'unicode61 separators '',()'''" })]
    [Arguments("CREATE VIRTUAL TABLE boxes USING rtree(id, minX, maxX)", "boxes", "rtree", new[] { "id", "minX", "maxX" })]
    public async Task ReadAsync_VirtualTableStatements_AreParsed(string sql, string name, string module, string[] arguments)
    {
        await using var connection = CreateConnection();
        await ExecuteAsync(connection, sql);

        var schema = await ReadAsync(connection);

        await Assert.That(schema.VirtualTables).Count().IsEqualTo(1);
        await Assert.That(schema.VirtualTables[0].Name).IsEqualTo(name);
        await Assert.That(schema.VirtualTables[0].Module).IsEqualTo(module);
        await Assert.That(schema.VirtualTables[0].Arguments).IsEquivalentTo(arguments);
    }

    [Test]
    public async Task ReadAsync_IgnoredVirtualTable_IsSkipped()
    {
        await using var connection = CreateConnection();
        await ExecuteAsync(connection, ChunksFtsSql);

        var schema = await ReadAsync(connection, new SchemaOptions { IgnoredTables = ["chunks_fts"] });

        await Assert.That(schema.VirtualTables).IsEmpty();
    }

    // Comparer

    [Test]
    public async Task Compare_MissingVirtualTable_CreatesItAfterTables()
    {
        var target = new SchemaDefinition
        {
            Tables = [new TableDefinition { Name = "docs", Columns = [new ColumnDefinition { Name = "id", Type = "INTEGER", IsPrimaryKey = true }] }],
            VirtualTables = [ChunksFts()],
        };

        var diff = new SqliteSchemaComparer().Compare(new SchemaDefinition(), target);

        await Assert.That(diff.Operations).Count().IsEqualTo(2);
        await Assert.That(diff.Operations[0].Type).IsEqualTo(MigrationOperationType.CreateTable);
        await Assert.That(diff.Operations[1].Type).IsEqualTo(MigrationOperationType.CreateVirtualTable);
        await Assert.That(diff.Operations[^1].Sql)
            .IsEqualTo("CREATE VIRTUAL TABLE IF NOT EXISTS \"chunks_fts\" USING fts5(text, headings, doc_set UNINDEXED, tokenize = \"porter unicode61 tokenchars '_.'\");");
    }

    [Test]
    public async Task Compare_WhitespaceOnlyDifference_HasNoChanges()
    {
        var current = new SchemaDefinition { VirtualTables = [ChunksFts()] };
        var target = new SchemaDefinition
        {
            VirtualTables =
            [
                new VirtualTableDefinition
                {
                    Name = "CHUNKS_FTS",
                    Module = "FTS5",
                    Arguments = ["text", "headings", "doc_set   UNINDEXED", "tokenize=\"porter unicode61 tokenchars '_.'\""],
                },
            ],
        };

        var diff = new SqliteSchemaComparer().Compare(current, target);

        await Assert.That(diff.HasChanges).IsFalse();
    }

    [Test]
    public async Task Compare_QuotedTextDifference_IsAChange()
    {
        var current = new SchemaDefinition { VirtualTables = [ChunksFts()] };
        var changed = ChunksFts();
        changed.Arguments[3] = "tokenize = \"porter unicode61 tokenchars '_. '\"";

        var diff = new SqliteSchemaComparer().Compare(current, new SchemaDefinition { VirtualTables = [changed] });

        await Assert.That(diff.HasChanges).IsTrue();
    }

    [Test]
    public async Task Compare_ChangedVirtualTable_WarnsByDefault()
    {
        var current = new SchemaDefinition { VirtualTables = [ChunksFts()] };
        var target = new SchemaDefinition { VirtualTables = [ChunksFts("summary")] };

        var diff = new SqliteSchemaComparer().Compare(current, target);

        await Assert.That(diff.Operations).Count().IsEqualTo(1);
        await Assert.That(diff.Operations[0].Type).IsEqualTo(MigrationOperationType.ModifyVirtualTable);
        await Assert.That(diff.Operations[0].Sql).IsEmpty();
        await Assert.That(diff.Operations[0].Warning).IsNotNull();
    }

    [Test]
    public async Task Compare_ChangedVirtualTableWithRecreateOnChange_DropsAndRecreates()
    {
        var current = new SchemaDefinition { VirtualTables = [ChunksFts()] };
        var changed = ChunksFts("summary");
        changed.RecreateOnChange = true;

        var diff = new SqliteSchemaComparer().Compare(current, new SchemaDefinition { VirtualTables = [changed] });

        await Assert.That(diff.Operations).Count().IsEqualTo(2);
        await Assert.That(diff.Operations[0].Type).IsEqualTo(MigrationOperationType.DropVirtualTable);
        await Assert.That(diff.Operations[1].Type).IsEqualTo(MigrationOperationType.CreateVirtualTable);
        await Assert.That(diff.Operations[0].Sql).IsEqualTo("DROP TABLE IF EXISTS \"chunks_fts\";");
        await Assert.That(diff.Operations[0].Warning).IsNotNull();
    }

    [Test]
    public async Task Compare_IgnoredVirtualTable_IsMarkedIgnored()
    {
        var diff = new SqliteSchemaComparer().Compare(new SchemaDefinition(), new SchemaDefinition { VirtualTables = [ChunksFts()] }, new SchemaOptions { IgnoredTables = ["chunks_fts"] });

        await Assert.That(diff.Operations).Count().IsEqualTo(1);
        await Assert.That(diff.Operations[0].IsIgnored).IsTrue();
        await Assert.That(diff.HasChanges).IsFalse();
    }

    // Migrator and round trip

    [Test]
    public async Task Migrate_ThenRead_ReportsNoChanges()
    {
        await using var connection = CreateConnection();
        var target = new SchemaDefinition { VirtualTables = [ChunksFts()] };
        var comparer = new SqliteSchemaComparer();

        var diff = comparer.Compare(await ReadAsync(connection), target);
        var result = await new SqliteSchemaMigrator(connection.ConnectionString).MigrateAsync(diff);
        await Assert.That(result.Success).IsTrue();

        var secondDiff = comparer.Compare(await ReadAsync(connection), target);
        await Assert.That(secondDiff.HasChanges).IsFalse();

        // The table works: insert and search.
        await ExecuteAsync(connection, "INSERT INTO chunks_fts (text, headings, doc_set) VALUES ('running schema_diff', 'Intro', 'a');");
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM chunks_fts WHERE chunks_fts MATCH 'run'";
        await Assert.That((long)(await cmd.ExecuteScalarAsync())!).IsEqualTo(1L);
    }

    [Test]
    public async Task Migrate_RecreateOnChange_ReplacesTheTable()
    {
        await using var connection = CreateConnection();
        await ExecuteAsync(connection, ChunksFtsSql);

        var changed = ChunksFts("summary");
        changed.RecreateOnChange = true;
        var target = new SchemaDefinition { VirtualTables = [changed] };

        var diff = new SqliteSchemaComparer().Compare(await ReadAsync(connection), target);
        var result = await new SqliteSchemaMigrator(connection.ConnectionString).MigrateAsync(diff);
        await Assert.That(result.Success).IsTrue();

        var schema = await ReadAsync(connection);
        await Assert.That(schema.VirtualTables[0].Arguments).Contains("summary");
        await Assert.That(schema.Tables).IsEmpty();
    }

    [Test]
    public async Task Migrate_ConfigureConnection_RunsBeforeOperations()
    {
        await using var connection = CreateConnection();
        var diff = new SqliteSchemaComparer().Compare(new SchemaDefinition(), new SchemaDefinition { VirtualTables = [ChunksFts()] });
        SqliteConnection? configured = null;

        var migrator = new SqliteSchemaMigrator(connection.ConnectionString) { ConfigureConnection = p => configured = p };
        var result = await migrator.MigrateAsync(diff);

        await Assert.That(result.Success).IsTrue();
        await Assert.That(configured).IsNotNull();
    }

    // Validator

    [Test]
    public async Task Validate_VirtualTableOnly_IsValid()
    {
        var result = new SqliteSchemaValidator().Validate(new SchemaDefinition { VirtualTables = [ChunksFts()] });

        await Assert.That(result.IsValid).IsTrue();
        await Assert.That(result.Warnings).IsEmpty();
    }

    [Test]
    public async Task Validate_VirtualTableProblems_AreReported()
    {
        var schema = new SchemaDefinition
        {
            Tables = [new TableDefinition { Name = "docs", Columns = [new ColumnDefinition { Name = "id", Type = "INTEGER", IsPrimaryKey = true }] }],
            VirtualTables =
            [
                new VirtualTableDefinition { Name = "docs", Module = "fts5", Arguments = ["body"] },
                new VirtualTableDefinition { Name = "sqlite_fts", Module = "fts5", Arguments = ["body"] },
                new VirtualTableDefinition { Name = "no_module", Module = "" },
            ],
        };

        var result = new SqliteSchemaValidator().Validate(schema);

        await Assert.That(result.Errors).Count().IsEqualTo(3);
    }

    [Test]
    public async Task Validate_TableNamedLikeAShadowTable_Warns()
    {
        var schema = new SchemaDefinition
        {
            Tables = [new TableDefinition { Name = "chunks_fts_data", Columns = [new ColumnDefinition { Name = "id", Type = "INTEGER", IsPrimaryKey = true }] }],
            VirtualTables = [ChunksFts()],
        };

        var result = new SqliteSchemaValidator().Validate(schema);

        await Assert.That(result.IsValid).IsTrue();
        await Assert.That(result.Warnings).Count().IsEqualTo(1);
    }

    // Serialization

    [Test]
    public async Task Json_RoundTrip_KeepsVirtualTables()
    {
        var schema = new SchemaDefinition { VirtualTables = [ChunksFts()] };
        schema.VirtualTables[0].RecreateOnChange = true;

        var copy = SchemaSerializer.FromJson(SchemaSerializer.ToJson(schema))!;

        await Assert.That(copy.VirtualTables).Count().IsEqualTo(1);
        await Assert.That(copy.VirtualTables[0].Module).IsEqualTo("fts5");
        await Assert.That(copy.VirtualTables[0].Arguments).IsEquivalentTo(ChunksFts().Arguments);
        await Assert.That(copy.VirtualTables[0].RecreateOnChange).IsTrue();
    }
}
