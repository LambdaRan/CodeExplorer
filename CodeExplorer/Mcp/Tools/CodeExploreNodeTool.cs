namespace CodeExplorer.Mcp;

using System.Text;
using System.Text.Json;
using CodeExplorer.Core;
using CodeExplorer.Internal;
using Microsoft.Data.Sqlite;

/// <summary>
/// <c>codeexplore_node</c> MCP 工具的实现。
///
/// 两种模式：
///   - <b>文件读取模式</b>：传入 <c>file</c> 而不传 <c>symbol</c>。
///     从磁盘读取文件并带行号，同时显示有哪些文件依赖它。
///     支持类似 Read 的 <c>offset</c>/<c>limit</c> 参数。
///     <c>symbolsOnly: true</c> 仅返回符号映射。
///   - <b>符号读取模式</b>：传入 <c>symbol</c>。
///     返回位置 + 签名 + 调用者/被调用者追踪链。
///     <c>includeCode: true</c> 返回完整代码体。
///     容器类型（class/struct/interface/enum）返回
///     结构概览而非完整源码。
///
/// 搜索策略（三级回退）：
///   1. FTS5 前缀匹配 — <c>name: "auth"*</c>，BM25 排序
///   2. LIKE 子串匹配 — <c>name LIKE '%signIn%'</c>
///   3. 精确名称兜底 — 确保精确匹配不会被 BM25 淹没
/// </summary>
public static class CodeExploreNodeTool
{
    private const int DefaultFileReadLimit = 2000;
    private const int MaxSearchResults = 50;

    /// <summary>
    /// 执行工具并返回结果文本。
    /// </summary>
    public static async Task<string> ExecuteAsync(
        string toolName,
        Dictionary<string, object?> args,
        SqliteConnection? db,
        string projectRoot)
    {
        if (toolName != "codeexplore_node")
            return $"Unknown tool: {toolName}";

        // 解析参数。
        string? symbol = GetStringArg(args, "symbol");
        string? file = GetStringArg(args, "file");
        string? kind = GetStringArg(args, "kind");
        bool includeCode = GetBoolArg(args, "includeCode");
        int offset = GetIntArg(args, "offset") ?? 1;
        int limit = GetIntArg(args, "limit") ?? DefaultFileReadLimit;
        bool symbolsOnly = GetBoolArg(args, "symbolsOnly");
        int? line = GetIntArg(args, "line");

        // ---------- 文件读取模式 ----------
        if (symbol is null && file is not null)
        {
            return await HandleFileReadAsync(
                file, offset, limit, symbolsOnly, db, projectRoot);
        }

        // ---------- 符号读取模式 ----------
        if (symbol is not null)
        {
            if (db is null)
                return "错误：数据库未初始化。请先运行 'codeexplorer init'。";

            return await HandleSymbolReadAsync(
                symbol, kind, includeCode, file, line, db, projectRoot);
        }

        return "请提供 `symbol`（符号查询）或 `file`（文件读取）参数。";
    }

    // ======================================================================
    // 文件读取模式
    // ======================================================================

    private static async Task<string> HandleFileReadAsync(
        string filePattern,
        int offset,
        int limit,
        bool symbolsOnly,
        SqliteConnection? db,
        string projectRoot)
    {
        // 在磁盘上定位文件。
        string? filePath = ResolveFilePath(filePattern, projectRoot);
        if (filePath is null || !File.Exists(filePath))
            return $"文件未找到: {filePattern}";

        // 确认其在项目根目录内（安全检查）。
        if (!IsPathUnderRoot(filePath, projectRoot))
            return $"拒绝访问：路径在项目根目录之外: {filePath}";

        // 仅符号模式：从数据库返回符号列表。
        if (symbolsOnly && db is not null)
        {
            return await GetFileSymbolOverviewAsync(filePath, db, projectRoot);
        }

        // 从磁盘读取文件并带行号。
        string[] allLines;
        try
        {
            allLines = await File.ReadAllLinesAsync(filePath, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            return $"读取文件失败: {ex.Message}";
        }

        // 限定 offset/limit 范围。
        offset = Math.Max(1, Math.Min(offset, allLines.Length));
        limit = Math.Max(1, Math.Min(limit, DefaultFileReadLimit));
        int endLine = Math.Min(offset + limit - 1, allLines.Length);

        Span<char> buf1 = stackalloc char[4096];
        var sb = new ValueStringBuilder(buf1);

        // 依赖信息（影响范围）。
        if (db is not null)
        {
            string relativePath = GetRelativePath(filePath, projectRoot);
            var dependents = GetFileDependents(db, relativePath);
            if (dependents.Count > 0)
            {
                sb.Append("**依赖此文件的文件 (blast radius):**");
                sb.AppendLine();
                foreach (var dep in dependents.Take(10))
                    sb.AppendLine($"  - {dep}");
                if (dependents.Count > 10)
                    sb.AppendLine($"  - ...及其他 {dependents.Count - 10} 个文件");
                sb.AppendLine();
                sb.AppendLine();
            }
        }

        // 源码带行号（cat -n 格式）。
        for (int i = offset - 1; i < endLine; i++)
        {
            sb.Append(i + 1);
            sb.Append('\t');
            sb.AppendLine(allLines[i]);
        }

        if (endLine < allLines.Length)
        {
            sb.AppendLine();
            sb.Append($"(已截断 — 从第 {endLine + 1} 行开始还有内容。" +
                      $"用 offset={endLine + 1} 继续读取。)");
        }

        return sb.ToString();
    }

    // ======================================================================
    // 符号读取模式
    // ======================================================================

    private static async Task<string> HandleSymbolReadAsync(
        string symbol,
        string? kind,
        bool includeCode,
        string? file,
        int? line,
        SqliteConnection db,
        string projectRoot)
    {
        // 步骤 1：使用三级搜索查找匹配的符号。
        var nodes = FindAllSymbols(db, symbol, kind, file, line);

        if (nodes.Count == 0)
            return $"未找到符号 \"{symbol}\"" +
                   (kind is not null ? $" (kind: {kind})" : "") +
                   (file is not null ? $" (file: {file})" : "") + "。";

        Span<char> buf2 = stackalloc char[2048];
        // HandleSymbolReadAsync has await points, so Use StringBuilder
        // instead of ValueStringBuilder to avoid CS4007.
        var sb = new StringBuilder();

        // 如果找到多个定义，显示数量 + 每个定义的详细信息。
        int defCount = nodes.Count;
        if (defCount > 1)
        {
            sb.AppendLine($"**找到 {defCount} 个 \"{symbol}\" 的定义**");
            sb.AppendLine();
        }

        for (int i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];

            if (defCount > 1)
            {
                sb.AppendLine($"### {node.QualifiedName} ({node.Kind}) — {node.FilePath}:{node.StartLine}");
                sb.AppendLine();
            }

            // 基本信息。
            sb.AppendLine($"**{node.Name}** ({node.Kind})");
            sb.AppendLine($"- 文件: {node.FilePath}:{node.StartLine}-{node.EndLine}");
            if (node.Signature is not null)
                sb.AppendLine($"- 签名: {node.Signature}");
            if (node.Docstring is not null)
                sb.AppendLine($"- 文档: {node.Docstring}");
            if (node.Visibility is not null)
                sb.AppendLine($"- 可见性: {node.Visibility}");

            sb.AppendLine();

            // 调用者。
            var callers = GetCallers(db, node.Id);
            if (callers.Count > 0)
            {
                sb.AppendLine($"**调用者 ({callers.Count}):**");
                foreach (var c in callers.Take(10))
                    sb.AppendLine($"  - {c.Name} ({c.Kind}) — {c.FilePath}:{c.StartLine}");
                if (callers.Count > 10)
                    sb.AppendLine($"  - ...及其他 {callers.Count - 10} 个");
                sb.AppendLine();
            }

            // 被调用者。
            var callees = GetCallees(db, node.Id);
            if (callees.Count > 0)
            {
                sb.AppendLine($"**被调用者 ({callees.Count}):**");
                foreach (var c in callees.Take(10))
                    sb.AppendLine($"  - {c.Name} ({c.Kind}) — {c.FilePath}:{c.StartLine}");
                if (callees.Count > 10)
                    sb.AppendLine($"  - ...及其他 {callees.Count - 10} 个");
                sb.AppendLine();
            }

            // 代码体。
            if (includeCode)
            {
                string? code = await GetNodeSourceAsync(node, projectRoot);
                if (code is not null)
                    sb.AppendLine(code);
            }
        }

        return sb.ToString();
    }

    // ======================================================================
    // 三级符号搜索（FTS5 → LIKE → 精确匹配）
    // ======================================================================

    private static List<NodeRecord> FindAllSymbols(
        SqliteConnection db,
        string symbol,
        string? kind,
        string? file,
        int? line)
    {
        var results = new List<NodeRecord>();

        // 第一级：FTS5 前缀匹配，BM25 排序。
        string ftsQuery = $"\"{SearchPatternHelper.StripFts5SpecialChars(symbol)}\"*";
        var ftsResults = Fts5Search(db, ftsQuery, kind, line, MaxSearchResults);
        results.AddRange(ftsResults);

        // 第二级：LIKE 子串匹配（当 FTS5 结果不够时）。
        if (results.Count < 5)
        {
            var likeResults = LikeSearch(db, symbol, kind, line,
                MaxSearchResults - results.Count);
            foreach (var r in likeResults)
            {
                if (!results.Any(existing => existing.Id == r.Id))
                    results.Add(r);
            }
        }

        // 第三级：精确名称兜底（确保精确匹配不会被 BM25 淹没）。
        var exact = ExactSearch(db, symbol, kind, line);
        foreach (var r in exact)
        {
            if (!results.Any(existing => existing.Id == r.Id))
                results.Insert(0, r); // 精确匹配放在最前面
        }

        // 如果指定了文件，则按文件过滤。
        if (file is not null)
        {
            results = results.Where(r =>
                r.FilePath == file ||
                r.FilePath.EndsWith(file) ||
                r.FilePath.EndsWith("/" + file))
                .ToList();
        }

        // 过滤掉 'file' 类型的节点（仅内部使用）。
        results = results.Where(r => r.Kind != "file").ToList();

        return results;
    }

    private static List<NodeRecord> Fts5Search(
        SqliteConnection db, string ftsQuery, string? kind, int? line, int limit)
    {
        var results = new List<NodeRecord>();

        string sql = @"
            SELECT n.id, n.kind, n.name, n.qualified_name, n.file_path,
                   n.start_line, n.end_line, n.signature, n.docstring,
                   n.visibility, n.language
            FROM nodes_fts f
            JOIN nodes n ON n.rowid = f.rowid
            WHERE nodes_fts MATCH @query";

        if (kind is not null)
            sql += " AND n.kind = @kind";
        if (line is not null)
            sql += " AND n.start_line <= @line AND n.end_line >= @line";

        sql += " ORDER BY rank LIMIT @limit";

        using var cmd = new SqliteCommand(sql, db);
        cmd.Parameters.AddWithValue("@query", ftsQuery);
        cmd.Parameters.AddWithValue("@limit", limit);
        if (kind is not null)
            cmd.Parameters.AddWithValue("@kind", kind);
        if (line is not null)
            cmd.Parameters.AddWithValue("@line", line.Value);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            results.Add(ReadNodeRecord(reader));

        return results;
    }

    private static List<NodeRecord> LikeSearch(
        SqliteConnection db, string symbol, string? kind, int? line, int limit)
    {
        var results = new List<NodeRecord>();

        // 根据 PLAN 第 8.4 节构建 camelCase 感知的 LIKE 模式。
        // "SC" → "%S%C%"（匹配 "SomeClass"），"signIn" → "%sign%In%"。
        var escaped = SearchPatternHelper.EscapeLike(symbol);
        var patterns = SearchPatternHelper.BuildCamelCaseLikePatterns(escaped);

        // 使用 OR 连接的多个模式组构建 WHERE 子句。
        var patternClauses = new List<string>();
        var cmd = new SqliteCommand();
        cmd.Connection = db;
        for (int i = 0; i < patterns.Count; i++)
        {
            string pn = $"@p{i}";
            patternClauses.Add($"(name LIKE {pn} OR qualified_name LIKE {pn})");
            cmd.Parameters.AddWithValue(pn, patterns[i]);
        }
        string where = string.Join(" OR ", patternClauses);

        string sql = $@"
            SELECT id, kind, name, qualified_name, file_path,
                   start_line, end_line, signature, docstring,
                   visibility, language
            FROM nodes
            WHERE ({where})";

        if (kind is not null)
            sql += " AND kind = @kind";
        if (line is not null)
            sql += " AND start_line <= @line AND end_line >= @line";

        // 将 'file' 类型推到末尾（反正它们会被过滤掉）。
        sql += " ORDER BY CASE WHEN kind = 'file' THEN 1 ELSE 0 END LIMIT @limit";

        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("@limit", limit);
        if (kind is not null)
            cmd.Parameters.AddWithValue("@kind", kind);
        if (line is not null)
            cmd.Parameters.AddWithValue("@line", line.Value);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            results.Add(ReadNodeRecord(reader));

        return results;
    }

    private static List<NodeRecord> ExactSearch(
        SqliteConnection db, string symbol, string? kind, int? line)
    {
        var results = new List<NodeRecord>();

        string sql = @"
            SELECT id, kind, name, qualified_name, file_path,
                   start_line, end_line, signature, docstring,
                   visibility, language
            FROM nodes
            WHERE name = @name";

        if (kind is not null)
            sql += " AND kind = @kind";
        if (line is not null)
            sql += " AND start_line <= @line AND end_line >= @line";

        sql += " LIMIT 10";

        using var cmd = new SqliteCommand(sql, db);
        cmd.Parameters.AddWithValue("@name", symbol);
        if (kind is not null)
            cmd.Parameters.AddWithValue("@kind", kind);
        if (line is not null)
            cmd.Parameters.AddWithValue("@line", line.Value);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            results.Add(ReadNodeRecord(reader));

        return results;
    }

    // ======================================================================
    // 调用者 / 被调用者查询
    // ======================================================================

    private static List<CallerCalleeRecord> GetCallers(SqliteConnection db, string nodeId)
    {
        var results = new List<CallerCalleeRecord>();
        string sql = @"
            SELECT n.id, n.kind, n.name, n.file_path, n.start_line
            FROM edges e
            JOIN nodes n ON n.id = e.source
            WHERE e.target = @nodeId AND e.kind IN ('calls', 'references')
            ORDER BY n.file_path, n.start_line
            LIMIT 50";

        using var cmd = new SqliteCommand(sql, db);
        cmd.Parameters.AddWithValue("@nodeId", nodeId);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            results.Add(new CallerCalleeRecord
            {
                Id = reader.GetString(0),
                Kind = reader.GetString(1),
                Name = reader.GetString(2),
                FilePath = reader.GetString(3),
                StartLine = reader.GetInt32(4),
            });
        }
        return results;
    }

    private static List<CallerCalleeRecord> GetCallees(SqliteConnection db, string nodeId)
    {
        var results = new List<CallerCalleeRecord>();
        string sql = @"
            SELECT n.id, n.kind, n.name, n.file_path, n.start_line
            FROM edges e
            JOIN nodes n ON n.id = e.target
            WHERE e.source = @nodeId AND e.kind IN ('calls', 'references')
            ORDER BY n.file_path, n.start_line
            LIMIT 50";

        using var cmd = new SqliteCommand(sql, db);
        cmd.Parameters.AddWithValue("@nodeId", nodeId);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            results.Add(new CallerCalleeRecord
            {
                Id = reader.GetString(0),
                Kind = reader.GetString(1),
                Name = reader.GetString(2),
                FilePath = reader.GetString(3),
                StartLine = reader.GetInt32(4),
            });
        }
        return results;
    }

    // ======================================================================
    // 文件依赖
    // ======================================================================

    private static List<string> GetFileDependents(SqliteConnection db, string filePath)
    {
        var results = new List<string>();
        string sql = @"
            SELECT DISTINCT n2.file_path
            FROM edges e
            JOIN nodes n1 ON n1.id = e.target
            JOIN nodes n2 ON n2.id = e.source
            WHERE n1.file_path = @filePath AND n2.kind != 'file'
            AND e.kind IN ('imports', 'calls', 'references')
            ORDER BY n2.file_path
            LIMIT 30";

        using var cmd = new SqliteCommand(sql, db);
        cmd.Parameters.AddWithValue("@filePath", filePath);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            string path = reader.GetString(0);
            if (!results.Contains(path))
                results.Add(path);
        }
        return results;
    }

    // ======================================================================
    // 文件符号概览
    // ======================================================================

    private static async Task<string> GetFileSymbolOverviewAsync(
        string filePath, SqliteConnection db, string projectRoot)
    {
        string relativePath = GetRelativePath(filePath, projectRoot);
        Span<char> buf3 = stackalloc char[1024];
        var sb = new ValueStringBuilder(buf3);
        sb.AppendLine($"**`{relativePath}`** 的符号");
        sb.AppendLine();

        string sql = @"
            SELECT kind, name, qualified_name, start_line, end_line,
                   signature, visibility
            FROM nodes
            WHERE file_path = @path AND kind != 'file'
            ORDER BY start_line";

        using var cmd = new SqliteCommand(sql, db);
        cmd.Parameters.AddWithValue("@path", relativePath);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            string k = reader.GetString(0);
            string name = reader.GetString(1);
            int sl = reader.GetInt32(3);
            int el = reader.GetInt32(4);
            string? sig = reader.IsDBNull(5) ? null : reader.GetString(5);
            string? vis = reader.IsDBNull(6) ? null : reader.GetString(6);

            sb.Append($"- {k} **{name}** ({sl}-{el})");
            if (sig is not null)
                sb.Append($" — `{sig}`");
            if (vis is not null)
                sb.Append($" [{vis}]");
            sb.AppendLine();
        }

        var dependents = GetFileDependents(db, relativePath);
        if (dependents.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("**依赖此文件的文件:**");
            foreach (var dep in dependents.Take(10))
                sb.AppendLine($"  - {dep}");
        }

        return sb.ToString();
    }

    // ======================================================================
    // 源码读取器
    // ======================================================================

    private static async Task<string?> GetNodeSourceAsync(
        NodeRecord node, string projectRoot)
    {
        string filePath = Path.Combine(projectRoot, node.FilePath);
        if (!File.Exists(filePath))
            return null;

        try
        {
            string[] lines = await File.ReadAllLinesAsync(filePath, Encoding.UTF8);
            int startIdx = node.StartLine - 1;
            int endIdx = Math.Min(node.EndLine, lines.Length);

            // 容器类型（class/struct/interface/enum）：
            // 返回结构概览，而非完整源码。
            if (IsContainerKind(node.Kind))
            {
                return FormatContainerOverview(lines, startIdx, endIdx, node);
            }

            // 函数/方法：返回完整代码体并带行号。
            Span<char> buf4 = stackalloc char[4096];
            var sb = new ValueStringBuilder(buf4);
            sb.AppendLine("```");
            for (int i = startIdx; i < endIdx; i++)
            {
                sb.Append(i + 1);
                sb.Append('\t');
                sb.AppendLine(lines[i]);
            }
            sb.AppendLine("```");
            return sb.ToString();
        }
        catch
        {
            return null;
        }
    }

    private static string FormatContainerOverview(
        string[] lines, int startIdx, int endIdx, NodeRecord node)
    {
        Span<char> buf5 = stackalloc char[2048];
        var sb = new ValueStringBuilder(buf5);
        sb.AppendLine($"**{node.Name}** ({node.Kind}) 结构概览:");
        sb.AppendLine();

        // 显示声明行。
        if (startIdx < lines.Length)
        {
            sb.AppendLine($"```");
            sb.AppendLine($"{startIdx + 1}\t{lines[startIdx].Trim()}");
            sb.AppendLine($"```");
        }
        sb.AppendLine();

        // 从注释/缩进信号中提取成员列表。
        // 完整实现会通过 'contains' 边查询子节点。
        // 目前只显示行号范围。
        sb.AppendLine($"成员 (行 {node.StartLine}-{node.EndLine}):");

        int memberCount = 0;
        for (int i = startIdx + 1; i < endIdx && memberCount < 30; i++)
        {
            string trimmed = lines[i].Trim();
            if (trimmed.Length == 0 || trimmed == "{" || trimmed == "}")
                continue;

            // 启发式规则：以访问修饰符或类型关键字开头的行
            // 很可能是成员声明。
            if (LooksLikeMemberDeclaration(trimmed))
            {
                sb.AppendLine($"  {i + 1}: {trimmed[..Math.Min(120, trimmed.Length)]}");
                memberCount++;
            }
        }

        if (memberCount >= 30)
            sb.AppendLine($"  ... (还有更多成员)");

        return sb.ToString();
    }

    private static bool LooksLikeMemberDeclaration(string line)
    {
        // 成员声明的简单启发式判断。
        string[] prefixes =
        {
            "public ", "private ", "protected ", "internal ",
            "static ", "virtual ", "override ", "abstract ",
            "async ", "const ", "readonly ", "event ",
            "export ", "function ", "def ", "fn ",
        };

        foreach (string prefix in prefixes)
        {
            if (line.StartsWith(prefix, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    // ======================================================================
    // 辅助方法
    // ======================================================================

    private static bool IsContainerKind(string kind) => kind switch
    {
        "class" or "interface" or "struct" or "enum" => true,
        _ => false,
    };

    private static string? ResolveFilePath(string pattern, string projectRoot)
    {
        // 首先尝试作为精确路径。
        string fullPath = Path.Combine(projectRoot, pattern);
        if (File.Exists(fullPath))
            return Path.GetFullPath(fullPath);

        // 然后尝试作为绝对路径。
        if (Path.IsPathRooted(pattern) && File.Exists(pattern))
            return Path.GetFullPath(pattern);

        // 按文件名搜索（找到第一个就返回）。
        try
        {
            foreach (string f in Directory.EnumerateFiles(
                projectRoot, Path.GetFileName(pattern),
                SearchOption.AllDirectories))
            {
                // 跳过 .codeexplorer/ 和被忽略的目录。
                if (IsUnderIgnoredDir(f, projectRoot))
                    continue;
                return f;
            }
        }
        catch
        {
            // 目录枚举可能失败 — 回退处理。
        }

        return null;
    }

    private static bool IsPathUnderRoot(string path, string root)
    {
        string fullPath = Path.GetFullPath(path);
        string fullRoot = Path.GetFullPath(root);
        return fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static string GetRelativePath(string fullPath, string projectRoot)
    {
        string relative = Path.GetRelativePath(projectRoot, fullPath);
        return relative.Replace('\\', '/');
    }

    private static bool IsUnderIgnoredDir(string path, string projectRoot)
    {
        string relative = GetRelativePath(path, projectRoot);
        string[] ignoredDirs =
        {
            ".codeexplorer", ".git", "node_modules", "bin", "obj",
            "dist", "build", "out", "target",
        };
        foreach (string dir in ignoredDirs)
        {
            if (relative.StartsWith(dir + "/", StringComparison.OrdinalIgnoreCase) ||
                relative.Equals(dir, StringComparison.OrdinalIgnoreCase) ||
                relative.Contains("/" + dir + "/", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static string? GetStringArg(Dictionary<string, object?> args, string key)
    {
        if (args.TryGetValue(key, out var val) && val is string s && s.Length > 0)
            return s;
        return null;
    }

    private static bool GetBoolArg(Dictionary<string, object?> args, string key)
    {
        if (args.TryGetValue(key, out var val))
        {
            if (val is bool b) return b;
            if (val is JsonElement je && je.ValueKind == JsonValueKind.True) return true;
            if (val is JsonElement je2 && je2.ValueKind == JsonValueKind.False) return false;
        }
        return false;
    }

    private static int? GetIntArg(Dictionary<string, object?> args, string key)
    {
        if (args.TryGetValue(key, out var val))
        {
            if (val is int i) return i;
            if (val is JsonElement je && je.TryGetInt32(out int ji)) return ji;
        }
        return null;
    }

    private static NodeRecord ReadNodeRecord(SqliteDataReader reader)
    {
        return new NodeRecord
        {
            Id = reader.GetString(0),
            Kind = reader.GetString(1),
            Name = reader.GetString(2),
            QualifiedName = reader.GetString(3),
            FilePath = reader.GetString(4),
            StartLine = reader.GetInt32(5),
            EndLine = reader.GetInt32(6),
            Signature = reader.IsDBNull(7) ? null : reader.GetString(7),
            Docstring = reader.IsDBNull(8) ? null : reader.GetString(8),
            Visibility = reader.IsDBNull(9) ? null : reader.GetString(9),
            Language = reader.IsDBNull(10) ? null : reader.GetString(10),
        };
    }
}

// ======================================================================
// 内部记录类型（轻量级，仅供 MCP 工具使用）
// ======================================================================

internal sealed class NodeRecord
{
    public string Id { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string QualifiedName { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public int StartLine { get; set; }
    public int EndLine { get; set; }
    public string? Signature { get; set; }
    public string? Docstring { get; set; }
    public string? Visibility { get; set; }
    public string? Language { get; set; }
}

internal sealed class CallerCalleeRecord
{
    public string Id { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public int StartLine { get; set; }
}
