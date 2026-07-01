namespace CodeExplorer.Commands;

using System.CommandLine;
using System.Reflection;

/// <summary>
/// 打印工具版本。
/// 通过 <c>codeexplorer version</c> 或 <c>codeexplorer -v</c> 调用。
/// <c>codeexplorer --version</c> 由 <c>Program.cs</c> 中根命令上的
/// <see cref="VersionOption"/> 处理。
/// </summary>
internal static class VersionCommand
{
    private const string ToolVersion = "1.0.0";

    public static Command Create()
    {
        var cmd = new Command("version", "Print version information");
        cmd.Aliases.Add("-v");

        cmd.SetAction((ParseResult _) =>
        {
            PrintVersion();
        });

        return cmd;
    }

    /// <summary>
    /// 共享的版本输出方法 —— 也由根命令的 <c>--version</c> 选项使用。
    /// </summary>
    public static void PrintVersion()
    {
        var asm = Assembly.GetExecutingAssembly();
        var informationalVersion =
            asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                ?.InformationalVersion
            ?? ToolVersion;

        Console.WriteLine($"CodeExplorer version {informationalVersion}");
        Console.WriteLine($"Runtime: {Environment.Version}");
        Console.WriteLine($"OS: {Environment.OSVersion}");
    }
}
