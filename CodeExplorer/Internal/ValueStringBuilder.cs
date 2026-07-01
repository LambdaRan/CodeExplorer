namespace CodeExplorer.Internal;

using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;

/// <summary>
/// 基于栈分配的字符串构建器，对小字符串避免堆分配。
/// 使用 <see cref="Span{T}"/> 作为内部缓冲区，
/// 当 span 耗尽时会扩容到池化数组。
///
/// 从 dotnet/runtime 仓库复制/改编（MIT 许可）。
/// </summary>
[DebuggerDisplay("Length = {Length}")]
internal ref struct ValueStringBuilder
{
    private Span<char> _buffer;
    private int _length;
    private char[]? _arrayFromPool;
    private int _position; // 写入游标

    public ValueStringBuilder(Span<char> initialBuffer)
    {
        _buffer = initialBuffer;
        _length = 0;
        _position = 0;
        _arrayFromPool = null;
    }

    public int Length
    {
        readonly get => _length;
        set
        {
            _length = value;
            _position = value;
        }
    }

    public readonly int Capacity => _buffer.Length;

    public ref char this[int index]
    {
        get
        {
            if ((uint)index >= (uint)_length)
                throw new IndexOutOfRangeException();
            return ref _buffer[index];
        }
    }

    /// <summary>
    /// 以 <see cref="ReadOnlySpan{T}"/> 形式返回构建好的字符串。
    /// </summary>
    public readonly ReadOnlySpan<char> AsSpan() => _buffer[.._length];

    /// <summary>
    /// 以 <see cref="ReadOnlySpan{T}"/> 形式返回构建好的字符串，
    /// 从 <paramref name="start"/> 偏移处开始。
    /// </summary>
    public readonly ReadOnlySpan<char> AsSpan(int start) => _buffer[start.._length];

    /// <summary>
    /// 以 <see cref="ReadOnlySpan{T}"/> 形式返回构建好的字符串，
    /// 指定 <paramref name="start"/> 和 <paramref name="length"/>。
    /// </summary>
    public readonly ReadOnlySpan<char> AsSpan(int start, int length) =>
        _buffer.Slice(start, length);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Append(char c)
    {
        var pos = _position;
        var buf = _buffer;
        if ((uint)pos < (uint)buf.Length)
        {
            buf[pos] = c;
            _position = pos + 1;
            _length = _position;
        }
        else
        {
            GrowAndAppend(c);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Append(string? s)
    {
        if (s is null) return;

        var pos = _position;
        if (s.Length == 1 && (uint)pos < (uint)_buffer.Length)
        {
            _buffer[pos] = s[0];
            _position = pos + 1;
            _length = _position;
        }
        else
        {
            AppendSlow(s);
        }
    }

    private void AppendSlow(string s)
    {
        var pos = _position;
        if (pos > _buffer.Length - s.Length)
        {
            Grow(s.Length);
        }

        s.AsSpan().CopyTo(_buffer[pos..]);
        _position += s.Length;
        _length = _position;
    }

    public void Append(ReadOnlySpan<char> value)
    {
        var pos = _position;
        if (pos > _buffer.Length - value.Length)
        {
            Grow(value.Length);
        }

        value.CopyTo(_buffer[pos..]);
        _position += value.Length;
        _length = _position;
    }

    /// <summary>
    /// 追加 <paramref name="value"/> 的 span 表示形式，不产生分配。
    /// </summary>
    public void AppendSpanFormattable<T>(T value, string? format = null,
        IFormatProvider? provider = null) where T : ISpanFormattable
    {
        if (value.TryFormat(_buffer[_position..], out var charsWritten, format, provider))
        {
            _position += charsWritten;
            _length = _position;
        }
        else
        {
            Append(value.ToString(format, provider));
        }
    }

    /// <summary>
    /// 追加 <paramref name="value"/> 的文本表示（整数专用快速路径）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Append(int value) => AppendSpanFormattable(value);

    /// <summary>
    /// 追加 <paramref name="value"/> 的文本表示（长整数专用快速路径）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Append(long value) => AppendSpanFormattable(value);

    /// <summary>追加一个换行符。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AppendLine() => Append(Environment.NewLine);

    /// <summary>追加一个字符串并后跟换行符。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AppendLine(string? s) { Append(s); Append(Environment.NewLine); }

    /// <summary>
    /// 获取当前写入位置的 <see cref="Span{T}"/>。
    /// 写入后，调用 <see cref="Advance"/> 提交已写入的字符。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Span<char> GetWriteSpan(int count)
    {
        if (_position > _buffer.Length - count)
        {
            Grow(count);
        }
        return _buffer.Slice(_position, count);
    }

    /// <summary>
    /// 将写入位置前移 <paramref name="count"/> 个字符。
    /// 必须在 <see cref="GetWriteSpan"/> 调用之后使用。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Advance(int count)
    {
        _position += count;
        _length = _position;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void GrowAndAppend(char c)
    {
        Grow(1);
        _buffer[_position] = c;
        _position++;
        _length = _position;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Grow(int additionalCapacityBeyondPos)
    {
        const int arrayMaxLength = 0x7FFFFFC7; // 与 Array.MaxLength 相同

        var newCapacity = Math.Max(
            _buffer.Length + Math.Max(_buffer.Length, additionalCapacityBeyondPos),
            256);

        if (newCapacity > arrayMaxLength)
            newCapacity = arrayMaxLength;

        var newArray = ArrayPool<char>.Shared.Rent(newCapacity);
        _buffer[.._length].CopyTo(newArray);

        var toReturn = _arrayFromPool;
        _buffer = _arrayFromPool = newArray;
        if (toReturn is not null)
        {
            ArrayPool<char>.Shared.Return(toReturn);
        }
    }

    public override readonly string ToString() => new(_buffer[.._length]);

    /// <summary>
    /// 释放构建器，将池化数组归还到池中。
    /// </summary>
    public void Dispose()
    {
        var toReturn = _arrayFromPool;
        this = default; // 防御性清零
        if (toReturn is not null)
        {
            ArrayPool<char>.Shared.Return(toReturn);
        }
    }
}
