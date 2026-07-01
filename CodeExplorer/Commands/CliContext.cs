namespace CodeExplorer.Commands;

using System.CommandLine;

/// <summary>
/// 共享 CLI 上下文：全局选项、路径解析和退出码。
/// </summary>
internal static class CliContext
{
    // ------------------------------------------------------------------
    // 全局选项 — 添加到 RootCommand，每个子命令都会继承它。
    // ------------------------------------------------------------------

    /// <summary>
    /// <c>--path</c> / <c>-p</c> — 显式指定项目根目录。
    /// 如果省略，则从 <see cref="Environment.CurrentDirectory"/> 向上查找
    /// <c>.ceignore</c> 文件。
    /// </summary>
    public static readonly Option<string?> PathOption = new(
        "--path",
        new[] { "-p" })
    {
        Description = "Project root directory (auto-detected from .ceignore if not specified)",
        Arity = ArgumentArity.ZeroOrOne
    };

    // ------------------------------------------------------------------
    // 退出码
    // ------------------------------------------------------------------

    public const int ExitOk = 0;
    public const int ExitError = 1;

    // ------------------------------------------------------------------
    // 路径解析
    // ------------------------------------------------------------------

    /// <summary>
    /// 解析项目根目录。
    /// <list type="number">
    ///   <item>如果提供了 <paramref name="explicitPath"/>，则使用它。</item>
    ///   <item>否则，从当前目录向上查找 <c>.ceignore</c> 文件。</item>
    ///   <item>如果找不到任何 <c>.ceignore</c>，
    ///         则回退到当前目录（对于会创建 <c>.ceignore</c> 的
    ///         <c>init</c> 命令很有用）。</item>
    /// </list>
    /// </summary>
    public static string ResolveProjectPath(string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return Path.GetFullPath(explicitPath);

        var dir = Environment.CurrentDirectory;
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir, ".ceignore")))
                return dir;

            var parent = Path.GetDirectoryName(dir);
            if (parent is null || parent == dir)
                break;
            dir = parent;
        }

        // 找不到 .ceignore — 返回当前目录。
        return Environment.CurrentDirectory;
    }

    /// <summary>
    /// 返回给定项目根目录的 <c>.codeexplorer</c> 目录路径。
    /// </summary>
    public static string GetCodeExplorerDir(string projectRoot) =>
        Path.Combine(projectRoot, ".codeexplorer");
}
