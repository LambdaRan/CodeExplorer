namespace CodeExplorer.Extraction;

using System.Collections.Frozen;
using CodeExplorer.Core;

/// <summary>
/// C#（<c>.cs</c>）的 Tree-sitter 提取规则。
/// </summary>
public sealed class CSharpExtractor : LanguageExtractor
{
    public override Language Language => Language.csharp;
    private static readonly string[] _extensions = ["cs"];
    public override string[] Extensions => _extensions;
    public override string QualifiedNameSeparator => ".";

    // ---- 定义类型 ----
    public override FrozenSet<string> FunctionTypes { get; } = new HashSet<string>
    {
        "local_function_statement",
    }.ToFrozenSet();

    public override FrozenSet<string> ClassTypes { get; } = new HashSet<string>
    {
        "class_declaration",
    }.ToFrozenSet();

    public override FrozenSet<string> MethodTypes { get; } = new HashSet<string>
    {
        "method_declaration",
        "constructor_declaration",
        "destructor_declaration",
        "operator_declaration",
        "conversion_operator_declaration",
    }.ToFrozenSet();

    public override FrozenSet<string> InterfaceTypes { get; } = new HashSet<string>
    {
        "interface_declaration",
    }.ToFrozenSet();

    public override FrozenSet<string> StructTypes { get; } = new HashSet<string>
    {
        "struct_declaration",
    }.ToFrozenSet();

    public override FrozenSet<string> EnumTypes { get; } = new HashSet<string>
    {
        "enum_declaration",
    }.ToFrozenSet();

    public override FrozenSet<string> ImportTypes { get; } = new HashSet<string>
    {
        "using_directive",
    }.ToFrozenSet();

    public override FrozenSet<string> CallExpressionTypes { get; } = new HashSet<string>
    {
        "invocation_expression",
        "object_creation_expression",
    }.ToFrozenSet();

    // ---- 预解析：将 #if / #else / #endif 注释掉 ----

    public override string? PreParse(ref string source)
    {
        // tree-sitter-c-sharp 不理解 C# 预处理指令。
        // 我们将它们替换为行注释，以免解析器出错。
        var lines = source.Split('\n');
        var sb = new System.Text.StringBuilder(source.Length + lines.Length * 2);

        foreach (var line in lines)
        {
            var trimmed = line.AsSpan().TrimStart();
            if (trimmed.StartsWith("#if", StringComparison.Ordinal) ||
                trimmed.StartsWith("#else", StringComparison.Ordinal) ||
                trimmed.StartsWith("#elif", StringComparison.Ordinal) ||
                trimmed.StartsWith("#endif", StringComparison.Ordinal) ||
                trimmed.StartsWith("#region", StringComparison.Ordinal) ||
                trimmed.StartsWith("#endregion", StringComparison.Ordinal) ||
                trimmed.StartsWith("#pragma", StringComparison.Ordinal) ||
                trimmed.StartsWith("#nullable", StringComparison.Ordinal) ||
                trimmed.StartsWith("#define", StringComparison.Ordinal) ||
                trimmed.StartsWith("#undef", StringComparison.Ordinal) ||
                trimmed.StartsWith("#error", StringComparison.Ordinal) ||
                trimmed.StartsWith("#warning", StringComparison.Ordinal) ||
                trimmed.StartsWith("#line", StringComparison.Ordinal))
            {
                // 注释掉该指令，但保留该行以维持行号对应。
                sb.Append("// ");
                sb.AppendLine(line);
            }
            else
            {
                sb.AppendLine(line);
            }
        }

        source = sb.ToString();
        return null; // 无错误
    }
}
