namespace CodeExplorer.Extraction;

using System.Runtime.CompilerServices;
using CodeExplorer.Core;

/// <summary>
/// 用于 AST 遍历的零分配作用域栈。
/// 跟踪包围定义链（文件 → 类 → 方法），
/// 以便在遍历过程中发出 <c>contains</c> 边并构建完全限定名。
/// </summary>
/// <remarks>
/// 实现为 ref struct，因此它存在于栈上，在深层 AST 递归期间
/// 不会触发 GC 分配。
/// </remarks>
internal ref struct ScopeStack
{
    private Span<ScopeEntry> _buffer;
    private int _count;

    public ScopeStack(Span<ScopeEntry> initialBuffer)
    {
        _buffer = initialBuffer;
        _count = 0;
    }

    /// <summary>
    /// 当前栈上的条目数量。
    /// </summary>
    public readonly int Count => _count;

    /// <summary>
    /// 当前（栈顶）条目，栈为空时返回 <c>null</c>。
    /// </summary>
    public readonly ScopeEntry? Current => _count > 0 ? _buffer[_count - 1] : null;

    /// <summary>
    /// 将作用域条目压入栈中。
    /// 调用者必须确保传递给构造函数的 span 足够大；
    /// 典型最大深度为 &lt; 32。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Push(ScopeEntry entry)
    {
        if ((uint)_count >= (uint)_buffer.Length)
            throw new InvalidOperationException(
                "ScopeStack overflow.  Increase the initial buffer size.");
        _buffer[_count] = entry;
        _count++;
    }

    /// <summary>
    /// 弹出栈顶条目并返回它。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ScopeEntry Pop()
    {
        if (_count <= 0)
            throw new InvalidOperationException("ScopeStack is empty.");
        _count--;
        return _buffer[_count];
    }

    /// <summary>
    /// 通过将作用域栈上所有非文件条目的名称
    /// 用给定分隔符连接起来，再加上符号自身的名称，
    /// 来构建符号的完全限定名。
    /// Uses <see cref="string.Create"/> for direct allocation without intermediate join.
    /// </summary>
    public readonly string BuildQualifiedName(string symbolName, string separator)
    {
        if (_count == 0)
            return symbolName;

        // First pass: count non-file scopes and compute total string length.
        var partCount = 0;
        var totalLen = 0;
        for (var i = 0; i < _count; i++)
        {
            if (_buffer[i].Kind != NodeKind.file)
            {
                partCount++;
                totalLen += _buffer[i].Name.Length;
            }
        }

        if (partCount == 0)
            return symbolName;

        totalLen += symbolName.Length + separator.Length * partCount;

        // Copy scope names into an array for the string.Create state
        // (ref struct ScopeStack cannot be used as a generic type argument).
        var names = new string[partCount];
        var idx = 0;
        for (var i = 0; i < _count; i++)
        {
            if (_buffer[i].Kind != NodeKind.file)
                names[idx++] = _buffer[i].Name;
        }

        return string.Create(totalLen, (names, symbolName, separator), (span, state) =>
        {
            var (ns, sym, sep) = state;
            var first = true;
            foreach (var n in ns)
            {
                if (!first)
                {
                    sep.AsSpan().CopyTo(span);
                    span = span.Slice(sep.Length);
                }
                first = false;
                n.AsSpan().CopyTo(span);
                span = span.Slice(n.Length);
            }
            // Write separator before the symbol name
            sep.AsSpan().CopyTo(span);
            span = span.Slice(sep.Length);
            sym.AsSpan().CopyTo(span);
        });
    }

    /// <summary>
    /// 返回类型为指定类型之一且最近的包围作用域，
    /// 如果找不到则返回 <c>null</c>。
    /// </summary>
    public readonly ScopeEntry? FindEnclosing(params NodeKind[] kinds)
    {
        for (var i = _count - 1; i >= 0; i--)
        {
            for (var j = 0; j < kinds.Length; j++)
            {
                if (_buffer[i].Kind == kinds[j])
                    return _buffer[i];
            }
        }
        return null;
    }

    /// <summary>
    /// 返回最近的包围作用域的节点 ID（包括
    /// 顶层定义的文件节点）。
    /// 仅在栈为空时返回 <c>null</c>。
    /// </summary>
    public readonly string? ParentNodeId
    {
        get
        {
            if (_count <= 0)
                return null;
            return _buffer[_count - 1].NodeId;
        }
    }
}

/// <summary>
/// <see cref="ScopeStack"/> 上的单个条目，表示一个
/// 包围定义（文件、类、函数等）。
/// </summary>
internal readonly record struct ScopeEntry
{
    public string NodeId { get; init; }
    public string Name { get; init; }
    public NodeKind Kind { get; init; }
}
