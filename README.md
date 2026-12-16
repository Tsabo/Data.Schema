# Tsabo.Data.Schema

[![CI](https://github.com/Tsabo/Tsabo.Data.Schema/actions/workflows/ci.yml/badge.svg)](https://github.com/Tsabo/Tsabo.Data.Schema/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/v/Tsabo.Data.Schema.svg)](https://www.nuget.org/packages/Tsabo.Data.Schema)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

Schema-first database management for .NET — define what your schema should look like, apply the diff.

## The Problem

While building [ClipMate](https://github.com/Tsabo/ClipMate), a SQLite-backed desktop application, I kept running into the same friction: Entity Framework Migrations are a great fit for server-side apps with a DBA and a deployment pipeline, but they're the wrong tool when your end user *is* the database.

EF migrations require you to track every incremental change in version-stamped files, ship those files with your app, and trust that the migration history table on the user's machine lines up with yours. When it doesn't, you're debugging `table "X" already exists` in a stranger's `AppData` folder.

What I actually wanted was simpler: **describe the schema you need, compare it to what's there, apply only the difference**. No migration history. No version stamps. Just a diff and a set of SQL statements.

## Why Not EF Migrations?

Traditional migration systems are stateful.

They require:

- Tracking migration history
- Shipping migration files
- Preserving migration ordering
- Ensuring migration state matches deployment state

Tsabo.Data.Schema is schema-first instead.

You define the desired schema, compare it against the database, and apply the difference.

No migration history table.
No version numbers.
No dependency on prior migration scripts.

## How It Works

1. **Define** a `SchemaDefinition` — either by hand, from JSON, or by reading it from an EF Core `DbContext` model.
2. **Read** the live schema from the database.
3. **Compare** to produce a `SchemaDiff` (a list of `MigrationOperation`s).
4. **Migrate** — execute the diff inside a transaction, with optional dry-run and before/after hooks.

```csharp
// 1. Define your target schema
var target = new SchemaDefinition
{
    Tables =
    [
        new TableDefinition
        {
            Name = "Notes",
            Columns =
            [
                new ColumnDefinition { Name = "Id",      Type = "INTEGER", IsPrimaryKey = true, IsAutoIncrement = true },
                new ColumnDefinition { Name = "Content",  Type = "TEXT",    IsNullable = false },
                new ColumnDefinition { Name = "CreatedAt", Type = "DATETIME", IsNullable = false },
            ],
        },
    ],
};

var connectionString = "Data Source=myapp.db";

// 2. Read the live schema
var reader   = new SqliteSchemaReader(connectionString);
var current  = await reader.ReadAsync();

// 3. Diff
var comparer = new SqliteSchemaComparer();
var diff     = comparer.Compare(current, target);

// 4. Apply
if (diff.HasChanges)
{
    var migrator = new SqliteSchemaMigrator(connectionString);
    var result   = await migrator.MigrateAsync(diff);

    if (!result.Success)
        throw result.Error!;

    foreach (var warning in result.Warnings)
        Console.WriteLine($"[warn] {warning}");
}
```

## Requirements

- .NET 10.
- SQLite 3.37 or newer. The SQLite bundled with `Microsoft.Data.Sqlite` meets this; a system SQLite may not.
- SQL Server 2016 or newer (the generated SQL uses `DROP CONSTRAINT IF EXISTS`).

## Packages

| Package | Description |
|---|---|
| `Tsabo.Data.Schema` | Core abstractions and models — no external dependencies |
| `Tsabo.Data.Schema.Sqlite` | SQLite provider (reader, comparer, migrator, validator) |
| `Tsabo.Data.Schema.SqlServer` | SQL Server provider |
| `Tsabo.Data.Schema.Postgres` | PostgreSQL provider |
| `Tsabo.Data.Schema.EntityFrameworkCore` | Read a `SchemaDefinition` from any EF Core `DbContext` |

Install only what you need — each provider package pulls in only its own driver.

Every package is trim- and Native AOT-compatible. [`samples/Tsabo.Data.Schema.AotSample`](Source/samples/Tsabo.Data.Schema.AotSample) is published with Native AOT in CI to prove it.

## Options

`SchemaOptions` is read by the reader, the comparer and the migrator, so pass the same instance to all three:

```csharp
var options = new SchemaOptions
{
    DryRun         = true,               // preview SQL without executing
    IgnoredTables  = ["__EFMigrationsHistory"],
    IgnoredColumns = ["RowVersion"],
    CacheSchema    = true,               // cache the live read (default: true)
};

var current = await new SqliteSchemaReader(connectionString, options).ReadAsync();
var diff    = new SqliteSchemaComparer().Compare(current, target, options);
var result  = await new SqliteSchemaMigrator(connectionString).MigrateAsync(diff, options);

foreach (var op in result.Operations)
    Console.WriteLine(op.Sql);
```

- `IgnoredTables` and `IgnoredColumns` match by name, ignoring case. A column name is ignored in every table. The reader leaves ignored tables and columns out, and the comparer still lists operations for them but marks them `IsIgnored`, so the migrator skips them and `SchemaDiff.HasChanges` doesn't count them.
- `DryRun` returns the operations and warnings without opening a connection or running any hooks.
- With `CacheSchema`, a reader returns its first result on every later `ReadAsync`. To re-read after migrating, use a new reader or turn caching off.

## Hooks

```csharp
public class BackupHook : IMigrationHook
{
    public async Task BeforeAsync(MigrationContext ctx, CancellationToken ct)
        => await CreateBackupAsync(ct);

    public Task AfterAsync(MigrationContext ctx, CancellationToken ct)
        => Task.CompletedTask;
}

var migrator = new SqliteSchemaMigrator(connectionString, [new BackupHook()]);
```

`BeforeAsync` runs before the connection and transaction are opened. `AfterAsync` runs only after the transaction commits. If an operation fails, the transaction is rolled back, `AfterAsync` is skipped, and the result's `Operations` lists only the operations that had completed before the failure. Hooks don't run on a dry run.

## JSON

A `SchemaDefinition` can be saved and loaded as JSON, for example to ship the target schema with your app or to snapshot a live database:

```csharp
await SchemaSerializer.ExportToFileAsync(current, "schema.json");
var target = await SchemaSerializer.ImportFromFileAsync("schema.json");

string json = SchemaSerializer.ToJson(target);
var copy    = SchemaSerializer.FromJson(json);
```

Property names are camelCase and enums are written as strings. Serialization uses a source-generated context, so it works under trimming and Native AOT.

## Keys, Indexes and Relationships

```csharp
new TableDefinition
{
    Name = "CardholderAccessLevel",
    Columns =
    [
        // More than one IsPrimaryKey column produces a table-level PRIMARY KEY (a, b),
        // in column declaration order.
        new ColumnDefinition { Name = "CardholderId",  Type = "TEXT", IsPrimaryKey = true },
        new ColumnDefinition { Name = "AccessLevelId", Type = "TEXT", IsPrimaryKey = true },
        new ColumnDefinition { Name = "ScheduleId",    Type = "TEXT", IsNullable = true },
    ],
    Indexes =
    [
        // Filter is the predicate of a partial index, written without WHERE.
        new IndexDefinition { Name = "IX_CAL_Schedule", Columns = ["ScheduleId"], Filter = "\"ScheduleId\" IS NOT NULL" },
    ],
    ForeignKeys =
    [
        new ForeignKeyDefinition { Name = "FK_CAL_Cardholder", Column = "CardholderId", ReferencedTable = "Cardholder", ReferencedColumn = "Id", OnDelete = ReferentialAction.Cascade },
        new ForeignKeyDefinition { Name = "FK_CAL_Schedule",   Column = "ScheduleId",   ReferencedTable = "Schedule",   ReferencedColumn = "Id", OnDelete = ReferentialAction.SetNull },
    ],
}
```

- `IsAutoIncrement` on a primary key column becomes `AUTOINCREMENT` on an SQLite `INTEGER PRIMARY KEY`, `SERIAL`/`BIGSERIAL`/`SMALLSERIAL` on PostgreSQL, and `IDENTITY(1,1)` on SQL Server.
- A `NOT NULL` column added to an existing table needs a default for the existing rows. Without a `DefaultValue`, one is chosen from the type: `0` for numbers, `''` for text, and on PostgreSQL and SQL Server the current time for dates and a new UUID for UUID columns.
- `OnDelete` accepts `NoAction` (the default), `Restrict`, `Cascade`, `SetNull` and `SetDefault`. The validators reject `SetNull` on a non-nullable column.
- An index whose columns, uniqueness or filter change is dropped and recreated. A foreign key whose referenced column or `OnDelete` changes is dropped and re-added (SQLite cannot do this; see Limitations).
- Filters are compared as text after removing identifier quotes, whitespace differences, letter case, outer parentheses and PostgreSQL `::type` casts. Inner parentheses matter, so write a compound predicate the way PostgreSQL stores it, with each operand parenthesised: `("DeletedAt" IS NULL) AND ("Name" <> '')`. Otherwise the index is recreated on every run.
- SQLite does not store foreign key names. The reader recovers them from `CONSTRAINT name` in the `CREATE TABLE` text, and the SQLite comparer matches foreign keys by column and referenced column rather than by name.

## SQLite Virtual Tables

Virtual tables such as FTS5 full-text indexes live in `SchemaDefinition.VirtualTables`. Each module has its own argument grammar, so arguments are kept as the text you would write between the parentheses:

```csharp
// CREATE VIRTUAL TABLE chunks_fts USING fts5(
//     text, headings, doc_set UNINDEXED, tokenize = "porter unicode61 tokenchars '_.'")
var target = new SchemaDefinition
{
    VirtualTables =
    [
        new VirtualTableDefinition
        {
            Name      = "chunks_fts",
            Module    = "fts5",
            Arguments = ["text", "headings", "doc_set UNINDEXED", "tokenize = \"porter unicode61 tokenchars '_.'\""],
        },
    ],
};
```

- The reader parses each table's module and arguments from its stored `CREATE VIRTUAL TABLE` text, so it does not need the module loaded. The module's shadow tables (`chunks_fts_data`, `chunks_fts_idx`, ...) are not part of the model, and SQLite creates and drops them itself.
- Missing virtual tables are created after ordinary tables, so an external-content FTS5 table can name its content table.
- Arguments are compared after whitespace is normalised; quoted text and letter case are significant.
- A virtual table cannot be altered. When its module or arguments change, the comparer warns and skips it. Set `RecreateOnChange = true` to drop and recreate it instead. That loses any data the table stores itself, which includes a plain FTS5 table like the one above. An external-content or contentless FTS5 table only needs `INSERT INTO chunks_fts(chunks_fts) VALUES ('rebuild')` afterwards.
- FTS5 and R*Tree need no setup: they are built into the SQLite that Microsoft.Data.Sqlite bundles.
- EF Core has no notion of a virtual table. If an entity maps onto one, exclude it from the EF-derived schema and add a `VirtualTableDefinition` by hand. The PostgreSQL and SQL Server providers ignore `VirtualTables`, and their validators warn when the list is not empty.

### Modules that are not built in (optional)

Only a module that isn't built in, such as sqlite-vec's `vec0`, has to be loaded, and only on the migrator's connection, since the migrator opens its own. The reader never needs it. The module's native library must ship with your application.

```csharp
// Only for modules that are not built in, e.g. sqlite-vec. Not needed for FTS5.
var migrator = new SqliteSchemaMigrator(connectionString)
{
    ConfigureConnection = connection => connection.LoadExtension("vec0"),
};
```

## Validation

Validate a target schema before comparing it:

```csharp
var validator = new SqliteSchemaValidator();
var result    = validator.Validate(target);

if (!result.IsValid)
    foreach (var error in result.Errors)
        Console.WriteLine(error);
```

Each provider's validator reports:

- duplicate table, column or index names;
- names that aren't plain identifiers (letters, digits and `_` only);
- tables without a primary key;
- column types the provider doesn't recognise (the check uses the base type, so `VARCHAR(50)` is fine);
- foreign keys that point at a missing table or column, are `SetNull` on a non-nullable column, or reference their own table.

The SQLite validator also rejects circular foreign keys between tables and names that start with the reserved `sqlite_` prefix.

## Reading from EF Core

If you already have a `DbContext`, you can derive the target schema from it instead of defining it by hand:

```csharp
var reader = new EFCoreSchemaReader(dbContext);
var target = await reader.ReadAsync();
```

This reads EF Core's relational model, so the column types it returns are whatever the configured provider actually uses — no manual type mapping required. Owned types that share their owner's table or are stored as a JSON column are read correctly, as one table. Tables marked with `ExcludeFromMigrations()` are skipped. A composite foreign key comes back as one `ForeignKeyDefinition` per column, all with the constraint's name.

## Limitations

- **SQLite does not support `ALTER COLUMN`** — type changes are flagged as warnings and skipped. A table rebuild is required; this library does not perform it automatically.
- Column changes are detected from the type alone, plus nullability on PostgreSQL. PostgreSQL and SQL Server alter the column in place. Changes to a column's default, and nullability changes on SQLite and SQL Server, are not detected.
- Only ordinary tables are read; views are ignored.
- Schema reading is scoped to the `dbo` schema (SQL Server) and `public` schema (PostgreSQL). Multi-schema support is not currently planned.
- **SQLite cannot add or change a foreign key on an existing table.** A new foreign key, or a changed `OnDelete`, is flagged as a warning and skipped; foreign keys take effect when the table is created.
- Tables and columns missing from the target are left in place; `DROP TABLE` and `DROP COLUMN` are never generated, except to recreate a virtual table that has `RecreateOnChange` set. Indexes and foreign keys are only dropped when they are recreated with a new definition.
- Foreign keys are single-column: `ForeignKeyDefinition` has one `Column` and one `ReferencedColumn`.
- Self-referencing foreign keys are not supported, and SQLite also rejects circular references between tables.

## License

MIT — see [LICENSE](LICENSE).
