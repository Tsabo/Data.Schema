namespace Tsabo.Data.Schema;

/// <summary>
/// A SQLite virtual table: <c>CREATE VIRTUAL TABLE name USING module(arguments)</c>, such as an FTS5
/// full-text index, an R*Tree or a sqlite-vec <c>vec0</c> table. Other providers ignore these.
/// </summary>
/// <remarks>
/// Each module has its own argument grammar, so the arguments are kept as the text written between
/// the parentheses, split on top-level commas. They are compared after whitespace is normalised.
/// SQLite creates and drops the module's shadow tables (for FTS5, <c>name_data</c>, <c>name_idx</c>
/// and so on) itself; they are not part of the model.
/// </remarks>
public class VirtualTableDefinition
{
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// The module name, e.g. <c>fts5</c>, <c>rtree</c> or <c>vec0</c>. A module that is not compiled into
    /// SQLite has to be loaded on the migrator's connection; see <c>SqliteSchemaMigrator.ConfigureConnection</c>.
    /// </summary>
    public string Module { get; set; } = string.Empty;

    /// <summary>
    /// The module arguments in order, e.g. <c>["text", "doc_set UNINDEXED", "tokenize = 'porter'"]</c>.
    /// </summary>
    public List<string> Arguments { get; set; } = [];

    /// <summary>
    /// A virtual table cannot be altered. When its module or arguments change, the comparer only warns,
    /// unless this is set, in which case it drops and recreates the table. That loses any data the table
    /// stores itself (a plain FTS5 table keeps its own copy of the text); an external-content or
    /// contentless FTS5 table only needs a <c>'rebuild'</c> afterwards. Only read from the target schema.
    /// </summary>
    public bool RecreateOnChange { get; set; }
}
