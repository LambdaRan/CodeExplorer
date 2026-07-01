using System.Text;
using CodeExplorer.Core;

namespace CodeExplorer.Tests;

/// <summary>
/// Tests for EncodingDetector — BOM detection, UTF-8 validation, GBK fallback.
/// </summary>
public class EncodingDetectorTests
{
    static EncodingDetectorTests()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    [Fact]
    public void Detect_Utf8Bom_ReturnsUtf8()
    {
        byte[] bytes = [0xEF, 0xBB, 0xBF, 0x48, 0x65, 0x6C, 0x6C, 0x6F];
        var enc = EncodingDetector.Detect(bytes);
        Assert.Equal(Encoding.UTF8, enc);
    }

    [Fact]
    public void Detect_Utf16LeBom_ReturnsUnicode()
    {
        byte[] bytes = [0xFF, 0xFE, 0x48, 0x00];
        var enc = EncodingDetector.Detect(bytes);
        Assert.Equal(Encoding.Unicode, enc);
    }

    [Fact]
    public void Detect_Utf16BeBom_ReturnsBigEndianUnicode()
    {
        byte[] bytes = [0xFE, 0xFF, 0x00, 0x48];
        var enc = EncodingDetector.Detect(bytes);
        Assert.Equal(Encoding.BigEndianUnicode, enc);
    }

    [Fact]
    public void Detect_ValidUtf8NoBom_ReturnsUtf8()
    {
        byte[] bytes = Encoding.UTF8.GetBytes("Hello, World! 你好世界");
        var enc = EncodingDetector.Detect(bytes);
        Assert.Equal(Encoding.UTF8, enc);
    }

    [Fact]
    public void Detect_AsciiOnly_ReturnsUtf8()
    {
        byte[] bytes = "Hello World 123"u8.ToArray();
        var enc = EncodingDetector.Detect(bytes);
        Assert.Equal(Encoding.UTF8, enc);
    }

    [Fact]
    public void Detect_InvalidUtf8_FallsBackToGbk()
    {
        // 0xC0 0x80 is an overlong encoding — invalid UTF-8
        byte[] bytes = [0xC0, 0x80, 0x41, 0x42];
        var enc = EncodingDetector.Detect(bytes);
        Assert.Equal(936, enc.CodePage); // GBK
    }

    [Fact]
    public void Detect_EmptyBuffer_ReturnsUtf8()
    {
        byte[] bytes = [];
        var enc = EncodingDetector.Detect(bytes);
        Assert.Equal(Encoding.UTF8, enc);
    }

    [Fact]
    public void Detect_SingleByte_ReturnsUtf8OrGbk()
    {
        byte[] bytes = [0x41]; // 'A' — valid ASCII/UTF-8
        var enc = EncodingDetector.Detect(bytes);
        Assert.Equal(Encoding.UTF8, enc);
    }
}
