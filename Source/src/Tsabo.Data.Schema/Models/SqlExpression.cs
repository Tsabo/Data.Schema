using System.Text;
using System.Text.RegularExpressions;

namespace Tsabo.Data.Schema;

/// <summary>
/// Helpers for comparing SQL expression text (index filters) that a database may have rewritten.
/// PostgreSQL, for example, stores <c>"Name" IS NULL</c> as <c>("Name" IS NULL)</c>, and SQL Server
/// as <c>([Name] IS NULL)</c>.
/// </summary>
/// <remarks>
/// The comparison is textual. Quoting, whitespace, letter case, outer parentheses and PostgreSQL
/// <c>::type</c> casts are ignored, but inner parentheses are significant. Write a compound
/// predicate with each operand parenthesised, the way PostgreSQL deparses it, e.g.
/// <c>("DeletedAt" IS NULL) AND ("Name" &lt;&gt; '')</c>; otherwise it is recreated on every run.
/// </remarks>
public static partial class SqlExpression
{
    /// <summary>
    /// Normalises an expression for comparison: identifier quoting (<c>"</c>, <c>[</c>, <c>]</c>,
    /// <c>`</c>) and <c>::type</c> casts are removed, whitespace is collapsed, redundant outer
    /// parentheses are stripped and the result is upper-cased. Empty or whitespace input normalises
    /// to an empty string.
    /// </summary>
    public static string Normalize(string? expression)
    {
        if (string.IsNullOrWhiteSpace(expression))
            return string.Empty;

        var builder = new StringBuilder(expression.Length);
        var previousWasSpace = false;

        foreach (var ch in expression)
        {
            if (ch is '"' or '[' or ']' or '`')
                continue;

            if (char.IsWhiteSpace(ch))
            {
                if (!previousWasSpace && builder.Length > 0)
                    builder.Append(' ');

                previousWasSpace = true;

                continue;
            }

            builder.Append(char.ToUpperInvariant(ch));
            previousWasSpace = false;
        }

        // Spacing just inside parentheses is insignificant: "( a )" and "(a)" compare equal.
        var text = CastRegex()
            .Replace(builder.ToString(), string.Empty)
            .Replace("( ", "(", StringComparison.Ordinal)
            .Replace(" )", ")", StringComparison.Ordinal)
            .Trim()
            .TrimEnd(';')
            .Trim();

        while (HasRedundantOuterParentheses(text))
            text = text[1..^1].Trim();

        return text;
    }

    /// <summary>
    /// True when both expressions are equivalent after <see cref="Normalize" />.
    /// </summary>
    public static bool AreEquivalent(string? left, string? right)
    {
        return string.Equals(Normalize(left), Normalize(right), StringComparison.Ordinal);
    }

    // A PostgreSQL cast as it appears after upper-casing, e.g. "::TEXT", "::CHARACTER VARYING",
    // "::TIMESTAMP WITH TIME ZONE", "::INT4[]".
    [GeneratedRegex(@"::\s*[A-Z_][A-Z0-9_]*(\s+VARYING|\s+PRECISION|\s+WITH(OUT)?\s+TIME\s+ZONE)?(\[\])?")]
    private static partial Regex CastRegex();

    private static bool HasRedundantOuterParentheses(string text)
    {
        if (text.Length < 2 || text[0] != '(' || text[^1] != ')')
            return false;

        var depth = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '(')
                depth++;
            else if (text[i] == ')')
                depth--;

            // The opening parenthesis closes before the end, e.g. "(a) AND (b)".
            if (depth == 0 && i < text.Length - 1)
                return false;
        }

        return depth == 0;
    }
}
