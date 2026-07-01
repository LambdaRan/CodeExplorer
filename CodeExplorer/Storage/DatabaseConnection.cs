namespace CodeExplorer.Storage;

using Microsoft.Data.Sqlite;

/// <summary>
/// 管理 SQLite 连接生命周期。以 WAL 模式打开，设置性能/安全 PRAGMAs，
/// 并在首次使用时应用嵌入式 schema。
/// </summary>
public sealed class DatabaseConnection : IDisposable
{
    private readonly SqliteConnection _connection;
    private bool _disposed;

    private DatabaseConnection(SqliteConnection connection)
    {
        _connection = connection;
    }

    /// <summary>
    /// 供 QueryBuilder 和其他存储层组件使用的底层
    /// <see cref="SqliteConnection"/>。
    /// </summary>
    public SqliteConnection Connection => _connection;

    // ------------------------------------------------------------------
    //  工厂方法
    // ------------------------------------------------------------------

    /// <summary>
    /// 打开（或创建）位于
    /// <c>{projectRoot}/.codeexplorer/codeexplorer.db</c> 的 SQLite
    /// 数据库，应用性能 PRAGMAs，并运行嵌入式 schema DDL。
    /// </summary>
    public static DatabaseConnection Open(string projectRoot)
    {
        var dir = Path.Combine(projectRoot, ".codeexplorer");
        Directory.CreateDirectory(dir);

        var dbPath = Path.Combine(dir, "codeexplorer.db");
        var connStr = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private
        }.ToString();

        var sqliteConn = new SqliteConnection(connStr);
        sqliteConn.Open();

        ApplyPragmas(sqliteConn);

        var db = new DatabaseConnection(sqliteConn);
        db.InitializeSchema();
        return db;
    }

    // ------------------------------------------------------------------
    //  PRAGMAs
    // ------------------------------------------------------------------

    private static void ApplyPragmas(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();

        // 预写式日志（WAL）– 允许在写入时并发读取。
        cmd.CommandText = "PRAGMA journal_mode=WAL;";
        cmd.ExecuteNonQuery();

        // 等待最多 5 秒，而不是在遇到 SQLITE_BUSY 时立即失败。
        cmd.CommandText = "PRAGMA busy_timeout=5000;";
        cmd.ExecuteNonQuery();

        // 强制外键约束。
        cmd.CommandText = "PRAGMA foreign_keys=ON;";
        cmd.ExecuteNonQuery();

        // NORMAL 级别在 WAL 模式下足够安全；FULL 级别不必要。
        cmd.CommandText = "PRAGMA synchronous=NORMAL;";
        cmd.ExecuteNonQuery();

        // 8 MB 页面缓存（负值 = KiB）。
        cmd.CommandText = "PRAGMA cache_size=-8000;";
        cmd.ExecuteNonQuery();

        // 将临时表/索引保留在内存中。
        cmd.CommandText = "PRAGMA temp_store=MEMORY;";
        cmd.ExecuteNonQuery();

        // 推荐在 WAL 模式下使用，以避免 WAL 文件过大。
        cmd.CommandText = "PRAGMA mmap_size=268435456;"; // 256 MiB
        cmd.ExecuteNonQuery();
    }

    // ------------------------------------------------------------------
    //  Schema 初始化
    // ------------------------------------------------------------------

    /// <summary>
    /// 读取嵌入的 <c>Storage/Schema.sql</c> 并在打开的连接上执行。
    /// 所有 DDL 使用 <c>IF NOT EXISTS</c>，因此多次调用也是安全的。
    /// 同时应用 FTS5 BM25 列权重配置（name=20，依据 PLAN 第 8.4 节）。
    /// </summary>
    public void InitializeSchema()
    {
        var sql = LoadEmbeddedSchema();
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();

        // 应用 FTS5 BM25 列权重：
        //   name=20.0, qualified_name=10.0, docstring=5.0, signature=5.0, id=0.0
        // 此操作是幂等的 — 重复项会被静默忽略。
        try
        {
            using var rankCmd = _connection.CreateCommand();
            rankCmd.CommandText =
                "INSERT INTO nodes_fts(nodes_fts, rank) " +
                "VALUES('rank', 'bm25(0.0, 20.0, 10.0, 5.0, 5.0)')";
            rankCmd.ExecuteNonQuery();
        }
        catch
        {
            // 排名配置已应用 — 可以安全忽略。
        }

        Migrations.RecordInitialSchema(_connection);
    }

    /// <summary>
    /// 返回嵌入的 Schema.sql 资源的原始文本。
    /// </summary>
    private static string LoadEmbeddedSchema()
    {
        var assembly = typeof(DatabaseConnection).Assembly;

        // 嵌入式资源的逻辑名称遵循
        // RootNamespace + 文件夹路径约定：
        //   CodeExplorer.Storage.Schema.sql
        const string resourceName = "CodeExplorer.Storage.Schema.sql";

        using var stream = assembly.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            // 回退方案 – 枚举所有资源以进行调试。
            var available = string.Join(", ", assembly.GetManifestResourceNames());
            throw new InvalidOperationException(
                $"Embedded resource '{resourceName}' not found. " +
                $"Available resources: [{available}]");
        }

        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    // ------------------------------------------------------------------
    //  IDisposable
    // ------------------------------------------------------------------

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        // 关闭前执行 WAL 检查点，以保持 WAL 文件较小。
        try
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            cmd.ExecuteNonQuery();
        }
        catch
        {
            // 尽力而为；连接可能已经断开。
        }

        _connection.Dispose();
    }
}
