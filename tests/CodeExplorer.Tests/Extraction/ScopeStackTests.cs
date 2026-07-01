using CodeExplorer.Core;
using CodeExplorer.Extraction;

namespace CodeExplorer.Tests;

/// <summary>
/// Tests for ScopeStack — ref struct scope tracking for qualified name building.
/// ScopeEntry is a managed record struct (contains strings), so we use heap arrays.
/// </summary>
public class ScopeStackTests
{
    private static ScopeEntry MakeEntry(string name, NodeKind kind, string id = "id")
        => new() { Name = name, Kind = kind, NodeId = id };

    [Fact]
    public void PushPop_BasicRoundTrip()
    {
        var buffer = new ScopeEntry[32];
        var stack = new ScopeStack(buffer);

        var entry = MakeEntry("MyClass", NodeKind.class_, "id1");
        stack.Push(entry);
        Assert.Equal(1, stack.Count);
        Assert.Equal(entry, stack.Current);

        var popped = stack.Pop();
        Assert.Equal(entry, popped);
        Assert.Equal(0, stack.Count);
    }

    [Fact]
    public void Pop_EmptyStack_ThrowsInvalidOperationException()
    {
        var buffer = new ScopeEntry[32];
        var stack = new ScopeStack(buffer);
        // Can't use Assert.Throws — ref struct can't be captured in lambda
        try
        {
            stack.Pop();
            Assert.Fail("Expected InvalidOperationException");
        }
        catch (InvalidOperationException) { }
    }

    [Fact]
    public void BuildQualifiedName_SingleScope()
    {
        var buffer = new ScopeEntry[32];
        var stack = new ScopeStack(buffer);
        stack.Push(MakeEntry("MyClass", NodeKind.class_));
        Assert.Equal("MyClass.DoWork", stack.BuildQualifiedName("DoWork", "."));
    }

    [Fact]
    public void BuildQualifiedName_NestedScopes()
    {
        var buffer = new ScopeEntry[32];
        var stack = new ScopeStack(buffer);
        stack.Push(MakeEntry("MyClass", NodeKind.class_));
        stack.Push(MakeEntry("InnerMethod", NodeKind.function));
        Assert.Equal("MyClass.InnerMethod.baz", stack.BuildQualifiedName("baz", "."));
    }

    [Fact]
    public void BuildQualifiedName_NoScopes_ReturnsSymbolOnly()
    {
        var buffer = new ScopeEntry[32];
        var stack = new ScopeStack(buffer);
        Assert.Equal("DoWork", stack.BuildQualifiedName("DoWork", "."));
    }

    [Fact]
    public void BuildQualifiedName_SkipsFileNodes()
    {
        var buffer = new ScopeEntry[32];
        var stack = new ScopeStack(buffer);
        stack.Push(MakeEntry("test.lua", NodeKind.file));
        stack.Push(MakeEntry("MyFunc", NodeKind.function));
        Assert.Equal("MyFunc.inner", stack.BuildQualifiedName("inner", "."));
    }

    [Fact]
    public void BuildQualifiedName_CppStyleSeparator()
    {
        var buffer = new ScopeEntry[32];
        var stack = new ScopeStack(buffer);
        stack.Push(MakeEntry("ns", NodeKind.class_));
        stack.Push(MakeEntry("MyClass", NodeKind.class_));
        Assert.Equal("ns::MyClass::method", stack.BuildQualifiedName("method", "::"));
    }

    [Fact]
    public void BuildQualifiedName_OnlyFileNode_ReturnsSymbolOnly()
    {
        var buffer = new ScopeEntry[32];
        var stack = new ScopeStack(buffer);
        stack.Push(MakeEntry("test.lua", NodeKind.file));
        Assert.Equal("globalFunc", stack.BuildQualifiedName("globalFunc", "."));
    }

    [Fact]
    public void ParentNodeId_ReturnsTopmostScopeId()
    {
        var buffer = new ScopeEntry[32];
        var stack = new ScopeStack(buffer);
        stack.Push(MakeEntry("file.lua", NodeKind.file, "file-id"));
        stack.Push(MakeEntry("MyClass", NodeKind.class_, "class-id"));
        Assert.Equal("class-id", stack.ParentNodeId);
    }

    [Fact]
    public void ParentNodeId_EmptyStack_ReturnsNull()
    {
        var buffer = new ScopeEntry[32];
        var stack = new ScopeStack(buffer);
        Assert.Null(stack.ParentNodeId);
    }

    [Fact]
    public void Push_Overflow_ThrowsInvalidOperationException()
    {
        var buffer = new ScopeEntry[2];
        var stack = new ScopeStack(buffer);
        stack.Push(MakeEntry("a", NodeKind.function));
        stack.Push(MakeEntry("b", NodeKind.function));
        // Can't use Assert.Throws with ref struct in lambda — do it manually
        try
        {
            stack.Push(MakeEntry("c", NodeKind.function));
            Assert.Fail("Expected InvalidOperationException");
        }
        catch (InvalidOperationException)
        {
            // Expected
        }
    }

    [Fact]
    public void Current_EmptyStack_ReturnsNull()
    {
        var buffer = new ScopeEntry[32];
        var stack = new ScopeStack(buffer);
        Assert.Null(stack.Current);
    }

    [Fact]
    public void PushPop_MultipleItems_FIFO()
    {
        var buffer = new ScopeEntry[32];
        var stack = new ScopeStack(buffer);
        stack.Push(MakeEntry("A", NodeKind.class_, "a"));
        stack.Push(MakeEntry("B", NodeKind.function, "b"));
        stack.Push(MakeEntry("C", NodeKind.function, "c"));

        Assert.Equal("C", stack.Pop().Name);
        Assert.Equal("B", stack.Pop().Name);
        Assert.Equal("A", stack.Pop().Name);
    }
}
