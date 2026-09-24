#pragma warning disable IDE0130
namespace Tsabo.Data.Schema;
#pragma warning restore IDE0130

public static class ReferentialActionExtensions
{
    /// <summary>
    /// The SQL keyword(s) for the action, e.g. <c>SET NULL</c>. The same spelling is used by
    /// SQLite, PostgreSQL and SQL Server.
    /// </summary>
    public static string ToSql(this ReferentialAction action)
    {
        return action switch
        {
            ReferentialAction.Restrict => "RESTRICT",
            ReferentialAction.Cascade => "CASCADE",
            ReferentialAction.SetNull => "SET NULL",
            ReferentialAction.SetDefault => "SET DEFAULT",
            _ => "NO ACTION"
        };
    }

    /// <summary>
    /// The <c> ON DELETE ...</c> clause for a foreign key, or an empty string for
    /// <see cref="ReferentialAction.NoAction" /> (the default on every provider).
    /// </summary>
    public static string ToOnDeleteClause(this ReferentialAction action)
    {
        return action == ReferentialAction.NoAction
            ? string.Empty
            : $" ON DELETE {action.ToSql()}";
    }

    /// <summary>
    /// Parses a catalog rule such as <c>CASCADE</c>, <c>SET NULL</c>, <c>SET_NULL</c> or <c>NO ACTION</c>.
    /// Unrecognised values map to <see cref="ReferentialAction.NoAction" />.
    /// </summary>
    public static ReferentialAction ParseReferentialAction(string? value)
    {
        return value?.Trim().Replace('_', ' ').ToUpperInvariant() switch
        {
            "RESTRICT" => ReferentialAction.Restrict,
            "CASCADE" => ReferentialAction.Cascade,
            "SET NULL" => ReferentialAction.SetNull,
            "SET DEFAULT" => ReferentialAction.SetDefault,
            _ => ReferentialAction.NoAction
        };
    }
}
