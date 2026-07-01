namespace CodeExplorer.Extraction;

using System.Collections.Frozen;
using CodeExplorer.Core;

/// <summary>
/// C（<c>.c</c>、<c>.h</c>）的 Tree-sitter 提取规则。
/// </summary>
public sealed class CExtractor : LanguageExtractor
{
    public override Language Language => Language.c;
    private static readonly string[] _extensions = ["c", "h"];
    public override string[] Extensions => _extensions;
    public override string QualifiedNameSeparator => ".";

    // ---- 定义类型 ----
    public override FrozenSet<string> FunctionTypes { get; } = new HashSet<string>
    {
        "function_definition",
    }.ToFrozenSet();

    public override FrozenSet<string> ClassTypes { get; } = new HashSet<string>().ToFrozenSet();

    public override FrozenSet<string> MethodTypes { get; } = new HashSet<string>().ToFrozenSet();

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
    }.ToFrozenSet();

    public override FrozenSet<string> CallExpressionTypes { get; } = new HashSet<string>
    {
        "call_expression",
    }.ToFrozenSet();
}
