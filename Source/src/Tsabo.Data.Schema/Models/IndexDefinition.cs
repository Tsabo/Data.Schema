namespace Tsabo.Data.Schema;

public class IndexDefinition
{
    public string Name { get; set; } = string.Empty;

    public List<string> Columns { get; set; } = [];

    public bool IsUnique { get; set; }

    /// <summary>
    /// Optional predicate for a filtered (partial) index, written without the <c>WHERE</c> keyword,
    /// e.g. <c>"DeletedAt" IS NULL</c>. Compared after <see cref="SqlExpression.Normalize" />.
    /// </summary>
    public string? Filter { get; set; }
}
