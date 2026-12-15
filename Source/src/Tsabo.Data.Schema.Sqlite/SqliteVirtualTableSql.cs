using System.Text;

namespace Tsabo.Data.Schema.Sqlite;

/// <summary>
/// Reads and writes <c>CREATE VIRTUAL TABLE</c> statements. SQLite keeps the statement text as written
/// (minus <c>IF NOT EXISTS</c>), and module arguments can hold quotes within quotes and nested
/// parentheses, e.g. <c>tokenize = "porter unicode61 tokenchars '_.'"</c>, so this scans the text
/// rather than matching it with a regular expression.
/// </summary>
internal static class SqliteVirtualTableSql
{
    /// <summary>
    /// Parses a <c>CREATE VIRTUAL TABLE</c> statement into its module and arguments. Returns false when
    /// the text is not one.
    /// </summary>
    public static bool TryParse(string sql, out string module, out List<string> arguments)
    {
        module = string.Empty;
        arguments = [];

        var position = 0;

        if (!TryReadKeyword(sql, ref position, "CREATE") || !TryReadKeyword(sql, ref position, "VIRTUAL") || !TryReadKeyword(sql, ref position, "TABLE"))
            return false;

        var afterTable = position;
        if (!(TryReadKeyword(sql, ref position, "IF") && TryReadKeyword(sql, ref position, "NOT") && TryReadKeyword(sql, ref position, "EXISTS")))
            position = afterTable;

        // [schema.]name
        if (!TrySkipIdentifier(sql, ref position))
            return false;

        SkipWhitespace(sql, ref position);
        if (position < sql.Length && sql[position] == '.')
        {
            position++;
            if (!TrySkipIdentifier(sql, ref position))
                return false;
        }

        if (!TryReadKeyword(sql, ref position, "USING"))
            return false;

        SkipWhitespace(sql, ref position);
        var moduleStart = position;
        if (!TrySkipIdentifier(sql, ref position))
            return false;

        module = Unquote(sql[moduleStart..position]);

        SkipWhitespace(sql, ref position);
        if (position >= sql.Length || sql[position] == ';')
            return true;

        if (sql[position] != '(')
            return false;

        position++;
        var argumentStart = position;
        var depth = 0;

        while (position < sql.Length)
        {
            var ch = sql[position];

            if (ch is '\'' or '"' or '`' or '[')
            {
                if (!TrySkipQuoted(sql, ref position))
                    return false;

                continue;
            }

            if (ch == '(')
                depth++;
            else if (ch == ')' && depth > 0)
                depth--;
            else if ((ch == ',' && depth == 0) || ch == ')')
            {
                var argument = sql[argumentStart..position].Trim();
                if (argument.Length > 0 || ch == ',')
                    arguments.Add(argument);

                if (ch == ')')
                    return true;

                argumentStart = position + 1;
            }

            position++;
        }

        // Unbalanced parentheses.
        return false;
    }

    /// <summary>
    /// Generates <c>CREATE VIRTUAL TABLE IF NOT EXISTS</c> for a definition.
    /// </summary>
    public static string GenerateCreate(VirtualTableDefinition table)
    {
        var arguments = table.Arguments.Count == 0
            ? string.Empty
            : $"({string.Join(", ", table.Arguments.Select(p => p.Trim()))})";

        return $"CREATE VIRTUAL TABLE IF NOT EXISTS \"{table.Name}\" USING {table.Module}{arguments};";
    }

    /// <summary>
    /// True when two definitions use the same module (case-insensitive) and the same arguments after
    /// <see cref="NormalizeArgument" />. The name and <see cref="VirtualTableDefinition.RecreateOnChange" />
    /// are not compared.
    /// </summary>
    public static bool AreEquivalent(VirtualTableDefinition left, VirtualTableDefinition right)
    {
        return string.Equals(left.Module, right.Module, StringComparison.OrdinalIgnoreCase)
               && left.Arguments.Select(NormalizeArgument).SequenceEqual(right.Arguments.Select(NormalizeArgument), StringComparer.Ordinal);
    }

    /// <summary>
    /// Collapses whitespace outside quoted text to a single space, and drops it entirely next to
    /// <c>=</c>, <c>(</c>, <c>)</c> and <c>,</c>. Quoted text and letter case are kept as written, since a
    /// tokenizer option such as <c>tokenchars</c> is case-sensitive.
    /// </summary>
    public static string NormalizeArgument(string argument)
    {
        var builder = new StringBuilder(argument.Length);
        var pendingSpace = false;
        var position = 0;
        var text = argument.Trim();

        while (position < text.Length)
        {
            var ch = text[position];

            if (char.IsWhiteSpace(ch))
            {
                pendingSpace = true;
                position++;

                continue;
            }

            var isPunctuation = ch is '=' or '(' or ')' or ',';

            if (pendingSpace && !isPunctuation && builder.Length > 0 && builder[^1] is not ('=' or '(' or ')' or ','))
                builder.Append(' ');

            pendingSpace = false;

            if (ch is '\'' or '"' or '`' or '[')
            {
                var start = position;
                if (!TrySkipQuoted(text, ref position))
                {
                    builder.Append(text, start, text.Length - start);

                    break;
                }

                builder.Append(text, start, position - start);

                continue;
            }

            builder.Append(ch);
            position++;
        }

        return builder.ToString();
    }

    private static bool TryReadKeyword(string sql, ref int position, string keyword)
    {
        SkipWhitespace(sql, ref position);

        if (position + keyword.Length > sql.Length || string.Compare(sql, position, keyword, 0, keyword.Length, StringComparison.OrdinalIgnoreCase) != 0)
            return false;

        var end = position + keyword.Length;
        if (end < sql.Length && IsIdentifierChar(sql[end]))
            return false;

        position = end;

        return true;
    }

    private static bool TrySkipIdentifier(string sql, ref int position)
    {
        SkipWhitespace(sql, ref position);

        if (position >= sql.Length)
            return false;

        if (sql[position] is '\'' or '"' or '`' or '[')
            return TrySkipQuoted(sql, ref position);

        var start = position;
        while (position < sql.Length && IsIdentifierChar(sql[position]))
            position++;

        return position > start;
    }

    /// <summary>
    /// Advances past a quoted token starting at <paramref name="position" />. A doubled closing quote is an
    /// escaped quote; <c>[...]</c> has no escape.
    /// </summary>
    private static bool TrySkipQuoted(string text, ref int position)
    {
        var close = text[position] == '['
            ? ']'
            : text[position];

        position++;

        while (position < text.Length)
        {
            if (text[position] == close)
            {
                if (close != ']' && position + 1 < text.Length && text[position + 1] == close)
                {
                    position += 2;

                    continue;
                }

                position++;

                return true;
            }

            position++;
        }

        return false;
    }

    private static string Unquote(string identifier)
    {
        if (identifier.Length >= 2 && identifier[0] is '\'' or '"' or '`' or '[')
            return identifier[1..^1];

        return identifier;
    }

    private static void SkipWhitespace(string sql, ref int position)
    {
        while (position < sql.Length && char.IsWhiteSpace(sql[position]))
            position++;
    }

    private static bool IsIdentifierChar(char ch)
    {
        return char.IsLetterOrDigit(ch) || ch == '_' || ch == '$' || ch > 127;
    }
}
