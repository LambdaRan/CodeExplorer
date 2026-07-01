namespace CodeExplorer.Extraction;

using System.Collections.Frozen;
using CodeExplorer.Core;

/// <summary>
/// TypeScript（<c>.ts</c>、<c>.tsx</c>）的 Tree-sitter 提取规则。
/// </summary>
public sealed class TypeScriptExtractor : LanguageExtractor
{
    public override Language Language => Language.typescript;
    private static readonly string[] _extensions = ["ts", "tsx"];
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
        "abstract_class_declaration",
    }.ToFrozenSet();

    public override FrozenSet<string> MethodTypes { get; } = new HashSet<string>
    {
        "method_definition",
    }.ToFrozenSet();

    public override FrozenSet<string> InterfaceTypes { get; } = new HashSet<string>
    {
        "interface_declaration",
    }.ToFrozenSet();

    public override FrozenSet<string> StructTypes { get; } = new HashSet<string>().ToFrozenSet(); // TypeScript 没有结构体。

    public override FrozenSet<string> EnumTypes { get; } = new HashSet<string>
    {
        "enum_declaration",
    }.ToFrozenSet();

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
