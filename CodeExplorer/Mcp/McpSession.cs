namespace CodeExplorer.Mcp;

using System.Text.Json;
using Microsoft.Data.Sqlite;

/// <summary>
/// 通过 <see cref="SocketTransport"/> 管理一个 MCP 客户端会话。
/// 处理 JSON-RPC 生命周期：initialize、tools/list、tools/call，
/// 以及服务器发起的请求。
/// </summary>
public sealed class McpSession
{
    private readonly SocketTransport _transport;
    private readonly SqliteConnection? _dbConnection;
    private readonly string _projectRoot;
    private readonly Action? _onDispose;

    private bool _initialized;
    private string? _clientName;
    private string? _clientVersion;

    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public McpSession(
        SocketTransport transport,
        SqliteConnection? dbConnection,
        string projectRoot,
        Action? onDispose = null)
    {
        _transport = transport;
        _dbConnection = dbConnection;
        _projectRoot = projectRoot;
        _onDispose = onDispose;
    }

    /// <summary>
    /// 启动会话——开始传输读取循环。
    /// 返回一个在传输关闭时完成的 Task。
    /// </summary>
    public Task StartAsync()
    {
        return _transport.StartAsync(HandleMessageAsync);
    }

    /// <summary>
    /// 停止会话并关闭传输。
    /// </summary>
    public void Stop()
    {
        _transport.Stop();
        _onDispose?.Invoke();
    }

    // ======================================================================
    // 消息分发
    // ======================================================================

    private async Task HandleMessageAsync(
        JsonRpcMessage message, JsonRpcResponder responder)
    {
        switch (message.Method)
        {
            case "initialize":
                await HandleInitializeAsync(message, responder);
                break;

            case "initialized":
                // 通知——客户端确认初始化。无需响应。
                break;

            case "tools/list":
                await HandleToolsListAsync(message, responder);
                break;

            case "tools/call":
                await HandleToolsCallAsync(message, responder);
                break;

            case "ping":
                await HandlePingAsync(message, responder);
                break;

            case "resources/list":
                await responder.SendResultAsync(new { resources = Array.Empty<object>() });
                break;

            case "resources/templates/list":
                await responder.SendResultAsync(new { resourceTemplates = Array.Empty<object>() });
                break;

            case "prompts/list":
                await responder.SendResultAsync(new { prompts = Array.Empty<object>() });
                break;

            default:
                await responder.SendErrorAsync(-32601,
                    $"Method not found: {message.Method}");
                break;
        }
    }

    // ======================================================================
    // initialize
    // ======================================================================

    private async Task HandleInitializeAsync(
        JsonRpcMessage message, JsonRpcResponder responder)
    {
        _initialized = true;

        // 提取客户端信息（如果提供）。
        if (message.Params is { } paramsElement &&
            paramsElement.TryGetProperty("clientInfo", out var clientInfo))
        {
            if (clientInfo.TryGetProperty("name", out var nameProp))
                _clientName = nameProp.GetString();
            if (clientInfo.TryGetProperty("version", out var verProp))
                _clientVersion = verProp.GetString();
        }

        // 返回服务器能力 + 中文使用指导。
        var result = new
        {
            protocolVersion = "2024-11-05",
            capabilities = new
            {
                tools = new { },
            },
            serverInfo = new
            {
                name = "CodeExplorer",
                version = "1.0.0",
            },
            instructions = CodeExplorerMcpServer.Instructions,
        };

        await responder.SendResultAsync(result);
    }

    // ======================================================================
    // tools/list
    // ======================================================================

    private Task HandleToolsListAsync(
        JsonRpcMessage message, JsonRpcResponder responder)
    {
        var tools = ToolDefinitions.GetAll();
        return responder.SendResultAsync(new { tools });
    }

    // ======================================================================
    // tools/call
    // ======================================================================

    private async Task HandleToolsCallAsync(
        JsonRpcMessage message, JsonRpcResponder responder)
    {
        if (!_initialized)
        {
            await responder.SendErrorAsync(-32002, "Not initialized");
            return;
        }

        string? toolName = null;
        Dictionary<string, object?>? args = null;

        if (message.Params is { } p)
        {
            if (p.TryGetProperty("name", out var nameProp))
                toolName = nameProp.GetString();

            if (p.TryGetProperty("arguments", out var argsProp))
            {
                args = JsonSerializer.Deserialize<Dictionary<string, object?>>(
                    argsProp.GetRawText(), s_jsonOptions);
            }
        }

        if (toolName is null)
        {
            await responder.SendErrorAsync(-32602, "Missing tool name");
            return;
        }

        args ??= new Dictionary<string, object?>();

        try
        {
            string resultText = await CodeExploreNodeTool.ExecuteAsync(
                toolName, args, _dbConnection, _projectRoot);

            await responder.SendResultAsync(new
            {
                content = new[]
                {
                    new { type = "text", text = resultText },
                },
            });
        }
        catch (Exception ex)
        {
            // 以成功格式返回错误，这样代理不会放弃
            // 使用该工具集（对应 codegraph 的 NotIndexedError 模式）。
            await responder.SendResultAsync(new
            {
                content = new[]
                {
                    new { type = "text", text = $"Error: {ex.Message}" },
                },
                isError = true,
            });
        }
    }

    // ======================================================================
    // ping
    // ======================================================================

    private Task HandlePingAsync(
        JsonRpcMessage message, JsonRpcResponder responder)
    {
        return responder.SendResultAsync(new { });
    }
}

// ======================================================================
// 工具定义（静态，无需引擎）
// ======================================================================

internal static class ToolDefinitions
{
    public static object[] GetAll() => new object[]
    {
        new
        {
            name = "codeexplore_node",
            description =
                "两种模式。(1) 读取文件 — 替代 Read 工具：传 `file`（路径或 basename）不传 `symbol`，" +
                "返回文件当前磁盘源码（带行号），附带被哪些文件依赖的信息。支持 `offset`/`limit` 分页，" +
                "和 Read 工具完全相同。`symbolsOnly: true` 只返回符号列表不返回源码。" +
                "(2) 读取符号：传 `symbol` 获取位置+签名+调用者/被调用者 trail。" +
                "如果名称模糊，返回所有匹配定义的代码体（无需 Read 去找重载）。" +
                "容器类型（class/struct/interface/enum）返回结构概览而非完整文件。" +
                "codeexplore_node 返回的源码视为已经 Read 过，不要重复打开。",
            inputSchema = new
            {
                type = "object",
                properties = new Dictionary<string, object>
                {
                    ["symbol"] = new
                    {
                        type = "string",
                        description = "符号名（符号模式）；不传则用 `file` 读文件",
                    },
                    ["includeCode"] = new
                    {
                        type = "boolean",
                        description = "是否返回完整代码体，默认 false",
                        @default = false,
                    },
                    ["kind"] = new
                    {
                        type = "string",
                        description = "按符号类型过滤",
                        @enum = new[] { "function", "method", "class", "interface", "struct", "enum" },
                    },
                    ["file"] = new
                    {
                        type = "string",
                        description = "文件路径或 basename",
                    },
                    ["offset"] = new
                    {
                        type = "number",
                        description = "文件模式：起始行（1-based）",
                    },
                    ["limit"] = new
                    {
                        type = "number",
                        description = "文件模式：最大行数，默认 2000",
                        @default = 2000,
                    },
                    ["symbolsOnly"] = new
                    {
                        type = "boolean",
                        description = "文件模式：只返回符号列表，默认 false",
                        @default = false,
                    },
                    ["line"] = new
                    {
                        type = "number",
                        description = "符号模式：按行号消歧义",
                    },
                },
                required = Array.Empty<string>(),
            },
        },
    };
}
