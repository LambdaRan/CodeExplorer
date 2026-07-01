namespace CodeExplorer.Extraction;

using CodeExplorer.Core;
using TreeSitter.Wrap;
using AstNode = TreeSitter.Wrap.Node;
using Language = CodeExplorer.Core.Language;

/// <summary>
/// 特定语言提取器的抽象基类。
/// 每个具体实现定义 tree-sitter 节点类型集合，
/// 并实现可选的覆盖点以支持特定语言的
/// 提取行为。
/// </summary>
/// <remarks>
/// 完整设计参见 PLAN 第 6.3 节。
/// </remarks>
public abstract class LanguageExtractor
{
    // ==================================================================
    // 抽象 — 身份标识
    // ==================================================================

    /// <summary>
    /// 此提取器处理的 <see cref="Core.Language"/> 枚举值。
    /// </summary>
    public abstract Language Language { get; }

    /// <summary>
    /// 映射到此语言的文件扩展名（不带前导点）。
    /// 示例：TypeScript 为 <c>["ts", "tsx"]</c>。
    /// </summary>
    public abstract string[] Extensions { get; }

    // ==================================================================
    // 抽象 — tree-sitter 节点类型分类
    // ==================================================================

    /// <summary>
    /// 表示函数声明 / 定义的 tree-sitter 节点类型名称
    /// （顶层函数和赋值给变量的 lambda）。
    /// </summary>
    public abstract IReadOnlySet<string> FunctionTypes { get; }

    /// <summary>
    /// 表示类 / 类型声明的 tree-sitter 节点类型名称。
    /// </summary>
    public abstract IReadOnlySet<string> ClassTypes { get; }

    /// <summary>
    /// 表示方法声明的 tree-sitter 节点类型名称
    /// （类 / 结构体内部的成员函数）。
    /// </summary>
    public abstract IReadOnlySet<string> MethodTypes { get; }

    /// <summary>
    /// 表示接口声明的 tree-sitter 节点类型名称。
    /// </summary>
    public abstract IReadOnlySet<string> InterfaceTypes { get; }

    /// <summary>
    /// 表示结构体声明的 tree-sitter 节点类型名称。
    /// </summary>
    public abstract IReadOnlySet<string> StructTypes { get; }

    /// <summary>
    /// 表示枚举声明的 tree-sitter 节点类型名称。
    /// </summary>
    public abstract IReadOnlySet<string> EnumTypes { get; }

    /// <summary>
    /// 表示导入 / 包含语句的 tree-sitter 节点类型名称。
    /// </summary>
    public abstract IReadOnlySet<string> ImportTypes { get; }

    /// <summary>
    /// 表示调用表达式的 tree-sitter 节点类型名称。
    /// 用于创建 <see cref="EdgeKind.calls"/> 边。
    /// </summary>
    public abstract IReadOnlySet<string> CallExpressionTypes { get; }

    // ==================================================================
    // 抽象 — 命名
    // ==================================================================

    /// <summary>
    /// 包含定义节点声明名称的 tree-sitter 字段名。
    /// 默认为 <c>"name"</c>，适用于大多数语法。
    /// </summary>
    public virtual string NameField => "name";

    /// <summary>
    /// 构建完全限定名时使用的分隔符。
    /// 示例：TypeScript / C# / Python 使用 <c>"."</c>，
    /// Rust / C++ / Go 使用 <c>"::"</c>。
    /// </summary>
    public abstract string QualifiedNameSeparator { get; }

    // ==================================================================
    // 虚方法 — 可选预处理
    // ==================================================================

    /// <summary>
    /// 在将源代码交给 tree-sitter 之前调用。
    /// 返回源代码的修改副本，如果不需要预处理则返回 <c>null</c>。
    /// </summary>
    /// <remarks>
    /// C# 使用此方法注释掉 <c>#if</c> / <c>#else</c> / <c>#endif</c>
    /// 预处理指令，使 tree-sitter-c-sharp 不会因它们而中断。
    /// </remarks>
    public virtual string? PreParse(ref string source) => null;

    // ==================================================================
    // 虚方法 — 名称解析
    // ==================================================================

    /// <summary>
    /// 使用 <see cref="NameField"/> 子节点从定义节点
    /// 解析声明名称。当语法以不同方式存储名称时，
    /// 请覆盖此方法。
    /// </summary>
    /// <param name="node">定义节点（例如 function_declaration）。</param>
    /// <param name="source">原始源代码字符串。</param>
    public virtual string? ResolveName(AstNode node, string source)
    {
        // 默认实现：查找 "name" 子节点并从源代码中切片。
        var nameNode = ChildByFieldName(node, NameField);
        if (nameNode is null || nameNode.Value.IsNull)
            return null;

        return ReadNodeText(nameNode.Value, source);
    }

    // ==================================================================
    // 虚方法 — 元数据提取
    // ==================================================================

    /// <summary>
    /// 提取与 <paramref name="node"/> 关联的文档字符串 / 文档注释。
    /// 当找不到文档字符串或语言不支持文档字符串时返回 <c>null</c>。
    /// </summary>
    public virtual string? GetDocstring(AstNode node, string source) => null;

    /// <summary>
    /// 提取可读的签名字符串（返回类型 + 名称 + 参数）。
    /// 当信息不可用时返回 <c>null</c>。
    /// </summary>
    public virtual string? GetSignature(AstNode node, string source) => null;

    /// <summary>
    /// 提取 <paramref name="node"/> 的可见性修饰符。
    /// 返回 <c>"public"</c>、<c>"private"</c>、
    /// <c>"protected"</c>、<c>"internal"</c> 之一，如果语言
    /// 没有可见性修饰符或节点未声明可见性则返回 <c>null</c>。
    /// </summary>
    public virtual string? GetVisibility(AstNode node, string source) => null;

    // ==================================================================
    // 受保护的辅助方法
    // ==================================================================

    /// <summary>
    /// 使用语言的字段名索引查找 <paramref name="node"/>
    /// 的命名子节点。
    /// </summary>
    public static AstNode? ChildByFieldName(AstNode node, string fieldName)
    {
        var child = node.ChildByFieldName(fieldName);
        return child.IsNull ? null : child;
    }

    /// <summary>
    /// 读取 <paramref name="node"/> 覆盖的源文本。
    /// 因为 tree-sitter 使用 UTF-16LE 编码解析字符串，
    /// 字节偏移量通过 <c>offset / 2</c> 与 char 索引一一映射。
    /// </summary>
    public static string ReadNodeText(AstNode node, string source)
    {
        var start = node.StartByte;
        var end = node.EndByte;
        if (end <= start)
            return string.Empty;

        var charStart = (int)(start / 2);
        var charEnd = (int)(end / 2);

        if (charStart < 0 || charEnd > source.Length || charStart >= charEnd)
            return string.Empty;

        return source[charStart..charEnd];
    }

    /// <summary>
    /// 返回 <paramref name="node"/> 的 1 起始起始行号。
    /// </summary>
    public static int StartLine(AstNode node)
    {
        return (int)node.StartPoint.Row + 1;
    }

    /// <summary>
    /// 返回 <paramref name="node"/> 的 1 起始结束行号。
    /// </summary>
    public static int EndLine(AstNode node)
    {
        return (int)node.EndPoint.Row + 1;
    }

    /// <summary>
    /// 返回 <paramref name="node"/> 的 0 起始起始列号。
    /// </summary>
    public static int StartColumn(AstNode node)
    {
        return (int)node.StartPoint.Column;
    }

    /// <summary>
    /// 返回 <paramref name="node"/> 的 0 起始结束列号。
    /// </summary>
    public static int EndColumn(AstNode node)
    {
        return (int)node.EndPoint.Column;
    }
}
