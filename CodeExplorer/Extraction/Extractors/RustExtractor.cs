namespace CodeExplorer.Extraction;

using System.Collections.Frozen;
using CodeExplorer.Core;

/// <summary>
/// Rust（<c>.rs</c>）的 Tree-sitter 提取规则。
/// </summary>
public sealed class RustExtractor : LanguageExtractor
{
    public override Language Language => Language.rust;
    private static readonly string[] _extensions = ["rs"];
    public override string[] Extensions => _extensions;
    public override string QualifiedNameSeparator => "::";

    // ---- 定义类型 ----
    public override FrozenSet<string> FunctionTypes { get; } = new HashSet<string>
    {
        "function_item",
    }.ToFrozenSet();

    public override FrozenSet<string> ClassTypes { get; } = new HashSet<string>().ToFrozenSet(); // Rust 没有类。

    /// <summary>
    /// Rust 中的方法是 <c>impl_item</c> 内部的 <c>function_item</c> 节点。
    /// 我们将它们单独列出，以便提取器在 impl 作用域内
    /// 将它们标记为方法。
    /// </summary>
    public override FrozenSet<string> MethodTypes { get; } = new HashSet<string>
    {
        "function_item", // 在 impl_item 内部 —— 由作用域上下文消歧。
    }.ToFrozenSet();

    public override FrozenSet<string> InterfaceTypes { get; } = new HashSet<string>
    {
        "trait_item",
    }.ToFrozenSet();

    public override FrozenSet<string> StructTypes { get; } = new HashSet<string>
    {
        "struct_item",
    }.ToFrozenSet();

    public override FrozenSet<string> EnumTypes { get; } = new HashSet<string>
    {
        "enum_item",
    }.ToFrozenSet();

    public override FrozenSet<string> ImportTypes { get; } = new HashSet<string>
    {
        "use_declaration",
        "extern_crate_declaration",
    }.ToFrozenSet();

    public override FrozenSet<string> CallExpressionTypes { get; } = new HashSet<string>
    {
        "call_expression",
    }.ToFrozenSet();
}
