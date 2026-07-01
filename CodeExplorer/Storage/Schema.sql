-- ============================================================================
-- CodeExplorer Schema v1
-- 嵌入式资源；在 DatabaseConnection 初始化时加载。
-- ============================================================================

-- Schema 版本跟踪
CREATE TABLE IF NOT EXISTS schema_versions (
    version INTEGER PRIMARY KEY,
    applied_at INTEGER NOT NULL,
    description TEXT
);

-- 符号节点
CREATE TABLE IF NOT EXISTS nodes (
    id TEXT PRIMARY KEY,                        -- SHA256(filePath:kind:name:startLine)
    kind TEXT NOT NULL,                         -- file|function|method|class|interface|struct|enum|import|export
    name TEXT NOT NULL,
    qualified_name TEXT NOT NULL,
    file_path TEXT NOT NULL,
    language TEXT NOT NULL,                     -- typescript|javascript|python|go|rust|csharp|c|cpp|lua
    start_line INTEGER NOT NULL,                -- 基于 1
    end_line INTEGER NOT NULL,
    start_column INTEGER NOT NULL,              -- 基于 0
    end_column INTEGER NOT NULL,
    docstring TEXT,
    signature TEXT,
    visibility TEXT,                            -- public|private|protected|internal
    is_exported INTEGER DEFAULT 0,
    is_async INTEGER DEFAULT 0,
    is_static INTEGER DEFAULT 0,
    is_abstract INTEGER DEFAULT 0,
    decorators TEXT,                            -- JSON 数组
    type_parameters TEXT,                       -- JSON 数组
    return_type TEXT,
    updated_at INTEGER NOT NULL
);

-- 关系边
CREATE TABLE IF NOT EXISTS edges (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    source TEXT NOT NULL,
    target TEXT NOT NULL,
    kind TEXT NOT NULL,                         -- contains|calls|imports|references
    metadata TEXT,                              -- JSON
    line INTEGER,
    col INTEGER,
    provenance TEXT DEFAULT NULL,               -- NULL（静态）|'heuristic'（合成，预留）
    FOREIGN KEY (source) REFERENCES nodes(id) ON DELETE CASCADE,
    FOREIGN KEY (target) REFERENCES nodes(id) ON DELETE CASCADE
);

-- 被追踪的源文件
CREATE TABLE IF NOT EXISTS files (
    path TEXT PRIMARY KEY,
    content_hash TEXT NOT NULL,                 -- SHA256
    language TEXT NOT NULL,
    size INTEGER NOT NULL,                      -- 字节
    modified_at INTEGER NOT NULL,               -- UTC 毫秒
    indexed_at INTEGER NOT NULL,                -- UTC 毫秒
    node_count INTEGER DEFAULT 0,
    errors TEXT                                 -- JSON 数组
);

-- FTS5 全文搜索
-- BM25 排名的列权重：name=20, qualified_name=10,
-- docstring=5, signature=5。id 列被排除（权重 0.0）。
-- 由 DatabaseConnection.InitializeSchema() 幂等应用。
CREATE VIRTUAL TABLE IF NOT EXISTS nodes_fts USING fts5(
    id, name, qualified_name, docstring, signature,
    content='nodes', content_rowid='rowid'
);

-- 项目元数据键值存储
CREATE TABLE IF NOT EXISTS project_metadata (
    key TEXT PRIMARY KEY,
    value TEXT NOT NULL,
    updated_at INTEGER NOT NULL
);

-- ============================================================================
-- 索引
-- ============================================================================

CREATE INDEX IF NOT EXISTS idx_nodes_kind ON nodes(kind);
CREATE INDEX IF NOT EXISTS idx_nodes_name ON nodes(name);
CREATE INDEX IF NOT EXISTS idx_nodes_qualified_name ON nodes(qualified_name);
CREATE INDEX IF NOT EXISTS idx_nodes_file_path ON nodes(file_path);
CREATE INDEX IF NOT EXISTS idx_nodes_language ON nodes(language);
CREATE INDEX IF NOT EXISTS idx_nodes_file_line ON nodes(file_path, start_line);
CREATE INDEX IF NOT EXISTS idx_nodes_lower_name ON nodes(lower(name));

CREATE INDEX IF NOT EXISTS idx_edges_kind ON edges(kind);
CREATE INDEX IF NOT EXISTS idx_edges_source_kind ON edges(source, kind);
CREATE INDEX IF NOT EXISTS idx_edges_target_kind ON edges(target, kind);
CREATE INDEX IF NOT EXISTS idx_edges_provenance ON edges(provenance);

CREATE INDEX IF NOT EXISTS idx_files_language ON files(language);
CREATE INDEX IF NOT EXISTS idx_files_modified_at ON files(modified_at);

-- ============================================================================
-- FTS5 同步触发器
-- ============================================================================

CREATE TRIGGER IF NOT EXISTS nodes_ai AFTER INSERT ON nodes BEGIN
    INSERT INTO nodes_fts(rowid, id, name, qualified_name, docstring, signature)
    VALUES (new.rowid, new.id, new.name, new.qualified_name, new.docstring, new.signature);
END;

CREATE TRIGGER IF NOT EXISTS nodes_ad AFTER DELETE ON nodes BEGIN
    INSERT INTO nodes_fts(nodes_fts, rowid, id, name, qualified_name, docstring, signature)
    VALUES ('delete', old.rowid, old.id, old.name, old.qualified_name, old.docstring, old.signature);
END;

CREATE TRIGGER IF NOT EXISTS nodes_au AFTER UPDATE ON nodes BEGIN
    INSERT INTO nodes_fts(nodes_fts, rowid, id, name, qualified_name, docstring, signature)
    VALUES ('delete', old.rowid, old.id, old.name, old.qualified_name, old.docstring, old.signature);
    INSERT INTO nodes_fts(rowid, id, name, qualified_name, docstring, signature)
    VALUES (new.rowid, new.id, new.name, new.qualified_name, new.docstring, new.signature);
END;
