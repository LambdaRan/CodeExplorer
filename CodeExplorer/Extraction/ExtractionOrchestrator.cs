namespace CodeExplorer.Extraction;

using System.Buffers;
using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using CodeExplorer.Core;
using CodeExplorer.Storage;
using TreeSitter.Wrap;
using Language = CodeExplorer.Core.Language;

/// <summary>
/// 高层编排器，将文件发现、语法加载、tree-sitter 提取
/// 和 SQLite 持久化整合在一起。
/// </summary>
/// <remarks>
/// 文件扫描参见 PLAN 第 10.4 节，提取流水线
/// 参见实现顺序的第 4 阶段。
/// </remarks>
public sealed class ExtractionOrchestrator : IDisposable
{
    private readonly string _projectRoot;
    private readonly DatabaseConnection _db;
    private readonly QueryBuilder _qb;
    private bool _disposed;

    // 为每种语言缓存解析器，这样不会为每个文件
    // 创建/销毁解析器。PLAN 要求基于池的重用；
    // 每种语言缓存一个是合理的第一步。
    private readonly Dictionary<Language, Parser> _parserCache = new();

    // 延迟解析的 calls 边（跨文件调用需要所有节点就位后才能解析）
    private readonly List<(Edge Edge, string CalleeName)> _pendingCallEdges = new();

    private ExtractionOrchestrator(string projectRoot, DatabaseConnection db)
    {
        _projectRoot = Path.GetFullPath(projectRoot);
        _db = db;
        _qb = new QueryBuilder(db.Connection);
    }

    /// <summary>
    /// 用于所有数据库操作的底层 <see cref="QueryBuilder"/>。
    /// 暴露给需要在调用 <see cref="IndexAll"/> 之前进行
    /// 完整重建清理等直接数据库访问的调用者。
    /// </summary>
    public QueryBuilder QueryBuilder => _qb;

    /// <summary>
    /// 为给定项目根目录创建编排器，打开（或创建）SQLite 数据库。
    /// </summary>
    public static ExtractionOrchestrator Open(string projectRoot)
    {
        var db = DatabaseConnection.Open(projectRoot);
        return new ExtractionOrchestrator(projectRoot, db);
    }

    // ==================================================================
    //  IndexAll
    // ==================================================================

    /// <summary>
    /// 对项目根目录下的所有源文件执行完整索引。
    /// 提取并行运行（每种语言每个线程一个解析器）；
    /// 数据库写入串行化以保证安全。
    /// </summary>
    /// <param name="quiet">当为 <c>true</c> 时，抑制进度输出。</param>
    /// <returns>索引运行的摘要。</returns>
    public IndexResult IndexAll(bool quiet = false)
    {
        var files = FileDiscovery.Discover(_projectRoot);

        var result = new IndexResult
        {
            TotalFiles = files.Count,
            SkippedFiles = 0,
            IndexedFiles = 0,
            TotalNodes = 0,
            TotalEdges = 0,
        };

        // 预加载所需的语法 DLL（单线程，初始化 LanguageCache）。
        var requiredLanguages = files
            .Select(f => f.Language)
            .Distinct();

        foreach (var lang in requiredLanguages)
        {
            try
            {
                LoadLanguage(lang);
            }
            catch (Exception ex)
            {
                result.Errors.Add(
                    $"[grammar] Failed to load grammar for {lang}: {ex.Message}");
            }
        }

        // ================================================================
        // 阶段 1：并行提取（不写数据库）
        // ================================================================
        // 每个线程获取自己的一组解析器以避免争用。
        var threadParsers = new System.Threading.ThreadLocal<Dictionary<Language, Parser>>(
            () => new Dictionary<Language, Parser>(),
            trackAllValues: true);

        var extractionResults = new System.Collections.Concurrent.ConcurrentBag<
            (string RelativePath, Language Language, ExtractionResult Extraction,
             string ContentHash, long ModifiedAt, long FileSize, List<string> Errors)>();

        try
        {
            Parallel.ForEach(files, fileEntry =>
            {
                var (relPath, lang, extraction, hash, mtime, size, errors) =
                    ExtractFromFile(fileEntry.RelativePath, fileEntry.Language, threadParsers);

                extractionResults.Add((relPath, lang, extraction, hash, mtime, size, errors));
            });
        }
        finally
        {
            // 清理线程本地解析器。
            foreach (var parserDict in threadParsers.Values)
            {
                foreach (var (_, parser) in parserDict)
                {
                    parser.Dispose();
                }
            }
            threadParsers.Dispose();
        }

        // ================================================================
        // 阶段 2：串行数据库写入
        // ================================================================
        foreach (var entry in extractionResults)
        {
            try
            {
                var fileResult = StoreExtractionResult(
                    entry.RelativePath, entry.Language, entry.Extraction,
                    entry.ContentHash, entry.ModifiedAt, entry.FileSize, entry.Errors);

                result.IndexedFiles++;
                result.TotalNodes += fileResult.NodeCount;
                result.TotalEdges += fileResult.EdgeCount;

                if (fileResult.Errors.Count > 0)
                    result.Errors.AddRange(fileResult.Errors);
            }
            catch (Exception ex)
            {
                result.SkippedFiles++;
                result.Errors.Add(
                    $"[{entry.RelativePath}] Store failed: {ex.Message}");
            }
        }

        result.CompletedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        // --- 解析延迟的 calls 边（跨文件调用名称解析）---
        if (_pendingCallEdges.Count > 0)
        {
            var resolvedCount = ResolvePendingCallEdges();
            result.TotalEdges += resolvedCount;
            _pendingCallEdges.Clear();
        }

        // 记录最后索引时间到元数据
        _qb.SetMetadata("last_indexed_at", result.CompletedAt.ToString());

        return result;
    }

    /// <summary>
    /// 从单个文件中提取符号，不写入数据库。
    /// 线程安全——每个线程使用自己的解析器句柄。
    /// </summary>
    private (string RelativePath, Language Language, ExtractionResult Extraction,
             string ContentHash, long ModifiedAt, long FileSize, List<string> Errors)
        ExtractFromFile(
            string relativePath,
            Language language,
            System.Threading.ThreadLocal<Dictionary<Language, Parser>> threadParsers)
    {
        // Deferred allocation: only create the list when the first error occurs.
        List<string>? errors = null;

        void AddError(string msg) => (errors ??= new List<string>()).Add(msg);

        var fullPath = Path.GetFullPath(Path.Combine(_projectRoot, relativePath));

        if (!File.Exists(fullPath))
        {
            AddError("File not found on disk.");
            return (relativePath, language, new ExtractionResult(), "", 0, 0, errors!);
        }

        var fileInfo = new FileInfo(fullPath);
        var fileSize = fileInfo.Length;
        if (fileSize > FileDiscovery.MaxFileSize)
        {
            AddError($"File too large ({fileSize} bytes > {FileDiscovery.MaxFileSize}).");
            return (relativePath, language, new ExtractionResult(), "", 0, fileSize, errors!);
        }

        byte[] rawBytes;
        try
        {
            var fileSizeInt = (int)fileSize;
            rawBytes = ArrayPool<byte>.Shared.Rent(fileSizeInt);
            try
            {
                using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read,
                    FileShare.Read, 4096, FileOptions.SequentialScan);
                var bytesRead = fs.Read(rawBytes, 0, fileSizeInt);
                var contentHash = ComputeHash(rawBytes.AsSpan(0, bytesRead));

                var encoding = EncodingDetector.Detect(rawBytes.AsSpan(0, bytesRead));
                string source;
                try
                {
                    source = encoding.GetString(rawBytes, 0, bytesRead);
                }
                catch (Exception ex)
                {
                    AddError($"Decode error ({encoding.EncodingName}): {ex.Message}");
                    return (relativePath, language, new ExtractionResult(), "", 0, fileSizeInt, errors!);
                }

                var modifiedAt = new DateTimeOffset(fileInfo.LastWriteTimeUtc).ToUnixTimeMilliseconds();

                // 获取或为此语言创建线程本地解析器。
                var parserDict = threadParsers.Value!;
                if (!parserDict.TryGetValue(language, out var parser))
                {
                    var tsLang = GrammarManager.GetLanguage(language);
                    parser = new Parser(tsLang);
                    parserDict[language] = parser;
                }

                var extractor = _extractorCache[language];
                ExtractionResult extraction;
                try
                {
                    extraction = TreeSitterExtractor.Extract(parser, extractor, source, relativePath);
                }
                catch (Exception ex)
                {
                    AddError($"Extraction error: {ex.Message}");
                    extraction = new ExtractionResult();
                }

                return (relativePath, language, extraction, contentHash, modifiedAt, fileSizeInt, errors!);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rawBytes);
            }
        }
        catch (Exception ex)
        {
            AddError($"Read error: {ex.Message}");
            return (relativePath, language, new ExtractionResult(), "", 0, fileSize, errors!);
        }
    }

    /// <summary>
    /// 将提取结果存储到数据库（节点、边、文件记录）。
    /// 必须以单线程方式调用。
    /// </summary>
    private FileIndexResult StoreExtractionResult(
        string relativePath,
        Language language,
        ExtractionResult extraction,
        string contentHash,
        long modifiedAt,
        long fileSize,
        List<string> preErrors)
    {
        var result = new FileIndexResult { FilePath = relativePath };
        if (preErrors is { Count: > 0 })
            result.Errors.AddRange(preErrors);

        // 删除此文件的旧数据。
        _qb.DeleteNodesByFile(relativePath);

        // 插入新节点。
        _qb.InsertNodes(extraction.Nodes);

        // 插入边（calls 边延迟到跨文件解析时处理）。
        var immediateEdges = new List<Edge>();
        foreach (var edge in extraction.Edges)
        {
            if (edge.Kind == EdgeKind.calls && edge.Metadata is not null)
            {
                var callee = ExtractCalleeName(edge.Metadata);
                if (callee is not null)
                    _pendingCallEdges.Add((edge, callee));
            }
            else
            {
                immediateEdges.Add(edge);
            }
        }
        _qb.InsertEdges(immediateEdges);

        // 记录文件。
        RecordFileEntry(relativePath, contentHash, language, fileSize,
                        modifiedAt, extraction.Nodes.Count, extraction.Errors);

        result.NodeCount = extraction.Nodes.Count;
        result.EdgeCount = extraction.Edges.Count;
        result.Errors.AddRange(extraction.Errors);

        return result;
    }

    // ==================================================================
    //  Sync
    // ==================================================================

    /// <summary>
    /// 执行增量同步：扫描文件系统，将文件修改时间
    /// 和内容哈希与存储的 <c>files</c> 表进行比较，
    /// 仅重新索引已更改的文件。已删除的文件从索引中移除。
    /// </summary>
    public IndexResult Sync()
    {
        var result = new IndexResult();

        // 发现当前文件。
        var discoveredFiles = FileDiscovery.Discover(_projectRoot);
        var discoveredMap = discoveredFiles.ToDictionary(
            f => f.RelativePath, f => f.Language);

        // 获取先前索引的文件。
        var indexedFiles = _qb.GetAllFiles();
        var indexedMap = indexedFiles.ToDictionary(f => f.Path);

        // --- 检测已删除的文件 ---
        foreach (var (path, record) in indexedMap)
        {
            if (!discoveredMap.ContainsKey(path))
            {
                // 文件已删除——从索引中移除。
                _qb.DeleteNodesByFile(path);
                _qb.DeleteFile(path);
                result.DeletedFiles++;
            }
        }

        // --- 检测已更改 / 新增的文件 ---
        foreach (var (relativePath, language) in discoveredMap)
        {
            var fullPath = Path.GetFullPath(Path.Combine(_projectRoot, relativePath));
            if (!File.Exists(fullPath))
                continue;

            var fileInfo = new FileInfo(fullPath);
            var currentSize = fileInfo.Length;
            var currentMtime = new DateTimeOffset(fileInfo.LastWriteTimeUtc).ToUnixTimeMilliseconds();

            if (indexedMap.TryGetValue(relativePath, out var existing))
            {
                // 快速预筛选：大小 + 修改时间匹配 → 假设未更改。
                if (existing.Size == currentSize && existing.ModifiedAt == currentMtime)
                {
                    result.SkippedFiles++;
                    continue;
                }

                // 通过内容哈希验证。
                var currentHash = ComputeFileHash(fullPath);
                if (currentHash == existing.ContentHash)
                {
                    // 修改时间变了但内容没变——仅更新修改时间。
                    existing.ModifiedAt = currentMtime;
                    _qb.UpdateFile(existing);
                    result.SkippedFiles++;
                    continue;
                }
            }

            // 文件是新的或已更改——重新索引。
            try
            {
                // 确保语法已加载。
                LoadLanguage(language);

                var fileResult = IndexFile(relativePath, language);
                result.IndexedFiles++;
                result.TotalNodes += fileResult.NodeCount;
                result.TotalEdges += fileResult.EdgeCount;

                if (fileResult.Errors.Count > 0)
                    result.Errors.AddRange(fileResult.Errors);
            }
            catch (Exception ex)
            {
                result.Errors.Add(
                    $"[{relativePath}] Sync failed: {ex.Message}");
            }
        }

        result.TotalFiles = discoveredFiles.Count;
        result.CompletedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        // 记录最后索引时间到元数据
        _qb.SetMetadata("last_indexed_at", result.CompletedAt.ToString());

        return result;
    }

    // ==================================================================
    //  IndexFile
    // ==================================================================

    /// <summary>
    /// 索引单个文件：读取、解析、提取符号，
    /// 并在事务中将所有内容写入数据库。
    /// </summary>
    /// <param name="relativePath">项目相对文件路径（正斜杠）。</param>
    /// <param name="language">文件检测到的语言。</param>
    /// <returns>提取结果的摘要。</returns>
    public FileIndexResult IndexFile(string relativePath, Language language)
    {
        var fullPath = Path.GetFullPath(Path.Combine(_projectRoot, relativePath));
        var result = new FileIndexResult { FilePath = relativePath };

        if (!File.Exists(fullPath))
        {
            result.Errors.Add("File not found on disk.");
            return result;
        }

        // --- 读取文件 ---
        var fileInfo = new FileInfo(fullPath);
        var fileSize = fileInfo.Length;
        if (fileSize > FileDiscovery.MaxFileSize)
        {
            result.Errors.Add($"File too large ({fileSize} bytes > {FileDiscovery.MaxFileSize}).");
            return result;
        }

        byte[] rawBytes;
        try
        {
            var fileSizeInt = (int)fileSize;
            rawBytes = ArrayPool<byte>.Shared.Rent(fileSizeInt);
            try
            {
                using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read,
                    FileShare.Read, 4096, FileOptions.SequentialScan);
                var bytesRead = fs.Read(rawBytes, 0, fileSizeInt);

                // --- 检测编码并解码 ---
                var encoding = EncodingDetector.Detect(rawBytes.AsSpan(0, bytesRead));
                string source;
                try
                {
                    source = encoding.GetString(rawBytes, 0, bytesRead);
                }
                catch (Exception ex)
                {
                    result.Errors.Add($"Decode error ({encoding.EncodingName}): {ex.Message}");
                    return result;
                }

                var contentHash = ComputeHash(rawBytes.AsSpan(0, bytesRead));
                var modifiedAt = new DateTimeOffset(fileInfo.LastWriteTimeUtc).ToUnixTimeMilliseconds();

                // --- 解析并提取 ---
                var parser = GetOrCreateParser(language);
                var extractor = _extractorCache[language];

                ExtractionResult extraction;
                try
                {
                    extraction = TreeSitterExtractor.Extract(parser, extractor, source, relativePath);
                }
                catch (Exception ex)
                {
                    result.Errors.Add($"Extraction error: {ex.Message}");
                    // 即使提取失败也仍然记录文件条目。
                    RecordFileEntry(relativePath, contentHash, language, fileSize,
                                    modifiedAt, 0, result.Errors);
                    return result;
                }

                // --- 移除此文件的旧数据 ---
                _qb.DeleteNodesByFile(relativePath);

                // --- 插入新节点 ---
                _qb.InsertNodes(extraction.Nodes);

                // --- 插入边（calls 边延迟解析）---
                var immediateEdges = new List<Edge>();
                foreach (var edge in extraction.Edges)
                {
                    if (edge.Kind == EdgeKind.calls && edge.Metadata is not null)
                    {
                        var callee = ExtractCalleeName(edge.Metadata);
                        if (callee is not null)
                            _pendingCallEdges.Add((edge, callee));
                    }
                    else
                    {
                        immediateEdges.Add(edge);
                    }
                }
                _qb.InsertEdges(immediateEdges);

                // --- 记录文件 ---
                RecordFileEntry(relativePath, contentHash, language, fileSize,
                                modifiedAt, extraction.Nodes.Count, extraction.Errors);

                result.NodeCount = extraction.Nodes.Count;
                result.EdgeCount = extraction.Edges.Count;
                result.Errors.AddRange(extraction.Errors);

                return result;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rawBytes);
            }
        }
        catch (Exception ex)
        {
            result.Errors.Add($"Read error: {ex.Message}");
            return result;
        }
    }

    // ==================================================================
    //  Calls 边名称解析
    // ==================================================================

    /// <summary>
    /// 在所有文件索引完成后，将 pending calls 边中的 callee 名称
    /// 解析为实际的函数/方法节点 ID，然后批量插入。
    /// </summary>
    private int ResolvePendingCallEdges()
    {
        if (_pendingCallEdges.Count == 0) return 0;

        // 1. 收集所有唯一的 callee 名称
        var calleeNames = _pendingCallEdges
            .Select(p => p.CalleeName)
            .Distinct()
            .ToList();

        // 2. 批量查询匹配的函数/方法节点（支持模糊名称匹配）
        var nameToIdMap = new Dictionary<string, string>();
        foreach (var name in calleeNames)
        {
            // 尝试精确匹配（包括 ClassName:MethodName 格式）
            var nodes = _qb.GetNodesByName(name, kind: null);
            if (nodes.Count > 0)
            {
                // 取第一个匹配的函数/方法节点
                var fnNode = nodes.FirstOrDefault(n =>
                    n.Kind == NodeKind.function || n.Kind == NodeKind.method);
                if (fnNode is not null)
                    nameToIdMap[name] = fnNode.Id;
            }

            // 如果没有精确匹配，尝试后缀匹配（如 "Ctor" 匹配 "CClassName:Ctor"）
            if (!nameToIdMap.ContainsKey(name))
            {
                var suffix = ":" + name;
                var suffixNodes = _qb.GetNodesByName(name, kind: null);
                if (suffixNodes.Count == 0)
                {
                    // 用 LIKE 查询找后缀匹配
                    using var cmd = _qb.Connection.CreateCommand();
                    cmd.CommandText = "SELECT id, name FROM nodes WHERE (kind = 'function' OR kind = 'method') AND name LIKE @pattern LIMIT 1";
                    cmd.Parameters.AddWithValue("@pattern", "%" + suffix);
                    using var reader = cmd.ExecuteReader();
                    if (reader.Read())
                        nameToIdMap[name] = reader.GetString(0);
                }
            }
        }

        // 3. 解析并插入有效的 calls 边
        var resolvedEdges = new List<Edge>();
        foreach (var (edge, calleeName) in _pendingCallEdges)
        {
            if (nameToIdMap.TryGetValue(calleeName, out var targetId))
            {
                // 用真实目标 ID 替换合成 ID
                resolvedEdges.Add(new Edge
                {
                    Source = edge.Source,
                    Target = targetId,
                    Kind = EdgeKind.calls,
                    Line = edge.Line,
                    Col = edge.Col,
                    Provenance = edge.Provenance,
                    Metadata = edge.Metadata,
                });
            }
        }

        if (resolvedEdges.Count > 0)
            _qb.InsertEdges(resolvedEdges);

        return resolvedEdges.Count;
    }

    // ==================================================================
    //  语法 / 解析器管理
    // ==================================================================

    /// <summary>
    /// 确保 <paramref name="language"/> 的语法 DLL 已加载
    /// 且其解析器已缓存。
    /// </summary>
    private void LoadLanguage(Language language)
    {
        if (_parserCache.ContainsKey(language))
            return;

        var tsLang = GrammarManager.GetLanguage(language);

        var parser = new Parser(tsLang);

        _parserCache[language] = parser;
    }

    /// <summary>
    /// 返回 <paramref name="language"/> 的缓存解析器，
    /// 如果需要则初始化。
    /// </summary>
    private Parser GetOrCreateParser(Language language)
    {
        if (_parserCache.TryGetValue(language, out var parser))
            return parser;

        LoadLanguage(language);
        return _parserCache[language];
    }

    /// <summary>
    /// 为给定语言实例化正确的 <see cref="LanguageExtractor"/> 子类。
    /// 提取器是无状态的（仅在构造函数中初始化 HashSet 属性），
    /// 因此以单例形式缓存以供所有文件重用。
    /// </summary>
    private static readonly FrozenDictionary<Language, LanguageExtractor> _extractorCache =
        new Dictionary<Language, LanguageExtractor>
        {
            [Language.typescript] = new TypeScriptExtractor(),
            [Language.javascript] = new JavaScriptExtractor(),
            [Language.python]     = new PythonExtractor(),
            [Language.go]         = new GoExtractor(),
            [Language.rust]       = new RustExtractor(),
            [Language.csharp]     = new CSharpExtractor(),
            [Language.c]          = new CExtractor(),
            [Language.cpp]        = new CppExtractor(),
            [Language.lua]        = new LuaExtractor(),
        }.ToFrozenDictionary();

    // ==================================================================
    //  辅助方法
    // ==================================================================

    private void RecordFileEntry(
        string relativePath,
        string contentHash,
        Language language,
        long size,
        long modifiedAt,
        int nodeCount,
        List<string> errors)
    {
        var fileRecord = new FileRecord
        {
            Path = relativePath,
            ContentHash = contentHash,
            Language = language,
            Size = size,
            ModifiedAt = modifiedAt,
            IndexedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            NodeCount = nodeCount,
            Errors = errors.Count > 0
                ? System.Text.Json.JsonSerializer.Serialize(errors)
                : null,
        };

        _qb.InsertFile(fileRecord);
    }

    private static string ComputeFileHash(string fullPath)
    {
        var fileInfo = new FileInfo(fullPath);
        var fileSize = (int)fileInfo.Length;
        var rawBytes = System.Buffers.ArrayPool<byte>.Shared.Rent(fileSize);
        try
        {
            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read,
                FileShare.Read, 4096, FileOptions.SequentialScan);
            var bytesRead = fs.Read(rawBytes, 0, fileSize);
            return ComputeHash(rawBytes.AsSpan(0, bytesRead));
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(rawBytes);
        }
    }

    private static string ComputeHash(ReadOnlySpan<byte> bytes)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(bytes, hash);
        return Convert.ToHexStringLower(hash);
    }

    /// <summary>
    /// 从 calls 边的 metadata JSON 中快速提取 callee 名称，
    /// 避免 <see cref="System.Text.Json.JsonDocument.Parse"/> 的开销。
    /// </summary>
    private static string? ExtractCalleeName(string? metadata)
    {
        if (metadata is null) return null;
        const string prefix = "{\"callee\":\"";
        if (!metadata.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var start = prefix.Length;
        var end = metadata.IndexOf('"', start);
        return end > start ? metadata.Substring(start, end - start) : null;
    }

    // ==================================================================
    //  IDisposable
    // ==================================================================

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        // 释放所有缓存的解析器。
        foreach (var (_, parser) in _parserCache)
        {
            parser.Dispose();
        }
        _parserCache.Clear();

        _db.Dispose();
    }
}

// ======================================================================
//  结果类型
// ======================================================================

/// <summary>
/// <see cref="ExtractionOrchestrator.IndexAll"/> 或
/// <see cref="ExtractionOrchestrator.Sync"/> 运行的摘要。
/// </summary>
public sealed class IndexResult
{
    public int TotalFiles { get; set; }
    public int IndexedFiles { get; set; }
    public int SkippedFiles { get; set; }
    public int DeletedFiles { get; set; }
    public int TotalNodes { get; set; }
    public int TotalEdges { get; set; }
    public List<string> Errors { get; init; } = new();
    public long CompletedAt { get; set; }
}

/// <summary>
/// 通过 <see cref="ExtractionOrchestrator.IndexFile"/>
/// 索引单个文件的结果。
/// </summary>
public sealed class FileIndexResult
{
    public string FilePath { get; set; } = string.Empty;
    public int NodeCount { get; set; }
    public int EdgeCount { get; set; }
    public List<string> Errors { get; init; } = new();
}
