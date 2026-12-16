namespace Tsabo.Data.Schema;

public class SchemaDefinition
{
    public List<TableDefinition> Tables { get; set; } = [];

    /// <summary>
    /// SQLite virtual tables. Ignored by the PostgreSQL and SQL Server providers.
    /// </summary>
    public List<VirtualTableDefinition> VirtualTables { get; set; } = [];
}
