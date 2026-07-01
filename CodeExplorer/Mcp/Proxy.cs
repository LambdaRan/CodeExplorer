namespace CodeExplorer.Mcp;

using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;

/// <summary>
/// 代理进程 — 一个轻量级的 stdio-to-socket 字节转发器。
///
/// 当 MCP 主机使用 "codeexplorer serve --mcp --path &lt;project&gt;" 配置启动时，
/// 它会生成此代理。代理执行以下步骤：
///
///   1. 尝试连接到守护进程套接字。
///   2. 如果没有守护进程在监听，则启动一个（分离模式）。
///   3. 重试连接（5 秒窗口，200 毫秒间隔）。
///   4. 连接成功后，验证守护进程的 hello 消息（版本匹配）。
///   5. 发送 client-hello 消息。
///   6. 开始双向字节转发（stdio &lt;--&gt; 套接字）。
///
/// 代理不进行任何 JSON-RPC 解析。也不引用 MCP SDK。
/// 它是一个纯管道 — MCP 主机的 stdio 字节流向守护进程，
/// 守护进程的套接字字节流向主机的 stdout。
/// </summary>
public static class Proxy
{
    private const int MaxConnectRetries = 25; // 25 × 200毫秒 = 5 秒
    private const int ConnectRetryDelayMs = 200;
    private const int HelloReadTimeoutMs = 3000;
    private const int MaxHelloLineBytes = 4096;

    /// <summary>
    /// 运行代理。连接到守护进程套接字，如果需要则启动守护进程，
    /// 验证 hello 消息，然后在双方关闭之前进行 stdio ↔ socket 管道转发。
    /// </summary>
    /// <param name="projectRoot">项目根目录。</param>
    /// <param name="version">预期的守护进程版本（必须匹配）。</param>
    /// <param name="daemonExePath">
    /// CodeExplorer 可执行文件的路径，用于启动守护进程。
    /// 默认值为当前进程的可执行文件。
    /// </param>
    /// <returns>
    /// 返回一个任务，当连接结束（stdin 关闭或守护进程套接字断开）时完成。
    /// </returns>
    public static async Task RunAsync(
        string projectRoot,
        string version,
        string? daemonExePath = null)
    {
        string socketPath = Daemon.GetDaemonSocketPath(projectRoot);
        daemonExePath ??= Environment.ProcessPath
                          ?? Path.Combine(AppContext.BaseDirectory, "codeexplorer");

        // ---- 阶段 1: 连接到已有守护进程 ----
        Stream? daemonStream = await TryConnectAsync(socketPath, version);

        // ---- 阶段 2: 如果需要则启动守护进程 ----
        if (daemonStream is null)
        {
            SpawnDaemon(projectRoot, daemonExePath);
            daemonStream = await WaitForConnectionAsync(socketPath, version);
        }

        if (daemonStream is null)
        {
            await Console.Error.WriteLineAsync(
                "[CodeExplorer MCP] Could not connect to the daemon. " +
                "Make sure the project is initialized (run 'codeexplorer init').");
            Environment.Exit(1);
            return;
        }

        // ---- 阶段 3: 发送 client-hello ----
        await SendClientHelloAsync(daemonStream);

        // ---- 阶段 4: 双向转发 ----
        await PipeStdioToSocketAsync(daemonStream);
    }

    // ======================================================================
    // 连接
    // ======================================================================

    /// <summary>
    /// 尝试一次性连接到守护进程套接字。
    /// 返回已连接的流（已消费 hello 消息），如果失败则返回 null。
    /// </summary>
    private static async Task<Stream?> TryConnectAsync(
        string socketPath, string expectedVersion)
    {
        try
        {
            Stream? stream = ConnectSocket(socketPath);
            if (stream is null) return null;

            // 读取守护进程的 hello 消息。
            var hello = await ReadHelloAsync(stream);
            if (hello is null)
            {
                await stream.DisposeAsync();
                return null;
            }

            if (hello.Version != expectedVersion)
            {
                await Console.Error.WriteLineAsync(
                    $"[CodeExplorer MCP] Daemon version mismatch: " +
                    $"daemon={hello.Version}, proxy={expectedVersion}. " +
                    $"Refusing to connect.");
                await stream.DisposeAsync();
                return null;
            }

            LogAttach(socketPath, hello);
            return stream;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 重试连接守护进程套接字，最多重试
    /// MaxConnectRetries × ConnectRetryDelayMs（默认 5 秒）。
    /// </summary>
    private static async Task<Stream?> WaitForConnectionAsync(
        string socketPath, string expectedVersion)
    {
        for (int attempt = 0; attempt < MaxConnectRetries; attempt++)
        {
            await Task.Delay(ConnectRetryDelayMs);

            var stream = await TryConnectAsync(socketPath, expectedVersion);
            if (stream is not null)
                return stream;
        }

        return null;
    }

    /// <summary>
    /// 连接到守护进程套接字。返回 Stream 或 null。
    /// </summary>
    private static Stream? ConnectSocket(string socketPath)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                // 命名管道客户端
                string pipeName = socketPath.Replace(
                    @"\\.\pipe\", "", StringComparison.OrdinalIgnoreCase);

                var pipe = new NamedPipeClientStream(
                    ".", pipeName, PipeDirection.InOut,
                    PipeOptions.Asynchronous);

                // 使用短超时连接。
                pipe.Connect(500);
                return pipe;
            }
            else
            {
                // Unix 域套接字
                var socket = new Socket(
                    AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);

                var endpoint = new UnixDomainSocketEndPoint(socketPath);
                socket.Connect(endpoint);
                return new NetworkStream(socket, ownsSocket: true);
            }
        }
        catch
        {
            return null;
        }
    }

    // ======================================================================
    // 守护进程启动
    // ======================================================================

    /// <summary>
    /// 为给定的项目根目录启动一个分离的守护进程。
    /// 守护进程自行管理其锁 — 如果已有另一个守护进程持有锁，
    /// 它会静默退出。
    /// </summary>
    private static void SpawnDaemon(string projectRoot, string exePath)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = $"serve --daemon --path \"{projectRoot}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            var process = Process.Start(startInfo);
            if (process is not null)
            {
                // 分离 — 守护进程必须比代理存活更久。
                // （在 Windows 上，守护进程有其自己的生命周期。）
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(
                $"[CodeExplorer MCP] Failed to spawn daemon: {ex.Message}");
        }
    }

    // ======================================================================
    // Hello 握手
    // ======================================================================

    /// <summary>
    /// 从套接字读取守护进程的 hello 帧。
    /// 根据 PLAN 第 9.3 节，hello 是一条帧消息：
    /// [4 字节 BE 长度][UTF-8 JSON 载荷]。
    /// </summary>
    private static async Task<DaemonHello?> ReadHelloAsync(Stream stream)
    {
        using var timeoutCts = new CancellationTokenSource(HelloReadTimeoutMs);

        try
        {
            // 读取 4 字节 BE 长度前缀。
            byte[] lenBuf = new byte[4];
            int total = 0;
            while (total < 4)
            {
                int read = await stream.ReadAsync(
                    lenBuf.AsMemory(total, 4 - total), timeoutCts.Token);
                if (read == 0)
                    return null; // 连接在 hello 之前关闭
                total += read;
            }

            int payloadLength = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(lenBuf);
            if (payloadLength <= 0 || payloadLength > MaxHelloLineBytes)
                return null;

            // 读取载荷。
            byte[] payload = new byte[payloadLength];
            int payloadTotal = 0;
            while (payloadTotal < payloadLength)
            {
                int read = await stream.ReadAsync(
                    payload.AsMemory(payloadTotal, payloadLength - payloadTotal),
                    timeoutCts.Token);
                if (read == 0) return null;
                payloadTotal += read;
            }

            return FrameProtocol.DeserializeFrame<DaemonHello>(payload);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 根据 PLAN 第 9.3 节，向守护进程发送 client-hello 帧
    /// （4 字节 BE 长度前缀 + UTF-8 JSON 载荷）。
    /// </summary>
    private static async Task SendClientHelloAsync(Stream stream)
    {
        try
        {
            var clientHello = new ClientHello
            {
                Type = "client-hello",
                ProxyPid = Environment.ProcessId,
            };
            byte[] frame = FrameProtocol.EncodeFrame(clientHello);
            await stream.WriteAsync(frame);
            await stream.FlushAsync();
        }
        catch
        {
            // 尽力而为 — 守护进程会回退到套接字关闭检测。
        }
    }

    // ======================================================================
    // 双向转发（stdio ↔ socket）
    // ======================================================================

    /// <summary>
    /// 在 MCP 主机的 stdio 和守护进程套接字之间转发字节，
    /// 直到任意一端关闭。
    /// </summary>
    private static async Task PipeStdioToSocketAsync(Stream daemonStream)
    {
        using var daemonStreamOwned = daemonStream;
        var stdin = Console.OpenStandardInput();
        var stdout = Console.OpenStandardOutput();

        using var exitCts = new CancellationTokenSource();

        // stdin → 守护进程
        var stdinToDaemon = Task.Run(async () =>
        {
            try
            {
                byte[] buf = new byte[65536];
                while (true)
                {
                    int read = await stdin.ReadAsync(buf, exitCts.Token);
                    if (read == 0) break;

                    await daemonStream.WriteAsync(buf.AsMemory(0, read), exitCts.Token);
                    await daemonStream.FlushAsync(exitCts.Token);
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            finally
            {
                try { daemonStream.Close(); }
                catch { /* 忽略 */ }
                exitCts.Cancel();
            }
        });

        // 守护进程 → stdout
        var daemonToStdout = Task.Run(async () =>
        {
            try
            {
                byte[] buf = new byte[65536];
                while (true)
                {
                    int read = await daemonStream.ReadAsync(buf, exitCts.Token);
                    if (read == 0) break;

                    await stdout.WriteAsync(buf.AsMemory(0, read), exitCts.Token);
                    await stdout.FlushAsync(exitCts.Token);
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            finally
            {
                exitCts.Cancel();
            }
        });

        // 等待任意一个任务完成。
        await Task.WhenAny(stdinToDaemon, daemonToStdout);
        exitCts.Cancel();

        // 短暂等待另一个任务完成清理。
        try { await Task.WhenAll(stdinToDaemon, daemonToStdout); }
        catch { /* 忽略 */ }

        Environment.Exit(0);
    }

    // ======================================================================
    // 辅助方法
    // ======================================================================

    private static void LogAttach(string socketPath, DaemonHello hello)
    {
        // 受 CODEEXPLORER_MCP_LOG_ATTACH=1 环境变量控制，避免日志噪音。
        if (Environment.GetEnvironmentVariable("CODEEXPLORER_MCP_LOG_ATTACH") != "1")
            return;

        Console.Error.WriteLine(
            $"[CodeExplorer MCP] Attached to shared daemon on {socketPath} " +
            $"(pid {hello.Pid}, v{hello.Version}).");
    }
}
