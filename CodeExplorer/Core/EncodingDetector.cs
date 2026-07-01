namespace CodeExplorer.Core;

using System.Text;

/// <summary>
/// 通过以下顺序检测字节缓冲区的文本编码：
/// <list type="number">
///   <item>基于 BOM 检测（UTF-8、UTF-16 LE、UTF-16 BE）。</item>
///   <item>严格 UTF-8 解码（无 BOM）。</item>
///   <item>GBK（代码页 936）作为最终回退方案。</item>
/// </list>
/// 调用方一次性读取文件字节并传入此处；不会进行二次磁盘 I/O。
/// </summary>
public static class EncodingDetector
{
    /// <summary>
    /// 严格 UTF-8 解码器，对任何无效序列（包括代理项和未配对代理项）
    /// 抛出 <see cref="DecoderFallbackException"/>。
    /// </summary>
    private static readonly Encoding Utf8Strict = Encoding.GetEncoding(
        "utf-8",
        EncoderFallback.ExceptionFallback,
        DecoderFallback.ExceptionFallback);

    /// <summary>
    /// GBK（代码页 936）。延迟初始化，因为 <c>Encoding.GetEncoding(936)</c>
    /// 是很少走的回退路径。
    /// </summary>
    private static Encoding? _gbk;

    private static Encoding Gbk => _gbk ??= Encoding.GetEncoding(936);

    /// <summary>
    /// 检测 <paramref name="bytes"/> 的编码。
    /// 接受 <see cref="ReadOnlySpan{T}"/>，避免调用方产生不必要的数组分配。
    /// </summary>
    public static Encoding Detect(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0)
            return Encoding.UTF8;

        // ---- 1. BOM 检测（前 4 字节） ----
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8;       // UTF-8 BOM

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode;    // UTF-16 LE

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode; // UTF-16 BE

        // ---- 2. 无 BOM：尝试严格 UTF-8 ----
        try
        {
            Utf8Strict.GetCharCount(bytes);
            return Encoding.UTF8;
        }
        catch (DecoderFallbackException)
        {
            // 不是有效的 UTF-8；回退到 GBK。
        }

        // ---- 3. 回退到 GBK ----
        return Gbk;
    }
}
