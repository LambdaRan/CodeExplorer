using CodeExplorer.Core;

namespace CodeExplorer.Tests;

/// <summary>
/// Tests for NodeIdGenerator — deterministic SHA256-based node ID generation.
/// </summary>
public class NodeIdGeneratorTests
{
    [Fact]
    public void Generate_ProducesDeterministicOutput()
    {
        var id1 = NodeIdGenerator.Generate("src/main.lua", "function", "DoWork", 10);
        var id2 = NodeIdGenerator.Generate("src/main.lua", "function", "DoWork", 10);
        Assert.Equal(id1, id2);
    }

    [Fact]
    public void Generate_DifferentInputsProduceDifferentIds()
    {
        var id1 = NodeIdGenerator.Generate("a.lua", "function", "Foo", 1);
        var id2 = NodeIdGenerator.Generate("a.lua", "function", "Bar", 1);
        var id3 = NodeIdGenerator.Generate("b.lua", "function", "Foo", 1);
        var id4 = NodeIdGenerator.Generate("a.lua", "class", "Foo", 1);
        var id5 = NodeIdGenerator.Generate("a.lua", "function", "Foo", 2);

        Assert.NotEqual(id1, id2);
        Assert.NotEqual(id1, id3);
        Assert.NotEqual(id1, id4);
        Assert.NotEqual(id1, id5);
    }

    [Fact]
    public void Generate_ReturnsHexStringOfLength64()
    {
        var id = NodeIdGenerator.Generate("test.lua", "function", "Hello", 1);
        Assert.Equal(64, id.Length);
        Assert.Matches("^[0-9a-f]{64}$", id);
    }

    [Fact]
    public void Generate_NormalizesBackslashes()
    {
        var id1 = NodeIdGenerator.Generate("src/main.lua", "function", "Foo", 1);
        var id2 = NodeIdGenerator.Generate("src\\main.lua", "function", "Foo", 1);
        Assert.Equal(id1, id2);
    }

    [Fact]
    public void Generate_HandlesUnicodeNames()
    {
        var id = NodeIdGenerator.Generate("中文.lua", "function", "函数名", 42);
        Assert.Equal(64, id.Length);
        Assert.Matches("^[0-9a-f]{64}$", id);
    }

    [Fact]
    public void Generate_HandlesEmptyName()
    {
        var id = NodeIdGenerator.Generate("test.lua", "function", "", 0);
        Assert.Equal(64, id.Length);
    }

    [Fact]
    public void Generate_HandlesVeryLongInput()
    {
        var longName = new string('x', 10_000);
        var id = NodeIdGenerator.Generate("test.lua", "function", longName, 1);
        Assert.Equal(64, id.Length);
    }
}
