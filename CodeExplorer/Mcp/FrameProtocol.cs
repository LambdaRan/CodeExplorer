namespace CodeExplorer.Mcp;

using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

/// <summary>
/// 4 字节大端长度前缀 + UTF-8 JSON 载荷。
/// 最大载荷大小为 10 MB。镜像了 codegraph 在守护进程套接字上
/// 使用的帧协议。
/// </summary>
public static class FrameProtocol
{
    /// <summary>最大载荷大小，单位字节（10 MB）。</summary>
    public const int MaxPayloadSize = 10 * 1024 * 1024;

    /// <summary>
    /// 共享的 JSON 序列化选项（camelCase，无缩进）。
    /// 供 CodeExplorerMcpServer 和 SocketTransport 使用。
    /// </summary>
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    // ======================================================================
    // 写入
    // ======================================================================

    /// <summary>
    /// 将 JSON 载荷编码为帧字节序列：
    /// [4 字节 BE 长度][UTF-8 JSON 字节]。
    /// </summary>
    public static byte[] EncodeFrame(string json)
    {
        int payloadLength = Encoding.UTF8.GetByteCount(json);
        if (payloadLength > MaxPayloadSize)
            throw new InvalidOperationException(
                $"Payload size {payloadLength} exceeds maximum {MaxPayloadSize}");

        byte[] frame = new byte[4 + payloadLength];
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(0, 4), payloadLength);
        Encoding.UTF8.GetBytes(json, frame.AsSpan(4));
        return frame;
    }

    /// <summary>
    /// 将 JSON 格式的帧直接写入流，使用 ArrayPool 避免分配。
    /// 比 <see cref="EncodeFrame"/> 更高效，适用于套接字传输。
    /// </summary>
    public static async Task WriteFrameAsync(Stream stream, string json)
    {
        int payloadLength = Encoding.UTF8.GetByteCount(json);
        if (payloadLength > MaxPayloadSize)
            throw new InvalidOperationException(
                $"Payload size {payloadLength} exceeds maximum {MaxPayloadSize}");

        // 写入长度前缀（4 字节大端）。
        byte[] lengthBuf = ArrayPool<byte>.Shared.Rent(4);
        try
        {
            BinaryPrimitives.WriteInt32BigEndian(lengthBuf, payloadLength);
            await stream.WriteAsync(lengthBuf.AsMemory(0, 4));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(lengthBuf);
        }

        // 写入 JSON 负载。
        int utf8ByteCount = Encoding.UTF8.GetMaxByteCount(json.Length);
        byte[] payloadBuf = ArrayPool<byte>.Shared.Rent(utf8ByteCount);
        try
        {
            int actualBytes = Encoding.UTF8.GetBytes(json, payloadBuf);
            await stream.WriteAsync(payloadBuf.AsMemory(0, actualBytes));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(payloadBuf);
        }

        await stream.FlushAsync();
    }

    /// <summary>
    /// 将对象编码为帧字节序列。使用 camelCase 序列化。
    /// </summary>
    public static byte[] EncodeFrame<T>(T value)
    {
        string json = JsonSerializer.Serialize(value, JsonOptions);
        return EncodeFrame(json);
    }

    /// <summary>
    /// 将对象序列化为 JSON（camelCase 格式），用于线上传输。
    /// 不会添加 4 字节长度前缀 — 如需添加请使用 EncodeFrame。
    /// 返回带尾部换行符的 JSON 字符串（守护进程 hello/握手
    /// 使用的换行分隔变体）。
    /// </summary>
    public static string SerializeMessage<T>(T value)
    {
        return JsonSerializer.Serialize(value, JsonOptions);
    }

    // ======================================================================
    // 读取
    // ======================================================================

    /// <summary>
    /// 从字节缓冲区读取一个完整帧的结果。
    /// </summary>
    public enum FrameReadResult
    {
        /// <summary>数据不足 — 需要更多字节。</summary>
        NeedsMoreData,
        /// <summary>已解码一个完整帧。</summary>
        Complete,
        /// <summary>声明的长度超过了 MaxPayloadSize。</summary>
        TooLarge,
    }

    /// <summary>
    /// 尝试从 <paramref name="buffer"/> 的前部读取一个完整帧。
    /// 成功时帧字节会写入 <paramref name="frame"/>，并设置
    /// <paramref name="bytesConsumed"/>；调用方应在下次调用前
    /// 将缓冲区切片越过已消费的部分。
    /// </summary>
    public static FrameReadResult TryReadFrame(
        ReadOnlySpan<byte> buffer,
        out byte[] frame,
        out int bytesConsumed)
    {
        frame = Array.Empty<byte>();
        bytesConsumed = 0;

        if (buffer.Length < 4)
            return FrameReadResult.NeedsMoreData;

        int payloadLength = BinaryPrimitives.ReadInt32BigEndian(buffer);
        if (payloadLength < 0 || payloadLength > MaxPayloadSize)
            return FrameReadResult.TooLarge;

        int totalFrameSize = 4 + payloadLength;
        if (buffer.Length < totalFrameSize)
            return FrameReadResult.NeedsMoreData;

        frame = new byte[payloadLength];
        buffer.Slice(4, payloadLength).CopyTo(frame);
        bytesConsumed = totalFrameSize;
        return FrameReadResult.Complete;
    }

    /// <summary>
    /// 将帧载荷（UTF-8 JSON 字节）反序列化为对象。
    /// </summary>
    public static T? DeserializeFrame<T>(byte[] payload)
    {
        return JsonSerializer.Deserialize<T>(payload, JsonOptions);
    }

    /// <summary>
    /// 使用帧协议的序列化选项，将 UTF-8 JSON 字符串反序列化为对象。
    /// </summary>
    public static T? DeserializeMessage<T>(string json)
    {
        return JsonSerializer.Deserialize<T>(json, JsonOptions);
    }

    // EncodeFrame / EncodeFrame&lt;T&gt; 和 SerializeMessage 覆盖了所有
    // 编码需求。SocketTransport.SendAsync 使用 EncodeFrame(json)
    // 生成干净的 [BE 长度][JSON] 帧，符合 PLAN 第 9.3 节。
}
