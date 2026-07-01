namespace CodeExplorer.Commands;

using System.CommandLine;

/// <summary>
/// 显示索引统计信息：文件数量、符号数量、边数量、
/// 语言分布、数据库大小以及最后索引时间戳。
/// </summary>
internal static class StatusCommand
{
    public static Command Create()
    {
        var cmd = new Command("status", "Show index statistics");

        cmd.SetAction(async (ParseResult parseResult, CancellationToken ct) =>
        {
            var path = parseResult.GetValue(CliContext.PathOption);
            var projectRoot = CliContext.ResolveProjectPath(path);

            var codeExplorerDir = CliContext.GetCodeExplorerDir(projectRoot);
            if (!Directory.Exists(codeExplorerDir))
            {
                Console.Error.WriteLine(
                    $".codeexplorer/ not found in {projectRoot}. " +
                    "Run 'codeexplorer init' first.");
                return;
            }
            var dbPath = Path.Combine(codeExplorerDir, "codeexplorer.db");
            if (!File.Exists(dbPath))
            {
                Console.Error.WriteLine(
                    $"Database not found at {dbPath}. " +
                    "Run 'codeexplorer init' first.");
                return;
            }

            var stats = await GetStats(projectRoot, ct);

            Console.WriteLine($"Project: {projectRoot}");
            Console.WriteLine();
            Console.WriteLine("----- Index -----");
            Console.WriteLine($"  Files:   {stats.FileCount:N0}");
            Console.WriteLine($"  Nodes:   {stats.NodeCount:N0}");
            Console.WriteLine($"  Edges:   {stats.EdgeCount:N0}");
            Console.WriteLine($"  DB size: {FormatBytes(stats.DbSizeBytes)}");

            if (stats.LastIndexedAt > 0)
            {
                var dt = DateTimeOffset
                    .FromUnixTimeMilliseconds(stats.LastIndexedAt).LocalDateTime;
                Console.WriteLine($"  Last indexed: {dt:yyyy-MM-dd HH:mm:ss}");
            }
            else
            {
                Console.WriteLine("  Last indexed: never");
            }

            if (stats.LanguageDistribution.Count > 0)
            {
                Console.WriteLine();
                Console.WriteLine("----- Languages -----");
                foreach (var (lang, count) in
                    stats.LanguageDistribution.OrderByDescending(kv => kv.Value))
                    Console.WriteLine($"  {lang,-12} {count,6:N0} nodes");
            }

            if (stats.KindDistribution.Count > 0)
            {
                Console.WriteLine();
                Console.WriteLine("----- Symbols -----");
                foreach (var (kind, count) in
                    stats.KindDistribution.OrderByDescending(kv => kv.Value))
                    Console.WriteLine($"  {(kind == "class_" ? "class" : kind),-12} {count,6:N0}");
            }
        });

        return cmd;
    }

    private sealed class IndexStats
    {
        public int FileCount { get; set; }
        public int NodeCount { get; set; }
        public int EdgeCount { get; set; }
        public long DbSizeBytes { get; set; }
        public long LastIndexedAt { get; set; }
        public Dictionary<string, int> LanguageDistribution { get; set; } = new();
        public Dictionary<string, int> KindDistribution { get; set; } = new();
    }

    private static async Task<IndexStats> GetStats(
        string projectRoot, CancellationToken ct)
    {
        using var db = Storage.DatabaseConnection.Open(projectRoot);
        var qb = new Storage.QueryBuilder(db.Connection);

        var stats = new IndexStats
        {
            FileCount = qb.GetFileCount(),
            NodeCount = qb.GetTotalNodeCount(),
            EdgeCount = qb.GetTotalEdgeCount(),
            DbSizeBytes = qb.GetDatabaseSize(),
        };

        // 语言分布（按节点数量统计）。
        stats.LanguageDistribution = new Dictionary<string, int>(
            qb.GetNodeCountByLanguage());

        // 种类分布。
        using (var cmd = db.Connection.CreateCommand())
        {
            cmd.CommandText =
                "SELECT kind, COUNT(*) FROM nodes GROUP BY kind ORDER BY COUNT(*) DESC";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var kind = reader.GetString(0);
                var count = reader.GetInt32(1);
                stats.KindDistribution[kind] = count;
            }
        }

        // 最后索引时间戳。
        var lastIndexed = qb.GetMetadata("last_indexed_at");
        if (lastIndexed is not null && long.TryParse(lastIndexed, out var ts))
            stats.LastIndexedAt = ts;

        await Task.CompletedTask;
        ct.ThrowIfCancellationRequested();
        return stats;
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:F1} KiB",
        < 1024 * 1024 * 1024 => $"{bytes / (1024.0 * 1024.0):F1} MiB",
        _ => $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GiB"
    };
}
