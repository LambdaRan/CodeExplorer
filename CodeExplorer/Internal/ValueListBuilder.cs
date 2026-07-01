namespace CodeExplorer.Internal;

using System.Buffers;
using System.Runtime.CompilerServices;

/// <summary>
/// 基于栈分配的可增长列表，对小集合避免堆分配。
/// 使用 <see cref="Span{T}"/> 作为内部缓冲区，
/// 当 span 耗尽时会扩容到池化数组。
///
/// 从 dotnet/runtime 仓库复制/改编（MIT 许可）。
/// </summary>
[System.Diagnostics.DebuggerDisplay("Count = {Count}")]
internal ref struct ValueListBuilder<T>
{
    private Span<T> _span;
    private T[]? _arrayFromPool;
    private int _pos;

    public ValueListBuilder(Span<T> initialSpan)
    {
        _span = initialSpan;
        _arrayFromPool = null;
        _pos = 0;
    }

    public readonly int Count => _pos;

    public ref T this[int index]
    {
        get
        {
            if ((uint)index >= (uint)_pos)
                throw new IndexOutOfRangeException();
            return ref _span[index];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Add(T item)
    {
        var pos = _pos;
        var span = _span;
        if ((uint)pos < (uint)span.Length)
        {
            span[pos] = item;
            _pos = pos + 1;
        }
        else
        {
            GrowAndAdd(item);
        }
    }

    /// <summary>
    /// 返回已填充部分的 <see cref="ReadOnlySpan{T}"/>。
    /// </summary>
    public readonly ReadOnlySpan<T> AsSpan() => _span[.._pos];

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void GrowAndAdd(T item)
    {
        var newCapacity = Math.Max(_span.Length + Math.Max(_span.Length, 1), 8);
        var newArray = ArrayPool<T>.Shared.Rent(newCapacity);
        _span[.._pos].CopyTo(newArray);

        var toReturn = _arrayFromPool;
        _span = _arrayFromPool = newArray;
        if (toReturn is not null)
        {
            ArrayPool<T>.Shared.Return(toReturn);
        }

        _span[_pos] = item;
        _pos++;
    }

    /// <summary>
    /// 释放构建器，将池化数组归还到池中。
    /// </summary>
    public void Dispose()
    {
        var toReturn = _arrayFromPool;
        this = default; // 防御性清零
        if (toReturn is not null)
        {
            ArrayPool<T>.Shared.Return(toReturn);
        }
    }
}
