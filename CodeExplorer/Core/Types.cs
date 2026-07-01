namespace CodeExplorer.Core;

using System.Text.Json.Serialization;

// ======================================================================
// 枚举
// ======================================================================

/// <summary>
/// 代码符号节点的种类。包含一个 <c>file</c> 类型，
/// 内部用作作用域栈的根节点；在公开查询结果中会被过滤掉
/// （与 codegraph 行为一致）。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum NodeKind
{
    file,
    function,
    method,
    [JsonPropertyName("class")]
    class_,
    [JsonPropertyName("interface")]
    @interface,
    [JsonPropertyName("struct")]
    @struct,
    [JsonPropertyName("enum")]
    @enum,
    import,
    export
}

/// <summary>
/// 两个符号节点之间的关系种类。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum EdgeKind
{
    contains,
    calls,
    imports,
    references
}

/// <summary>
/// 检测到的源文件编程语言。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum Language
{
    typescript,
    javascript,
    python,
    go,
    rust,
    csharp,
    c,
    cpp,
    lua
}

// ======================================================================
// 领域类型
// ======================================================================

/// <summary>
/// 从源代码中提取的符号节点。
/// </summary>
public sealed class Node
{
    public string Id { get; set; } = string.Empty;
    public NodeKind Kind { get; set; }
    public string Name { get; set; } = string.Empty;
    public string QualifiedName { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public Language Language { get; set; }
    public int StartLine { get; set; }      // 基于 1
    public int EndLine { get; set; }         // 基于 1
    public int StartColumn { get; set; }     // 基于 0
    public int EndColumn { get; set; }       // 基于 0
    public string? Docstring { get; set; }
    public string? Signature { get; set; }
    public string? Visibility { get; set; }
    public bool IsExported { get; set; }
    public bool IsAsync { get; set; }
    public bool IsStatic { get; set; }
    public bool IsAbstract { get; set; }
    public string? Decorators { get; set; }    // JSON 数组
    public string? TypeParameters { get; set; } // JSON 数组
    public string? ReturnType { get; set; }
    public long UpdatedAt { get; set; }        // UTC 毫秒
}

/// <summary>
/// 两个符号节点之间的有向边。
/// </summary>
public sealed class Edge
{
    public long Id { get; set; }
    public string Source { get; set; } = string.Empty;
    public string Target { get; set; } = string.Empty;
    public EdgeKind Kind { get; set; }
    public string? Metadata { get; set; }  // JSON
    public int? Line { get; set; }
    public int? Col { get; set; }
    public string? Provenance { get; set; } // null = 静态分析, "heuristic" = 启发式推断
}

/// <summary>
/// 已跟踪源文件的元数据记录。
/// </summary>
public sealed class FileRecord
{
    public string Path { get; set; } = string.Empty;
    public string ContentHash { get; set; } = string.Empty; // SHA256
    public Language Language { get; set; }
    public long Size { get; set; }           // 字节数
    public long ModifiedAt { get; set; }     // UTC 毫秒
    public long IndexedAt { get; set; }      // UTC 毫秒
    public int NodeCount { get; set; }
    public string? Errors { get; set; }       // JSON 数组
}

/// <summary>
/// 从单个源文件提取符号的完整结果。
/// </summary>
public sealed class ExtractionResult
{
    public List<Node> Nodes { get; init; } = new();
    public List<Edge> Edges { get; init; } = new();
    public List<string> Errors { get; init; } = new();
}

// ======================================================================
// 语言辅助方法
// ======================================================================

public static class LanguageExtensions
{
    private static readonly string[] _tsExtensions = ["ts", "tsx"];
    private static readonly string[] _jsExtensions = ["js", "jsx", "mjs"];
    private static readonly string[] _pyExtensions = ["py"];
    private static readonly string[] _goExtensions = ["go"];
    private static readonly string[] _rsExtensions = ["rs"];
    private static readonly string[] _csExtensions = ["cs"];
    private static readonly string[] _cExtensions  = ["c", "h"];
    private static readonly string[] _cppExtensions = ["cpp", "hpp", "cc"];
    private static readonly string[] _luaExtensions = ["lua"];
    private static readonly string[] _emptyExtensions = [];

    /// <summary>
    /// 映射到指定语言的文件扩展名（不含前导点号）。
    /// Returns cached static arrays to avoid per-call allocations.
    /// </summary>
    public static string[] GetExtensions(this Language lang) => lang switch
    {
        Language.typescript => _tsExtensions,
        Language.javascript => _jsExtensions,
        Language.python     => _pyExtensions,
        Language.go         => _goExtensions,
        Language.rust       => _rsExtensions,
        Language.csharp     => _csExtensions,
        Language.c          => _cExtensions,
        Language.cpp        => _cppExtensions,
        Language.lua        => _luaExtensions,
        _ => _emptyExtensions
    };

    /// <summary>
    /// 根据文件扩展名（不含前导点号）确定语言。
    /// 对无法识别的扩展名返回 <c>null</c>。
    /// Uses stack-allocated lowercasing to avoid heap allocation.
    /// </summary>
    public static Language? FromExtension(ReadOnlySpan<char> ext)
    {
        Span<char> lower = stackalloc char[ext.Length];
        ext.ToLowerInvariant(lower);
        return lower switch
        {
            "ts" or "tsx" => Language.typescript,
            "js" or "jsx" or "mjs" => Language.javascript,
            "py" => Language.python,
            "go" => Language.go,
            "rs" => Language.rust,
            "cs" => Language.csharp,
            "c" => Language.c,
            "h" => Language.c,
            "cpp" or "cc" or "hpp" => Language.cpp,
            "lua" => Language.lua,
            _ => null
        };
    }

    /// <summary>
    /// 语言的限定名称分隔符（"." 或 "::"）。
    /// </summary>
    public static string QualifiedNameSeparator(this Language lang) => lang switch
    {
        Language.go or Language.rust or Language.cpp => "::",
        _ => "."
    };
}
