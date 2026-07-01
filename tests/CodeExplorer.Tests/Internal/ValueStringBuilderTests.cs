using CodeExplorer.Internal;

namespace CodeExplorer.Tests;

/// <summary>
/// Tests for ValueStringBuilder — stack-allocated string building with ArrayPool fallback.
/// </summary>
public class ValueStringBuilderTests
{
    [Fact]
    public void Append_Char()
    {
        Span<char> buf = stackalloc char[64];
        var sb = new ValueStringBuilder(buf);
        sb.Append('H');
        sb.Append('i');
        Assert.Equal("Hi", sb.ToString());
    }

    [Fact]
    public void Append_String()
    {
        Span<char> buf = stackalloc char[64];
        var sb = new ValueStringBuilder(buf);
        sb.Append("Hello");
        sb.Append(" ");
        sb.Append("World");
        Assert.Equal("Hello World", sb.ToString());
    }

    [Fact]
    public void Append_NullString()
    {
        Span<char> buf = stackalloc char[64];
        var sb = new ValueStringBuilder(buf);
        sb.Append("Before");
        sb.Append((string?)null);
        sb.Append("After");
        Assert.Equal("BeforeAfter", sb.ToString());
    }

    [Fact]
    public void Append_GrowsBeyondInitialBuffer()
    {
        Span<char> buf = stackalloc char[4];
        var sb = new ValueStringBuilder(buf);
        sb.Append("This is a longer string that exceeds the initial buffer");
        Assert.Equal("This is a longer string that exceeds the initial buffer", sb.ToString());
        sb.Dispose();
    }

    [Fact]
    public void Append_Int()
    {
        Span<char> buf = stackalloc char[64];
        var sb = new ValueStringBuilder(buf);
        sb.Append("Line ");
        sb.Append(42);
        Assert.Equal("Line 42", sb.ToString());
    }

    [Fact]
    public void AppendLine_AddsNewline()
    {
        Span<char> buf = stackalloc char[64];
        var sb = new ValueStringBuilder(buf);
        sb.AppendLine("Line1");
        sb.AppendLine("Line2");
        var result = sb.ToString();
        Assert.Contains("Line1", result);
        Assert.Contains("Line2", result);
        Assert.Contains(Environment.NewLine, result);
    }

    [Fact]
    public void Length_TracksCorrectly()
    {
        Span<char> buf = stackalloc char[64];
        var sb = new ValueStringBuilder(buf);
        Assert.Equal(0, sb.Length);
        sb.Append("abc");
        Assert.Equal(3, sb.Length);
        sb.Append("de");
        Assert.Equal(5, sb.Length);
    }

    [Fact]
    public void AsSpan_ReturnsCorrectSlice()
    {
        Span<char> buf = stackalloc char[64];
        var sb = new ValueStringBuilder(buf);
        sb.Append("test");
        var span = sb.AsSpan();
        Assert.Equal(4, span.Length);
        Assert.Equal('t', span[0]);
        Assert.Equal('s', span[2]);
    }

    [Fact]
    public void EmptyBuilder_ToStringReturnsEmpty()
    {
        Span<char> buf = stackalloc char[64];
        var sb = new ValueStringBuilder(buf);
        Assert.Equal("", sb.ToString());
    }
}
