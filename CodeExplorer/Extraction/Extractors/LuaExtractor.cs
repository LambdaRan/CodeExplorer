namespace CodeExplorer.Extraction;

using System.Collections.Frozen;
using CodeExplorer.Core;

/// <summary>
/// Lua（<c>.lua</c>）的 Tree-sitter 提取规则。
/// </summary>
public sealed class LuaExtractor : LanguageExtractor
{
    public override Language Language => Language.lua;
    private static readonly string[] _extensions = ["lua"];
    public override string[] Extensions => _extensions;
    public override string QualifiedNameSeparator => ".";

    // ---- 定义类型 ----
    public override FrozenSet<string> FunctionTypes { get; } = new HashSet<string>
    {
        "function_declaration",
        "function_definition",
    }.ToFrozenSet();

    public override FrozenSet<string> ClassTypes { get; } = new HashSet<string>().ToFrozenSet(); // Lua 使用元表，没有 class 关键字。

    public override FrozenSet<string> MethodTypes { get; } = new HashSet<string>().ToFrozenSet();

    public override FrozenSet<string> InterfaceTypes { get; } = new HashSet<string>().ToFrozenSet();

    public override FrozenSet<string> StructTypes { get; } = new HashSet<string>().ToFrozenSet();

    public override FrozenSet<string> EnumTypes { get; } = new HashSet<string>().ToFrozenSet();

    /// <summary>
    /// Lua 的 import 通过 require("module") 实现，这在 tree-sitter 中
    /// 是 function_call 节点。我们在 HandleCallExpression 中专门检测
    /// require 调用并创建 import 节点，而不是把所有 function_call
    /// 都标记为 import。
    /// </summary>
    public override FrozenSet<string> ImportTypes { get; } = new HashSet<string>().ToFrozenSet();

    public override FrozenSet<string> CallExpressionTypes { get; } = new HashSet<string>
    {
        "function_call",
    }.ToFrozenSet();
}
