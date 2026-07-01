namespace CodeExplorer.Commands;

using System.CommandLine;
using System.Text;
using CodeExplorer.Core;
using CodeExplorer.Storage;
using CodeExplorer.Graph;

/// <summary>
/// 符号查询 CLI —— <c>codeexplore_node</c> MCP 工具的命令行对应版本。
/// </summary>
internal static class NodeCommand
{
    public static Command Create()
    {
        var symbolArg = new Argument<string?>("symbol")
        {
            Description = "Symbol name to search for " +
                "(omit with --file for file-reading mode)",
            Arity = ArgumentArity.ZeroOrOne
        };
        symbolArg.DefaultValueFactory = _ => null;

        var fileOpt = new Option<string?>("--file", new[] { "-f" })
        {
            Description = "File path or basename filter",
            Arity = ArgumentArity.ZeroOrOne
        };
        var lineOpt = new Option<int?>("--line", new[] { "-l" })
        {
            Description = "Filter by line number (1-based)",
            Arity = ArgumentArity.ZeroOrOne
        };
        var kindOpt = new Option<string?>("--kind", new[] { "-k" })
        {
            Description = "Filter by symbol kind: file, function, method, " +
                "class, interface, struct, enum, import, export",
            Arity = ArgumentArity.ZeroOrOne
        };
        var codeOpt = new Option<bool>("--code")
        {
            Description = "Include full code body in output",
            Arity = ArgumentArity.Zero
        };

        var cmd = new Command("node", "Query symbols or read source files from the index")
        {
            symbolArg, fileOpt, lineOpt, kindOpt, codeOpt
        };

        cmd.SetAction(async (ParseResult parseResult, CancellationToken ct) =>
        {
            var path = parseResult.GetValue(CliContext.PathOption);
            var symbol = parseResult.GetValue(symbolArg);
            var file = parseResult.GetValue(fileOpt);
            var line = parseResult.GetValue(lineOpt);
            var kindStr = parseResult.GetValue(kindOpt);
            var includeCode = parseResult.GetValue(codeOpt);
            var projectRoot = CliContext.ResolveProjectPath(path);

            var codeExplorerDir = CliContext.GetCodeExplorerDir(projectRoot);
            if (!Directory.Exists(codeExplorerDir))
            {
                Console.Error.WriteLine(
                    $".codeexplorer/ not found in {projectRoot}. " +
                    "Run 'codeexplorer init' first.");
                return;
            }
            var dbPath = Path.Combine(codeExplorerDir, "codeexplorer.db");
            if (!File.Exists(dbPath))
            {
                Console.Error.WriteLine(
                    $"Database not found at {dbPath}. " +
                    "Run 'codeexplorer init' first.");
                return;
            }

            NodeKind? kindFilter = null;
            if (!string.IsNullOrWhiteSpace(kindStr))
            {
                kindFilter = ParseNodeKind(kindStr);
                if (kindFilter is null)
                {
                    Console.Error.WriteLine(
                        $"Invalid --kind value: '{kindStr}'. " +
                        "Valid: file, function, method, class, " +
                        "interface, struct, enum, import, export");
                    return;
                }
            }

            using var db = DatabaseConnection.Open(projectRoot);
            var qb = new QueryBuilder(db.Connection);
            var traverser = new GraphTraverser(qb);

            if (string.IsNullOrWhiteSpace(symbol) && !string.IsNullOrWhiteSpace(file))
                await ReadFile(projectRoot, qb, traverser, file, kindFilter, includeCode, ct);
            else if (!string.IsNullOrWhiteSpace(symbol))
                await SearchSymbols(projectRoot, qb, traverser, symbol, file, line,
                    kindFilter, includeCode, ct);
            else
                Console.Error.WriteLine(
                    "Specify a <symbol> to search for, " +
                    "or use --file to read a file.");
        });

        return cmd;
    }

    private static NodeKind? ParseNodeKind(string kind) => kind.ToLowerInvariant() switch
    {
        "file" => NodeKind.file, "function" => NodeKind.function,
        "method" => NodeKind.method, "class" => NodeKind.class_,
        "interface" => NodeKind.@interface, "struct" => NodeKind.@struct,
        "enum" => NodeKind.@enum, "import" => NodeKind.import,
        "export" => NodeKind.export, _ => null
    };

    // ==================================================================
    // 文件读取模式
    // ==================================================================

    private static async Task ReadFile(
        string projectRoot,
        QueryBuilder qb,
        GraphTraverser traverser,
        string filePath,
        NodeKind? kindFilter,
        bool includeCode,
        CancellationToken ct)
    {
        var resolvedFile = ResolveFilePath(filePath, projectRoot);
        if (resolvedFile is null || !File.Exists(resolvedFile))
        {
            Console.Error.WriteLine($"File not found: {filePath}");
            return;
        }

        // 检查文件是否在项目根目录内。
        if (!resolvedFile.StartsWith(projectRoot, StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine(
                $"File is outside the project root: {resolvedFile}");
            return;
        }

        var relativePath = resolvedFile[projectRoot.Length..]
            .TrimStart(Path.DirectorySeparatorChar)
            .Replace('\\', '/');

        // 显示文件依赖关系（影响范围）。
        var deps = traverser.GetFileDependencies(relativePath);
        if (deps.Count > 0)
        {
            Console.WriteLine("--- Dependents (blast radius) ---");
            foreach (var dep in deps.Take(10))
                Console.WriteLine($"  {dep}");
            if (deps.Count > 10)
                Console.WriteLine($"  ... and {deps.Count - 10} more");
            Console.WriteLine();
        }

        // 显示数据库中的符号。
        var nodes = qb.GetNodesByFile(relativePath);
        if (nodes.Count > 0)
        {
            Console.WriteLine("--- Symbols ---");
            foreach (var node in nodes)
            {
                if (kindFilter is not null && node.Kind != kindFilter) continue;
                Console.Write($"  {NodeKindLabel(node.Kind)} {node.Name} " +
                            $"({node.StartLine}-{node.EndLine})");
                if (node.Signature is not null)
                    Console.Write($" — {node.Signature}");
                Console.WriteLine();
            }
            Console.WriteLine();
        }

        // 显示文件源代码（含行号）。
        Console.WriteLine("--- Source ---");
        var bytes = await File.ReadAllBytesAsync(resolvedFile, ct);
        var encoding = Core.EncodingDetector.Detect(bytes);
        var content = encoding.GetString(bytes);
        var lines = content.Split('\n');
        var maxLine = Math.Min(lines.Length, 2000);
        var width = lines.Length.ToString().Length;

        for (var i = 0; i < maxLine; i++)
            Console.WriteLine(
                $"{(i + 1).ToString().PadLeft(width)}  {lines[i].TrimEnd('\r')}");

        if (lines.Length > 2000)
            Console.WriteLine($"[... truncated; {lines.Length - 2000} more lines]");
    }

    // ==================================================================
    // 符号搜索模式
    // ==================================================================

    private static async Task SearchSymbols(
        string projectRoot,
        QueryBuilder qb,
        GraphTraverser traverser,
        string symbol,
        string? file,
        int? line,
        NodeKind? kindFilter,
        bool includeCode,
        CancellationToken ct)
    {
        // 使用 QueryBuilder 的三层搜索。
        var results = qb.Search(symbol, kindFilter, limit: 50);

        // 如果指定了文件，按文件过滤。
        if (file is not null)
        {
            results = results.Where(n =>
                n.FilePath == file ||
                n.FilePath.EndsWith(file) ||
                n.FilePath.Replace('\\', '/').EndsWith("/" + file))
                .ToList();
        }

        // 如果指定了行号，按行号过滤。
        if (line.HasValue)
        {
            results = results.Where(n =>
                n.StartLine <= line.Value && n.EndLine >= line.Value)
                .ToList();
        }

        // 过滤掉 'file' 类型的节点。
        results = results.Where(n => n.Kind != NodeKind.file).ToList();

        if (results.Count == 0)
        {
            Console.WriteLine($"No nodes found for '{symbol}'" +
                (kindFilter is not null ? $" (kind: {kindFilter})" : "") +
                (file is not null ? $" (file: {file})" : "") +
                ".");
            return;
        }

        if (results.Count > 1)
            Console.WriteLine($"Found {results.Count} match(es) for '{symbol}':");
        Console.WriteLine();

        for (int i = 0; i < results.Count; i++)
        {
            var node = results[i];
            if (node.Kind == NodeKind.file) continue;

            Console.WriteLine($"--- {NodeKindLabel(node.Kind)}: {node.QualifiedName} ---");
            Console.WriteLine($"  File:      {node.FilePath}:{node.StartLine}-{node.EndLine}");
            if (node.Signature is not null)
                Console.WriteLine($"  Signature: {node.Signature}");
            if (node.Docstring is not null)
                Console.WriteLine($"  Doc:       {node.Docstring}");
            if (node.Visibility is not null)
                Console.WriteLine($"  Visibility: {node.Visibility}");

            // 调用者。
            var callers = traverser.GetCallers(node.Id);
            if (callers.Count > 0)
            {
                Console.WriteLine($"  Callers ({callers.Count}):");
                foreach (var c in callers.Take(5))
                    Console.WriteLine($"    - {c.Name} ({NodeKindLabel(c.Kind)}) — " +
                        $"{c.FilePath}:{c.StartLine}");
                if (callers.Count > 5)
                    Console.WriteLine($"    ... and {callers.Count - 5} more");
            }

            // 被调用者。
            var callees = traverser.GetCallees(node.Id);
            if (callees.Count > 0)
            {
                Console.WriteLine($"  Callees ({callees.Count}):");
                foreach (var c in callees.Take(5))
                    Console.WriteLine($"    - {c.Name} ({NodeKindLabel(c.Kind)}) — " +
                        $"{c.FilePath}:{c.StartLine}");
                if (callees.Count > 5)
                    Console.WriteLine($"    ... and {callees.Count - 5} more");
            }

            // 源代码。
            if (includeCode)
            {
                var fullPath = Path.Combine(projectRoot, node.FilePath);
                if (File.Exists(fullPath))
                {
                    Console.WriteLine($"  Code:");
                    var rawBytes = await File.ReadAllBytesAsync(fullPath, ct);
                    var enc = Core.EncodingDetector.Detect(rawBytes);
                    var src = enc.GetString(rawBytes);
                    var allLines = src.Split('\n');
                    for (int li = node.StartLine - 1; li < node.EndLine && li < allLines.Length; li++)
                        Console.WriteLine($"    {li + 1}|{allLines[li].TrimEnd('\r')}");
                }
            }

            Console.WriteLine();
        }
    }

    // ==================================================================
    // 辅助方法
    // ==================================================================

    private static string NodeKindLabel(NodeKind kind) => kind switch
    {
        NodeKind.file      => "file",
        NodeKind.function  => "function",
        NodeKind.method    => "method",
        NodeKind.class_    => "class",
        NodeKind.@interface => "interface",
        NodeKind.@struct   => "struct",
        NodeKind.@enum     => "enum",
        NodeKind.import    => "import",
        NodeKind.export    => "export",
        _ => kind.ToString()
    };

    private static string? ResolveFilePath(string filePath, string projectRoot)
    {
        // 尝试作为相对于项目根目录的精确路径。
        var full = Path.GetFullPath(Path.Combine(projectRoot, filePath));
        if (File.Exists(full)) return full;

        // 尝试作为绝对路径。
        if (Path.IsPathRooted(filePath) && File.Exists(filePath))
            return Path.GetFullPath(filePath);

        // 在项目内按文件名匹配搜索。
        try
        {
            foreach (string f in Directory.EnumerateFiles(
                projectRoot, Path.GetFileName(filePath),
                SearchOption.AllDirectories))
            {
                // 跳过 .codeexplorer/ 和其他被忽略的目录。
                var rel = Path.GetRelativePath(projectRoot, f);
                if (rel.StartsWith(".codeexplorer") ||
                    rel.StartsWith(".git") ||
                    rel.Contains("node_modules"))
                    continue;
                return f;
            }
        }
        catch { /* 静默失败 */ }

        // 尝试相对于当前目录。
        full = Path.GetFullPath(Path.Combine(Environment.CurrentDirectory, filePath));
        if (File.Exists(full)) return full;

        return null;
    }
}
