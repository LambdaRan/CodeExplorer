namespace CodeExplorer.Commands;

using System.CommandLine;
using System.Diagnostics;

/// <summary>
/// 增量同步索引与文件系统。
/// </summary>
internal static class SyncCommand
{
    public static Command Create()
    {
        var cmd = new Command("sync",
            "Incrementally update the index to match the file system");

        cmd.SetAction(async (ParseResult parseResult, CancellationToken ct) =>
        {
            var path = parseResult.GetValue(CliContext.PathOption);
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

            Console.WriteLine("Scanning for changes...");
            var sw = Stopwatch.StartNew();
            var result = await RunSync(projectRoot, ct);
            sw.Stop();

            Console.WriteLine($"Sync complete in {sw.Elapsed.TotalSeconds:F1}s.");
            Console.WriteLine($"  Added/Updated: {result.IndexedFiles}");
            Console.WriteLine($"  Removed:       {result.DeletedFiles}");
            Console.WriteLine($"  Unchanged:     {result.SkippedFiles}");
            if (result.Errors.Count > 0)
                Console.Error.WriteLine($"  Errors:        {result.Errors.Count}");
        });

        return cmd;
    }

    /// <summary>
    /// 通过 <see cref="Extraction.ExtractionOrchestrator"/> 运行增量同步管道。
    /// </summary>
    private static async Task<Extraction.IndexResult> RunSync(
        string projectRoot, CancellationToken ct)
    {
        using var orchestrator = Extraction.ExtractionOrchestrator.Open(projectRoot);
        var result = orchestrator.Sync();
        await Task.CompletedTask;

        if (result.Errors.Count > 0)
        {
            foreach (var err in result.Errors.Take(5))
                Console.Error.WriteLine($"  - {err}");
            if (result.Errors.Count > 5)
                Console.Error.WriteLine($"  ... and {result.Errors.Count - 5} more");
        }

        ct.ThrowIfCancellationRequested();
        return result;
    }
}
