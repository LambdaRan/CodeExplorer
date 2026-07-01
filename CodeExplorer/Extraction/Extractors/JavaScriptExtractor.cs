namespace CodeExplorer.Extraction;

using System.Collections.Frozen;
using CodeExplorer.Core;

/// <summary>
/// JavaScript（<c>.js</c>、<c>.jsx</c>、<c>.mjs</c>）的 Tree-sitter 提取规则。
/// 使用与 TypeScript 相同的 tree-sitter-typescript 语法；
/// JS 解析树中不会出现 TS 特有的节点类型。
/// </summary>
public sealed class JavaScriptExtractor : LanguageExtractor
{
    public override Language Language => Language.javascript;
    private static readonly string[] _extensions = ["js", "jsx", "mjs"];
    public override string[] Extensions => _extensions;
    public override string QualifiedNameSeparator => ".";

    // ---- 定义类型 ----
    public override FrozenSet<string> FunctionTypes { get; } = new HashSet<string>
    {
        "function_declaration",
        "generator_function_declaration",
        "function_expression",
        "arrow_function",
    }.ToFrozenSet();

    public override FrozenSet<string> ClassTypes { get; } = new HashSet<string>
    {
        "class_declaration",
    }.ToFrozenSet();

    public override FrozenSet<string> MethodTypes { get; } = new HashSet<string>
    {
        "method_definition",
    }.ToFrozenSet();

    public override FrozenSet<string> InterfaceTypes { get; } = new HashSet<string>().ToFrozenSet(); // JS 没有接口（TS 独有）。

    public override FrozenSet<string> StructTypes { get; } = new HashSet<string>().ToFrozenSet();

    public override FrozenSet<string> EnumTypes { get; } = new HashSet<string>().ToFrozenSet(); // JS 没有枚举（TS 独有）。

    public override FrozenSet<string> ImportTypes { get; } = new HashSet<string>
    {
        "import_statement",
    }.ToFrozenSet();

    public override FrozenSet<string> CallExpressionTypes { get; } = new HashSet<string>
    {
        "call_expression",
        "new_expression",
    }.ToFrozenSet();
}
