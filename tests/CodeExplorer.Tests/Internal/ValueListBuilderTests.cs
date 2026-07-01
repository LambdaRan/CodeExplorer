using CodeExplorer.Internal;

namespace CodeExplorer.Tests;

/// <summary>
/// Tests for ValueListBuilder — stack-allocated list with ArrayPool fallback.
/// </summary>
public class ValueListBuilderTests
{
    [Fact]
    public void Add_SingleItem()
    {
        Span<int> buf = stackalloc int[16];
        var list = new ValueListBuilder<int>(buf);
        list.Add(42);
        Assert.Equal(1, list.Count);
        Assert.Equal(42, list[0]);
        list.Dispose();
    }

    [Fact]
    public void Add_MultipleItems()
    {
        Span<int> buf = stackalloc int[16];
        var list = new ValueListBuilder<int>(buf);
        for (int i = 0; i < 10; i++)
            list.Add(i);
        Assert.Equal(10, list.Count);
        for (int i = 0; i < 10; i++)
            Assert.Equal(i, list[i]);
        list.Dispose();
    }

    [Fact]
    public void Add_GrowsBeyondInitialBuffer()
    {
        Span<int> buf = stackalloc int[2];
        var list = new ValueListBuilder<int>(buf);
        for (int i = 0; i < 100; i++)
            list.Add(i);
        Assert.Equal(100, list.Count);
        for (int i = 0; i < 100; i++)
            Assert.Equal(i, list[i]);
        list.Dispose();
    }

    [Fact]
    public void AsSpan_ReturnsCorrectSlice()
    {
        Span<string> buf = new string[4];
        var list = new ValueListBuilder<string>(buf);
        list.Add("a");
        list.Add("b");
        list.Add("c");
        var span = list.AsSpan();
        Assert.Equal(3, span.Length);
        Assert.Equal("a", span[0]);
        Assert.Equal("b", span[1]);
        Assert.Equal("c", span[2]);
        list.Dispose();
    }

    [Fact]
    public void Indexer_ReadWrite()
    {
        Span<int> buf = stackalloc int[16];
        var list = new ValueListBuilder<int>(buf);
        list.Add(10);
        list.Add(20);
        list[0] = 99;
        Assert.Equal(99, list[0]);
        Assert.Equal(20, list[1]);
        list.Dispose();
    }
}
