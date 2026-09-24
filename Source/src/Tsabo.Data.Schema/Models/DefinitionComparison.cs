namespace Tsabo.Data.Schema;

/// <summary>
/// Provider-neutral equivalence checks used by the schema comparers.
/// </summary>
public static class DefinitionComparison
{
    /// <summary>
    /// True when two indexes have the same key columns (in order), uniqueness and filter.
    /// The name is not compared.
    /// </summary>
    public static bool IndexesEquivalent(IndexDefinition left, IndexDefinition right)
    {
        return left.IsUnique == right.IsUnique
               && left.Columns.SequenceEqual(right.Columns, StringComparer.OrdinalIgnoreCase)
               && SqlExpression.AreEquivalent(left.Filter, right.Filter);
    }

    /// <summary>
    /// True when two foreign keys reference the same column pair. The name and
    /// <see cref="ForeignKeyDefinition.OnDelete" /> are not compared.
    /// </summary>
    public static bool ForeignKeysReferenceSame(ForeignKeyDefinition left, ForeignKeyDefinition right)
    {
        return string.Equals(left.Column, right.Column, StringComparison.OrdinalIgnoreCase)
               && string.Equals(left.ReferencedTable, right.ReferencedTable, StringComparison.OrdinalIgnoreCase)
               && string.Equals(left.ReferencedColumn, right.ReferencedColumn, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Builds a name-keyed lookup that tolerates duplicate names (a composite foreign key is read
    /// back as one definition per column, all sharing the constraint name). The first entry wins.
    /// </summary>
    public static Dictionary<string, T> ByName<T>(IEnumerable<T> items, Func<T, string> name)
    {
        var map = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
            map.TryAdd(name(item), item);

        return map;
    }
}
