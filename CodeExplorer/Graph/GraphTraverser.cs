namespace CodeExplorer.Graph;

using Microsoft.Data.Sqlite;
using CodeExplorer.Core;
using CodeExplorer.Storage;

/// <summary>
/// 遍历代码知识图谱，以回答调用者/被调用者/所属文件/文件依赖查询。
///
/// 所有公共方法都会从结果中过滤掉 <see cref="NodeKind.file"/> 节点，
/// 依据 PLAN — 文件节点仅用于作用域锚定。
/// </summary>
public sealed class GraphTraverser
{
    private readonly QueryBuilder _queryBuilder;

    public GraphTraverser(QueryBuilder queryBuilder)
    {
        _queryBuilder = queryBuilder ?? throw new ArgumentNullException(nameof(queryBuilder));
    }

    private SqliteConnection Connection => _queryBuilder.Connection;

    // ==================================================================
    //  公共 API
    // ==================================================================

    /// <summary>
    /// 调用给定 <paramref name="nodeId"/> 的节点。
    /// </summary>
    public IReadOnlyList<Node> GetCallers(string nodeId)
    {
        using var cmd = Connection.CreateCommand();
        cmd.CommandText = @"
            SELECT DISTINCT n.*
            FROM edges e
            INNER JOIN nodes n ON n.id = e.source
            WHERE e.target = @nodeId
              AND e.kind = 'calls'
              AND n.kind != 'file'
            ORDER BY n.name";

        cmd.Parameters.AddWithValue("@nodeId", nodeId);

        var results = new List<Node>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            results.Add(ReadNode(reader));
        return results;
    }

    /// <summary>
    /// 给定 <paramref name="nodeId"/> 调用的节点。
    /// </summary>
    public IReadOnlyList<Node> GetCallees(string nodeId)
    {
        using var cmd = Connection.CreateCommand();
        cmd.CommandText = @"
            SELECT DISTINCT n.*
            FROM edges e
            INNER JOIN nodes n ON n.id = e.target
            WHERE e.source = @nodeId
              AND e.kind = 'calls'
              AND n.kind != 'file'
            ORDER BY n.name";

        cmd.Parameters.AddWithValue("@nodeId", nodeId);

        var results = new List<Node>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            results.Add(ReadNode(reader));
        return results;
    }

    /// <summary>
    /// 返回包含 <paramref name="nodeId"/> 的文件路径，
    /// 查找失败时返回 <c>null</c>。
    /// </summary>
    /// <remarks>
    /// 沿着 <c>contains</c> 边从文件根节点走到符号节点。
    /// 父节点（kind=file）在其他公共方法中从不返回，
    /// 但其 <c>file_path</c> 在此处暴露，因为调用者需要定位源文件。
    /// </remarks>
    public string? GetContainingFile(string nodeId)
    {
        using var cmd = Connection.CreateCommand();
        cmd.CommandText = @"
            SELECT n.file_path
            FROM edges e
            INNER JOIN nodes n ON n.id = e.source
            WHERE e.target = @nodeId
              AND e.kind = 'contains'
              AND n.kind = 'file'
            LIMIT 1";

        cmd.Parameters.AddWithValue("@nodeId", nodeId);

        var result = cmd.ExecuteScalar();
        return result as string ?? result?.ToString();
    }

    /// <summary>
    /// 返回给定文件所依赖的文件路径集合
    /// （即包含给定文件调用、导入或引用的符号的文件）。
    /// 输入文件本身会从结果中排除。
    /// </summary>
    public IReadOnlyList<string> GetFileDependencies(string filePath)
    {
        var results = new HashSet<string>();

        using var cmd = Connection.CreateCommand();
        cmd.CommandText = @"
            SELECT DISTINCT dep.file_path
            FROM nodes src
            INNER JOIN edges e ON e.source = src.id
            INNER JOIN nodes dep ON dep.id = e.target
            WHERE src.file_path = @filePath
              AND src.kind != 'file'
              AND dep.kind != 'file'
              AND dep.file_path != @filePath
              AND e.kind IN ('calls', 'imports', 'references')
            UNION
            SELECT DISTINCT dep.file_path
            FROM nodes src
            INNER JOIN edges e ON e.target = src.id
            INNER JOIN nodes dep ON dep.id = e.source
            WHERE src.file_path = @filePath
              AND src.kind != 'file'
              AND dep.kind != 'file'
              AND dep.file_path != @filePath
              AND e.kind IN ('calls', 'imports', 'references')
            ORDER BY 1";

        cmd.Parameters.AddWithValue("@filePath", filePath);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            results.Add(reader.GetString(0));

        return results.ToList();
    }

    /// <summary>
    /// 返回与给定文件中任何节点直接连接的所有节点
    /// （通过调用/导入/引用），排除 file 类型的节点。
    /// </summary>
    public IReadOnlyList<Node> GetFileConnectedNodes(string filePath)
    {
        var results = new List<Node>();
        var seen = new HashSet<string>();

        using var cmd = Connection.CreateCommand();
        cmd.CommandText = @"
            SELECT DISTINCT dep.*
            FROM nodes src
            INNER JOIN edges e ON e.source = src.id
            INNER JOIN nodes dep ON dep.id = e.target
            WHERE src.file_path = @filePath
              AND src.kind != 'file'
              AND dep.kind != 'file'
              AND e.kind IN ('calls', 'imports', 'references')
            UNION
            SELECT DISTINCT dep.*
            FROM nodes src
            INNER JOIN edges e ON e.target = src.id
            INNER JOIN nodes dep ON dep.id = e.source
            WHERE src.file_path = @filePath
              AND src.kind != 'file'
              AND dep.kind != 'file'
              AND e.kind IN ('calls', 'imports', 'references')
            ORDER BY dep.file_path, dep.start_line";

        cmd.Parameters.AddWithValue("@filePath", filePath);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var node = ReadNode(reader);
            if (seen.Add(node.Id))
                results.Add(node);
        }

        return results;
    }

    /// <summary>
    /// 返回 <paramref name="nodeId"/> 的所有调用者和被调用者节点，
    /// 排除 file 类型的节点。用于构建本地调用图。
    /// </summary>
    public IReadOnlyList<Node> GetCallNeighbors(string nodeId)
    {
        var results = new List<Node>();
        var seen = new HashSet<string>();

        // 调用者
        using (var cmd = Connection.CreateCommand())
        {
            cmd.CommandText = @"
                SELECT DISTINCT n.*
                FROM edges e
                INNER JOIN nodes n ON n.id = e.source
                WHERE e.target = @nodeId
                  AND e.kind = 'calls'
                  AND n.kind != 'file'";
            cmd.Parameters.AddWithValue("@nodeId", nodeId);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var node = ReadNode(reader);
                if (seen.Add(node.Id))
                    results.Add(node);
            }
        }

        // 被调用者
        using (var cmd = Connection.CreateCommand())
        {
            cmd.CommandText = @"
                SELECT DISTINCT n.*
                FROM edges e
                INNER JOIN nodes n ON n.id = e.target
                WHERE e.source = @nodeId
                  AND e.kind = 'calls'
                  AND n.kind != 'file'";
            cmd.Parameters.AddWithValue("@nodeId", nodeId);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var node = ReadNode(reader);
                if (seen.Add(node.Id))
                    results.Add(node);
            }
        }

        return results;
    }

    /// <summary>
    /// 返回 <paramref name="nodeId"/> 的容器符号
    /// （class/struct/interface/enum），或返回 <c>null</c>。
    /// 沿 <c>contains</c> 边向上遍历。
    /// </summary>
    public Node? GetContainerSymbol(string nodeId)
    {
        using var cmd = Connection.CreateCommand();
        cmd.CommandText = @"
            SELECT n.*
            FROM edges e
            INNER JOIN nodes n ON n.id = e.source
            WHERE e.target = @nodeId
              AND e.kind = 'contains'
              AND n.kind != 'file'
            LIMIT 1";

        cmd.Parameters.AddWithValue("@nodeId", nodeId);

        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadNode(reader) : null;
    }

    /// <summary>
    /// 返回 <paramref name="nodeId"/> 包含的所有节点
    /// （<see cref="GetContainerSymbol"/> 的逆操作）。
    /// 仅对 class/struct/interface/enum/file 节点有意义。
    /// </summary>
    public IReadOnlyList<Node> GetContainedNodes(string nodeId)
    {
        var results = new List<Node>();

        using var cmd = Connection.CreateCommand();
        cmd.CommandText = @"
            SELECT n.*
            FROM edges e
            INNER JOIN nodes n ON n.id = e.target
            WHERE e.source = @nodeId
              AND e.kind = 'contains'
              AND n.kind != 'file'
            ORDER BY n.start_line";
        cmd.Parameters.AddWithValue("@nodeId", nodeId);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            results.Add(ReadNode(reader));

        return results;
    }

    // ==================================================================
    //  私有辅助方法
    // ==================================================================

    private static Node ReadNode(SqliteDataReader r) =>
        QueryBuilder.ReadNode(r);
}
