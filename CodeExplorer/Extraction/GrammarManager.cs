namespace CodeExplorer.Extraction;

using System.Reflection;
using System.Runtime.InteropServices;
using CodeExplorer.Core;
using TreeSitter.Wrap;
using TsLanguage = TreeSitter.Wrap.Language;
using Language = CodeExplorer.Core.Language;

/// <summary>
/// 管理 tree-sitter 语法共享库的生命周期。
/// 语法 DLL 从应用程序的 <c>runtimes/{rid}/native/</c> 目录通过
/// <see cref="NativeLibrary"/> 加载并缓存，确保每种语言
/// 每个进程只加载一次。
/// </summary>
public static class GrammarManager
{
    // ------------------------------------------------------------------
    // 私有委托（替代已删除的 TreeSitterLanguageFn.cs）
    // ------------------------------------------------------------------

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr TreeSitterLanguageFn();

    // ------------------------------------------------------------------
    // 每种语言的元数据
    // ------------------------------------------------------------------

    /// <summary>
    /// 将每种受支持的语言映射到原生 DLL 文件名（不带
    /// 扩展名——操作系统会自动添加 .dll/.so/.dylib）和导出的
    /// 入口点函数名。
    /// </summary>
    private static readonly Dictionary<Language, (string DllName, string ExportName)> LanguageMeta = new()
    {
        [Language.typescript] = ("tree-sitter-typescript",  "tree_sitter_typescript"),
        [Language.javascript] = ("tree-sitter-typescript",  "tree_sitter_tsx"),       // TSX 语法也涵盖 JSX/JS
        [Language.python]     = ("tree-sitter-python",      "tree_sitter_python"),
        [Language.go]         = ("tree-sitter-go",          "tree_sitter_go"),
        [Language.rust]       = ("tree-sitter-rust",        "tree_sitter_rust"),
        [Language.csharp]     = ("tree-sitter-c-sharp",     "tree_sitter_c_sharp"),
        [Language.c]          = ("tree-sitter-c",           "tree_sitter_c"),
        [Language.cpp]        = ("tree-sitter-cpp",         "tree_sitter_cpp"),
        [Language.lua]        = ("tree-sitter-lua",         "tree_sitter_lua"),
    };

    // ------------------------------------------------------------------
    // 缓存
    // ------------------------------------------------------------------

    /// <summary>
    /// 已加载的语言包装器。访问已同步以保证
    /// 初始化安全——初始加载后，读取是无锁的，
    /// 因为我们从不卸载语法。
    /// </summary>
    private static readonly Dictionary<Language, TsLanguage> LanguageCache = new();

    /// <summary>
    /// 保持 <see cref="NativeLibrary"/> 句柄存活，防止操作系统
    /// 在我们仍持有 TSLanguage* 指针时卸载共享库。
    /// </summary>
    private static readonly Dictionary<Language, IntPtr> LibraryHandles = new();

    private static readonly Lock Lock = new();

    // ------------------------------------------------------------------
    // 公共 API
    // ------------------------------------------------------------------

    /// <summary>
    /// 返回 <paramref name="language"/> 的 <see cref="TsLanguage"/> 包装器。
    /// 首次调用时从磁盘加载语法 DLL。
    /// </summary>
    public static TsLanguage GetLanguage(Language language)
    {
        // 快速路径——已加载。
        if (LanguageCache.TryGetValue(language, out var cached))
            return cached;

        lock (Lock)
        {
            // 在锁内二次检查。
            if (LanguageCache.TryGetValue(language, out cached))
                return cached;

            if (!LanguageMeta.TryGetValue(language, out var meta))
                throw new NotSupportedException($"Language '{language}' is not supported.");

            if (!NativeLibrary.TryLoad(meta.DllName, typeof(GrammarManager).Assembly, null, out var libHandle))
                throw new FileNotFoundException($"Grammar DLL not found: {meta.DllName}");

            LibraryHandles[language] = libHandle;

            if (!NativeLibrary.TryGetExport(libHandle, meta.ExportName, out var fnPtr))
            {
                NativeLibrary.Free(libHandle);
                throw new EntryPointNotFoundException(
                    $"Export '{meta.ExportName}' not found in {meta.DllName}.");
            }

            var fn = Marshal.GetDelegateForFunctionPointer<TreeSitterLanguageFn>(fnPtr);
            var tsLangPtr = fn();

            if (tsLangPtr == IntPtr.Zero)
            {
                NativeLibrary.Free(libHandle);
                throw new InvalidOperationException(
                    $"'{meta.ExportName}()' returned null from {meta.DllName}.");
            }

            // 借用模式：不拥有原生句柄，NativeLibrary 句柄保持 DLL 存活。
            var tsLang = new TsLanguage(tsLangPtr);
            LanguageCache[language] = tsLang;
            return tsLang;
        }
    }

    /// <summary>
    /// 如果 <paramref name="language"/> 的语法已加载，返回 <c>true</c>。
    /// </summary>
    public static bool IsLoaded(Language language) =>
        LanguageCache.ContainsKey(language);

    /// <summary>
    /// 卸载所有缓存的语法。用于测试和干净
    /// 关闭场景。调用此方法后，后续对
    /// <see cref="GetLanguage"/> 的调用将从磁盘重新加载。
    /// </summary>
    public static void UnloadAll()
    {
        lock (Lock)
        {
            foreach (var lang in LanguageCache.Values)
                lang.Dispose();
            LanguageCache.Clear();
            foreach (var handle in LibraryHandles.Values)
            {
                NativeLibrary.Free(handle);
            }
            LibraryHandles.Clear();
        }
    }

    /// <summary>
    /// 返回所有受支持的语言集合。
    /// </summary>
    public static IReadOnlyCollection<Language> SupportedLanguages => LanguageMeta.Keys;

    // ------------------------------------------------------------------
    // 辅助方法
    // ------------------------------------------------------------------

    /// <summary>
    /// 获取指定语言的 DLL 基名和导出函数名。
    /// 用于下载 / 诊断工具。
    /// </summary>
    public static (string DllName, string ExportName) GetMeta(Language language)
    {
        if (LanguageMeta.TryGetValue(language, out var meta))
            return meta;
        throw new NotSupportedException($"Language '{language}' is not supported.");
    }

}
