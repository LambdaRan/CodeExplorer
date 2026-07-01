namespace CodeExplorer.Core;

using System.Buffers;
using System.Security.Cryptography;
using System.Text;

/// <summary>
/// 符号节点的确定性唯一标识符。
/// ID 为 <c>SHA256(filePath:kind:name:startLine)</c> 的小写十六进制字符串。
/// </summary>
public static class NodeIdGenerator
{
    /// <summary>
    /// 生成一个稳定、确定性的节点 ID。
    ///
    /// 使用零分配路径：将各段直接编码到栈分配字节缓冲区中，
    /// 通过 <see cref="SHA256.TryHashData"/>（静态，免加锁）计算哈希，
    /// 仅对超出栈阈值的输入回退到 <see cref="ArrayPool{T}"/>。
    /// </summary>
    public static string Generate(string filePath, string kind, string name, int startLine)
    {
        // 将文件路径中的反斜杠统一转换为正斜杠，以保证跨平台稳定性。
        var normalisedPath = filePath.Contains('\\')
            ? filePath.Replace('\\', '/')
            : filePath;

        // 将整数直接写入字符 span，无需分配。
        Span<char> lineChars = stackalloc char[16];
        startLine.TryFormat(lineChars, out var lineCharsWritten);
        var lineSpan = lineChars[..lineCharsWritten];

        // 计算每个段的精确 UTF-8 字节数。
        var utf8 = Encoding.UTF8;
        var pathBytes = utf8.GetByteCount(normalisedPath);
        var kindBytes = utf8.GetByteCount(kind);
        var nameBytes = utf8.GetByteCount(name);
        var lineBytes = utf8.GetByteCount(lineSpan);

        var totalBytes = pathBytes + 1 + kindBytes + 1 + nameBytes + 1 + lineBytes;

        byte[]? rented = null;
        var buffer = totalBytes <= 512
            ? stackalloc byte[totalBytes]
            : (rented = ArrayPool<byte>.Shared.Rent(totalBytes)).AsSpan(0, totalBytes);

        try
        {
            // 将各段和冒号分隔符直接编码到字节缓冲区中。
            var pos = 0;
            pos += utf8.GetBytes(normalisedPath, buffer[pos..]);
            buffer[pos++] = (byte)':';
            pos += utf8.GetBytes(kind, buffer[pos..]);
            buffer[pos++] = (byte)':';
            pos += utf8.GetBytes(name, buffer[pos..]);
            buffer[pos++] = (byte)':';
            pos += utf8.GetBytes(lineSpan, buffer[pos..]);

            // 使用静态 TryHashData — 免加锁且免 SHA256 实例分配。
            Span<byte> hash = stackalloc byte[32];
            SHA256.TryHashData(buffer[..pos], hash, out _);

            return Convert.ToHexStringLower(hash);
        }
        finally
        {
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }
}
