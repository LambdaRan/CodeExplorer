namespace CodeExplorer.Mcp;

using Microsoft.Data.Sqlite;

/// <summary>
/// CodeExplorer MCP 服务器的公开 API。
///
/// 提供工厂方法以创建守护进程、代理或直连模式
/// 服务器。MCP 协议生命周期（initialize、tools/list、tools/call）
/// 由 <see cref="McpSession"/> 处理；工具分发交由
/// <see cref="CodeExploreNodeTool"/> 处理。
///
/// 在 <c>initialize</c> 响应中返回的中文使用指导
/// 告诉 AI 代理如何正确使用 <c>codeexplore_node</c> 工具。
/// </summary>
public static class CodeExplorerMcpServer
{
    /// <summary>
    /// 在 MCP <c>initialize</c> 响应中返回的完整服务器指令。
    /// 以中文编写，确保 AI 代理正确使用 codeexplore_node
    /// 工具（根据 PLAN 8.1）。
    /// </summary>
    public const string Instructions = """
        CodeExplorer 是一个代码知识图谱工具，基于 tree-sitter 解析源码，存储在 SQLite 中。

        ## codeexplore_node — 主工具

        两种模式：

        ### 文件读取模式（传 `file`，不传 `symbol`）
        - 像 Read 工具一样读文件源码（带行号），附带"哪些文件依赖了它"
        - 支持 `offset`/`limit` 分页（和 Read 完全相同）
        - `symbolsOnly: true` 只返回符号列表，不返回源码
        - 用这个替代 Read 工具——更快，而且附带 blast radius

        ### 符号读取模式（传 `symbol`）
        - `includeCode: false`（默认）：返回位置 + 签名 + 调用者/被调用者 trail
        - `includeCode: true`：额外返回完整代码体
        - `kind` 参数可过滤符号类型（function|method|class|interface|struct|enum）
        - 模糊名称返回所有匹配定义的代码体（无需 Read 找重载）
        - 传 `file` 或 `line` 可精准定位
        - 容器符号（class/struct/interface/enum）返回结构概览（成员列表），不返回完整文件

        > **重要**：codeexplore_node 返回的源码视为已经 Read 过，不要重复打开。
        """;

    /// <summary>
    /// 当前版本字符串。用于守护进程/代理握手时的版本检查和
    /// initialize 响应中的服务器信息。
    /// </summary>
    public static string Version { get; set; } = "1.0.0";

    /// <summary>
    /// 以守护进程模式运行。获取锁、绑定套接字、
    /// 启动文件监视器，并服务 MCP 连接，直到空闲超时或收到信号。
    /// </summary>
    /// <param name="projectRoot">项目根目录。</param>
    /// <param name="dbFactory">创建项目 SQLite 连接的工厂方法。</param>
    /// <param name="onFileChanged">监控文件变更时调用的回调（已去抖）。</param>
    /// <param name="idleTimeoutMs">空闲超时时间（毫秒），默认 300 秒。</param>
    public static async Task RunDaemonAsync(
        string projectRoot,
        Func<string, SqliteConnection>? dbFactory = null,
        Action<string>? onFileChanged = null,
        int idleTimeoutMs = 300_000)
    {
        var daemon = new Daemon(
            projectRoot, Version, dbFactory, onFileChanged, idleTimeoutMs);

        var result = await daemon.StartAsync();

        if (!result.Listening && result.Lock is not null)
        {
            // 已有健康的守护进程正在运行——静默退出。
            await Console.Error.WriteLineAsync(
                $"[CodeExplorer daemon] Another daemon (pid {result.Lock.Pid}) " +
                $"already serves this project. Exiting.");
            Environment.Exit(0);
        }

        // 守护进程现在正在监听。它将保持存活直到
        // 空闲超时或收到信号。此调用会阻塞直到关闭。
        await Task.Delay(Timeout.Infinite);
    }

    /// <summary>
    /// 以代理模式运行。连接到守护进程套接字，必要时
    /// 启动守护进程，并将 stdio ↔ socket 管道连接。
    /// 这是 MCP 宿主启动的命令：<c>codeexplorer serve --mcp</c>。
    /// </summary>
    /// <param name="projectRoot">项目根目录。</param>
    /// <param name="daemonExePath">codeexplorer 可执行文件路径（用于启动守护进程）。</param>
    public static async Task RunProxyAsync(
        string projectRoot,
        string? daemonExePath = null)
    {
        await Proxy.RunAsync(projectRoot, Version, daemonExePath);
    }

    /// <summary>
    /// 以直连模式运行（单进程、stdio MCP）。作为守护进程
    /// 不可用或已禁用时的后备方案。从 stdin 读取 JSON-RPC，
    /// 写入 stdout，使用换行分隔的帧格式。
    /// </summary>
    /// <param name="projectRoot">项目根目录。</param>
    /// <param name="dbFactory">创建 SQLite 连接的工厂方法。</param>
    public static async Task RunDirectAsync(
        string projectRoot,
        Func<string, SqliteConnection>? dbFactory = null)
    {
        SqliteConnection? db = null;
        if (dbFactory is not null)
        {
            try { db = dbFactory(projectRoot); }
            catch (Exception ex)
            {
                await Console.Error.WriteLineAsync(
                    $"[CodeExplorer MCP] Failed to open database: {ex.Message}");
            }
        }

        // 使用 stdin/stdout 作为传输流。
        // 在直连模式下使用换行分隔的 JSON-RPC（非帧协议），
        // 因为这是 MCP 宿主对 stdio 的期望格式。
        using var stdin = Console.OpenStandardInput();
        using var stdout = Console.OpenStandardOutput();

        var transport = new StdioTransport(stdin, stdout);
        var session = new McpSession(transport, db, projectRoot,
            onDispose: () => Environment.Exit(0));

        // 注册信号处理器以实现优雅关闭。
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            session.Stop();
        };

        var sessionTask = session.StartAsync();

        // 等待会话结束（传输关闭或收到信号）。
        await sessionTask;
    }
}

/// <summary>
/// 直连模式的最小化 stdio 传输（换行分隔的 JSON-RPC）。
/// 从 stdin 读取行并写入 stdout。仅作为守护进程不可用时的
/// 后备方案。
/// </summary>
internal sealed class StdioTransport : SocketTransport
{
    private readonly Stream _stdin;
    private readonly Stream _stdout;
    private readonly StreamReader _reader;
    private static readonly byte[] s_newline = { (byte)'\n' };

    public StdioTransport(Stream stdin, Stream stdout)
        : base(stdin)
    {
        _stdin = stdin;
        _stdout = stdout;
        _reader = new StreamReader(stdin, System.Text.Encoding.UTF8, false);
    }

    /// <summary>
    /// 启动读取循环（换行分隔，非帧协议）。
    /// </summary>
    public new async Task StartAsync(MessageHandler handler)
    {
        try
        {
            while (!_stopped)
            {
                string? line = await _reader.ReadLineAsync();
                if (line is null) break; // EOF

                line = line.Trim();
                if (line.Length == 0) continue;

                JsonRpcMessage? message;
                try
                {
                    message = System.Text.Json.JsonSerializer.Deserialize<JsonRpcMessage>(line);
                }
                catch
                {
                    // 解析错误——静默跳过（MCP 宿主会重试）。
                    continue;
                }

                if (message is null || message.Method is null) continue;

                var responder = new JsonRpcResponder(this, message);
                try
                {
                    await handler(message, responder);
                }
                catch (Exception ex)
                {
                    await WriteErrorAsync(message.Id, -32603,
                        $"Internal error: {ex.Message}");
                }
            }
        }
        catch (IOException) { /* stdin 已关闭 */ }
        catch (ObjectDisposedException) { /* 已释放 */ }
        finally
        {
            Stop();
        }
    }

    /// <summary>
    /// 将 JSON-RPC 响应以换行分隔的行写入 stdout。
    /// </summary>
    public override async Task SendAsync(JsonRpcResponse response)
    {
        if (_stopped) return;

        string json = System.Text.Json.JsonSerializer.Serialize(
            response, FrameProtocol.JsonOptions);
        try
        {
            byte[] jsonBytes = System.Text.Encoding.UTF8.GetBytes(json);
            await _stdout.WriteAsync(jsonBytes);
            await _stdout.WriteAsync(s_newline);
            await _stdout.FlushAsync();
        }
        catch { /* stdout 已关闭 */ }
    }

    private async Task WriteErrorAsync(string? id, int code, string message)
    {
        await SendAsync(new JsonRpcResponse
        {
            Jsonrpc = "2.0",
            Id = id,
            Error = new JsonRpcError { Code = code, Message = message },
        });
    }
}
