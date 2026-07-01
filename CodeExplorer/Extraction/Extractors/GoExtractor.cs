namespace CodeExplorer.Extraction;

using System.Collections.Frozen;
using CodeExplorer.Core;

/// <summary>
/// Go（<c>.go</c>）的 Tree-sitter 提取规则。
/// </summary>
public sealed class GoExtractor : LanguageExtractor
{
    public override Language Language => Language.go;
    private static readonly string[] _extensions = ["go"];
    public override string[] Extensions => _extensions;
    public override string QualifiedNameSeparator => "::";

    // ---- 定义类型 ----
    public override FrozenSet<string> FunctionTypes { get; } = new HashSet<string>
    {
        "function_declaration",
    }.ToFrozenSet();

    public override FrozenSet<string> ClassTypes { get; } = new HashSet<string>().ToFrozenSet(); // Go 没有类。

    public override FrozenSet<string> MethodTypes { get; } = new HashSet<string>
    {
        "method_declaration",
    }.ToFrozenSet();

    public override FrozenSet<string> InterfaceTypes { get; } = new HashSet<string>
    {
        "type_declaration", // type X interface { ... }
    }.ToFrozenSet();

    public override FrozenSet<string> StructTypes { get; } = new HashSet<string>
    {
        "type_declaration", // type X struct { ... }
    }.ToFrozenSet();

    public override FrozenSet<string> EnumTypes { get; } = new HashSet<string>().ToFrozenSet(); // Go 使用 iota 常量块，没有专门的枚举语法。

    public override FrozenSet<string> ImportTypes { get; } = new HashSet<string>
    {
        "import_declaration",
    }.ToFrozenSet();

    public override FrozenSet<string> CallExpressionTypes { get; } = new HashSet<string>
    {
        "call_expression",
    }.ToFrozenSet();
}
