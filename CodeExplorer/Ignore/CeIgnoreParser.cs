namespace CodeExplorer.Ignore;

using System.Buffers;
using CommunityToolkit.HighPerformance;

/// <summary>
/// 解析具有完整 gitignore 语义的 <c>.ceignore</c> 文件。
///
/// <para>功能：</para>
/// <list type="bullet">
///   <item>以 <c>#</c> 开头的行注释和空行会被忽略。</item>
///   <item><c>!</c> 取反会覆盖之前的忽略规则。</item>
///   <item>尾部 <c>/</c> 将规则限定为仅匹配目录。</item>
///   <item><c>*</c> 匹配任意单个路径段，<c>**</c> 匹配零个或多个目录，
///       <c>?</c> 匹配单个非斜杠字符。</item>
///   <item>规则相对于 <c>.ceignore</c> 文件所在位置。</item>
///   <item>以 <c>/</c> 开头的规则锚定在忽略文件所在目录；
///       否则匹配任意深度。</item>
///   <item>支持多层级 <c>.ceignore</c> 叠加——每个目录都可以贡献
///       应用于其下级的规则。</item>
/// </list>
///
/// 内置默认忽略规则始终生效，无需在 <c>.ceignore</c> 文件中显式声明。
/// </summary>
public sealed class CeIgnoreParser
{
    // ------------------------------------------------------------------
    // 始终排除的内置目录。
    // ------------------------------------------------------------------
    private static readonly string[] BuiltinIgnores =
    {
        "node_modules/",
        "bin/",
        "obj/",
        "dist/",
        "build/",
        "out/",
        "target/",
        ".git/",
        ".svn/",
        ".hg/",
        "__pycache__/",
        ".pytest_cache/",
        ".venv/",
        "venv/",
        ".tox/",
        ".next/",
        ".nuxt/",
        ".output/",
        "packages/",
        "vendor/",
        ".codeexplorer/"
    };

    // ------------------------------------------------------------------
    // 内部类型
    // ------------------------------------------------------------------

    private sealed record PatternEntry(string Pattern, bool Negated, bool DirectoryOnly);

    private sealed class RuleSet
    {
        public List<PatternEntry> Patterns { get; } = new();
    }

    private readonly string _rootDir;
    private readonly Dictionary<string, RuleSet> _ruleSets = new();

    // ------------------------------------------------------------------
    // 公开 API
    // ------------------------------------------------------------------

    /// <summary>
    /// 始终会被忽略的内置目录规则集合，
    /// 无论 <c>.ceignore</c> 内容如何。
    /// </summary>
    public static IReadOnlyList<string> DefaultIgnores => BuiltinIgnores;

    /// <summary>
    /// 创建限定在 <paramref name="rootDir"/>（包含顶级 <c>.ceignore</c> 的目录）
    /// 范围内的新解析器。
    /// </summary>
    public CeIgnoreParser(string rootDir)
    {
        _rootDir = Path.GetFullPath(rootDir);
        AddBuiltinRules();
    }

    /// <summary>
    /// 加载并解析给定路径的 <c>.ceignore</c> 文件。
    /// 文件的相对目录决定了其规则的作用范围。
    /// </summary>
    public void Load(string ceignorePath)
    {
        if (!File.Exists(ceignorePath))
            return;

        var dir = Path.GetDirectoryName(Path.GetFullPath(ceignorePath)) ?? _rootDir;
        var relativeScope = GetRelativeScope(dir);

        if (!_ruleSets.TryGetValue(relativeScope, out var ruleSet))
        {
            ruleSet = new RuleSet();
            _ruleSets[relativeScope] = ruleSet;
        }

        foreach (var line in File.ReadLines(ceignorePath))
        {
            var pattern = line.AsSpan().Trim();

            // 跳过空行和注释。
            if (pattern.IsEmpty || pattern[0] == '#')
                continue;

            var negated = false;
            if (pattern[0] == '!')
            {
                negated = true;
                pattern = pattern[1..];
                if (pattern.IsEmpty)
                    continue;
            }

            // 去除尾部空白（gitignore 会忽略它）。
            pattern = pattern.TrimEnd();

            var directoryOnly = false;
            if (pattern[^1] == '/')
            {
                directoryOnly = true;
                pattern = pattern[..^1];
            }

            // 将反斜杠统一规范化为正斜杠。
            var norm = NormalisePattern(pattern);

            ruleSet.Patterns.Add(new PatternEntry(norm, negated, directoryOnly));
        }
    }

    /// <summary>
    /// 判断给定的相对 <paramref name="path"/>（使用正斜杠分隔符）
    /// 是否应当被忽略。
    /// </summary>
    public bool IsIgnored(string relativePath, bool isDirectory)
    {
        // 从最具体到最不具体的顺序遍历作用域。
        var scopes = GetMatchingScopes(relativePath);
        scopes.Reverse(); // 最具体的优先

        var ignored = false;

        foreach (var scope in scopes)
        {
            if (!_ruleSets.TryGetValue(scope, out var ruleSet))
                continue;

            foreach (var entry in ruleSet.Patterns)
            {
                if (entry.DirectoryOnly && !isDirectory)
                    continue;

                if (MatchPattern(entry.Pattern, relativePath, scope, isDirectory))
                {
                    ignored = !entry.Negated;
                }
            }
        }

        return ignored;
    }

    /// <summary>
    /// 返回在执行 <c>codeexplorer init</c> 时写入的默认 .ceignore 内容。
    /// </summary>
    public static string DefaultContent()
    {
        return
            "# CodeExplorer ignore file — follows .gitignore syntax\n" +
            "# https://git-scm.com/docs/gitignore\n\n" +
            "# Built-in ignores (always active - listed here for visibility):\n" +
            "#   node_modules/, bin/, obj/, dist/, build/, out/, target/,\n" +
            "#   .git/, .svn/, .hg/, __pycache__/, .pytest_cache/,\n" +
            "#   .venv/, venv/, .tox/, .next/, .nuxt/, .output/, packages/,\n" +
            "#   vendor/, .codeexplorer/\n" +
            "#\n" +
            "# Add custom ignores below:\n\n";
    }

    // ------------------------------------------------------------------
    // 辅助方法
    // ------------------------------------------------------------------

    private void AddBuiltinRules()
    {
        var rootScope = string.Empty;

        if (!_ruleSets.TryGetValue(rootScope, out var ruleSet))
        {
            ruleSet = new RuleSet();
            _ruleSets[rootScope] = ruleSet;
        }

        foreach (var pattern in BuiltinIgnores)
        {
            ruleSet.Patterns.Add(
                new PatternEntry(pattern.TrimEnd('/'), Negated: false, DirectoryOnly: true));
        }
    }

    private string GetRelativeScope(string dir)
    {
        if (!dir.StartsWith(_rootDir, StringComparison.OrdinalIgnoreCase))
            return string.Empty;

        var rel = dir[_rootDir.Length..].TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return rel.Replace('\\', '/');
    }

    private List<string> GetMatchingScopes(string relativePath)
    {
        var scopes = new List<string> { string.Empty }; // 根作用域始终适用

        var segments = relativePath.Split('/');
        var accum = "";
        for (var i = 0; i < segments.Length - 1; i++)
        {
            accum = accum.Length == 0 ? segments[i] : $"{accum}/{segments[i]}";
            scopes.Add(accum);
        }

        return scopes;
    }

    private static string NormalisePattern(ReadOnlySpan<char> pattern)
    {
        // 替换反斜杠，折叠冗余斜杠。
        Span<char> buf = stackalloc char[pattern.Length];
        var w = 0;
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '\\')
                c = '/';
            // 折叠 "//"
            if (c == '/' && w > 0 && buf[w - 1] == '/')
                continue;
            buf[w++] = c;
        }
        return buf[..w].ToString();
    }

    private static bool MatchPattern(string pattern, string path, string scope, bool isDirectory)
    {
        // ---- 确定搜索空间 ----
        var anchored = pattern.Length > 0 && pattern[0] == '/';
        var searchText = path;

        if (anchored)
        {
            // 锚定到作用域目录。
            var anchoredPattern = pattern[1..];
            var scopePrefix = scope.Length == 0 ? "" : scope + "/";
            var slice = searchText;
            if (scope.Length > 0 && slice.StartsWith(scopePrefix, StringComparison.Ordinal))
                slice = slice[scopePrefix.Length..];
            return GlobMatch(slice, anchoredPattern, isDirectory);
        }

        // 非锚定：匹配任意深度。如果规则不包含 '/'
        // （尾部除外），则只匹配基本名称。如果包含 '/'，
        // 则匹配完整路径。
        var slashIdx = pattern.IndexOf('/');
        if (slashIdx < 0)
        {
            // 基本名称匹配。
            var basename = Path.GetFileName(searchText.AsSpan());
            return GlobMatch(basename, pattern, isDirectory);
        }

        // 完整路径匹配 — 在每个位置尝试。
        // 首先从根相对路径尝试。
        if (GlobMatch(searchText, pattern, isDirectory))
            return true;

        // 然后尝试去掉作用域前缀。
        if (scope.Length > 0)
        {
            var scopePrefix = scope + "/";
            if (searchText.StartsWith(scopePrefix, StringComparison.Ordinal))
            {
                var sub = searchText[scopePrefix.Length..];
                if (GlobMatch(sub, pattern, isDirectory))
                    return true;
            }
        }

        // 尝试匹配任意后缀（对于包含 / 的非锚定规则）。
        // 使用基于 span 的方法，避免 Split 数组分配。
        var suffixSpan = searchText.AsSpan();
        var offset = 0;
        while (true)
        {
            var remaining = suffixSpan[offset..];
#pragma warning disable CS9193 // ref readonly parameter on extension method
            var nextSlash = remaining.IndexOf('/');
#pragma warning restore CS9193
            if (nextSlash < 0) break;
            offset += nextSlash + 1;
            var suffix = suffixSpan[offset..];
            if (GlobMatch(suffix, pattern, isDirectory))
                return true;
        }

        return false;
    }

    private static bool GlobMatch(ReadOnlySpan<char> text, string pattern, bool isDirectory)
    {
        var textLen = text.Length;
        var patternLen = pattern.Length;
        var totalCells = (patternLen + 1) * (textLen + 1);

        bool result;
        if (totalCells <= 4096)
        {
            Span<bool> memo = stackalloc bool[totalCells];
            memo.Clear();
            result = GlobMatchImpl(
                text,
                pattern.AsSpan(),
                ti: 0, pi: 0,
                isDirectory,
                memo,
                textLen);
        }
        else
        {
            var rented = ArrayPool<bool>.Shared.Rent(totalCells);
            rented.AsSpan(0, totalCells).Clear();
            try
            {
                result = GlobMatchImpl(
                    text,
                    pattern.AsSpan(),
                    ti: 0, pi: 0,
                    isDirectory,
                    rented,
                    textLen);
            }
            finally
            {
                ArrayPool<bool>.Shared.Return(rented);
            }
        }

        return result;
    }

    private static bool GlobMatchImpl(
        ReadOnlySpan<char> text,
        ReadOnlySpan<char> pattern,
        int ti, int pi,
        bool isDirectory,
        Span<bool> memo,
        int textLen)
    {
        var idx = pi * (textLen + 1) + ti;
        if (memo[idx])
            return true;

        while (pi < pattern.Length)
        {
            var pc = pattern[pi];

            if (pc == '*')
            {
                // 检查 **
                if (pi + 1 < pattern.Length && pattern[pi + 1] == '*')
                {
                    // 消费可选的 '/'
                    var afterStarStar = pi + 2;
                    if (afterStarStar < pattern.Length && pattern[afterStarStar] == '/')
                        afterStarStar++;

                    // ** 匹配零个或多个目录。
                    if (GlobMatchImpl(text, pattern, ti, afterStarStar, isDirectory, memo, textLen))
                    {
                        memo[idx] = true;
                        return true;
                    }

                    for (var i = ti; i <= text.Length; i++)
                    {
                        // 只允许跨越目录边界。
                        if (i == text.Length || text[i] == '/')
                        {
                            var next = i == text.Length ? i : i + 1; // 跳过 /
                            if (GlobMatchImpl(text, pattern, next, afterStarStar, isDirectory, memo, textLen))
                            {
                                memo[idx] = true;
                                return true;
                            }
                        }
                    }

                    return false;
                }
                else
                {
                    // 单个 * — 匹配一个路径段内的内容。
                    var afterStar = pi + 1;

                    // 匹配零个字符。
                    if (GlobMatchImpl(text, pattern, ti, afterStar, isDirectory, memo, textLen))
                    {
                        memo[idx] = true;
                        return true;
                    }

                    // 匹配同一段内的一个或多个字符。
                    for (var i = ti; i < text.Length && text[i] != '/'; i++)
                    {
                        if (GlobMatchImpl(text, pattern, i + 1, afterStar, isDirectory, memo, textLen))
                        {
                            memo[idx] = true;
                            return true;
                        }
                    }

                    return false;
                }
            }

            if (ti >= text.Length)
                return false;

            if (pc == '?')
            {
                if (text[ti] == '/')
                    return false;
                ti++; pi++;
                continue;
            }

            if (pc == '[')
            {
                // 简单字符类支持。
                var end = pi + 1;
                while (end < pattern.Length && pattern[end] != ']')
                {
                    if (pattern[end] == '/' || end > pi + 64)
                    {
                        // 未终止或过长；按字面字符处理。
                        if (text[ti] != pc)
                            return false;
                        ti++; pi++;
                        goto nextIter;
                    }
                    end++;
                }
                if (end >= pattern.Length)
                {
                    // 没有闭合的 ]；按字面字符处理。
                    if (text[ti] != pc)
                        return false;
                    ti++; pi++;
                    continue;
                }

                var negated = pattern[pi + 1] == '!' || pattern[pi + 1] == '^';
                var charStart = negated ? pi + 2 : pi + 1;
                var matched = false;
                for (var ci = charStart; ci < end; ci++)
                {
                    if (ci + 2 < end && pattern[ci + 1] == '-')
                    {
                        if (text[ti] >= pattern[ci] && text[ti] <= pattern[ci + 2])
                        {
                            matched = true;
                            break;
                        }
                        ci += 2;
                    }
                    else if (text[ti] == pattern[ci])
                    {
                        matched = true;
                        break;
                    }
                }

                if (negated ? matched : !matched)
                    return false;

                ti++;
                pi = end + 1;
                continue;
            }

            if (text[ti] != pc)
                return false;

            ti++; pi++;
            nextIter: ;
        }

        var result = ti == text.Length;
        if (result)
            memo[idx] = true;
        return result;
    }
}
