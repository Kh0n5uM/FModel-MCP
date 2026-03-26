# FModel MCP 使用说明（Cursor / Cline / Claude Desktop）

本文说明如何把 FModel 内置 MCP 服务接入到常见客户端。

## 1. 当前实现（与你这次需求对应）

- 主菜单里已新增 `MCP` 标签，位置在 `Help` 后面。
- MCP 服务会在资源包加载完成后才启动（`UpdateProvider(true)` 之后）。
- 服务仅监听本机：`127.0.0.1`。
- 服务端点：`POST /mcp`。
- 鉴权方式：`Authorization: Bearer <token>`。

## 2. 在 FModel 里查看连接信息

1. 启动 FModel 并完成资源包加载。
2. 点击主菜单 `MCP`。
3. 在打开的 `MCP` Tab 中查看：
   - `endpoint`
   - `token`
   - `state`

后续配置里请直接使用这里显示的端口和 token。

## 3. Cursor 配置（推荐，`command + args` 风格）

Cursor 常见是 stdio 型 `mcpServers`，推荐通过 `mcp-remote` 桥接到 FModel 的 HTTP MCP。

```json
{
  "mcpServers": {
    "fmodel": {
      "command": "npx",
      "args": [
        "-y",
        "mcp-remote@latest",
        "http://127.0.0.1:38493/mcp",
        "--transport",
        "http-only",
        "--allow-http",
        "--header",
        "Authorization:${FMODEL_AUTH}"
      ],
      "env": {
        "FMODEL_AUTH": "Bearer REPLACE_WITH_FMODEL_TOKEN"
      }
    }
  }
}
```

说明：

- 把 `38493` 替换为 FModel MCP Tab 里显示的端口。
- 把 `REPLACE_WITH_FMODEL_TOKEN` 替换为 FModel MCP Tab 里显示的 token。
- `Authorization:${FMODEL_AUTH}` 这种写法是为了兼容部分 Windows 客户端参数空格处理问题。

## 4. 其他客户端

### 4.1 也是 stdio 配置（例如 Cline / Claude Desktop）

可直接复用上面 Cursor 的同一套 `command + args` 思路（`mcp-remote` + Header）。

### 4.2 客户端支持 HTTP 直连时

可直接连接：

- URL: `http://127.0.0.1:<port>/mcp`
- Header: `Authorization: Bearer <token>`

## 5. 连通性自检

### 5.1 标准 MCP JSON-RPC（用于客户端桥接场景）

```bash
curl -X POST "http://127.0.0.1:38493/mcp" ^
  -H "Content-Type: application/json" ^
  -H "Authorization: Bearer REPLACE_WITH_FMODEL_TOKEN" ^
  -d "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\",\"params\":{}}"
```

### 5.2 直接工具调用（兼容旧请求风格）

```bash
curl -X POST "http://127.0.0.1:38493/mcp" ^
  -H "Content-Type: application/json" ^
  -H "Authorization: Bearer REPLACE_WITH_FMODEL_TOKEN" ^
  -d "{\"id\":\"req_1\",\"method\":\"get_status\",\"params\":{}}"
```

## 6. 可用工具

- `get_status`
- `get_capabilities`
- `asset_search`
- `asset_get_refs`
- `datatable_rows`
- `datatable_get_row`
- `blueprint_decompile`
- `wwise_event_resolve`
- `wwise_wem_lookup`

## 7. 分页（cursor）约定

以下工具支持分页：

- `asset_search`
- `datatable_rows`
- `wwise_event_resolve`

参数与返回：

- 输入：`limit`（或 `limit_rows`）、`cursor`
- 输出：`meta.next_cursor`
  - 非空：继续请求下一页
  - `null`：到达末页

