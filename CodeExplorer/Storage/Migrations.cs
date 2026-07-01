namespace CodeExplorer.Storage;

using Microsoft.Data.Sqlite;

/// <summary>
/// 通过 <c>schema_versions</c> 表跟踪并应用 schema 迁移。
///
/// 初始 schema（v1）由 <see cref="DatabaseConnection"/>
/// 通过嵌入的 Schema.sql 应用。未来版本可以在此添加为
/// 增量 SQL，按版本号索引。
/// </summary>
public static class Migrations
{
    /// <summary>
    /// 迁移的有序列表。每个元组为
    /// （<c>version</c>，<c>description</c>，<c>sql</c>）。
    /// 版本 1 是初始 DDL，通过嵌入式资源单独处理；
    /// 此处列出仅用于记录。
    /// </summary>
    private static readonly (int Version, string Description, string? Sql)[] _migrations =
    [
        (1, "Initial schema (tables, indexes, FTS5, triggers)", null)
        // 未来的迁移：
        // (2, "Add column X to nodes table", "ALTER TABLE nodes ADD COLUMN ..."),
        // (3, "Create index on ...",              "CREATE INDEX IF NOT EXISTS ..."),
    ];

    // ------------------------------------------------------------------
    //  公共 API
    // ------------------------------------------------------------------

    /// <summary>
    /// 返回 <c>schema_versions</c> 中记录的最高 schema 版本，
    /// 如果表为空或不存在则返回 0。
    /// </summary>
    public static int GetCurrentVersion(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(MAX(version), 0) FROM schema_versions";
        var result = cmd.ExecuteScalar();
        return result is long l ? (int)l : Convert.ToInt32(result ?? 0);
    }

    /// <summary>
    /// 应用所有版本大于当前记录版本的迁移。
    /// 每次启动时调用都是安全的。
    /// </summary>
    public static void ApplyPending(SqliteConnection connection)
    {
        var current = GetCurrentVersion(connection);

        foreach (var (version, description, sql) in _migrations)
        {
            if (version <= current) continue;

            if (string.IsNullOrWhiteSpace(sql))
                throw new InvalidOperationException(
                    $"Migration v{version} ('{description}') has no SQL body.");

            using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();

            RecordVersion(connection, version, description);
        }
    }

    // ------------------------------------------------------------------
    //  内部辅助方法
    // ------------------------------------------------------------------

    /// <summary>
    /// 记录版本 1（初始嵌入式 DDL）已被应用。
    /// 由 <see cref="DatabaseConnection"/> 在执行 Schema.sql 后调用。
    /// 仅当记录不存在时才插入（幂等）。
    /// </summary>
    internal static void RecordInitialSchema(SqliteConnection connection)
    {
        var current = GetCurrentVersion(connection);
        if (current >= 1) return;

        RecordVersion(connection, 1, "Initial schema");
    }

    /// <summary>
    /// 为给定迁移向 <c>schema_versions</c> 插入一行。
    /// </summary>
    private static void RecordVersion(
        SqliteConnection connection,
        int version,
        string description)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            @"INSERT OR IGNORE INTO schema_versions (version, applied_at, description)
              VALUES (@version, @applied_at, @description)";

        cmd.Parameters.AddWithValue("@version", version);
        cmd.Parameters.AddWithValue("@applied_at", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("@description", description);
        cmd.ExecuteNonQuery();
    }
}
