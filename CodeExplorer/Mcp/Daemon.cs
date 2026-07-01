namespace CodeExplorer.Mcp;

using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

/// <summary>
/// 守护进程 pid 锁文件的结构化内容。一个 JSON 文件，
/// 同时作为互斥锁和进程信息记录
/// （对应 codegraph 的 DaemonLockInfo）。
/// </summary>
public sealed class DaemonLockInfo
{
    public int Pid { get; init; }
    public string Version { get; init; } = string.Empty;
    public string SocketPath { get; init; } = string.Empty;
    public long StartedAt { get; init; } // UTC 毫秒
}

/// <summary>
/// 共享的 MCP 守护进程——每个项目根目录一个实例。
///
/// 持有 SQLite 连接（WAL）、FileSystemWatcher 和套接字
/// 监听器。每个已连接的代理获得一个独立会话；所有会话
/// 共享同一个数据库和文件监视器。
///
/// 生命周期：
///   1. 获取原子锁（File.Move 临时文件 → daemon.pid）。
///   2. 绑定套接字（Windows 为命名管道，其他平台为 Unix 域套接字）。
///   3. 接受连接；每个连接创建一个 MCP 会话。
///   4. 当最后一个客户端断开时，启动空闲计时器（默认 300 秒）。
///   5. 空闲超时或收到 SIGTERM 时，清理锁文件并退出。
/// </summary>
public sealed class Daemon : IAsyncDisposable
{
    private const int DefaultIdleTimeoutMs = 300_000;
    private const int FileWatcherDebounceMs = 300;
    private const int MaxHelloLineBytes = 4096;

    private readonly string _projectRoot;
    private readonly string _codeExplorerDir;
    private readonly string _lockFilePath;
    private readonly string _socketPath;
    private readonly string _version;
    private readonly int _idleTimeoutMs;

    private readonly object _lock = new();
    private readonly HashSet<McpSession> _clients = new();
    private CancellationTokenSource? _idleCts;
    private CancellationTokenSource? _shutdownCts;

    private bool _stopping;
    private Socket? _listener;
    private NamedPipeServerStream? _pipeServer;
    private SqliteConnection? _dbConnection;
    private FileSystemWatcher? _fileWatcher;
    private DateTime _lastFileEvent = DateTime.MinValue;
    private Timer? _debounceTimer;

    // 当 Storage/Graph 层存在后将被注入的抽象。
    private readonly Func<string, SqliteConnection>? _dbFactory;
    private readonly Action<string>? _onFileChanged;

    public Daemon(
        string projectRoot,
        string version,
        Func<string, SqliteConnection>? dbFactory = null,
        Action<string>? onFileChanged = null,
        int idleTimeoutMs = DefaultIdleTimeoutMs)
    {
        _projectRoot = Path.GetFullPath(projectRoot);
        _codeExplorerDir = Path.Combine(_projectRoot, ".codeexplorer");
        _lockFilePath = Path.Combine(_codeExplorerDir, "daemon.pid");
        _socketPath = GetDaemonSocketPath(_projectRoot);
        _version = version;
        _idleTimeoutMs = idleTimeoutMs;
        _dbFactory = dbFactory;
        _onFileChanged = onFileChanged;
    }

    // ======================================================================
    // 套接字路径辅助方法
    // ======================================================================

    /// <summary>
    /// 计算给定项目根目录的套接字路径。确定性计算：
    /// 独立进程会收敛到相同路径。
    /// </summary>
    public static string GetDaemonSocketPath(string projectRoot)
    {
        if (OperatingSystem.IsWindows())
        {
            // 命名管道: \\.\pipe\codeexplorer-<hash>
            string hash = ComputeProjectHash(projectRoot);
            return $@"\\.\pipe\codeexplorer-{hash}";
        }
        else
        {
            // Unix 域套接字: .codeexplorer/daemon.sock
            return Path.Combine(
                Path.GetFullPath(projectRoot), ".codeexplorer", "daemon.sock");
        }
    }

    /// <summary>
    /// 获取项目根目录对应的守护进程 pid 锁文件路径。
    /// </summary>
    public static string GetDaemonPidPath(string projectRoot)
    {
        return Path.Combine(
            Path.GetFullPath(projectRoot), ".codeexplorer", "daemon.pid");
    }

    private static string ComputeProjectHash(string projectRoot)
    {
        // 16 个十六进制字符，跨进程稳定
        var bytes = System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes(Path.GetFullPath(projectRoot)));
        return Convert.ToHexStringLower(bytes)[..16];
    }

    // ======================================================================
    // 锁文件
    // ======================================================================

    /// <summary>
    /// 原子性地创建守护进程 pid 文件，其中包含完整的记录。
    /// 获取锁成功时返回 <c>true</c>；锁已被
    /// 活跃守护进程持有时返回 <c>false</c>。
    ///
    /// 策略（对应 codegraph）：将完整记录写入名为
    /// <c>daemon.pid.{pid}.tmp</c> 的临时文件，然后执行
    /// <c>File.Move(tmp, daemon.pid, overwrite: false)</c>。
    /// 在 Windows 上此操作是原子的；在 POSIX 上依赖
    /// 同一文件系统内 rename 的原子性。
    /// </summary>
    public static AcquireLockResult TryAcquireLock(string projectRoot, string version)
    {
        string codeExplorerDir = Path.Combine(Path.GetFullPath(projectRoot), ".codeexplorer");
        Directory.CreateDirectory(codeExplorerDir);

        string pidPath = Path.Combine(codeExplorerDir, "daemon.pid");
        string tempPath = $"{pidPath}.{Environment.ProcessId}.tmp";

        var info = new DaemonLockInfo
        {
            Pid = Environment.ProcessId,
            Version = version,
            SocketPath = GetDaemonSocketPath(projectRoot),
            StartedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };

        try
        {
            // 先将完整记录写入临时文件。
            string json = JsonSerializer.Serialize(info);
            File.WriteAllText(tempPath, json, Encoding.UTF8);

            // 原子移动：如果目标已存在则失败。
            File.Move(tempPath, pidPath, overwrite: false);
            return new AcquireLockResult(true, pidPath, info, null);
        }
        catch (IOException)
        {
            // 目标已存在——另一个守护进程抢先了一步。
            CleanupTempFile(tempPath);
            DaemonLockInfo? existing = ReadLockInfo(pidPath);
            return new AcquireLockResult(false, pidPath, info, existing);
        }
        finally
        {
            CleanupTempFile(tempPath);
        }
    }

    /// <summary>
    /// 检查 <paramref name="pid"/> 所标识的进程是否存活。
    /// 在 Windows 上使用 Process.GetProcessById；在 POSIX 上发送信号 0。
    /// </summary>
    public static bool IsProcessAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false; // 进程不存在
        }
        catch (InvalidOperationException)
        {
            return true; // 进程存在但无法访问——视为存活
        }
    }

    /// <summary>
    /// 移除过期的 pid 文件，但仅当持有者已死亡时。
    /// 在删除前重新读取文件，以确保不会删除
    /// 存活守护进程在此期间（重新）获取的锁。
    /// </summary>
    public static bool ClearStaleLock(string pidPath, int? expectedDeadPid = null)
    {
        try
        {
            var info = ReadLockInfo(pidPath);
            if (info is not null)
            {
                if (expectedDeadPid.HasValue && info.Pid != expectedDeadPid.Value)
                    return false; // 不同 pid 接管了
                if (info.Pid > 0 && IsProcessAlive(info.Pid))
                    return false; // 持有者仍存活
            }
            File.Delete(pidPath);
            return true;
        }
        catch (FileNotFoundException)
        {
            return true; // 已经不存在了
        }
    }

    // ======================================================================
    // 启动 / 停止
    // ======================================================================

    /// <summary>
    /// 获取锁、绑定套接字、打开数据库、启动文件
    /// 监视器，并开始接受连接。在套接字进入监听状态后返回
    /// （守护进程将保持存活直到空闲超时或收到信号）。
    /// </summary>
    public async Task<DaemonStartResult> StartAsync(CancellationToken outerCt = default)
    {
        // 1. 获取原子锁。
        var lockResult = TryAcquireLock(_projectRoot, _version);
        if (!lockResult.Acquired)
        {
            // 检查现有持有者是否存活。
            if (lockResult.Existing is not null &&
                lockResult.Existing.Pid > 0 &&
                IsProcessAlive(lockResult.Existing.Pid))
            {
                // 已有活跃守护进程服务此项目。
                return new DaemonStartResult(
                    false, lockResult.SocketPath, lockResult.Existing);
            }

            // 持有者已死亡——清理并重试一次。
            ClearStaleLock(lockResult.PidPath, lockResult.Existing?.Pid);
            lockResult = TryAcquireLock(_projectRoot, _version);
            if (!lockResult.Acquired)
            {
                throw new InvalidOperationException(
                    "Could not acquire daemon lock after clearing stale entry.");
            }
        }

        _shutdownCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);

        // 2. 清理之前崩溃守护进程留下的过期套接字。
        if (!OperatingSystem.IsWindows() && File.Exists(_socketPath))
        {
            try { File.Delete(_socketPath); }
            catch { /* 尽力而为 */ }
        }

        // 3. 绑定套接字。
        if (OperatingSystem.IsWindows())
        {
            await StartPipeServerAsync(_shutdownCts.Token);
        }
        else
        {
            await StartUnixSocketAsync(_shutdownCts.Token);
        }

        // 4. 打开数据库连接。
        if (_dbFactory is not null)
        {
            _dbConnection = _dbFactory(_projectRoot);
        }

        // 5. 启动文件监视器。
        StartFileWatcher();

        // 6. 启动空闲计时器（尚无客户端）。
        ArmIdleTimer();

        // 7. 注册信号处理器。
        Console.CancelKeyPress += OnConsoleCancel;
        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;

        // 记录启动日志。
        await Console.Error.WriteLineAsync(
            $"[CodeExplorer daemon] Listening on {_socketPath} " +
            $"(pid {Environment.ProcessId}, v{_version}). " +
            $"Idle timeout {_idleTimeoutMs}ms.");

        return new DaemonStartResult(
            true, _socketPath, lockResult.Info!);
    }

    /// <summary>
    /// 优雅关闭：关闭所有会话、数据库、监视器、
    /// 套接字，并清理锁文件。
    /// </summary>
    public async Task StopAsync(string reason = "stop")
    {
        lock (_lock)
        {
            if (_stopping) return;
            _stopping = true;
        }

        await Console.Error.WriteLineAsync(
            $"[CodeExplorer daemon] Shutting down ({reason}; " +
            $"clients={_clients.Count}).");

        // 取消所有空闲计时器。
        CancelIdleTimer();

        // 停止接受新连接。
        _shutdownCts?.Cancel();

        // 关闭所有客户端会话。
        McpSession[] clients;
        lock (_lock)
        {
            clients = _clients.ToArray();
            _clients.Clear();
        }
        foreach (var client in clients)
        {
            try { client.Stop(); }
            catch { /* 尽力而为 */ }
        }

        // 停止文件监视器和去抖计时器。
        _debounceTimer?.Dispose();
        _debounceTimer = null;
        _fileWatcher?.Dispose();
        _fileWatcher = null;

        // 关闭数据库。
        if (_dbConnection is not null)
        {
            await _dbConnection.DisposeAsync();
            _dbConnection = null;
        }

        // 关闭监听器。
        _listener?.Close();
        _listener = null;
        _pipeServer?.Dispose();
        _pipeServer = null;

        // 在 POSIX 上删除套接字文件。
        if (!OperatingSystem.IsWindows())
        {
            try { File.Delete(_socketPath); }
            catch { /* 尽力而为 */ }
        }

        // 清理锁文件（仅当仍属于我们时）。
        CleanupLockfile();

        // 退出进程。
        Environment.Exit(0);
    }

    // ======================================================================
    // 连接处理
    // ======================================================================

    private async Task StartUnixSocketAsync(CancellationToken ct)
    {
        var endpoint = new UnixDomainSocketEndPoint(_socketPath);
        _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        _listener.Bind(endpoint);
        _listener.Listen(128);

        // 收紧权限为用户独有（仅 Unix）。
        if (!OperatingSystem.IsWindows())
        {
            try { File.SetUnixFileMode(_socketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
            catch { /* 尽力而为 */ }
        }

        _ = AcceptUnixConnectionsAsync(ct);
    }

    private async Task AcceptUnixConnectionsAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var socket = await _listener!.AcceptAsync(ct);
                _ = HandleSocketConnectionAsync(socket, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                await Console.Error.WriteLineAsync(
                    $"[CodeExplorer daemon] Accept error: {ex.Message}");
            }
        }
    }

    private async Task StartPipeServerAsync(CancellationToken ct)
    {
        // 从路径中提取管道名称（移除 \\.\pipe\ 前缀）。
        string pipeName = _socketPath.Replace(@"\\.\pipe\", "", StringComparison.OrdinalIgnoreCase);

        _ = AcceptPipeConnectionsAsync(pipeName, ct);
    }

    private async Task AcceptPipeConnectionsAsync(string pipeName, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var pipeServer = new NamedPipeServerStream(
                    pipeName, PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await pipeServer.WaitForConnectionAsync(ct);
                _ = HandlePipeConnectionAsync(pipeServer, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                await Console.Error.WriteLineAsync(
                    $"[CodeExplorer daemon] Pipe accept error: {ex.Message}");
                // 避免在持续错误上忙循环。
                try { await Task.Delay(100, ct); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private async Task HandleSocketConnectionAsync(Socket socket, CancellationToken ct)
    {
        try
        {
            using var networkStream = new NetworkStream(socket, ownsSocket: true);
            await HandleConnectionStreamAsync(networkStream, ct);
        }
        catch (Exception ex)
        {
            await Console.Error.WriteLineAsync(
                $"[CodeExplorer daemon] Connection error: {ex.Message}");
        }
        finally
        {
            try { socket.Close(); }
            catch { /* 尽力而为 */ }
        }
    }

    private async Task HandlePipeConnectionAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        try
        {
            await HandleConnectionStreamAsync(pipe, ct);
        }
        catch (Exception ex)
        {
            await Console.Error.WriteLineAsync(
                $"[CodeExplorer daemon] Pipe connection error: {ex.Message}");
        }
        finally
        {
            try { pipe.Close(); }
            catch { /* 尽力而为 */ }
        }
    }

    /// <summary>
    /// 处理一个代理连接。守护进程发送 hello 行
    /// （换行分隔的 JSON），读取可选的 client-hello，
    /// 然后通过同一流使用帧协议创建 MCP 会话
    /// 进行 JSON-RPC 通信。阻塞直到会话结束
    /// （传输关闭或客户端断开）。
    /// </summary>
    private async Task HandleConnectionStreamAsync(Stream stream, CancellationToken ct)
    {
        // ---- 发送守护进程 hello（按 PLAN 9.3 节帧格式） ----
        var hello = new DaemonHello
        {
            Type = "hello",
            Version = _version,
            Pid = Environment.ProcessId,
        };
        byte[] helloFrame = FrameProtocol.EncodeFrame(hello);
        await stream.WriteAsync(helloFrame, ct);
        await stream.FlushAsync(ct);

        // ---- 读取可选的 client-hello ----
        var (clientPid, clientHostPid) = await ReadClientHelloAsync(stream, ct);

        // ---- 创建传输 + 会话 ----
        var transport = new SocketTransport(stream);
        McpSession? session = null;  // 在 lambda 捕获前声明
        session = new McpSession(
            transport,
            _dbConnection,
            _projectRoot,
            onDispose: () => DropClient(session!));

        // 连接传输的关闭处理器以移除客户端。
        transport.OnClose(() => DropClient(session!));

        lock (_lock)
        {
            _clients.Add(session);
        }
        DisarmIdleTimer();

        // 启动会话读取循环。这会阻塞直到传输
        // 关闭（客户端断开或出错）。我们在此 await 它，
        // 以便调用方在整个会话生命周期内保持流存活。
        await session.StartAsync();
    }

    /// <summary>
    /// 从流中读取可选的 client-hello 帧
    /// （4 字节大端长度前缀 + JSON，按 PLAN 9.3 节）。
    /// 返回 (proxyPid, hostPid)，如果未发送则返回 (null, null)。
    /// 超时时间为 3 秒。
    /// </summary>
    private static async Task<(int? proxyPid, int? hostPid)> ReadClientHelloAsync(
        Stream stream, CancellationToken ct)
    {
        using var timeoutCts = new CancellationTokenSource(3000);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        try
        {
            // 读取 4 字节大端长度前缀。
            byte[] lenBuf = new byte[4];
            int total = 0;
            while (total < 4)
            {
                int read = await stream.ReadAsync(
                    lenBuf.AsMemory(total, 4 - total), linkedCts.Token);
                if (read == 0) return (null, null); // EOF
                total += read;
            }

            int payloadLength = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(lenBuf);
            if (payloadLength <= 0 || payloadLength > MaxHelloLineBytes)
                return (null, null);

            // 读取负载。
            byte[] payload = new byte[payloadLength];
            int payloadTotal = 0;
            while (payloadTotal < payloadLength)
            {
                int read = await stream.ReadAsync(
                    payload.AsMemory(payloadTotal, payloadLength - payloadTotal),
                    linkedCts.Token);
                if (read == 0) return (null, null);
                payloadTotal += read;
            }

            var hello = FrameProtocol.DeserializeFrame<ClientHello>(payload);
            if (hello?.Type == "client-hello")
                return (hello.ProxyPid, hello.HostPid);
        }
        catch (OperationCanceledException)
        {
            // 超时或关闭——无 client-hello，继续执行。
        }
        catch
        {
            // 解析错误——无 client-hello，继续执行。
        }

        return (null, null);
    }

    private void DropClient(McpSession? session)
    {
        if (session is null) return;
        lock (_lock)
        {
            if (!_clients.Remove(session)) return;
        }
        if (_clients.Count == 0)
            ArmIdleTimer();
    }

    // ======================================================================
    // 空闲计时器
    // ======================================================================

    private void ArmIdleTimer()
    {
        CancelIdleTimer();
        if (_stopping || _idleTimeoutMs <= 0) return;

        _idleCts = new CancellationTokenSource();
        var ct = _idleCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(_idleTimeoutMs, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            lock (_lock)
            {
                if (_clients.Count > 0)
                {
                    // 在计时器触发和现在之间有客户端连入。
                    ArmIdleTimer();
                    return;
                }
            }
            await StopAsync("idle timeout");
        }, ct);
    }

    private void DisarmIdleTimer()
    {
        CancelIdleTimer();
    }

    private void CancelIdleTimer()
    {
        if (_idleCts is not null)
        {
            _idleCts.Cancel();
            _idleCts.Dispose();
            _idleCts = null;
        }
    }

    // ======================================================================
    // 文件监视器
    // ======================================================================

    private void StartFileWatcher()
    {
        try
        {
            _fileWatcher = new FileSystemWatcher(_projectRoot)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName
                             | NotifyFilters.LastWrite
                             | NotifyFilters.Size,
                InternalBufferSize = 65536, // 64 KB
            };

            // 忽略 .codeexplorer/ 和常见的 VCS/产物目录。
            _fileWatcher.Filters.Add("*");

            _fileWatcher.Changed += OnFileSystemEvent;
            _fileWatcher.Created += OnFileSystemEvent;
            _fileWatcher.Deleted += OnFileSystemEvent;
            _fileWatcher.Renamed += OnFileSystemEvent;
            _fileWatcher.Error += OnWatcherError;

            _fileWatcher.EnableRaisingEvents = true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(
                $"[CodeExplorer daemon] Failed to start FileWatcher: {ex.Message}");
        }
    }

    private void OnFileSystemEvent(object sender, FileSystemEventArgs e)
    {
        // 忽略 .codeexplorer/ 下的事件
        if (IsUnderCodeExplorerDir(e.FullPath))
            return;

        // 忽略隐藏目录 / VCS 目录。
        if (IsIgnoredDirectory(e.FullPath))
            return;

        _lastFileEvent = DateTime.UtcNow;

        // 去抖：每次事件重置计时器；静默后触发。
        _debounceTimer?.Dispose();
        _debounceTimer = new Timer(_ =>
        {
            var elapsed = (DateTime.UtcNow - _lastFileEvent).TotalMilliseconds;
            if (elapsed >= FileWatcherDebounceMs)
            {
                _onFileChanged?.Invoke(e.FullPath);
            }
        }, null, FileWatcherDebounceMs, Timeout.Infinite);
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        Console.Error.WriteLine(
            $"[CodeExplorer daemon] FileWatcher error: {e.GetException().Message}");
    }

    private bool IsUnderCodeExplorerDir(string path)
    {
        return path.StartsWith(_codeExplorerDir, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsIgnoredDirectory(string path)
    {
        // 快速检查：任何路径段是否匹配内置的忽略模式。
        // 这是一个简化检查；完整的 .ceignore 解析器将在
        // 生产环境中使用。
        string[] ignoredDirs =
        {
            ".git", ".svn", ".hg", "node_modules", "bin", "obj",
            "dist", "build", "out", "target", "__pycache__",
            ".pytest_cache", ".venv", "venv", ".tox", ".next",
            ".nuxt", ".output", "packages", "vendor",
        };

        string normalized = path.Replace('\\', '/');
        foreach (string dir in ignoredDirs)
        {
            if (normalized.Contains($"/{dir}/") || normalized.EndsWith($"/{dir}"))
                return true;
        }
        return false;
    }

    // ======================================================================
    // 锁文件清理
    // ======================================================================

    private void CleanupLockfile()
    {
        try
        {
            if (File.Exists(_lockFilePath))
            {
                var info = ReadLockInfo(_lockFilePath);
                if (info is not null && info.Pid == Environment.ProcessId)
                {
                    File.Delete(_lockFilePath);
                }
            }
        }
        catch
        {
            // 尽力而为；反正我们都要退出了。
        }
    }

    private static DaemonLockInfo? ReadLockInfo(string pidPath)
    {
        try
        {
            string raw = File.ReadAllText(pidPath, Encoding.UTF8).Trim();
            if (string.IsNullOrEmpty(raw)) return null;

            return JsonSerializer.Deserialize<DaemonLockInfo>(raw);
        }
        catch
        {
            return null;
        }
    }

    private static void CleanupTempFile(string path)
    {
        try { File.Delete(path); }
        catch { /* 尽力而为 */ }
    }

    // ======================================================================
    // 信号 / 进程退出处理器
    // ======================================================================

    private void OnConsoleCancel(object? sender, ConsoleCancelEventArgs e)
    {
        e.Cancel = true;
        _ = StopAsync(e.SpecialKey == ConsoleSpecialKey.ControlC ? "SIGINT" : "SIGQUIT");
    }

    private void OnProcessExit(object? sender, EventArgs e)
    {
        _ = StopAsync("process exit");
    }

    // ======================================================================
    // IAsyncDisposable
    // ======================================================================

    public async ValueTask DisposeAsync()
    {
        await StopAsync("dispose");
    }
}

// ======================================================================
// 辅助类型
// ======================================================================

/// <summary>
/// 尝试获取守护进程锁的结果。
/// </summary>
public sealed record AcquireLockResult(
    bool Acquired,
    string PidPath,
    DaemonLockInfo? Info,
    DaemonLockInfo? Existing)
{
    public string SocketPath => Info?.SocketPath ?? Existing?.SocketPath ?? "";
    public string Version => Info?.Version ?? Existing?.Version ?? "";
}

/// <summary>
/// 启动守护进程的结果。
/// </summary>
public sealed record DaemonStartResult(
    bool Listening,
    string SocketPath,
    DaemonLockInfo? Lock);

/// <summary>
/// 守护进程在每个新连接上发送的 hello 消息。
/// </summary>
public sealed class DaemonHello
{
    public string Type { get; set; } = "hello";
    public string Version { get; set; } = string.Empty;
    public int Pid { get; set; }
}

/// <summary>
/// 代理在验证守护进程 hello 后发送的可选
/// client-hello 消息。
/// </summary>
public sealed class ClientHello
{
    public string Type { get; set; } = "client-hello";
    public int ProxyPid { get; set; }
    public int? HostPid { get; set; }
}
