using System.CommandLine;
using System.Text;
using CodeExplorer.Commands;

namespace CodeExplorer;

/// <summary>
/// CodeExplorer CLI 入口 — 基于 tree-sitter 的代码知识图谱工具。
///
/// 命令结构：
///   codeexplorer init      [--path] [--init-only]
///   codeexplorer uninit    [--path] --force
///   codeexplorer index     [--path] --force --quiet
///   codeexplorer sync      [--path]
///   codeexplorer status    [--path]
///   codeexplorer node      &lt;symbol&gt; [--path] [--file] [--line] [--kind] [--code]
///   codeexplorer serve     --mcp [--path]
///   codeexplorer serve     --daemon [--path]   (隐藏)
///   codeexplorer version   | -v | --version
/// </summary>
internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        // 注册代码页编码（GBK/CP936 等）— .NET Core/5+ 默认不包含
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        var rootCommand = BuildRootCommand();
        var parseResult = rootCommand.Parse(args);
        return await parseResult.InvokeAsync();
    }

    /// <summary>
    /// 构建根命令及所有子命令。
    /// </summary>
    private static RootCommand BuildRootCommand()
    {
        // ---- 全局选项 ----
        var versionOpt = new Option<bool>("--version")
        {
            Description = "Print version information",
            Arity = ArgumentArity.Zero
        };

        var rootCommand = new RootCommand(
            "CodeExplorer — fast code symbol search and source reading MCP tool.\n" +
            "Runs a tree-sitter powered SQLite knowledge graph of your codebase.\n" +
            "https://github.com/colbymchenry/codegraph")
        {
            CliContext.PathOption,
            versionOpt
        };

        // ---- 根命令处理器（无子命令时执行）----
        rootCommand.SetAction((ParseResult parseResult) =>
        {
            if (parseResult.GetValue(versionOpt))
            {
                VersionCommand.PrintVersion();
                return;
            }

            // 裸调用无参数 → System.CommandLine 内置 --help 中间件自动显示帮助
        });

        // ---- 注册子命令 ----
        // System.CommandLine 2.0.0 不会将根命令选项继承到子命令，
        // 因此显式为每个子命令添加全局 --path 选项。
        var subcommands = new Command[]
        {
            InitCommand.Create(),
            UninitCommand.Create(),
            IndexCommand.Create(),
            SyncCommand.Create(),
            StatusCommand.Create(),
            NodeCommand.Create(),
            VersionCommand.Create(),
            ServeCommand.Create(),
        };

        foreach (var sub in subcommands)
        {
            sub.Add(CliContext.PathOption);
            rootCommand.Add(sub);
        }

        return rootCommand;
    }
}
