namespace CodeExplorer.Mcp;

using System.Buffers;
using System.Text;
using System.Text.Json;

/// <summary>
/// 处理传入 JSON-RPC 请求和通知的委托。
/// </summary>
public delegate Task MessageHandler(
    JsonRpcMessage message, JsonRpcResponder responder);

/// <summary>
/// 自定义 MCP 传输层，通过 <see cref="Stream"/> 使用
/// <see cref="FrameProtocol"/>（4 字节大端长度前缀 + UTF-8 JSON 负载）
/// 读写 JSON-RPC 消息。
///
/// 此传输层包装一个已连接的套接字/管道流（每个代理客户端一个）。
/// 它直接实现 JSON-RPC 2.0 消息解析和分发，而非依赖
/// MCP SDK 的 ITransport 接口——PLAN 14 中指出的风险是
/// SDK 的 ITransport 可能与我们的帧协议不兼容。
/// 此实现是自包含的（约 200 行，对应 codegraph 的 transport.ts）。
///
/// 当 ModelContextProtocol SDK 的套接字传输方案稳定后，
/// 可将其适配为实现 ITransport。
/// </summary>
public class SocketTransport : IDisposable
{
    private readonly Stream _stream;
    private readonly byte[] _readBuffer;
    private int _readPos;
    private int _readEnd;

    private readonly List<Action> _closeHandlers = new();
    protected volatile bool _stopped;
    private MessageHandler? _messageHandler;

    /// <summary>
    /// 创建新的套接字传输，包装给定的流。
    /// 流必须已连接并准备好读写。
    /// </summary>
    public SocketTransport(Stream stream)
    {
        _stream = stream;
        _readBuffer = new byte[65536]; // 64 KB 读缓冲区
    }

    // ======================================================================
    // 生命周期
    // ======================================================================

    /// <summary>
    /// 注册套接字关闭时（任一端）触发的回调。
    /// 供守护进程用于递减其已连接客户端引用计数。
    /// </summary>
    public void OnClose(Action handler)
    {
        lock (_closeHandlers)
        {
            _closeHandlers.Add(handler);
        }
    }

    /// <summary>
    /// 启动读取循环。收到的消息会分发给
    /// <paramref name="handler"/>。一直运行直到流关闭或
    /// 调用 <see cref="Stop"/>。
    /// </summary>
    public async Task StartAsync(MessageHandler handler)
    {
        _messageHandler = handler;

        try
        {
            while (!_stopped)
            {
                // 读取一个完整帧。
                string? json = await ReadFrameAsync();
                if (json is null)
                    break; // 流已关闭

                json = json.Trim();
                if (json.Length == 0) continue;

                JsonRpcMessage? message;
                try
                {
                    message = JsonSerializer.Deserialize<JsonRpcMessage>(json);
                }
                catch (JsonException)
                {
                    // 解析错误——如果有 id 则发送错误响应。
                    await SendErrorAsync(null, -32700, "Parse error");
                    continue;
                }

                if (message is null) continue;

                // 验证基本 JSON-RPC 结构。
                if (!IsValidMessage(message))
                {
                    await SendErrorAsync(message.Id, -32600, "Invalid Request");
                    continue;
                }

                // 分发。
                var responder = new JsonRpcResponder(this, message);
                if (_messageHandler is not null)
                {
                    try
                    {
                        await _messageHandler(message, responder);
                    }
                    catch (Exception ex)
                    {
                        await SendErrorAsync(
                            message.Id, -32603, $"Internal error: {ex.Message}");
                    }
                }
            }
        }
        catch (IOException)
        {
            // 流关闭或管道断开——正常情况。
        }
        catch (ObjectDisposedException)
        {
            // 流已释放——关闭过程中的正常情况。
        }
        finally
        {
            HandleClose();
        }
    }

    /// <summary>
    /// 停止传输。关闭底层流并触发关闭处理器。
    /// </summary>
    public void Stop()
    {
        if (_stopped) return;
        _stopped = true;

        try
        {
            _stream.Close();
            _stream.Dispose();
        }
        catch { /* 尽力而为 */ }

        HandleClose();
    }

    public void Dispose()
    {
        Stop();
    }

    // ======================================================================
    // 写入
    // ======================================================================

    /// <summary>
    /// 向客户端发送 JSON-RPC 响应或通知。
    /// 设为 virtual 以便 StdioTransport 可重写为换行分隔输出。
    /// </summary>
    public virtual async Task SendAsync(JsonRpcResponse response)
    {
        if (_stopped) return;

        string json = JsonSerializer.Serialize(response, FrameProtocol.JsonOptions);

        try
        {
            await FrameProtocol.WriteFrameAsync(_stream, json);
        }
        catch (IOException) { /* 套接字已关闭 */ }
        catch (ObjectDisposedException) { /* 已释放 */ }
    }

    /// <summary>
    /// 直接向套接字发送原始行（无 JSON-RPC 帧格式）。
    /// 供守护进程在 JSON-RPC 流之前发送 hello/握手行使用。
    /// </summary>
    public async Task WriteRawAsync(string line)
    {
        if (_stopped) return;

        string text = line.EndsWith('\n') ? line : line + "\n";
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        try
        {
            await _stream.WriteAsync(bytes);
            await _stream.FlushAsync();
        }
        catch { /* 尽力而为 */ }
    }

    // ======================================================================
    // 读取（帧协议）
    // ======================================================================

    /// <summary>
    /// 从流中读取一个完整帧。返回解码后的 JSON 字符串
    /// （直接从内部缓冲区解码，无中间字节数组复制），
    /// 如果流正常关闭则返回 null。
    /// </summary>
    private async Task<string?> ReadFrameAsync()
    {
        // 确保至少有 4 个字节用于长度前缀。
        while (_readEnd - _readPos < 4)
        {
            int read = await ReadMoreAsync();
            if (read == 0) return null; // EOF
        }

        int payloadLength = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(
            _readBuffer.AsSpan(_readPos, 4));

        if (payloadLength < 0 || payloadLength > FrameProtocol.MaxPayloadSize)
            throw new IOException($"Invalid frame length: {payloadLength}");

        int totalFrameSize = 4 + payloadLength;

        // 必要时扩容缓冲区。
        if (totalFrameSize > _readBuffer.Length)
        {
            throw new IOException(
                $"Frame too large: {totalFrameSize} > buffer {_readBuffer.Length}");
        }

        // 确保有完整帧。
        while (_readEnd - _readPos < totalFrameSize)
        {
            int read = await ReadMoreAsync();
            if (read == 0) return null; // 帧中途 EOF
        }

        // 直接从内部缓冲区解码（无中间 byte[] 分配）。
        string json = Encoding.UTF8.GetString(
            _readBuffer.AsSpan(_readPos + 4, payloadLength));
        _readPos += totalFrameSize;

        return json;
    }

    /// <summary>
    /// 将更多字节读入缓冲区，必要时先进行压缩。
    /// 返回读取的字节数（0 = EOF）。
    /// </summary>
    private async Task<int> ReadMoreAsync()
    {
        // 压缩：将未读字节移到缓冲区前端。
        if (_readPos > 0 && _readPos < _readEnd)
        {
            int remaining = _readEnd - _readPos;
            Array.Copy(_readBuffer, _readPos, _readBuffer, 0, remaining);
            _readEnd = remaining;
            _readPos = 0;
        }
        else if (_readPos >= _readEnd)
        {
            _readPos = 0;
            _readEnd = 0;
        }

        try
        {
            int read = await _stream.ReadAsync(
                _readBuffer.AsMemory(_readEnd, _readBuffer.Length - _readEnd));
            _readEnd += read;
            return read;
        }
        catch (IOException)
        {
            return 0;
        }
        catch (ObjectDisposedException)
        {
            return 0;
        }
    }

    // ======================================================================
    // JSON-RPC 辅助方法
    // ======================================================================

    private async Task SendErrorAsync(string? id, int code, string message)
    {
        await SendAsync(new JsonRpcResponse
        {
            Jsonrpc = "2.0",
            Id = id,
            Error = new JsonRpcError { Code = code, Message = message },
        });
    }

    private static bool IsValidMessage(JsonRpcMessage message)
    {
        return message.Jsonrpc == "2.0" && message.Method is not null;
    }

    // ======================================================================
    // 关闭
    // ======================================================================

    private void HandleClose()
    {
        _stopped = true;

        Action[] handlers;
        lock (_closeHandlers)
        {
            handlers = _closeHandlers.ToArray();
            _closeHandlers.Clear();
        }

        foreach (var h in handlers)
        {
            try { h(); }
            catch { /* 绝不让关闭处理器向上传播异常 */ }
        }
    }
}

// ======================================================================
// JSON-RPC 2.0 类型（轻量级，无 SDK 依赖）
// ======================================================================

/// <summary>
/// 传入的 JSON-RPC 2.0 消息（请求或通知）。
/// </summary>
public sealed class JsonRpcMessage
{
    public string Jsonrpc { get; set; } = "2.0";
    public string? Id { get; set; }
    public string Method { get; set; } = string.Empty;
    public JsonElement? Params { get; set; }
}

/// <summary>
/// 传出的 JSON-RPC 2.0 响应。
/// </summary>
public sealed class JsonRpcResponse
{
    public string Jsonrpc { get; set; } = "2.0";
    public string? Id { get; set; }
    public JsonElement? Result { get; set; }
    public JsonRpcError? Error { get; set; }
}

/// <summary>
/// JSON-RPC 2.0 错误对象。
/// </summary>
public sealed class JsonRpcError
{
    public int Code { get; set; }
    public string Message { get; set; } = string.Empty;
    public JsonElement? Data { get; set; }
}

/// <summary>
/// 用于工具处理器构建并发送 JSON-RPC 响应的辅助类。
/// </summary>
public sealed class JsonRpcResponder
{
    private readonly SocketTransport _transport;
    private readonly JsonRpcMessage _request;

    public JsonRpcResponder(SocketTransport transport, JsonRpcMessage request)
    {
        _transport = transport;
        _request = request;
    }

    /// <summary>
    /// 发送成功结果。对于通知（无 id 的消息）
    /// 不执行任何操作。
    /// </summary>
    public async Task SendResultAsync(object? result)
    {
        if (_request.Id is null) return; // 通知——不期望响应。

        string resultJson = result is string s
            ? $"\"{JsonEncodedText.Encode(s)}\""
            : JsonSerializer.Serialize(result, FrameProtocol.JsonOptions);

        using var doc = JsonDocument.Parse(resultJson);
        await _transport.SendAsync(new JsonRpcResponse
        {
            Jsonrpc = "2.0",
            Id = _request.Id,
            Result = doc.RootElement.Clone(),
        });
    }

    /// <summary>
    /// 发送错误响应。
    /// </summary>
    public async Task SendErrorAsync(int code, string message)
    {
        await _transport.SendAsync(new JsonRpcResponse
        {
            Jsonrpc = "2.0",
            Id = _request.Id,
            Error = new JsonRpcError { Code = code, Message = message },
        });
    }
}
