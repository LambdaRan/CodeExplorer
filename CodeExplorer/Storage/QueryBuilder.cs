namespace CodeExplorer.Storage;

using Microsoft.Data.Sqlite;
using CodeExplorer.Core;
using CodeExplorer.Internal;

/// <summary>
/// 所有 Node / Edge / FileRecord 的 CRUD 操作以及 FTS5 符号搜索。
///
/// 每个公共方法都使用参数化查询，针对 <see cref="DatabaseConnection"/> 所拥有的连接。
/// </summary>
public sealed class QueryBuilder
{
    private readonly SqliteConnection _connection;

    public QueryBuilder(SqliteConnection connection)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
    }

    public SqliteConnection Connection => _connection;

    // ==================================================================
    //  NodeKind / EdgeKind 与数据库字符串互转辅助方法
    // ==================================================================

    /// <summary>
    /// 将 <see cref="NodeKind"/> 转换为存储在 <c>kind</c> 列中的字符串。
    /// 根据 schema 注释，数据库存储的是概念名称（例如 "class" 而不是 "class_"）。
    /// </summary>
    internal static string NodeKindToDb(NodeKind kind) => kind switch
    {
        NodeKind.file      => "file",
        NodeKind.function  => "function",
        NodeKind.method    => "method",
        NodeKind.class_    => "class",
        NodeKind.@interface => "interface",
        NodeKind.@struct   => "struct",
        NodeKind.@enum     => "enum",
        NodeKind.import    => "import",
        NodeKind.export    => "export",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
    };

    internal static NodeKind? NodeKindFromDb(string? value) => value switch
    {
        "file"      => NodeKind.file,
        "function"  => NodeKind.function,
        "method"    => NodeKind.method,
        "class"     => NodeKind.class_,
        "interface"  => NodeKind.@interface,
        "struct"    => NodeKind.@struct,
        "enum"      => NodeKind.@enum,
        "import"    => NodeKind.import,
        "export"    => NodeKind.export,
        _ => null
    };

    internal static string EdgeKindToDb(EdgeKind kind) => kind switch
    {
        EdgeKind.contains   => "contains",
        EdgeKind.calls      => "calls",
        EdgeKind.imports    => "imports",
        EdgeKind.references => "references",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
    };

    internal static EdgeKind? EdgeKindFromDb(string? value) => value switch
    {
        "contains"   => EdgeKind.contains,
        "calls"      => EdgeKind.calls,
        "imports"    => EdgeKind.imports,
        "references" => EdgeKind.references,
        _ => null
    };

    // ==================================================================
    //  Language 与数据库字符串互转辅助方法
    // ==================================================================

    internal static string LanguageToDb(Language lang) => lang switch
    {
        Language.typescript => "typescript",
        Language.javascript => "javascript",
        Language.python     => "python",
        Language.go         => "go",
        Language.rust       => "rust",
        Language.csharp     => "csharp",
        Language.c          => "c",
        Language.cpp        => "cpp",
        Language.lua        => "lua",
        _ => throw new ArgumentOutOfRangeException(nameof(lang), lang, null)
    };

    internal static Language LanguageFromDb(string value) => value switch
    {
        "typescript" => Language.typescript,
        "javascript" => Language.javascript,
        "python"     => Language.python,
        "go"         => Language.go,
        "rust"       => Language.rust,
        "csharp"     => Language.csharp,
        "c"          => Language.c,
        "cpp"        => Language.cpp,
        "lua"        => Language.lua,
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
    };

    // ==================================================================
    //  Node CRUD
    // ==================================================================

    /// <summary>插入或替换单个节点。</summary>
    public void InsertNode(Node node)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = _insertNodeSql;
        BindNodeParameters(cmd, node);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// 批量插入节点。在事务内每 <c>batchSize</c> 行提交一次；整个批次使用同一条预编译语句。
    /// </summary>
    public void InsertNodes(IReadOnlyList<Node> nodes, int batchSize = 500)
    {
        if (nodes.Count == 0) return;

        // 整个批次使用单个事务。
        // 对于典型文件（< 500 个节点），这已经足够高效。
        using var tx = _connection.BeginTransaction();
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = _insertNodeSql;

        var p = CreateNodeParameters(cmd);

        for (int i = 0; i < nodes.Count; i++)
        {
            SetNodeParameterValues(p, nodes[i]);
            cmd.ExecuteNonQuery();
        }

        tx.Commit();
    }

    /// <summary>
    /// 删除 <c>file_path</c> 匹配的所有节点，并通过 <c>ON DELETE CASCADE</c> 一并删除其所有边。
    /// </summary>
    public void DeleteNodesByFile(string filePath)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "DELETE FROM nodes WHERE file_path = @file_path";
        cmd.Parameters.AddWithValue("@file_path", filePath);
        cmd.ExecuteNonQuery();
    }

    /// <summary>通过 SHA256 id 检索单个节点。</summary>
    public Node? GetNodeById(string id)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT * FROM nodes WHERE id = @id";
        cmd.Parameters.AddWithValue("@id", id);

        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadNode(reader) : null;
    }

    /// <summary>
    /// 批量查找节点。将 id 列表拆分为 <c>chunkSize</c> 大小的块，以避免达到 SQLite 变量数量限制。
    /// </summary>
    public IReadOnlyList<Node> GetNodesByIds(IReadOnlyList<string> ids, int chunkSize = 500)
    {
        if (ids.Count == 0) return Array.Empty<Node>();

        var results = new List<Node>(ids.Count);

        // Pre-allocated buffer for placeholder generation (reused across chunks).
        Span<char> phBuf = stackalloc char[4096];

        for (int offset = 0; offset < ids.Count; offset += chunkSize)
        {
            var slice = ids.Skip(offset).Take(chunkSize).ToList();
            // Build placeholders with ValueStringBuilder — avoids string.Join + LINQ allocation.
            var phSb = new ValueStringBuilder(phBuf);
            for (int i = 0; i < slice.Count; i++)
            {
                if (i > 0) phSb.Append(", ");
                phSb.Append("@p");
                phSb.AppendSpanFormattable(i);
            }
            var placeholders = phSb.ToString();

            using var cmd = _connection.CreateCommand();
            cmd.CommandText = $"SELECT * FROM nodes WHERE id IN ({placeholders})";

            for (int i = 0; i < slice.Count; i++)
                cmd.Parameters.AddWithValue($"@p{i}", slice[i]);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                results.Add(ReadNode(reader));
        }

        return results;
    }

    /// <summary>获取属于某个文件的所有节点（不包括文件根节点）。</summary>
    public IReadOnlyList<Node> GetNodesByFile(string filePath)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT * FROM nodes WHERE file_path = @file_path AND kind != 'file'";
        cmd.Parameters.AddWithValue("@file_path", filePath);

        var results = new List<Node>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            results.Add(ReadNode(reader));
        return results;
    }

    /// <summary>按名称获取节点，可选按 kind 过滤。</summary>
    public IReadOnlyList<Node> GetNodesByName(string name, NodeKind? kind = null)
    {
        using var cmd = _connection.CreateCommand();
        if (kind.HasValue)
        {
            cmd.CommandText = "SELECT * FROM nodes WHERE name = @name AND kind = @kind";
            cmd.Parameters.AddWithValue("@kind", NodeKindToDb(kind.Value));
        }
        else
        {
            cmd.CommandText = "SELECT * FROM nodes WHERE name = @name";
        }
        cmd.Parameters.AddWithValue("@name", name);

        var results = new List<Node>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            results.Add(ReadNode(reader));
        return results;
    }

    /// <summary>获取指定文件的节点数。</summary>
    public int GetNodeCountByFile(string filePath)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM nodes WHERE file_path = @file_path";
        cmd.Parameters.AddWithValue("@file_path", filePath);
        return Convert.ToInt32(cmd.ExecuteScalar()!);
    }

    /// <summary>更新节点的 <c>updated_at</c> 时间戳。</summary>
    public void TouchNode(string id)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "UPDATE nodes SET updated_at = @updated_at WHERE id = @id";
        cmd.Parameters.AddWithValue("@updated_at", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("@id", id);
        cmd.ExecuteNonQuery();
    }

    // ==================================================================
    //  Edge CRUD
    // ==================================================================

    /// <summary>插入单条边。</summary>
    public void InsertEdge(Edge edge)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = _insertEdgeSql;
        BindEdgeParameters(cmd, edge);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// 在事务内批量插入边（每 500 条提交一次）。插入前验证引用的节点 id 是否存在；引用未知节点的边会被跳过。
    /// </summary>
    public void InsertEdges(IReadOnlyList<Edge> edges, int batchSize = 500)
    {
        if (edges.Count == 0) return;

        // 收集所有引用的节点 id。
        var nodeIds = new HashSet<string>();
        foreach (var e in edges)
        {
            nodeIds.Add(e.Source);
            nodeIds.Add(e.Target);
        }

        var existingIds = GetExistingNodeIds(nodeIds);

        using var tx = _connection.BeginTransaction();
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = _insertEdgeSql;
        var p = CreateEdgeParameters(cmd);

        for (int i = 0; i < edges.Count; i++)
        {
            var edge = edges[i];
            if (!existingIds.Contains(edge.Source) || !existingIds.Contains(edge.Target))
                continue; // 跳过悬空引用

            SetEdgeParameterValues(p, edge);
            cmd.ExecuteNonQuery();
        }

        tx.Commit();
    }

    /// <summary>获取从某个节点出发的所有边。</summary>
    public IReadOnlyList<Edge> GetEdgesBySource(string sourceId)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT * FROM edges WHERE source = @source";
        cmd.Parameters.AddWithValue("@source", sourceId);

        var results = new List<Edge>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            results.Add(ReadEdge(reader));
        return results;
    }

    /// <summary>获取指向某个节点的所有边。</summary>
    public IReadOnlyList<Edge> GetEdgesByTarget(string targetId)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT * FROM edges WHERE target = @target";
        cmd.Parameters.AddWithValue("@target", targetId);

        var results = new List<Edge>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            results.Add(ReadEdge(reader));
        return results;
    }

    /// <summary>
    /// 按 source 和 kind 获取边。
    /// </summary>
    public IReadOnlyList<Edge> GetEdgesBySourceAndKind(string sourceId, EdgeKind kind)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT * FROM edges WHERE source = @source AND kind = @kind";
        cmd.Parameters.AddWithValue("@source", sourceId);
        cmd.Parameters.AddWithValue("@kind", EdgeKindToDb(kind));

        var results = new List<Edge>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            results.Add(ReadEdge(reader));
        return results;
    }

    /// <summary>获取指向某个节点的边，按 kind 过滤。</summary>
    public IReadOnlyList<Edge> GetEdgesByTargetAndKind(string targetId, EdgeKind kind)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT * FROM edges WHERE target = @target AND kind = @kind";
        cmd.Parameters.AddWithValue("@target", targetId);
        cmd.Parameters.AddWithValue("@kind", EdgeKindToDb(kind));

        var results = new List<Edge>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            results.Add(ReadEdge(reader));
        return results;
    }

    /// <summary>
    /// 删除引用指定文件中任何节点的所有边。
    /// </summary>
    public void DeleteEdgesByFile(string filePath)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = @"
            DELETE FROM edges
            WHERE source IN (SELECT id FROM nodes WHERE file_path = @file_path)
               OR target IN (SELECT id FROM nodes WHERE file_path = @file_path)";
        cmd.Parameters.AddWithValue("@file_path", filePath);
        cmd.ExecuteNonQuery();
    }

    // ==================================================================
    //  FileRecord CRUD
    // ==================================================================

    /// <summary>插入或替换一条文件记录。</summary>
    public void InsertFile(FileRecord file)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = _upsertFileSql;
        BindFileParameters(cmd, file);
        cmd.ExecuteNonQuery();
    }

    /// <summary>按路径检索文件记录。</summary>
    public FileRecord? GetFile(string path)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT * FROM files WHERE path = @path";
        cmd.Parameters.AddWithValue("@path", path);

        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadFileRecord(reader) : null;
    }

    /// <summary>返回所有被追踪的文件。</summary>
    public IReadOnlyList<FileRecord> GetAllFiles()
    {
        var results = new List<FileRecord>();
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT * FROM files ORDER BY path";

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            results.Add(ReadFileRecord(reader));
        return results;
    }

    /// <summary>更新已有的文件记录。</summary>
    public void UpdateFile(FileRecord file)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = _upsertFileSql;
        BindFileParameters(cmd, file);
        cmd.ExecuteNonQuery();
    }

    /// <summary>删除文件记录（不会级联删除节点 – 调用者必须自行处理）。</summary>
    public void DeleteFile(string path)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "DELETE FROM files WHERE path = @path";
        cmd.Parameters.AddWithValue("@path", path);
        cmd.ExecuteNonQuery();
    }

    /// <summary>获取被追踪的文件数量。</summary>
    public int GetFileCount()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM files";
        return Convert.ToInt32(cmd.ExecuteScalar()!);
    }

    /// <summary>获取所有文件的节点总数。</summary>
    public int GetTotalNodeCount()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM nodes";
        return Convert.ToInt32(cmd.ExecuteScalar()!);
    }

    /// <summary>获取边的总数。</summary>
    public int GetTotalEdgeCount()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM edges";
        return Convert.ToInt32(cmd.ExecuteScalar()!);
    }

    /// <summary>按语言分组获取节点数量。</summary>
    public IReadOnlyDictionary<string, int> GetNodeCountByLanguage()
    {
        var dict = new Dictionary<string, int>();
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT language, COUNT(*) AS cnt FROM nodes GROUP BY language ORDER BY cnt DESC";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            dict[reader.GetString(0)] = reader.GetInt32(1);
        return dict;
    }

    /// <summary>获取 SQLite 数据库文件大小（字节）。</summary>
    public long GetDatabaseSize()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "PRAGMA page_count";
        var pages = Convert.ToInt64(cmd.ExecuteScalar()!);
        cmd.CommandText = "PRAGMA page_size";
        var pageSize = Convert.ToInt64(cmd.ExecuteScalar()!);
        return pages * pageSize;
    }

    /// <summary>从 <c>project_metadata</c> 读取键值。</summary>
    public string? GetMetadata(string key)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT value FROM project_metadata WHERE key = @key";
        cmd.Parameters.AddWithValue("@key", key);
        return cmd.ExecuteScalar() as string;
    }

    /// <summary>写入（插入或更新）<c>project_metadata</c> 中的键。</summary>
    public void SetMetadata(string key, string value)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO project_metadata (key, value, updated_at)
            VALUES (@key, @value, @updated_at)
            ON CONFLICT(key) DO UPDATE SET
                value      = excluded.value,
                updated_at = excluded.updated_at";
        cmd.Parameters.AddWithValue("@key", key);
        cmd.Parameters.AddWithValue("@value", value);
        cmd.Parameters.AddWithValue("@updated_at", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        cmd.ExecuteNonQuery();
    }

    // ==================================================================
    //  FTS5 搜索（三层回退，依据 PLAN 第 8.4 节）
    // ==================================================================

    /// <summary>
    /// 按名称搜索符号，使用三层回退策略：
    /// <list type="number">
    ///   <item>FTS5 前缀匹配，BM25 排名</item>
    ///   <item>LIKE 子串匹配（当 FTS5 返回少于 <c>limit</c> 条结果时）</item>
    ///   <item>精确名称匹配（始终包含，以捕获 BM25 遗漏的结果）</item>
    /// </list>
    /// </summary>
    public IReadOnlyList<Node> Search(
        string query,
        NodeKind? kind = null,
        int limit = 50)
    {
        if (string.IsNullOrWhiteSpace(query))
            return Array.Empty<Node>();

        query = query.Trim();
        var seen = new HashSet<string>();
        var results = new List<Node>(limit);

        // 第 1 层 – FTS5 前缀匹配，BM25 排名。
        var ftsResults = SearchFts5(query, kind, limit);
        foreach (var node in ftsResults)
        {
            if (seen.Add(node.Id))
                results.Add(node);
        }

        // 第 2 层 – 当 FTS5 未填满 limit 时，进行 LIKE 子串匹配。
        if (results.Count < limit)
        {
            var likeResults = SearchLike(query, kind, limit - results.Count);
            foreach (var node in likeResults)
            {
                if (seen.Add(node.Id))
                    results.Add(node);
            }
        }

        // 第 3 层 – 精确名称匹配（幂等包含）。
        var exactResults = SearchExact(query, kind, limit);
        foreach (var node in exactResults)
        {
            if (seen.Add(node.Id) && results.Count < limit)
                results.Add(node);
        }

        return results;
    }

    /// <summary>
    /// FTS5 前缀匹配。权重：name=20, qualified_name=10,
    /// docstring=5, signature=5。使用 <c>bm25</c> 排名。
    /// </summary>
    private IReadOnlyList<Node> SearchFts5(string query, NodeKind? kind, int limit)
    {
        var results = new List<Node>();

        // 构建 FTS5 查询：转义特殊字符，添加 * 后缀进行前缀匹配。
        var safe = SearchPatternHelper.StripFts5SpecialChars(query);
        var ftsQuery = $"name:{safe}* OR qualified_name:{safe}* OR signature:{safe}*";

        // 如果查询包含点号（限定名），也尝试精确段匹配。
        if (query.Contains('.'))
            ftsQuery = $"qualified_name:{safe}* OR {ftsQuery}";
        if (query.Contains(':'))
            ftsQuery = $"qualified_name:{safe}* OR {ftsQuery}";

        string sql;
        if (kind is not null)
        {
            sql = @"
                SELECT n.*
                FROM nodes n
                INNER JOIN nodes_fts fts ON n.rowid = fts.rowid
                WHERE nodes_fts MATCH @ftsQuery
                  AND n.kind = @kind
                ORDER BY rank
                LIMIT @limit";
        }
        else
        {
            sql = @"
                SELECT n.*
                FROM nodes n
                INNER JOIN nodes_fts fts ON n.rowid = fts.rowid
                WHERE nodes_fts MATCH @ftsQuery
                ORDER BY rank
                LIMIT @limit";
        }

        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("@ftsQuery", ftsQuery);
        if (kind is not null)
            cmd.Parameters.AddWithValue("@kind", NodeKindToDb(kind.Value));
        cmd.Parameters.AddWithValue("@limit", limit);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            results.Add(ReadNode(reader));

        return results;
    }

    /// <summary>
    /// LIKE 子串匹配（通过 SQLite <c>LIKE</c> 实现不区分大小写，SQLite 的 LIKE 默认对 ASCII 不区分大小写）。
    /// 支持驼峰命名子模式，依据 PLAN 第 8.4 节：
    /// 缩写查询如 "SC" 展开为 "%S%C%" 以匹配
    /// "SomeClass"，而 "signIn" 分解为 "%sign%In%" 以
    /// 匹配 "handleSignIn"。
    /// </summary>
    private IReadOnlyList<Node> SearchLike(string query, NodeKind? kind, int limit)
    {
        var results = new List<Node>();
        var escaped = SearchPatternHelper.EscapeLike(query);
        var patterns = SearchPatternHelper.BuildCamelCaseLikePatterns(escaped);

        // 构建带 OR 模式分组的 WHERE 子句。
        var cmd = _connection.CreateCommand();
        Span<char> whereBuf = stackalloc char[512];
        var whereSb = new ValueStringBuilder(whereBuf);
        for (int i = 0; i < patterns.Count; i++)
        {
            if (i > 0)
                whereSb.Append(" OR ");
            string pn = $"@p{i}";
            whereSb.Append('(');
            whereSb.Append("name LIKE ");
            whereSb.Append(pn);
            whereSb.Append(" OR qualified_name LIKE ");
            whereSb.Append(pn);
            whereSb.Append(')');
            cmd.Parameters.AddWithValue(pn, patterns[i]);
        }
        string where = whereSb.ToString();

        var sql = kind is not null
            ? $@"SELECT * FROM nodes
                WHERE ({where})
                  AND kind = @kind
                ORDER BY CASE WHEN name = @exact THEN 0 ELSE 1 END, name
                LIMIT @limit"
            : $@"SELECT * FROM nodes
                WHERE ({where})
                ORDER BY CASE WHEN name = @exact THEN 0 ELSE 1 END, name
                LIMIT @limit";

        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("@exact", query);
        if (kind is not null)
            cmd.Parameters.AddWithValue("@kind", NodeKindToDb(kind.Value));
        cmd.Parameters.AddWithValue("@limit", limit);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            results.Add(ReadNode(reader));

        return results;
    }

    /// <summary>
    /// 精确名称匹配 – 捕获 BM25 排名可能推到截断线以下的符号。
    /// </summary>
    private IReadOnlyList<Node> SearchExact(string query, NodeKind? kind, int limit)
    {
        var results = new List<Node>();

        var sql = kind is not null
            ? @"SELECT * FROM nodes
                WHERE name = @exact AND kind = @kind
                LIMIT @limit"
            : @"SELECT * FROM nodes
                WHERE name = @exact
                LIMIT @limit";

        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("@exact", query);
        if (kind is not null)
            cmd.Parameters.AddWithValue("@kind", NodeKindToDb(kind.Value));
        cmd.Parameters.AddWithValue("@limit", limit);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            results.Add(ReadNode(reader));

        return results;
    }

    // ==================================================================
    //  内部辅助方法
    // ==================================================================

    /// <summary>
    /// 返回数据库中已存在的节点 id 集合。用于在批量插入前过滤悬空边引用。
    /// </summary>
    private HashSet<string> GetExistingNodeIds(IEnumerable<string> ids)
    {
        var result = new HashSet<string>();
        var list = ids.ToList();
        if (list.Count == 0) return result;

        const int chunk = 500;
        Span<char> phBuf2 = stackalloc char[4096];
        for (int offset = 0; offset < list.Count; offset += chunk)
        {
            var slice = list.Skip(offset).Take(chunk).ToList();
            var phSb2 = new ValueStringBuilder(phBuf2);
            for (int i = 0; i < slice.Count; i++)
            {
                if (i > 0) phSb2.Append(", ");
                phSb2.Append("@p");
                phSb2.AppendSpanFormattable(i);
            }
            var placeholders = phSb2.ToString();

            using var cmd = _connection.CreateCommand();
            cmd.CommandText = $"SELECT id FROM nodes WHERE id IN ({placeholders})";
            for (int i = 0; i < slice.Count; i++)
                cmd.Parameters.AddWithValue($"@p{i}", slice[i]);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                result.Add(reader.GetString(0));
        }

        return result;
    }

    // ==================================================================
    //  行映射器
    // ==================================================================

    internal static Node ReadNode(SqliteDataReader r)
    {
        return new Node
        {
            Id             = r.GetString(r.GetOrdinal("id")),
            Kind           = NodeKindFromDb(r.GetString(r.GetOrdinal("kind"))) ?? NodeKind.file,
            Name           = r.GetString(r.GetOrdinal("name")),
            QualifiedName = r.GetString(r.GetOrdinal("qualified_name")),
            FilePath       = r.GetString(r.GetOrdinal("file_path")),
            Language       = LanguageFromDb(r.GetString(r.GetOrdinal("language"))),
            StartLine      = r.GetInt32(r.GetOrdinal("start_line")),
            EndLine        = r.GetInt32(r.GetOrdinal("end_line")),
            StartColumn    = r.GetInt32(r.GetOrdinal("start_column")),
            EndColumn      = r.GetInt32(r.GetOrdinal("end_column")),
            Docstring      = r.IsDBNull(r.GetOrdinal("docstring"))      ? null : r.GetString(r.GetOrdinal("docstring")),
            Signature      = r.IsDBNull(r.GetOrdinal("signature"))      ? null : r.GetString(r.GetOrdinal("signature")),
            Visibility     = r.IsDBNull(r.GetOrdinal("visibility"))     ? null : r.GetString(r.GetOrdinal("visibility")),
            IsExported     = r.GetInt32(r.GetOrdinal("is_exported")) != 0,
            IsAsync        = r.GetInt32(r.GetOrdinal("is_async"))    != 0,
            IsStatic       = r.GetInt32(r.GetOrdinal("is_static"))   != 0,
            IsAbstract     = r.GetInt32(r.GetOrdinal("is_abstract")) != 0,
            Decorators     = r.IsDBNull(r.GetOrdinal("decorators"))     ? null : r.GetString(r.GetOrdinal("decorators")),
            TypeParameters = r.IsDBNull(r.GetOrdinal("type_parameters"))? null : r.GetString(r.GetOrdinal("type_parameters")),
            ReturnType     = r.IsDBNull(r.GetOrdinal("return_type"))    ? null : r.GetString(r.GetOrdinal("return_type")),
            UpdatedAt      = r.GetInt64(r.GetOrdinal("updated_at"))
        };
    }

    private static Edge ReadEdge(SqliteDataReader r)
    {
        return new Edge
        {
            Id         = r.GetInt64(r.GetOrdinal("id")),
            Source     = r.GetString(r.GetOrdinal("source")),
            Target     = r.GetString(r.GetOrdinal("target")),
            Kind       = EdgeKindFromDb(r.GetString(r.GetOrdinal("kind"))) ?? EdgeKind.calls,
            Metadata   = r.IsDBNull(r.GetOrdinal("metadata"))  ? null : r.GetString(r.GetOrdinal("metadata")),
            Line       = r.IsDBNull(r.GetOrdinal("line"))      ? null : r.GetInt32(r.GetOrdinal("line")),
            Col        = r.IsDBNull(r.GetOrdinal("col"))       ? null : r.GetInt32(r.GetOrdinal("col")),
            Provenance = r.IsDBNull(r.GetOrdinal("provenance")) ? null : r.GetString(r.GetOrdinal("provenance"))
        };
    }

    private static FileRecord ReadFileRecord(SqliteDataReader r)
    {
        return new FileRecord
        {
            Path        = r.GetString(r.GetOrdinal("path")),
            ContentHash = r.GetString(r.GetOrdinal("content_hash")),
            Language    = LanguageFromDb(r.GetString(r.GetOrdinal("language"))),
            Size        = r.GetInt64(r.GetOrdinal("size")),
            ModifiedAt  = r.GetInt64(r.GetOrdinal("modified_at")),
            IndexedAt   = r.GetInt64(r.GetOrdinal("indexed_at")),
            NodeCount   = r.GetInt32(r.GetOrdinal("node_count")),
            Errors      = r.IsDBNull(r.GetOrdinal("errors")) ? null : r.GetString(r.GetOrdinal("errors"))
        };
    }

    // ==================================================================
    //  SQL 常量
    // ==================================================================

    private const string _insertNodeSql = @"
        INSERT OR REPLACE INTO nodes
            (id, kind, name, qualified_name, file_path, language,
             start_line, end_line, start_column, end_column,
             docstring, signature, visibility,
             is_exported, is_async, is_static, is_abstract,
             decorators, type_parameters, return_type, updated_at)
        VALUES
            (@id, @kind, @name, @qualified_name, @file_path, @language,
             @start_line, @end_line, @start_column, @end_column,
             @docstring, @signature, @visibility,
             @is_exported, @is_async, @is_static, @is_abstract,
             @decorators, @type_parameters, @return_type, @updated_at)";

    private const string _insertEdgeSql = @"
        INSERT OR IGNORE INTO edges
            (source, target, kind, metadata, line, col, provenance)
        VALUES
            (@source, @target, @kind, @metadata, @line, @col, @provenance)";

    private const string _upsertFileSql = @"
        INSERT INTO files
            (path, content_hash, language, size, modified_at, indexed_at, node_count, errors)
        VALUES
            (@path, @content_hash, @language, @size, @modified_at, @indexed_at, @node_count, @errors)
        ON CONFLICT(path) DO UPDATE SET
            content_hash = excluded.content_hash,
            language     = excluded.language,
            size         = excluded.size,
            modified_at  = excluded.modified_at,
            indexed_at   = excluded.indexed_at,
            node_count   = excluded.node_count,
            errors       = excluded.errors";

    // ==================================================================
    //  参数辅助方法
    // ==================================================================

    private static void BindNodeParameters(SqliteCommand cmd, Node n)
    {
        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("@id",              n.Id);
        cmd.Parameters.AddWithValue("@kind",            NodeKindToDb(n.Kind));
        cmd.Parameters.AddWithValue("@name",            n.Name);
        cmd.Parameters.AddWithValue("@qualified_name",  n.QualifiedName);
        cmd.Parameters.AddWithValue("@file_path",       n.FilePath);
        cmd.Parameters.AddWithValue("@language",        LanguageToDb(n.Language));
        cmd.Parameters.AddWithValue("@start_line",      n.StartLine);
        cmd.Parameters.AddWithValue("@end_line",        n.EndLine);
        cmd.Parameters.AddWithValue("@start_column",    n.StartColumn);
        cmd.Parameters.AddWithValue("@end_column",      n.EndColumn);
        cmd.Parameters.AddWithValue("@docstring",       (object?)n.Docstring ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@signature",       (object?)n.Signature ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@visibility",      (object?)n.Visibility ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@is_exported",     n.IsExported ? 1L : 0L);
        cmd.Parameters.AddWithValue("@is_async",        n.IsAsync    ? 1L : 0L);
        cmd.Parameters.AddWithValue("@is_static",       n.IsStatic   ? 1L : 0L);
        cmd.Parameters.AddWithValue("@is_abstract",     n.IsAbstract ? 1L : 0L);
        cmd.Parameters.AddWithValue("@decorators",      (object?)n.Decorators ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@type_parameters", (object?)n.TypeParameters ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@return_type",     (object?)n.ReturnType ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@updated_at",      n.UpdatedAt);
    }

    /// <summary>
    /// 为节点插入一次性创建完整的参数集。调用者通过仅修改值来跨多行重用这些参数。
    /// </summary>
    private static SqliteParameter[] CreateNodeParameters(SqliteCommand cmd)
    {
        var names = new[]
        {
            "@id", "@kind", "@name", "@qualified_name", "@file_path", "@language",
            "@start_line", "@end_line", "@start_column", "@end_column",
            "@docstring", "@signature", "@visibility",
            "@is_exported", "@is_async", "@is_static", "@is_abstract",
            "@decorators", "@type_parameters", "@return_type", "@updated_at"
        };
        var parameters = new SqliteParameter[names.Length];
        for (int i = 0; i < names.Length; i++)
        {
            parameters[i] = new SqliteParameter(names[i], DBNull.Value);
            cmd.Parameters.Add(parameters[i]);
        }
        return parameters;
    }

    private static void SetNodeParameterValues(SqliteParameter[] p, Node n)
    {
        p[0].Value  = n.Id;
        p[1].Value  = NodeKindToDb(n.Kind);
        p[2].Value  = n.Name;
        p[3].Value  = n.QualifiedName;
        p[4].Value  = n.FilePath;
        p[5].Value  = LanguageToDb(n.Language);
        p[6].Value  = n.StartLine;
        p[7].Value  = n.EndLine;
        p[8].Value  = n.StartColumn;
        p[9].Value  = n.EndColumn;
        p[10].Value = (object?)n.Docstring      ?? DBNull.Value;
        p[11].Value = (object?)n.Signature      ?? DBNull.Value;
        p[12].Value = (object?)n.Visibility     ?? DBNull.Value;
        p[13].Value = n.IsExported ? 1L : 0L;
        p[14].Value = n.IsAsync    ? 1L : 0L;
        p[15].Value = n.IsStatic   ? 1L : 0L;
        p[16].Value = n.IsAbstract ? 1L : 0L;
        p[17].Value = (object?)n.Decorators     ?? DBNull.Value;
        p[18].Value = (object?)n.TypeParameters ?? DBNull.Value;
        p[19].Value = (object?)n.ReturnType     ?? DBNull.Value;
        p[20].Value = n.UpdatedAt;
    }

    private static void BindEdgeParameters(SqliteCommand cmd, Edge e)
    {
        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("@source",     e.Source);
        cmd.Parameters.AddWithValue("@target",     e.Target);
        cmd.Parameters.AddWithValue("@kind",       EdgeKindToDb(e.Kind));
        cmd.Parameters.AddWithValue("@metadata",   (object?)e.Metadata   ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@line",       (object?)e.Line       ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@col",        (object?)e.Col        ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@provenance", (object?)e.Provenance ?? DBNull.Value);
    }

    private static SqliteParameter[] CreateEdgeParameters(SqliteCommand cmd)
    {
        var names = new[]
        {
            "@source", "@target", "@kind", "@metadata", "@line", "@col", "@provenance"
        };
        var parameters = new SqliteParameter[names.Length];
        for (int i = 0; i < names.Length; i++)
        {
            parameters[i] = new SqliteParameter(names[i], DBNull.Value);
            cmd.Parameters.Add(parameters[i]);
        }
        return parameters;
    }

    private static void SetEdgeParameterValues(SqliteParameter[] p, Edge e)
    {
        p[0].Value = e.Source;
        p[1].Value = e.Target;
        p[2].Value = EdgeKindToDb(e.Kind);
        p[3].Value = (object?)e.Metadata   ?? DBNull.Value;
        p[4].Value = (object?)e.Line       ?? DBNull.Value;
        p[5].Value = (object?)e.Col        ?? DBNull.Value;
        p[6].Value = (object?)e.Provenance ?? DBNull.Value;
    }

    private static void BindFileParameters(SqliteCommand cmd, FileRecord f)
    {
        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("@path",         f.Path);
        cmd.Parameters.AddWithValue("@content_hash", f.ContentHash);
        cmd.Parameters.AddWithValue("@language",     LanguageToDb(f.Language));
        cmd.Parameters.AddWithValue("@size",         f.Size);
        cmd.Parameters.AddWithValue("@modified_at",  f.ModifiedAt);
        cmd.Parameters.AddWithValue("@indexed_at",   f.IndexedAt);
        cmd.Parameters.AddWithValue("@node_count",   f.NodeCount);
        cmd.Parameters.AddWithValue("@errors",       (object?)f.Errors ?? DBNull.Value);
    }
}
