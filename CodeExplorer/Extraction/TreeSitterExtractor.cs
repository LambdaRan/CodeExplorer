namespace CodeExplorer.Extraction;

using CodeExplorer.Core;
using TreeSitter.Wrap;
using AstNode = TreeSitter.Wrap.Node;
using Language = CodeExplorer.Core.Language;
using Node = CodeExplorer.Core.Node;

/// <summary>
/// Tree-sitter AST 遍历引擎。
/// 使用 UTF-16LE 编码解析源文本，遍历具体语法树，
/// 并根据 <see cref="LanguageExtractor"/> 定义的规则
/// 发出 <see cref="Node"/> 和 <see cref="Edge"/> 记录。
/// </summary>
/// <remarks>
/// 完整设计参见 PLAN 第 6.4 节。
///
/// 关键设计决策：
/// <list type="bullet">
///   <item>使用 <see cref="Parser.Parse(string, Tree?)"/> 解析，
///         内部采用 UTF-16LE 编码，使字节偏移量与 .NET
///         <c>char</c> 索引一一映射（偏移量 / 2）。</item>
///   <item>所有源文本通过 <see cref="string"/> 切片提取。</item>
///   <item>使用 <see cref="ScopeStack"/>（栈分配的 ref struct）
///         跟踪定义链，以便发出 <c>contains</c> 边。</item>
/// </list>
/// </remarks>
public static class TreeSitterExtractor
{
    /// <summary>
    /// 作用域栈的最大 AST 嵌套深度。
    /// （文件 → 命名空间 → 类 → 方法 → 内部函数大约 5 层；
    /// 32 已经非常宽裕。）
    /// </summary>
    private const int MaxScopeDepth = 32;

    /// <summary>
    /// Per-thread cached scope buffer to avoid per-call array allocation.
    /// ScopeEntry contains string references so stackalloc is not possible.
    /// </summary>
    [ThreadStatic]
    private static ScopeEntry[]? _tsScopeBuffer;

    /// <summary>
    /// 使用给定的 <paramref name="extractor"/> 和 tree-sitter
    /// <paramref name="parser"/> 从 <paramref name="source"/> 中
    /// 提取符号和边。
    /// </summary>
    /// <param name="parser">
    /// 已配置了正确语言的 tree-sitter <see cref="Parser"/>。
    /// </param>
    /// <param name="extractor">特定语言的提取规则。</param>
    /// <param name="source">源文本。</param>
    /// <param name="filePath">规范化的项目相对文件路径
    /// （正斜杠）。</param>
    public static ExtractionResult Extract(
        Parser parser,
        LanguageExtractor extractor,
        string source,
        string filePath)
    {
        var result = new ExtractionResult();

        // --- 预处理钩子（例如 C# 的 #ifdef 剥离）---
        var workingSource = source;
        var preParseError = extractor.PreParse(ref workingSource);
        if (preParseError is not null)
            result.Errors.Add($"[{filePath}] PreParse: {preParseError}");

        // --- 解析 ---
        Tree tree;
        try
        {
            tree = parser.Parse(workingSource, oldTree: null);
        }
        catch (Exception ex)
        {
            result.Errors.Add($"[{filePath}] Parse error: {ex.Message}");
            return result;
        }

        using (tree)
        {
            var rootNode = tree.RootNode;

            if (rootNode.IsNull)
            {
                result.Errors.Add($"[{filePath}] Root node is null.");
                return result;
            }

            // --- 跟踪解析错误 ---
            if (rootNode.HasError)
            {
                CollectErrorNodes(rootNode, result.Errors, filePath);
            }

            // --- 创建文件节点（作用域根）---
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var fileNodeId = NodeIdGenerator.Generate(
                filePath, "file", Path.GetFileName(filePath), 1);

            var fileNode = new Node
            {
                Id = fileNodeId,
                Kind = NodeKind.file,
                Name = Path.GetFileName(filePath),
                QualifiedName = Path.GetFileName(filePath),
                FilePath = filePath,
                Language = extractor.Language,
                StartLine = 1,
                EndLine = CountLines(workingSource),
                StartColumn = 0,
                EndColumn = 0,
                UpdatedAt = now,
            };
            result.Nodes.Add(fileNode);

            // --- 遍历 AST ---
            var scopeBuffer = _tsScopeBuffer;
            if (scopeBuffer is null)
            {
                scopeBuffer = new ScopeEntry[MaxScopeDepth];
                _tsScopeBuffer = scopeBuffer;
            }
            Span<ScopeEntry> scopeSpan = scopeBuffer;
            var scopeStack = new ScopeStack(scopeSpan);
            scopeStack.Push(new ScopeEntry
            {
                NodeId = fileNodeId,
                Name = fileNode.Name,
                Kind = NodeKind.file,
            });

            VisitNode(rootNode, workingSource, extractor, filePath, result,
                       ref scopeStack, now);

            // 弹出文件作用域（防御性操作）。
            if (scopeStack.Count > 0)
                scopeStack.Pop();
        }

        return result;
    }

    // ==================================================================
    // 递归访问器
    // ==================================================================

    private static void VisitNode(
        AstNode node,
        string source,
        LanguageExtractor extractor,
        string filePath,
        ExtractionResult result,
        ref ScopeStack scopeStack,
        long now)
    {
        if (node.IsNull)
            return;

        if (!node.IsNamed)
            return;

        // 获取节点类型字符串。
        var nodeType = node.Type;
        if (nodeType is null)
            return;

        // 判断此节点是否为定义。
        var kind = ClassifyNode(nodeType, extractor);
        var pushed = false;

        if (kind is not null)
        {
            var name = extractor.ResolveName(node, source);
            if (!string.IsNullOrEmpty(name))
            {
                var startLine = LanguageExtractor.StartLine(node);
                var nodeId = NodeIdGenerator.Generate(
                    filePath, KindToString(kind.Value), name, startLine);

                // --- 构建元数据 ---
                var qualifiedName = scopeStack.BuildQualifiedName(
                    name, extractor.QualifiedNameSeparator);

                var docstring = extractor.GetDocstring(node, source);
                var signature = extractor.GetSignature(node, source);
                var visibility = extractor.GetVisibility(node, source);

                // 启发式标记。
                var isExported = scopeStack.Count <= 1; // 顶层 = 已导出
                var isAsync = nodeType.Contains("async", StringComparison.Ordinal);

                var symbolNode = new Node
                {
                    Id = nodeId,
                    Kind = kind.Value,
                    Name = name,
                    QualifiedName = qualifiedName,
                    FilePath = filePath,
                    Language = extractor.Language,
                    StartLine = startLine,
                    EndLine = LanguageExtractor.EndLine(node),
                    StartColumn = LanguageExtractor.StartColumn(node),
                    EndColumn = LanguageExtractor.EndColumn(node),
                    Docstring = docstring,
                    Signature = signature,
                    Visibility = visibility,
                    IsExported = isExported,
                    IsAsync = isAsync,
                    UpdatedAt = now,
                };

                result.Nodes.Add(symbolNode);

                // --- 从父作用域发出 contains 边 ---
                var parentId = scopeStack.ParentNodeId;
                if (parentId is not null)
                {
                    result.Edges.Add(new Edge
                    {
                        Source = parentId,
                        Target = nodeId,
                        Kind = EdgeKind.contains,
                        Line = startLine,
                    });
                }

                // --- 压入作用域 ---
                scopeStack.Push(new ScopeEntry
                {
                    NodeId = nodeId,
                    Name = name,
                    Kind = kind.Value,
                });
                pushed = true;
            }
        }

        // --- 导入处理 ---
        if (extractor.ImportTypes.Contains(nodeType))
        {
            HandleImport(node, source, extractor, filePath, result, now);
        }

        // --- 调用表达式处理 ---
        if (extractor.CallExpressionTypes.Contains(nodeType))
        {
            HandleCallExpression(node, source, extractor, filePath, result,
                                  ref scopeStack);
        }

        // --- 递归进入子节点 ---
        var childCount = node.NamedChildCount;
        for (uint i = 0; i < childCount; i++)
        {
            var child = node.NamedChild(i);
            VisitNode(child, source, extractor, filePath, result,
                       ref scopeStack, now);
        }

        if (pushed)
            scopeStack.Pop();
    }

    // ==================================================================
    // 分类
    // ==================================================================

    /// <summary>
    /// 根据提取器的类型集合将 tree-sitter 节点类型字符串
    /// 映射到对应的 <see cref="NodeKind"/>。
    /// </summary>
    private static NodeKind? ClassifyNode(string nodeType, LanguageExtractor extractor)
    {
        if (extractor.FunctionTypes.Contains(nodeType))
            return NodeKind.function;
        if (extractor.ClassTypes.Contains(nodeType))
            return NodeKind.class_;
        if (extractor.MethodTypes.Contains(nodeType))
            return NodeKind.method;
        if (extractor.InterfaceTypes.Contains(nodeType))
            return NodeKind.@interface;
        if (extractor.StructTypes.Contains(nodeType))
            return NodeKind.@struct;
        if (extractor.EnumTypes.Contains(nodeType))
            return NodeKind.@enum;
        if (extractor.ImportTypes.Contains(nodeType))
            return NodeKind.import;

        return null;
    }

    /// <summary>
    /// 将 <see cref="NodeKind"/> 转换为其规范的数据库字符串。
    /// 对于 C# 关键字规避名称（如 <c>class_</c>），
    /// 这与 <c>ToString()</c> 的结果不同。
    /// </summary>
    private static string KindToString(NodeKind kind) => kind switch
    {
        NodeKind.class_    => "class",
        NodeKind.@interface => "interface",
        NodeKind.@struct   => "struct",
        NodeKind.@enum     => "enum",
        _                  => kind.ToString(),
    };

    // ==================================================================
    // 导入处理
    // ==================================================================

    private static void HandleImport(
        AstNode node,
        string source,
        LanguageExtractor extractor,
        string filePath,
        ExtractionResult result,
        long now)
    {
        // 尝试提取模块路径 / 导入名称。
        var importTarget = FindFirstStringChild(node, source);
        if (importTarget is null)
        {
            // 回退：使用完整节点文本作为导入说明符。
            var fullText = LanguageExtractor.ReadNodeText(node, source);
            if (string.IsNullOrWhiteSpace(fullText))
                return;
            importTarget = fullText.Trim();
        }

        var startLine = LanguageExtractor.StartLine(node);
        var importName = $"import:{importTarget}";
        var importId = NodeIdGenerator.Generate(
            filePath, "import", importName, startLine);

        // 去重：如果已发出完全相同的导入则跳过。
        if (result.Nodes.Any(n => n.Id == importId))
            return;

        var importNode = new Node
        {
            Id = importId,
            Kind = NodeKind.import,
            Name = importTarget,
            QualifiedName = importName,
            FilePath = filePath,
            Language = extractor.Language,
            StartLine = startLine,
            EndLine = LanguageExtractor.EndLine(node),
            StartColumn = LanguageExtractor.StartColumn(node),
            EndColumn = LanguageExtractor.EndColumn(node),
            UpdatedAt = now,
        };
        result.Nodes.Add(importNode);

        // --- imports 边：文件 → 导入 ---
        var fileNodeId = result.Nodes
            .Where(n => n.Kind == NodeKind.file && n.FilePath == filePath)
            .Select(n => n.Id)
            .FirstOrDefault();

        if (fileNodeId is not null)
        {
            result.Edges.Add(new Edge
            {
                Source = fileNodeId,
                Target = importId,
                Kind = EdgeKind.imports,
                Line = startLine,
            });
        }
    }

    // ==================================================================
    // 调用表达式处理
    // ==================================================================

    private static void HandleCallExpression(
        AstNode node,
        string source,
        LanguageExtractor extractor,
        string filePath,
        ExtractionResult result,
        ref ScopeStack scopeStack)
    {
        // 尝试提取被调用的函数/方法。
        // 大多数语法都有一个 "function" 字段子节点。
        AstNode? calleeNode = LanguageExtractor.ChildByFieldName(node, "function");
        if (calleeNode is null)
        {
            // 回退：第一个命名子节点通常是被调用者。
            calleeNode = node.NamedChild(0);
        }

        if (calleeNode is null || calleeNode.Value.IsNull)
            return;

        var calleeText = LanguageExtractor.ReadNodeText(calleeNode.Value, source);
        if (string.IsNullOrWhiteSpace(calleeText))
            return;

        // --- Lua require() 特殊处理：创建 import 节点 ---
        if (extractor.Language == Language.lua && calleeText == "require")
        {
            HandleLuaRequire(node, source, extractor, filePath, result);
            return;
        }

        // 从当前包围函数/方法向被调用者名称发出临时 calls 边。
        var callerId = scopeStack.ParentNodeId;
        if (callerId is null)
            return;

        // 目标 ID 在当前阶段无法精确计算，因为我们尚不知道
        // 被调用者定义在哪里。我们创建一个合成占位符 ID；
        // 编排器或链接阶段可以在之后解析它。
        var syntheticTargetId = NodeIdGenerator.Generate(
            filePath, "function", calleeText,
            LanguageExtractor.StartLine(node));

        result.Edges.Add(new Edge
        {
            Source = callerId,
            Target = syntheticTargetId,
            Kind = EdgeKind.calls,
            Line = LanguageExtractor.StartLine(node),
            Col = LanguageExtractor.StartColumn(node),
            Provenance = "static",
            Metadata = $"{{\"callee\":\"{EscapeJsonString(calleeText)}\"}}",
        });
    }

    /// <summary>
    /// 处理 Lua require("module") 调用——创建 import 节点和
    /// 从文件节点到该 import 节点的 imports 边。
    /// </summary>
    private static void HandleLuaRequire(
        AstNode node,
        string source,
        LanguageExtractor extractor,
        string filePath,
        ExtractionResult result)
    {
        // require 的参数通常是一个字符串字面量
        AstNode? argsNode = LanguageExtractor.ChildByFieldName(node, "arguments");
        if (argsNode is null)
        {
            argsNode = node.NamedChild(1);
        }
        if (argsNode is null || argsNode.Value.IsNull)
            return;

        // 从参数节点中提取模块名（去除引号）
        var moduleText = LanguageExtractor.ReadNodeText(argsNode.Value, source);
        if (string.IsNullOrWhiteSpace(moduleText))
            return;

        // 去除引号
        moduleText = moduleText.Trim().Trim('"', '\'');
        if (string.IsNullOrEmpty(moduleText))
            return;

        var startLine = LanguageExtractor.StartLine(node);
        var importName = $"import:{moduleText}";
        var importId = NodeIdGenerator.Generate(filePath, "import", importName, startLine);

        // 去重
        if (result.Nodes.Any(n => n.Id == importId))
            return;

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        result.Nodes.Add(new Node
        {
            Id = importId,
            Kind = NodeKind.import,
            Name = moduleText,
            QualifiedName = importName,
            FilePath = filePath,
            Language = extractor.Language,
            StartLine = startLine,
            EndLine = LanguageExtractor.EndLine(node),
            StartColumn = LanguageExtractor.StartColumn(node),
            EndColumn = LanguageExtractor.EndColumn(node),
            UpdatedAt = now,
        });

        // imports 边：file → import
        var fileNodeId = result.Nodes
            .Where(n => n.Kind == NodeKind.file && n.FilePath == filePath)
            .Select(n => n.Id)
            .FirstOrDefault();

        if (fileNodeId is not null)
        {
            result.Edges.Add(new Edge
            {
                Source = fileNodeId,
                Target = importId,
                Kind = EdgeKind.imports,
                Line = startLine,
            });
        }
    }

    // ==================================================================
    // 辅助方法
    // ==================================================================

    /// <summary>
    /// 查找 <paramref name="node"/> 的第一个字符串字面量后代节点，
    /// 并返回其文本内容（不含包围引号）。
    /// </summary>
    private static string? FindFirstStringChild(AstNode node, string source)
    {
        var childCount = node.NamedChildCount;
        for (uint i = 0; i < childCount; i++)
        {
            var child = node.NamedChild(i);
            var type = child.Type;

            if (type is "string" or "string_literal" or "string_fragment" or
                "system_lib_string" or "preproc_include")
            {
                var text = LanguageExtractor.ReadNodeText(child, source);
                if (text is not null)
                {
                    // Span-based trim and quote stripping — avoids extra substring allocations.
                    var trimmed = text.AsSpan().Trim();
                    if (trimmed.Length >= 2 && ((trimmed[0] == '\'' && trimmed[^1] == '\'') ||
                                                (trimmed[0] == '"' && trimmed[^1] == '"')))
                        return trimmed.Slice(1, trimmed.Length - 2).ToString();
                    return trimmed.ToString();
                }
            }

            // 递归：导入语句通常具有嵌套结构。
            var nested = FindFirstStringChild(child, source);
            if (nested is not null)
                return nested;
        }

        return null;
    }

    /// <summary>
    /// 收集错误节点并附加诊断消息。
    /// </summary>
    private static void CollectErrorNodes(
        AstNode node,
        List<string> errors,
        string filePath)
    {
        var childCount = node.ChildCount;
        for (uint i = 0; i < childCount; i++)
        {
            var child = node.Child(i);
            if (child.IsNull)
                continue;

            if (child.IsError || child.IsMissing)
            {
                var pt = child.StartPoint;
                var typeName = child.Type ?? "ERROR";
                errors.Add($"[{filePath}] {typeName} at line {pt.Row + 1}, col {pt.Column}");
            }
            else
            {
                CollectErrorNodes(child, errors, filePath);
            }
        }
    }

    /// <summary>
    /// 统计源字符串中的换行数（1 起始行数）。
    /// </summary>
    private static int CountLines(string source)
    {
        var count = 1;
        foreach (var c in source.AsSpan())
        {
            if (c == '\n')
                count++;
        }
        return count;
    }

    /// <summary>
    /// 转义字符串中的特殊字符以安全嵌入 JSON 字符串值。
    /// </summary>
    private static string EscapeJsonString(string value)
    {
        if (value.IndexOfAny(['\\', '"', '\n', '\r', '\t']) < 0)
            return value;

        return value
            .Replace("\\", "\\\\")
            .Replace("\"", "\\\"")
            .Replace("\n", "\\n")
            .Replace("\r", "\\r")
            .Replace("\t", "\\t");
    }
}
