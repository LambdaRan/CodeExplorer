# CodeExplorer

基于 tree-sitter 的高性能代码知识图谱工具，为 AI 编程助手提供代码库的结构化理解能力。

## 功能特性

- **多语言支持**：TypeScript、JavaScript、Python、Go、Rust、C#、C、C++、Lua
- **智能索引**：使用 tree-sitter 进行精确的 AST 解析，提取函数、类、接口、导入等符号
- **全文搜索**：基于 FTS5 的三阶段搜索策略（BM25 排序 → LIKE 子串 → 精确匹配）
- **关系追踪**：自动识别函数调用、导入依赖、类型引用等代码关系
- **增量同步**：基于文件修改时间和内容哈希的智能增量更新，Daemon 模式下自动监听文件变更
- **MCP 协议**：支持 Model Context Protocol，可直接集成到 Claude 等 AI 助手
- **守护进程架构**：Daemon/Proxy 模式，支持多客户端并发访问
- **忽略规则**：支持 `.ceignore` 文件，语法兼容 `.gitignore`

## 架构概览

```
┌─────────────┐
│  AI 助手    │  (Claude, MCP Client)
└──────┬──────┘
       │ stdio (JSON-RPC)
┌──────▼──────┐
│   Proxy     │  轻量转发进程 (serve --mcp)
└──────┬──────┘
       │ socket (帧协议)
┌──────▼──────────────────────────┐
│          Daemon                 │  (serve --daemon)
│  ┌─────────────────────────┐   │
│  │   MCP Server            │   │
│  │  (CodeExplorerMcpServer)│   │
│  └───────────┬─────────────┘   │
│              │                  │
│  ┌───────────▼─────────────┐   │
│  │  ExtractionOrchestrator │   │
│  │   (tree-sitter 解析)    │   │
│  └───────────┬─────────────┘   │
│              │                  │
│  ┌───────────▼─────────────┐   │
│  │    SQLite + FTS5        │   │
│  └─────────────────────────┘   │
└─────────────────────────────────┘
```

> 帧协议、两阶段并行索引、数据库 Schema 等技术细节详见 [CLAUDE.md](CLAUDE.md)。

## 从源码构建

### 前置要求

- .NET 10 SDK
- Git（含 submodule 支持）
- **Windows**: MSVC（Visual Studio 构建工具）
- **Linux**: GCC/Clang
- **macOS**: Xcode Command Line Tools

### 克隆与构建

```bash
# 克隆（含子模块）
git clone --recursive <repo-url>
cd CodeExplorer

# 如果已克隆但未初始化子模块
git submodule update --init --recursive

# 编译原生库（首次构建必须执行）
# Windows:
NativeLibs\build\build-all.bat
# Linux/macOS:
bash NativeLibs/build/build-all.sh

# 编译项目
dotnet build CodeExplorer.slnx
```

> **提示**：如果原生库已编译过且 DLL 存在于 `NativeLibs/out/`，可设置 `SkipNativeBuild=true` 跳过重复编译。

### 运行命令

```bash
dotnet run --project CodeExplorer -- <command> [options]
```

## 使用方法

### 初始化项目

```bash
# 完整初始化（创建 .ceignore、数据库、执行索引）
codeexplorer init --path /path/to/project

# 仅创建配置，不索引
codeexplorer init --path /path/to/project --init-only
```

### 索引和同步

```bash
# 全量索引
codeexplorer index --path /path/to/project

# 强制重新索引（忽略缓存）
codeexplorer index --path /path/to/project --force

# 静默模式（不显示进度）
codeexplorer index --path /path/to/project --quiet

# 增量同步（推荐日常使用）
codeexplorer sync --path /path/to/project

# 查看索引状态
codeexplorer status --path /path/to/project
```

### 查询符号

```bash
# 搜索符号（支持模糊匹配）
codeexplorer node "StartUp"

# 按类型过滤
codeexplorer node "StartUp" --kind function

# 显示完整代码
codeexplorer node "StartUp" --kind function --code

# 按文件查询
codeexplorer node --file lua/connMgr/Rpc.lua

# 按行号查询
codeexplorer node --line 42 --file src/main.ts
```

### 卸载

```bash
# 移除 .codeexplorer/ 目录（会提示确认）
codeexplorer uninit --path /path/to/project

# 强制移除（跳过确认，同时停止运行中的 daemon）
codeexplorer uninit --path /path/to/project --force
```

### 版本信息

```bash
codeexplorer version    # 或 -v / --version
```

### 启动 MCP 服务

```bash
# 启动 daemon（后台常驻服务，持有数据库和文件监听）
codeexplorer serve --daemon --path /path/to/project

# 启动 proxy（stdio ↔ socket 转发，由 MCP 宿主自动拉起）
codeexplorer serve --mcp --path /path/to/project
```

### 配置 AI 助手

在 Claude Desktop 的 `claude_desktop_config.json` 中添加：

```json
{
  "mcpServers": {
    "codeexplorer": {
      "command": "dotnet",
      "args": [
        "run",
        "--project",
        "E:\\lambda\\selfcode\\CodeExplorer",
        "--",
        "serve",
        "--mcp",
        "--path",
        "E:\\lambda\\database"
      ]
    }
  }
}
```

## MCP 工具

CodeExplorer 通过 MCP 协议暴露工具 `codeexplore_node`：

| 参数 | 类型 | 说明 |
|------|------|------|
| `symbol` | string | 符号名称（模糊搜索） |
| `file` | string | 文件路径或模式（按文件查询） |
| `kind` | string | 符号类型：`function`, `method`, `class`, `interface`, `struct`, `enum`, `import`, `export` |
| `includeCode` | bool | 返回完整代码体 |
| `line` | int | 按行号过滤（1-based） |
| `offset` | int | 分页起始行（1-based） |
| `limit` | int | 最大返回行数（默认 2000） |
| `symbolsOnly` | bool | 仅返回符号概览 |

## 命令行选项速查

| 选项 | 短形式 | 说明 |
|------|--------|------|
| `--path` | `-p` | 项目路径 |
| `--force` | `-f` | 强制操作 / 跳过确认 |
| `--quiet` | `-q` | 静默模式 |
| `--kind` | `-k` | 符号类型过滤 |
| `--file` | `-f` | 文件路径 |
| `--line` | `-l` | 行号 |
| `--version` | `-v` | 版本信息 |

## 开发计划

- [ ] 支持更多语言（Java、PHP、Ruby）
- [ ] 符号依赖可视化
- [ ] 代码相似度分析
- [ ] 多项目联合索引

## 许可证

MIT License

## 参考项目

- [codegraph](https://github.com/colbymchenry/codegraph) - TypeScript 版本的代码知识图谱工具
- [tree-sitter](https://tree-sitter.github.io/) - 增量解析库
