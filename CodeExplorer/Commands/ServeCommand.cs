namespace CodeExplorer.Commands;

using System.CommandLine;
using System.Diagnostics;

/// <summary>
/// 启动 CodeExplorer 服务器进程：代理模式（--mcp）或守护进程模式（--daemon，隐藏选项）。
/// 两种模式都处理 SIGINT/SIGTERM 信号以实现优雅关闭。
/// </summary>
internal static class ServeCommand
{
    private const string Version = "1.0.0";

    public static Command Create()
    {
        var mcpOpt = new Option<bool>("--mcp")
        {
            Description = "Start as MCP proxy (stdio <-> socket forwarding)",
            Arity = ArgumentArity.Zero
        };
        var daemonOpt = new Option<bool>("--daemon")
        {
            Description = "Start as daemon process (socket listener + FileWatcher)",
            Arity = ArgumentArity.Zero
        };
        daemonOpt.Hidden = true;

        var cmd = new Command("serve", "Start CodeExplorer server")
        {
            mcpOpt, daemonOpt
        };

        cmd.SetAction(async (ParseResult parseResult, CancellationToken ct) =>
        {
            var path = parseResult.GetValue(CliContext.PathOption);
            var mcp = parseResult.GetValue(mcpOpt);
            var daemon = parseResult.GetValue(daemonOpt);

            if (mcp && daemon)
            {
                Console.Error.WriteLine(
                    "Cannot specify both --mcp and --daemon.");
                return;
            }
            if (!mcp && !daemon)
            {
                Console.Error.WriteLine(
                    "Specify --mcp (proxy) or --daemon (daemon).");
                return;
            }

            var projectRoot = CliContext.ResolveProjectPath(path);

            try
            {
                if (mcp)
                    await RunProxy(projectRoot, ct);
                else
                    await RunDaemon(projectRoot, ct);
            }
            catch (OperationCanceledException)
            {
                Console.Error.WriteLine("Shutdown complete.");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Serve failed: {ex.Message}");
                throw;
            }
        });

        return cmd;
    }

    // ==================================================================
    // 代理模式（--mcp）
    // ==================================================================

    private static async Task RunProxy(string projectRoot, CancellationToken ct)
    {
        Console.Error.WriteLine($"[proxy] Starting for project: {projectRoot}");

        // Proxy.RunAsync 处理完整的生命周期：
        // 1. 连接到已有的守护进程 socket
        // 2. 如果未找到，启动守护进程并重试
        // 3. 验证守护进程 hello（版本匹配）
        // 4. 发送 client-hello
        // 5. 双向 stdio <-> socket 转发
        // 使用当前进程的可执行文件路径作为守护进程的 exe。
        await Mcp.Proxy.RunAsync(projectRoot, Version, daemonExePath: null);
    }

    // ==================================================================
    // 守护进程模式（--daemon，隐藏选项）
    // ==================================================================

    private static async Task RunDaemon(string projectRoot, CancellationToken ct)
    {
        Console.Error.WriteLine($"[daemon] Starting for project: {projectRoot}");

        // 数据库工厂：打开一个带 WAL + PRAGMA 的 SQLite 连接。
        // 我们在这里打开原始连接（不通过 DatabaseConnection），以便
        // Daemon 独占管理其生命周期。schema 已在之前的
        // `init` 调用中初始化；如果没有，守护进程将在
        // 首次查询时优雅失败。
        Func<string, Microsoft.Data.Sqlite.SqliteConnection> dbFactory = (root) =>
        {
            var dir = Path.Combine(root, ".codeexplorer");
            var dbPath = Path.Combine(dir, "codeexplorer.db");

            var conn = new Microsoft.Data.Sqlite.SqliteConnection(
                $"Data Source={dbPath};Mode=ReadWriteCreate;Cache=Private");
            conn.Open();

            using var pragmaCmd = conn.CreateCommand();
            pragmaCmd.CommandText = "PRAGMA journal_mode=WAL;";
            pragmaCmd.ExecuteNonQuery();
            pragmaCmd.CommandText = "PRAGMA busy_timeout=5000;";
            pragmaCmd.ExecuteNonQuery();
            pragmaCmd.CommandText = "PRAGMA foreign_keys=ON;";
            pragmaCmd.ExecuteNonQuery();
            pragmaCmd.CommandText = "PRAGMA synchronous=NORMAL;";
            pragmaCmd.ExecuteNonQuery();
            pragmaCmd.CommandText = "PRAGMA cache_size=-8000;";
            pragmaCmd.ExecuteNonQuery();
            pragmaCmd.CommandText = "PRAGMA temp_store=MEMORY;";
            pragmaCmd.ExecuteNonQuery();
            pragmaCmd.CommandText = "PRAGMA mmap_size=268435456;";
            pragmaCmd.ExecuteNonQuery();

            return conn;
        };

        // 文件变更处理器：当 FileWatcher 检测到变化时，
        // 执行防抖并进行增量同步。
        Action<string>? onFileChanged = (changedPath) =>
        {
            var relative = Path.GetRelativePath(projectRoot, changedPath)
                .Replace('\\', '/');
            Console.Error.WriteLine(
                $"[daemon] File change detected: {relative} — triggering sync...");
            try
            {
                using var orchestrator =
                    Extraction.ExtractionOrchestrator.Open(projectRoot);
                orchestrator.Sync();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(
                    $"[daemon] Sync error after file change: {ex.Message}");
            }
        };

        // 创建并启动守护进程。
        // Daemon 负责自身的锁获取、socket 绑定、
        // 文件监视器、空闲超时以及客户端生命周期管理。
        var daemon = new Mcp.Daemon(
            projectRoot,
            Version,
            dbFactory,
            onFileChanged,
            idleTimeoutMs: 300_000);

        var result = await daemon.StartAsync(ct);

        if (!result.Listening)
        {
            // 一个健康的守护进程已在运行 —— 静默退出。
            if (result.Lock is not null)
            {
                Console.Error.WriteLine(
                    $"[daemon] Another daemon (pid {result.Lock.Pid}) " +
                    $"already serves this project. Exiting.");
            }
            else
            {
                Console.Error.WriteLine(
                    "[daemon] Could not acquire lock. Another daemon may be running.");
            }
            Environment.Exit(0);
        }

        // 守护进程现在正在监听并在后台处理连接。
        // 它会一直存活，直到空闲超时或收到信号。
        // 等待外部取消或守护进程关闭。
        var tcs = new TaskCompletionSource<bool>();
        await using var reg = ct.Register(() => tcs.TrySetResult(true));

        // 同时钩住进程退出事件以便优雅关闭。
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            tcs.TrySetResult(true);
        };

        await tcs.Task;

        await daemon.StopAsync("signal");
    }
}
