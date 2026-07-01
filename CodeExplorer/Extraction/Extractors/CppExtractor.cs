namespace CodeExplorer.Extraction;

using System.Collections.Frozen;
using CodeExplorer.Core;

/// <summary>
/// C++（<c>.cpp</c>、<c>.cc</c>、<c>.hpp</c>）的 Tree-sitter 提取规则。
/// </summary>
public sealed class CppExtractor : LanguageExtractor
{
    public override Language Language => Language.cpp;
    private static readonly string[] _extensions = ["cpp", "cc", "hpp"];
    public override string[] Extensions => _extensions;
    public override string QualifiedNameSeparator => "::";

    // ---- 定义类型 ----
    public override FrozenSet<string> FunctionTypes { get; } = new HashSet<string>
    {
        "function_definition",
        "template_declaration",
    }.ToFrozenSet();

    public override FrozenSet<string> ClassTypes { get; } = new HashSet<string>
    {
        "class_specifier",
    }.ToFrozenSet();

    public override FrozenSet<string> MethodTypes { get; } = new HashSet<string>
    {
        "function_definition", // 在类体内通过作用域上下文识别。
    }.ToFrozenSet();

    public override FrozenSet<string> InterfaceTypes { get; } = new HashSet<string>().ToFrozenSet();

    public override FrozenSet<string> StructTypes { get; } = new HashSet<string>
    {
        "struct_specifier",
    }.ToFrozenSet();

    public override FrozenSet<string> EnumTypes { get; } = new HashSet<string>
    {
        "enum_specifier",
    }.ToFrozenSet();

    public override FrozenSet<string> ImportTypes { get; } = new HashSet<string>
    {
        "preproc_include",
        "using_declaration",
    }.ToFrozenSet();

    public override FrozenSet<string> CallExpressionTypes { get; } = new HashSet<string>
    {
        "call_expression",
    }.ToFrozenSet();
}
