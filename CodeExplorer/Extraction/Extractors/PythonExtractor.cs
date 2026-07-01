namespace CodeExplorer.Extraction;

using System.Collections.Frozen;
using CodeExplorer.Core;

/// <summary>
/// Python（<c>.py</c>）的 Tree-sitter 提取规则。
/// </summary>
public sealed class PythonExtractor : LanguageExtractor
{
    public override Language Language => Language.python;
    private static readonly string[] _extensions = ["py"];
    public override string[] Extensions => _extensions;
    public override string QualifiedNameSeparator => ".";

    // ---- 定义类型 ----
    public override FrozenSet<string> FunctionTypes { get; } = new HashSet<string>
    {
        "function_definition",
    }.ToFrozenSet();

    public override FrozenSet<string> ClassTypes { get; } = new HashSet<string>
    {
        "class_definition",
    }.ToFrozenSet();

    /// <summary>
    /// Python 中的方法是恰好位于 <c>class_definition</c> 体内的
    /// <c>function_definition</c> 节点。作用域栈负责区分方法与函数：
    /// 当在类作用域内遇到 <c>function_definition</c> 时，
    /// 提取器会将其归类为 <see cref="NodeKind.method"/>。
    /// 我们将同一类型同时列入两个集合中；<see cref="TreeSitterExtractor"/>
    /// 在类作用域内会优先检查 <see cref="MethodTypes"/>。
    /// </summary>
    /// <remarks>
    /// 由于提取器的分类纯粹基于类型，不查询作用域栈，
    /// 我们将 <c>function_definition</c> 列在 <see cref="FunctionTypes"/>
    /// 而非 <see cref="MethodTypes"/> 中。
    /// Python 方法是类体内的顶层函数 ——
    /// 作用域栈中的外围类将提供上下文。
    /// </remarks>
    public override FrozenSet<string> MethodTypes { get; } = new HashSet<string>().ToFrozenSet();

    public override FrozenSet<string> InterfaceTypes { get; } = new HashSet<string>().ToFrozenSet(); // Python 使用 ABC，不使用接口。

    public override FrozenSet<string> StructTypes { get; } = new HashSet<string>().ToFrozenSet();

    public override FrozenSet<string> EnumTypes { get; } = new HashSet<string>().ToFrozenSet(); // tree-sitter-python 没有 enum_declaration。

    public override FrozenSet<string> ImportTypes { get; } = new HashSet<string>
    {
        "import_statement",
        "import_from_statement",
    }.ToFrozenSet();

    public override FrozenSet<string> CallExpressionTypes { get; } = new HashSet<string>
    {
        "call",
    }.ToFrozenSet();
}
