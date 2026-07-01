namespace CodeExplorer.Commands;

using System.CommandLine;

/// <summary>
/// 在项目中初始化 CodeExplorer：
///  1. 如果不存在则创建默认的 .ceignore。
///  2. 创建 .codeexplorer/ 目录。
///  3. 初始化 SQLite 数据库（模式 + 迁移）。
///  4. 运行完整索引（除非设置了 --init-only）。
/// </summary>
internal static class InitCommand
{
    public static Command Create()
    {
        var initOnlyOpt = new Option<bool>("--init-only")
        {
            Description = "Create .ceignore + .codeexplorer/ + DB but skip indexing",
            Arity = ArgumentArity.Zero
        };

        var cmd = new Command("init", "Initialize CodeExplorer in a project")
        {
            initOnlyOpt
        };

        cmd.SetAction(async (ParseResult parseResult, CancellationToken ct) =>
        {
            var path = parseResult.GetValue(CliContext.PathOption);
            var initOnly = parseResult.GetValue(initOnlyOpt);
            var projectRoot = CliContext.ResolveProjectPath(path);

            try
            {
                // 1. 如果不存在则创建默认的 .ceignore
                var ceignorePath = Path.Combine(projectRoot, ".ceignore");
                if (!File.Exists(ceignorePath))
                {
                    await File.WriteAllTextAsync(ceignorePath,
                        Ignore.CeIgnoreParser.DefaultContent(), ct);
                    Console.WriteLine($"Created {ceignorePath}");
                }
                else
                {
                    Console.WriteLine(".ceignore already exists — skipping.");
                }

                // 2. 创建 .codeexplorer/ 目录
                var codeExplorerDir = CliContext.GetCodeExplorerDir(projectRoot);
                Directory.CreateDirectory(codeExplorerDir);
                Console.WriteLine($"Created {codeExplorerDir}/");

                // 3. 初始化 SQLite 数据库（实际：模式 + pragma）
                var dbPath = Path.Combine(codeExplorerDir, "codeexplorer.db");
                var dbCreated = !File.Exists(dbPath);

                await InitDatabase(projectRoot);

                Console.WriteLine(dbCreated
                    ? $"Initialised database: {dbPath}"
                    : "Database already exists — schema up to date.");

                // 4. 如果设置了 --init-only，到此停止
                if (initOnly)
                {
                    Console.WriteLine(
                        "--init-only specified; skipping indexing.");
                    return;
                }

                // 5. 运行完整索引
                Console.WriteLine("Running full index...");
                await RunFullIndex(projectRoot);

                Console.WriteLine("Initialisation complete.");
            }
            catch (OperationCanceledException)
            {
                Console.Error.WriteLine("Init cancelled.");
                throw;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Init failed: {ex.Message}");
                throw;
            }
        });

        return cmd;
    }

    // ------------------------------------------------------------------
    // 数据库初始化 — 委托给 Storage.DatabaseConnection（实际实现）
    // ------------------------------------------------------------------

    private static async Task InitDatabase(string projectRoot)
    {
        // DatabaseConnection.Open 创建 .codeexplorer/ 目录，以 WAL 模式打开数据库，
        // 应用所有 PRAGMA，并运行内嵌的 Schema.sql DDL。
        // 它是幂等的（所有 DDL 均使用 IF NOT EXISTS）。
        using var db = Storage.DatabaseConnection.Open(projectRoot);
        await Task.CompletedTask;
    }

    // ------------------------------------------------------------------
    // 完整索引 — 委托给 Extraction.ExtractionOrchestrator（实际实现）
    // ------------------------------------------------------------------

    private static async Task RunFullIndex(string projectRoot)
    {
        using var orchestrator = Extraction.ExtractionOrchestrator.Open(projectRoot);
        var result = orchestrator.IndexAll(quiet: false);
        await Task.CompletedTask;

        Console.WriteLine();
        Console.WriteLine($"  Files indexed:  {result.IndexedFiles}");
        Console.WriteLine($"  Files skipped:  {result.SkippedFiles}");
        Console.WriteLine($"  Nodes created:  {result.TotalNodes}");
        Console.WriteLine($"  Edges created:  {result.TotalEdges}");
        if (result.Errors.Count > 0)
        {
            Console.WriteLine($"  Errors:         {result.Errors.Count}");
            foreach (var err in result.Errors.Take(10))
                Console.Error.WriteLine($"    - {err}");
            if (result.Errors.Count > 10)
                Console.Error.WriteLine($"    ... and {result.Errors.Count - 10} more");
        }
    }

}
