# CodeExplorer — 项目指南

## 概述

CodeExplorer 是基于 .NET 10 和 tree-sitter 构建的高性能代码知识图谱工具。它将源代码解析为 AST，提取符号（函数、类、导入），构建关系图（调用、包含、导入），并将所有数据存储在支持 FTS5 全文搜索的 SQLite 中。通过 MCP（Model Context Protocol）服务器与 AI 助手集成。

## 构建与运行

```bash
# 构建
dotnet build CodeExplorer.slnx

# 运行 CLI 命令（从仓库根目录）
dotnet run --project CodeExplorer -- <command> [options]

# 可用命令：
#   init     [--path] [--init-only]     初始化项目（创建 .ceignore、数据库、索引）
#   uninit   [--path] [--force]         移除 .codeexplorer/ 目录
#   index    [--path] [--force] [--quiet]  全量重新索引
#   sync     [--path]                   增量同步（mtime + hash 检查）
#   status   [--path]                   显示索引统计信息
#   node     <symbol> [--path] [--file] [--line] [--kind] [--code]  查询符号
#   serve    --mcp | --daemon [--path]  启动 MCP 服务（proxy 或 daemon 模式）
#   version                             打印版本信息
```

## 架构

### Daemon/Proxy 模型
- **Daemon**（`serve --daemon`）：长驻进程，持有 SQLite（WAL 模式）、FileSystemWatcher、tree-sitter 语法库。在 Windows 上监听 Named Pipe，在 Linux/macOS 上监听 Unix Domain Socket。
- **Proxy**（`serve --mcp`）：轻量级 stdio↔socket 字节转发器。由 MCP 宿主（Claude Desktop 等）启动。连接 daemon，若 daemon 未运行则自动拉起。
- **锁文件**：`.codeexplorer/daemon.pid` — 使用原子 `File.Move` 实现互斥，JSON 负载包含 PID/版本/时间戳。

### 帧协议
`[4 字节大端长度][UTF-8 JSON 负载]` — 单帧最大 10MB。连接时进行 Hello/Client-Hello 握手。

### 两阶段并行索引
1. **阶段一（并行）**：`Parallel.ForEach` 并行提取所有文件。每个线程通过 `ThreadLocal<Dictionary<Language, IntPtr>>` 获取独立的 tree-sitter parser。
2. **阶段二（顺序）**：所有 `ExtractionResult` 按序写入 SQLite。`calls` 边延迟到跨文件名解析阶段处理。

## 目录结构

```
CodeExplorer/                          （仓库根目录）
├── CodeExplorer.slnx                  （解决方案）
├── .gitignore
├── NativeLibs/                        （tree-sitter 原生库）
│   ├── NativeLibs.csproj              （容器项目）
│   ├── .gitignore                     （out/ 被 gitignore）
│   ├── submodule/                     （git 子模块）
│   │   ├── tree-sitter/
│   │   ├── tree-sitter-typescript/
│   │   ├── tree-sitter-python/
│   │   ├── tree-sitter-go/
│   │   ├── tree-sitter-rust/
│   │   ├── tree-sitter-c-sharp/
│   │   ├── tree-sitter-c/
│   │   ├── tree-sitter-cpp/
│   │   └── tree-sitter-lua/
│   ├── build/
│   │   ├── build-all.sh
│   │   └── build-all.bat
│   └── out/                           （被 gitignore，编译产物）
│       ├── win-x64/
│       ├── linux-x64/
│       ├── osx-arm64/
│       └── osx-x64/
├── CodeExplorer/                      （主项目）
│   ├── CodeExplorer.csproj
│   ├── Program.cs
│   ├── Commands/
│   ├── Core/
│   ├── Extraction/
│   ├── Graph/
│   ├── Ignore/
│   ├── Internal/
│   ├── Mcp/
│   ├── Storage/
│   └── Properties/
├── tests/CodeExplorer.Tests/
└── tools/membench/
```

## 关键约定

### 命名空间
- `CodeExplorer` — 根（Program.cs）
- `CodeExplorer.Commands` — CLI 命令
- `CodeExplorer.Core` — 领域类型
- `CodeExplorer.Extraction` — tree-sitter 集成（通过 TreeSitter.TSWrap NuGet）
- `CodeExplorer.Extraction.Extractors` — 语言提取器（目前在 Extraction/ 命名空间中）
- `CodeExplorer.Storage` — SQLite 操作
- `CodeExplorer.Graph` — 图遍历
- `CodeExplorer.Mcp` — MCP 服务器 + daemon/proxy
- `CodeExplorer.Ignore` — .ceignore 解析器
- `CodeExplorer.Internal` — 底层工具

### 枚举命名
枚举使用**小写**值以匹配数据库存储：`NodeKind.function`、`EdgeKind.calls`、`Language.lua`。与 C# 关键字冲突时使用 `_` 后缀：`NodeKind.class_`、`NodeKind.@interface`、`NodeKind.@struct`。JSON 序列化使用 `JsonStringEnumConverter` 配合 `JsonPropertyName` 覆写。

### 节点 ID
确定性 SHA256 哈希：`SHA256(filePath + ":" + kind + ":" + name + ":" + startLine)` → 十六进制字符串。由 `NodeIdGenerator.Generate()` 生成。

### Tree-sitter 解析
- 源码使用 **UTF-16LE** 编码解析：`ts_parser_parse_string_encoding(parser, null, bytes, length, TSInputEncodingUTF16LE)`
- 字节偏移除以 2 得到字符索引（UTF-16LE：每字符 2 字节）
- 所有源码文本操作使用 `ReadOnlySpan<byte>` 切片 — 无子字符串分配

### 数据库
- SQLite WAL 模式，`busy_timeout=5000`，`synchronous=NORMAL`，`foreign_keys=ON`
- FTS5 虚拟表 `nodes_fts` 用于全文搜索，BM25 排序（name 权重=20）
- 批量插入：每个文件的 nodes/edges 使用单事务
- `edges` 表具有外键约束，`ON DELETE CASCADE`
- 搜索策略：FTS5 前缀匹配 → LIKE 子串 → 精确名称匹配

### Grammar DLL
- 核心 `tree-sitter.dll`：由 `NativeLibs/` 项目管理 — 从 `NativeLibs/submodule/tree-sitter/` 源码编译
- Grammar DLL：由 `NativeLibs/build/build-all.bat`（或 `.sh`）编译到 `NativeLibs/out/{rid}/`，然后在构建时通过 MSBuild `None` 项复制到构建输出的 `runtimes/{rid}/native/` 目录
- RID：`win-x64`、`linux-x64`、`osx-arm64`、`osx-x64`
- 每个 grammar DLL 导出 `tree_sitter_<language>()` 返回 `TSLanguage*`

## 依赖

| 包 | 版本 | 用途 |
|---------|---------|---------|
| NativeLibs | （项目引用） | Tree-sitter 原生语法库（从子模块源码编译） |
| System.CommandLine | 2.0.0 | CLI 框架 |
| Microsoft.Data.Sqlite | 10.0.* | SQLite 访问 |
| ModelContextProtocol | 1.4.0 | MCP SDK |
| CommunityToolkit.HighPerformance | 8.* | StringPool、Span 工具 |
| Microsoft.Extensions.ObjectPool | 10.0.* | 对象池（预留） |
| TreeSitter.TSWrap | 0.1.0 | Tree-sitter C# 封装（Parser、Language、TsLanguage） |

## 已知问题与注意事项

1. **`--path` 选项**：必须显式添加到每个子命令（System.CommandLine 2.0.0 不会继承根选项）。在 `Program.cs BuildRootCommand()` 中完成。

2. **GBK 编码**：启动时需要 `Encoding.RegisterProvider(CodePagesEncodingProvider.Instance)`（Program.cs）。.NET 默认不注册代码页编码。

3. **SQLite 事务**：始终使用 `using var tx = _connection.BeginTransaction()` 配合 `cmd.Transaction = tx` 以确保异常时清理。禁止嵌套事务。

4. **Calls 边**：提取期间使用合成目标 ID。在所有文件索引完成后，通过 `ResolvePendingCallEdges()` 按名称查找解析。被调用者名称存储在边的 `Metadata` 中，格式为 `{"callee":"name"}`。

5. **Lua require()**：在 `HandleCallExpression` 中特殊处理 — 通过被调用者名称 "require" 检测，创建 import 节点 + imports 边。其他函数调用仅创建 calls 边。

6. **ScopeStack.ParentNodeId**：返回最顶层作用域（包括文件节点）用于生成 contains 边。之前跳过了文件节点，导致顶层函数没有 contains 边。

7. **文件节点**：`kind=file` 节点存在于数据库中用于作用域锚定，但在 MCP 工具结果和图查询中被过滤。

8. **.h 文件歧义**：`.h` 文件默认使用 C 语法。`looksLikeCpp()` 启发式检查前 8KB 是否包含 C++ 特性（namespace、class、template 等）。逻辑位于 `CodeExplorer/Extraction/FileDiscovery.cs`。

9. **NativeLibs 构建**：首次构建前需运行 `NativeLibs/build/build-all.bat`（Windows）或 `NativeLibs/build/build-all.sh`（Linux/macOS）从子模块源码编译 grammar DLL。如果 DLL 已存在于 `NativeLibs/out/`，可设置 `SkipNativeBuild=true` 跳过编译。

## 测试

```bash
# 对真实项目测试：
dotnet run --project CodeExplorer -- init --path E:\lambda\database
dotnet run --project CodeExplorer -- status --path E:\lambda\database
dotnet run --project CodeExplorer -- node "StartUp" --kind function --code --path E:\lambda\database
dotnet run --project CodeExplorer -- node --file "lua/connMgr/Rpc.lua" --path E:\lambda\database
dotnet run --project CodeExplorer -- sync --path E:\lambda\database

# 首次运行前必须先编译 NativeLibs（参见已知问题中的 NativeLibs 构建说明）
```
