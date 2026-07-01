namespace CodeExplorer.Commands;

using System.CommandLine;
using System.Text.Json;

/// <summary>
/// 从项目中移除 <c>.codeexplorer/</c> 目录，实际上是反初始化 CodeExplorer。
/// 除非提供了 <c>--force</c>，否则会提示确认。
/// </summary>
internal static class UninitCommand
{
    public static Command Create()
    {
        var forceOpt = new Option<bool>("--force", new[] { "-f" })
        {
            Description = "Delete without confirmation prompt",
            Arity = ArgumentArity.Zero
        };

        var cmd = new Command("uninit", "Remove .codeexplorer/ from the project")
        {
            forceOpt
        };

        cmd.SetAction(async (ParseResult parseResult, CancellationToken ct) =>
        {
            var path = parseResult.GetValue(CliContext.PathOption);
            var force = parseResult.GetValue(forceOpt);
            var projectRoot = CliContext.ResolveProjectPath(path);

            var codeExplorerDir = CliContext.GetCodeExplorerDir(projectRoot);
            if (!Directory.Exists(codeExplorerDir))
            {
                Console.WriteLine(
                    $".codeexplorer/ not found in {projectRoot}. Nothing to do.");
                return;
            }

            // 确认
            if (!force)
            {
                Console.Write(
                    "This will permanently delete:\n" +
                    $"  {codeExplorerDir}\n" +
                    "Are you sure? [y/N] ");
                var key = Console.ReadKey(intercept: true);
                Console.WriteLine(key.KeyChar);
                if (key.KeyChar != 'y' && key.KeyChar != 'Y')
                {
                    Console.WriteLine("Aborted.");
                    return;
                }
            }

            // 尽力而为的守护进程关闭
            await TryStopDaemon(projectRoot, ct);

            // 删除
            try
            {
                Directory.Delete(codeExplorerDir, recursive: true);
                Console.WriteLine($"Deleted {codeExplorerDir}");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Error deleting .codeexplorer/: {ex.Message}");
                throw;
            }
        });

        return cmd;
    }

    // ------------------------------------------------------------------
    // 尽力而为的守护进程关闭
    // ------------------------------------------------------------------

    private static async Task TryStopDaemon(string projectRoot, CancellationToken ct)
    {
        var pidFile = Path.Combine(
            CliContext.GetCodeExplorerDir(projectRoot), "daemon.pid");
        if (!File.Exists(pidFile))
            return;

        try
        {
            var json = await File.ReadAllTextAsync(pidFile, ct);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("pid", out var pidProp) &&
                pidProp.TryGetInt32(out var pid))
            {
                try
                {
                    using var proc = System.Diagnostics.Process.GetProcessById(pid);
                    proc.Kill(entireProcessTree: true);
                    Console.WriteLine($"Stopped running daemon (PID {pid}).");
                }
                catch (ArgumentException) { /* 过期的 pid 文件 */ }
                catch (InvalidOperationException) { /* 已经退出 */ }
            }
        }
        catch
        {
            // 尽力而为；忽略读取 pid 文件的错误。
        }
    }
}
