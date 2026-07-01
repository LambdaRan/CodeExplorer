namespace CodeExplorer.Internal;

using System.Runtime.CompilerServices;

/// <summary>
/// Shared FTS5/LIKE search pattern utilities used by both
/// <see cref="Storage.QueryBuilder"/> and <see cref="Mcp.CodeExploreNodeTool"/>.
/// Eliminates code duplication between the two search implementations.
/// </summary>
internal static class SearchPatternHelper
{
    /// <summary>
    /// Escape LIKE wildcard characters (<c>%</c>, <c>_</c>) with backslash.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static string EscapeLike(string input)
    {
        return input
            .Replace("%", "\\%")
            .Replace("_", "\\_");
    }

    /// <summary>
    /// Escape FTS5 special characters by stripping them.
    /// Used for prefix-match FTS5 queries where the query text
    /// is wrapped in double quotes.
    /// </summary>
    public static string StripFts5SpecialChars(string input)
    {
        Span<char> buf = stackalloc char[128];
        var sb = new ValueStringBuilder(buf);
        foreach (var ch in input)
        {
            if (ch is '*' or '"' or '+' or '-' or '^' or '(' or ')' or '{' or '}' or '[' or ']' or '~')
                continue;
            sb.Append(ch);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Build one or more LIKE patterns from a user query, with camelCase awareness.
    ///
    /// Always includes a plain "%substring%" pattern.
    /// For queries containing uppercase letters, additional patterns are added:
    /// <list type="bullet">
    ///   <item>CamelCase boundary expansion: "signIn" → "%sign%In%"</item>
    ///   <item>All-uppercase abbreviation expansion: "SC" → "%S%C%"</item>
    /// </list>
    /// </summary>
    /// <param name="escapedQuery">The LIKE-escaped user query string.</param>
    /// <returns>A list of LIKE patterns to OR together.</returns>
    public static List<string> BuildCamelCaseLikePatterns(string escapedQuery)
    {
        var patterns = new List<string> { $"%{escapedQuery}%" };

        if (!escapedQuery.Any(char.IsUpper))
            return patterns;

        // CamelCase-aware: insert % at lowercase→uppercase boundaries.
        Span<char> camelBuf = stackalloc char[escapedQuery.Length * 2 + 2];
        var camelSb = new ValueStringBuilder(camelBuf);
        camelSb.Append('%');
        for (int i = 0; i < escapedQuery.Length; i++)
        {
            if (i > 0 && char.IsUpper(escapedQuery[i]) && char.IsLower(escapedQuery[i - 1]))
                camelSb.Append('%');
            camelSb.Append(escapedQuery[i]);
        }
        camelSb.Append('%');
        string camelPattern = camelSb.ToString();
        if (camelPattern != patterns[0])
            patterns.Add(camelPattern);

        // Abbreviation: all-uppercase (2+ chars) → insert % between each char.
        if (escapedQuery.All(char.IsUpper) && escapedQuery.Length >= 2)
        {
            Span<char> abbrBuf = stackalloc char[escapedQuery.Length * 2 + 2];
            var abbrSb = new ValueStringBuilder(abbrBuf);
            abbrSb.Append('%');
            foreach (char c in escapedQuery)
            {
                abbrSb.Append(c);
                abbrSb.Append('%');
            }
            patterns.Add(abbrSb.ToString());
        }

        return patterns;
    }
}
