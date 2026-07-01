namespace CodeExplorer.Commands;

using System.CommandLine;
using System.Diagnostics;

/// <summary>
/// 索引项目：默认增量（基于大小/修改时间的预过滤），
/// 或使用 <c>--force</c> 进行完整重建。
/// </summary>
internal static class IndexCommand
{
    public static Command Create()
    {
        var forceOpt = new Option<bool>("--force", new[] { "-f" })
        {
            Description = "Force a full re-index (drop and rebuild all data)",
            Arity = ArgumentArity.Zero
        };
        var quietOpt = new Option<bool>("--quiet", new[] { "-q" })
        {
            Description = "Suppress per-file progress output",
            Arity = ArgumentArity.Zero
        };

        var cmd = new Command("index", "Index source files (incremental by default)")
        {
            forceOpt,
            quietOpt
        };

        cmd.SetAction(async (ParseResult parseResult, CancellationToken ct) =>
        {
            var path = parseResult.GetValue(CliContext.PathOption);
            var force = parseResult.GetValue(forceOpt);
            var quiet = parseResult.GetValue(quietOpt);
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

            Console.WriteLine(force
                ? "Running full re-index..."
                : "Running incremental index...");

            var sw = Stopwatch.StartNew();
            await RunIndex(projectRoot, force, quiet, ct);
            sw.Stop();
            Console.WriteLine($"Index complete in {sw.Elapsed.TotalSeconds:F1}s.");
        });

        return cmd;
    }

    private static async Task RunIndex(
        string projectRoot, bool force, bool quiet,
        CancellationToken ct)
    {
        using var orchestrator = Extraction.ExtractionOrchestrator.Open(projectRoot);

        Extraction.IndexResult result;
        if (force)
        {
            // 完整重新索引：首先清除所有数据，然后重新扫描。
            using var cmd = orchestrator.QueryBuilder.Connection.CreateCommand();
            cmd.CommandText =
                "DELETE FROM edges; DELETE FROM nodes; DELETE FROM files; " +
                "DELETE FROM nodes_fts; DELETE FROM project_metadata WHERE key != 'schema_version';";
            cmd.ExecuteNonQuery();

            result = orchestrator.IndexAll(quiet);
        }
        else
        {
            result = orchestrator.Sync();
        }

        await Task.CompletedTask;

        if (!quiet)
        {
            Console.WriteLine($"  Project:  {projectRoot}");
            Console.WriteLine($"  Mode:     {(force ? "full" : "incremental")}");
            Console.WriteLine($"  Files:    {result.IndexedFiles} indexed, " +
                            $"{result.SkippedFiles} skipped, " +
                            $"{result.DeletedFiles} removed");
            Console.WriteLine($"  Nodes:    {result.TotalNodes}");
            Console.WriteLine($"  Edges:    {result.TotalEdges}");
        }

        if (result.Errors.Count > 0)
        {
            if (!quiet)
                Console.Error.WriteLine($"  Errors:   {result.Errors.Count}");
            foreach (var err in result.Errors.Take(quiet ? 0 : 5))
                Console.Error.WriteLine($"    - {err}");
            if (result.Errors.Count > 5 && !quiet)
                Console.Error.WriteLine($"    ... and {result.Errors.Count - 5} more");
        }

        ct.ThrowIfCancellationRequested();
    }
}
