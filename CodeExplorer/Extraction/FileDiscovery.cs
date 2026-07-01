namespace CodeExplorer.Extraction;

using CodeExplorer.Core;
using CodeExplorer.Ignore;

/// <summary>
/// 在项目根目录下递归发现源文件。
/// 应用 <c>.ceignore</c> 过滤、基于扩展名的语言
/// 检测、大小限制以及 <c>.h</c> 文件的 C/C++ 歧义消除。
/// </summary>
/// <remarks>
/// 文件发现参见 PLAN 第 10 节，C/C++ 头文件歧义消除参见第 13.1 节。
/// </remarks>
public static class FileDiscovery
{
    /// <summary>
    /// 将被索引的最大文件大小（字节）。超过此大小的文件将被跳过。
    /// </summary>
    public const long MaxFileSize = 1_048_576; // 1 MB

    /// <summary>
    /// 从 <c>.h</c> 文件开头读取的字节数，用于 C++ 特征检测。
    /// </summary>
    private const int CppDetectionWindow = 8192;

    /// <summary>
    /// 发现 <paramref name="projectRoot"/> 下的所有受支持的源文件，
    /// 并遵循 <c>.ceignore</c> 规则。
    /// </summary>
    /// <param name="projectRoot">
    /// 项目根目录（应包含 <c>.ceignore</c> 文件）。
    /// </param>
    /// <returns>
    /// <see cref="FileDiscoveryResult"/> 条目列表，每个条目将
    /// 规范化的相对路径与其检测到的语言配对。
    /// </returns>
    public static List<FileDiscoveryResult> Discover(string projectRoot)
    {
        projectRoot = Path.GetFullPath(projectRoot);

        if (!Directory.Exists(projectRoot))
            throw new DirectoryNotFoundException($"Project root not found: {projectRoot}");

        // --- 构建忽略解析器 ---
        var parser = new CeIgnoreParser(projectRoot);

        // 加载项目根目录下的每个 .ceignore 文件。
        foreach (var ceignorePath in Directory.EnumerateFiles(
            projectRoot, ".ceignore", SearchOption.AllDirectories))
        {
            parser.Load(ceignorePath);
        }

        // --- 收集所有受支持的扩展名 ---
        var allExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Language lang in Enum.GetValues<Language>())
        {
            foreach (var ext in lang.GetExtensions())
            {
                allExtensions.Add(ext);
            }
        }

        // --- 枚举文件 ---
        var results = new List<FileDiscoveryResult>();

        // 使用队列进行迭代遍历（避免深层递归限制）。
        var dirQueue = new Queue<string>();
        dirQueue.Enqueue(projectRoot);

        while (dirQueue.Count > 0)
        {
            var currentDir = dirQueue.Dequeue();

            // 检查此目录本身是否应被跳过。
            var dirRelative = GetRelativePath(projectRoot, currentDir);
            if (!string.IsNullOrEmpty(dirRelative) && parser.IsIgnored(dirRelative, isDirectory: true))
                continue;

            // 枚举当前目录中的文件。
            string[] files;
            try
            {
                files = Directory.GetFiles(currentDir);
            }
            catch (UnauthorizedAccessException)
            {
                continue; // 跳过无法读取的目录。
            }
            catch (DirectoryNotFoundException)
            {
                continue;
            }

            foreach (var filePath in files)
            {
                var fileName = Path.GetFileName(filePath);

                // 快速跳过：以 '.' 开头的文件（隐藏文件）。
                if (fileName.Length > 0 && fileName[0] == '.')
                    continue;

                var extStr = Path.GetExtension(fileName);
                if (extStr.Length == 0)
                    continue;
                var ext = extStr.AsSpan().TrimStart('.');
                if (ext.IsEmpty || !allExtensions.Contains(ext.ToString()))
                    continue;

                // 检查 .ceignore。
                var fileRelative = GetRelativePath(projectRoot, filePath);
                if (parser.IsIgnored(fileRelative, isDirectory: false))
                    continue;

                // 检查文件大小。
                long fileSize;
                try
                {
                    fileSize = new FileInfo(filePath).Length;
                }
                catch (FileNotFoundException)
                {
                    continue;
                }

                if (fileSize > MaxFileSize)
                    continue;

                // 跳过符号链接。
                if (IsSymbolicLink(filePath))
                    continue;

                // 确定语言。
                var language = LanguageExtensions.FromExtension(ext);
                if (language is null)
                    continue;

                // --- C/C++ 头文件歧义消除（.h 文件）---
                if (language == Language.c && ext is "h")
                {
                    // 默认为 C；检查 C++ 特征。
                    if (LooksLikeCpp(filePath))
                        language = Language.cpp;
                }

                results.Add(new FileDiscoveryResult(fileRelative, language.Value));
            }

            // 将子目录入队。
            string[] subDirs;
            try
            {
                subDirs = Directory.GetDirectories(currentDir);
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }
            catch (DirectoryNotFoundException)
            {
                continue;
            }

            foreach (var subDir in subDirs)
            {
                var dirName = Path.GetFileName(subDir);

                // 快速跳过的隐藏目录。
                if (dirName.Length > 0 && dirName[0] == '.')
                    continue;

                var subDirRelative = GetRelativePath(projectRoot, subDir);
                if (parser.IsIgnored(subDirRelative, isDirectory: true))
                    continue;

                dirQueue.Enqueue(subDir);
            }
        }

        return results;
    }

    /// <summary>
    /// 从 <paramref name="startDir"/> 向上搜索 <c>.ceignore</c> 文件
    /// 来查找项目根目录。返回目录路径，如果未找到则返回 <c>null</c>。
    /// </summary>
    public static string? FindProjectRoot(string? startDir = null)
    {
        startDir ??= Environment.CurrentDirectory;
        var dir = Path.GetFullPath(startDir);

        while (true)
        {
            if (File.Exists(Path.Combine(dir, ".ceignore")))
                return dir;

            var parent = Path.GetDirectoryName(dir);
            if (parent is null || parent == dir)
                return null;

            dir = parent;
        }
    }

    // ==================================================================
    // C/C++ 头文件歧义消除（PLAN 第 13.1 节）
    // ==================================================================

    /// <summary>
    /// 通过扫描前 8 KB 中仅 C++ 的构造，
    /// 启发式判断 <c>.h</c> 头文件是否实际上是 C++ 文件。
    /// Uses <see cref="ReadOnlySpan{T}"/> contains checks instead of Regex for zero-allocation matching.
    /// </summary>
    private static bool LooksLikeCpp(string filePath)
    {
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var buffer = new byte[CppDetectionWindow];
            var bytesRead = fs.Read(buffer, 0, buffer.Length);

            // 尝试解码为 UTF-8。
            string content;
            try
            {
                content = System.Text.Encoding.UTF8.GetString(buffer, 0, bytesRead);
            }
            catch
            {
                return false; // 二进制文件或不寻常的编码；默认视为 C。
            }

            return HasCppFeatures(content.AsSpan());
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Span-based C++ feature detection — checks for C++-specific keywords and constructs
    /// that do not appear in C headers. Avoids Regex allocation and compilation overhead.
    /// </summary>
    private static bool HasCppFeatures(ReadOnlySpan<char> content)
    {
        // Key C++ indicators (ordered by discriminating power):
        //   namespace X, template<, public:/private:/protected:, virtual, using namespace
        if (content.Contains("namespace ", StringComparison.Ordinal)) return true;
        if (content.Contains("template<", StringComparison.Ordinal)) return true;
        if (content.Contains("template <", StringComparison.Ordinal)) return true;
        if (content.Contains("public:", StringComparison.Ordinal)) return true;
        if (content.Contains("private:", StringComparison.Ordinal)) return true;
        if (content.Contains("protected:", StringComparison.Ordinal)) return true;
        if (content.Contains("virtual ", StringComparison.Ordinal)) return true;
        if (content.Contains("using namespace ", StringComparison.Ordinal)) return true;
        if (content.Contains("class ", StringComparison.Ordinal)) return true;
        return false;
    }

    // ==================================================================
    // 辅助方法
    // ==================================================================

    /// <summary>
    /// 返回从 <paramref name="root"/> 到 <paramref name="fullPath"/>
    /// 的正斜杠规范化相对路径。
    /// </summary>
    private static string GetRelativePath(string root, string fullPath)
    {
        var rel = Path.GetRelativePath(root, fullPath);
        // Guard: avoid allocation when no backslash replacement is needed.
        if (!rel.Contains('\\'))
            return rel;
        return rel.Replace('\\', '/');
    }

    /// <summary>
    /// 检查文件路径是否为符号链接（重解析点）。
    /// </summary>
    private static bool IsSymbolicLink(string path)
    {
        try
        {
            var attr = File.GetAttributes(path);
            return (attr & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// 单个文件发现操作的结果，将文件路径
/// 与其检测到的语言配对。
/// </summary>
public readonly record struct FileDiscoveryResult(string RelativePath, Language Language);
