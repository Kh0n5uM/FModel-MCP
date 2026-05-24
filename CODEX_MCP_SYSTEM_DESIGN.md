# FModel MCP（面向 Codex）系统设计文档

> 目标：让 **FModel 启动时自动启用 MCP 服务**，并复用 FModel 已完成的 CUE4Parse 初始化（Provider/AES/Mappings/Wwise 等），使 Codex 可以通过 MCP 工具调用完成：
> - 查找资源位置与资产架构（引用/依赖）
> - 解析蓝图大致逻辑（伪代码/字节码行表达式）
> - 查询/检索 DataTable、CurveTable
> - Wwise：`.wem/.bnk/.pck` “乱码/ID → debugName/源文件名候选”映射与导出清单

---

## 1. 背景与现状复用点

### 1.1 现有初始化链路（必须复用）
FModel 已经把 CUE4Parse 的复杂配置封装在 `CUE4ParseViewModel.Initialize()` 中，并在窗口加载时执行：

- `FModel/MainWindow.xaml.cs`：`OnLoaded` 内依次执行 `CUE4Parse.Initialize()`、`UpdateProvider(true)`、`InitMappings()` 等。
- `FModel/ViewModels/CUE4ParseViewModel.cs`：
  - 持有 `public AbstractVfsFileProvider Provider { get; }`
  - 持有 `public WwiseProvider WwiseProvider => _wwiseProviderLazy.Value;`
  - `Provider.Initialize()` 后才创建 `WwiseProvider`（Lazy）

**结论**：MCP 模块不得自行搭建 Provider 配置；必须“挂靠” FModel 的生命周期与已初始化对象。

### 1.2 为什么做“进程内 MCP”
- 你希望“FModel 启动时自动启用 MCP”，避免外部再配置 CUE4Parse。
- FModel 是 GUI（WinExe），更适合 **进程内常驻监听**，对外暴露工具服务。

---

## 2. 目标与非目标

### 2.1 目标（必须）
- **自动启动**：FModel 启动后自动开启 MCP Listener（可由设置开关控制）。
- **就绪状态**：Provider 未就绪时，工具返回 `not_ready`；Provider 就绪后，工具可用。
- **只读优先**：默认仅提供只读解析/查询能力；写文件导出需显式开关。
- **输出可检索**：所有工具输出结构化 JSON，且支持分页/截断。
- **兼容 Codex**：提供 Codex 连接方式、tool schema、错误码表与示例请求。

### 2.2 非目标（本期不做）
- 不做资产编辑/回写/打包。
- 不做“完整蓝图节点图可视化”。
- 不要求覆盖所有 UE 变体（以 FModel 已支持范围为准）。

---

## 3. 总体方案与关键决策

### 3.1 通讯方式选择
建议优先 **HTTP（127.0.0.1）**：
- Codex/Host 侧更容易接入（跨语言）
- 调试简单（curl/Postman）

备选：Windows Named Pipe（更安全但接入稍复杂）。

> 备注：本文档以 HTTP 为主；Named Pipe 可按同一工具层抽象替换传输层。

### 3.2 安全策略（必须）
- 仅绑定 `127.0.0.1`
- `Authorization: Bearer <token>`（随机生成，支持持久化）
- 写出工具默认禁用；启用后仅允许写入 `UserSettings.Default.OutputDirectory` 子目录

---

## 4. 生命周期与状态机

### 4.1 状态机
- `NotStarted`：未启动监听
- `Listening`：监听中，但未关联 Provider
- `ProviderInitializing`：FModel 正在初始化 Provider
- `Ready`：Provider 就绪，可执行解析/查询
- `ShuttingDown`：退出中

### 4.2 启动时机（建议实现）
- `App.OnStartup()`：启动 Listener（轻量），进入 `Listening`
- `MainWindow.OnLoaded()`：
  - 在 `CUE4Parse.Initialize()`、`UpdateProvider(true)`、`InitMappings()` 完成后：
    - `McpRuntime.Attach(ApplicationService.ApplicationView.CUE4Parse)`
    - 状态置为 `Ready`

### 4.3 退出
在 `AppExit`/窗口关闭时 `Stop()` Listener，等待正在执行请求在超时内结束。

---

## 5. 模块划分（工程结构建议）

在 `FModel` 项目中新增命名空间（建议）：

- `FModel.Mcp`
  - `McpHost`：HTTP listener + 路由
  - `McpRuntime`：状态机、就绪门闩、引用注入
  - `Tools/`：各工具 handler
  - `Security/`：token、鉴权、路径沙箱
  - `Models/`：请求/响应 DTO
  - `Index/`：可选索引缓存（后续）

**依赖原则**：
- `FModel.Mcp` 只依赖 FModel 现有 ViewModel/Settings（只读调用），不反向影响 UI。

---

## 6. 并发、超时、分页（必须落地）

### 6.1 并发限制
为避免内存峰值与磁盘抖动，建议：
- 全局并发上限 `MaxConcurrentRequests = 2~4`
- 细分：`LoadPackage` 类操作单独限流（可用 `SemaphoreSlim`）

### 6.2 超时
每个工具支持 `timeout_ms`（默认 30_000），到期返回：
- `ok=false`
- `error.code="timeout"`
- 若可返回部分结果：`meta.truncated=true`

### 6.3 分页/游标
所有可能返回大量结果的工具必须支持：
- `limit`（默认 50，最大 500）
- `cursor`（不透明字符串或 `offset`）
输出：
- `meta.next_cursor`（若还有更多）
- `meta.truncated=true`

---

## 7. MCP 工具协议（HTTP 版）

### 7.1 端点
- `POST /mcp`：统一入口（JSON-RPC 风格）

#### 请求格式
```json
{
  "id": "req_123",
  "method": "asset_search",
  "params": { }
}
```

#### 响应格式（统一）
```json
{
  "id": "req_123",
  "ok": true,
  "data": {},
  "error": null,
  "meta": {
    "elapsed_ms": 12,
    "truncated": false,
    "next_cursor": null
  }
}
```

### 7.2 错误码表（必须）
- `not_ready`：Provider 未就绪
- `unauthorized`：token 无效
- `invalid_params`：参数校验失败
- `not_found`：资源/对象不存在
- `parse_error`：解析失败
- `timeout`：超时
- `internal_error`：未知异常（要求日志有 request_id）

---

## 8. 工具清单（最小可用集，MVP）

> 设计目标：让 Codex 通过少量工具组合实现“反复查询→缩小范围→深挖细节”。

### 8.1 基础与能力发现

#### 8.1.1 `get_status`
**用途**：Codex 在任何操作前先确认 Ready、版本、容器数等。

**params**：`{}`

**data**：
- `state`: `"listening" | "provider_initializing" | "ready" | "error"`
- `project_name`: string
- `game_version`: string（可用 `Provider.Versions.Game` + `Platform`）
- `mounted_vfs_count`: number
- `unloaded_vfs_count`: number
- `file_count`: number
- `mappings_loaded`: boolean（若可判断）
- `wwise_ready`: boolean（Lazy 是否已创建不重要；能否解析为准）

#### 8.1.2 `get_capabilities`
**用途**：返回工具列表与限制（写出是否启用、最大并发、最大 limit 等）。

---

### 8.2 资源定位 / 资产架构

#### 8.2.1 `asset_search`
**用途**：按关键词/正则定位文件（uasset/umap/bin/wem/bnk 等）。

**params**：
- `query`: string（substring 匹配）
- `regex`?: string（可选，启用正则）
- `path_prefix`?: string（如 `FortniteGame/Content/UI/`）
- `ext`?: string 或 string[]（如 `["uasset","umap"]`）
- `limit`?: number
- `cursor`?: string

**data**：
- `matches`: array of
  - `path`: string（Provider 虚拟路径）
  - `name`: string
  - `ext`: string
  - `size`?: number（如果能取到）
- `stats`: { `scanned`: number }

#### 8.2.2 `asset_get_refs`
**用途**：给定资产，返回引用关系（用于“资产架构/依赖链”）。

**params**：
- `package_path`: string（必须是 Provider 内路径）

**data**：
- `refs`: array（至少包含 `path`，可附 `kind`/`reason`）

> 实现建议：复用 `Provider.ScanForPackageRefs(entry)`（FModel 已用作引用查找）。

---

### 8.3 数据表（DataTable/CurveTable）

#### 8.3.1 `datatable_rows`
**用途**：列出 DataTable 行名、可选返回前 N 行摘要。

**params**：
- `uasset_path`: string
- `limit_rows`?: number
- `cursor`?: string

**data**：
- `row_struct`?: string
- `row_names`: string[]
- `preview_rows`?: object（可选：行名→行数据摘要）

#### 8.3.2 `datatable_get_row`
**用途**：按 rowKey 精确取一行（给 AI 继续追踪字段引用）。

**params**：
- `uasset_path`: string
- `row_key`: string
- `comparison`?: `"ordinal" | "ordinal_ignore_case"`（默认 ignore case）

**data**：
- `row_struct`?: string
- `row`: object

---

### 8.4 蓝图逻辑（伪代码）

#### 8.4.1 `blueprint_decompile`
**用途**：输出“蓝图大致逻辑”伪代码文本（最适合 AI 阅读/总结）。

**params**：
- `uasset_path`: string（Blueprint/含 Class 的包）
- `max_chars`?: number（默认 50_000）

**data**：
- `cpp_pseudo`: string
- `truncated`: boolean

> 实现建议：复用 `CUE4ParseViewModel.Decompile(GameFile entry)` 的核心逻辑（`UClass.DecompileBlueprintToPseudo(...)`）。

---

### 8.5 Wwise：ID/乱码映射与事件解析

#### 8.5.1 `wwise_event_resolve`
**用途**：给定 `UAkAudioEvent` 的 uasset，解析出对应 `wem` 清单，并返回“建议文件名”（debugName）。

**params**：
- `event_uasset_path`: string
- `limit`?: number
- `cursor`?: string

**data**：
- `wems`: array of
  - `wem_id`?: number（若可解析）
  - `output_path`: string（含 debugName 的建议路径，来自 WwiseProvider）
  - `extension`: `"wem"`
  - `language`?: string
- `stats`: { `count`: number }

#### 8.5.2 `wwise_wem_lookup`
**用途**：输入 `wem_id`，返回候选 debugName/来源（如果能从已缓存 hierarchy/media 中定位）。

**params**：
- `wem_id`: number

**data**：
- `candidates`: array of { `output_path`: string, `source`?: string }

---

## 9. 可选增强（Phase 2）

### 9.1 资产索引缓存（提升搜索性能）
- 启动后在后台构建 `path → (ext, size, tags)` 索引
- 支持 `path_prefix` 快速过滤
- TTL / 版本签名：绑定 `Provider.ProjectName + MountedVfsCount + MappingsHash`（若可得）

### 9.2 蓝图更细粒度（按函数/字节码行）
复用 `CUE4Parse.UE4.Objects.UObject.BlueprintDecompiler.BlueprintDecompilerUtils.GetLineExpression(...)` 抽取：
- `function_name`
- `lines[]`（行表达式）
- `calls[]`（被调用函数/类）

---

## 10. Codex 接入说明（操作手册）

> 本节目标：外包交付时，能让 Codex “开箱即用”。

### 10.1 运行方式
1. 启动 FModel
2. 在设置中启用 `EnableMcp`（或默认开启，视你策略）
3. 在状态栏/日志中显示：
   - `MCP listening on 127.0.0.1:<port>`
   - `MCP token: <token>`（建议只显示一次，并提供“复制”按钮）

### 10.2 连接信息（Host 侧）
- Server URL：`http://127.0.0.1:<port>/mcp`
- Header：`Authorization: Bearer <token>`

> 注：不同 Codex Host 的 MCP 配置文件格式可能不同，本项目以“HTTP + Bearer Token”作为稳定契约。若 Host 仅支持 stdio，则增加一个轻量“桥接进程”（可选，不在 MVP 内）。

---

## 11. 验收标准（外包必测）

### 11.1 启动与就绪
- FModel 启动后 2 秒内 MCP 开始监听（`get_status.state=listening` 或 `provider_initializing`）
- Provider 初始化完成后 `get_status.state=ready`，并包含正确的 `project_name`、`file_count`

### 11.2 功能
- `asset_search("DataTable")` 能返回合理数量匹配项（在有该资产的游戏上）
- `blueprint_decompile(<某bp>)` 返回非空伪代码
- `datatable_get_row(<某表>, <某行>)` 返回字段对象
- `wwise_event_resolve(<某event>)` 返回 `output_path` 包含 debugName（如果游戏/资产提供）

### 11.3 稳定性
- 连续 200 次请求无崩溃
- 并发 4 请求时 UI 不冻结（窗口可拖动、日志可滚动）

---

## 12. 风险与对策

- **许可证**：FModel 为 GPL-3；进程内集成本质属于 FModel 项目派生，分发时需遵循 GPL。若你要把 MCP 模块独立分发到闭源产品，需另行评估并可能改为“外部进程 + Apache 组件”方案。
- **不同游戏差异**：AES/Mappings/版本差异由 FModel 现有设置解决，MCP 不额外引入配置复杂度。
- **大包扫描性能**：必须做分页与索引缓存（Phase 2）。

---

## 13. 附：工具参数 JSON Schema（简版，便于实现）

> 说明：这里给的是实现侧/调用侧对齐用的“简版 schema”。最终可在 `get_capabilities` 中返回完整机器可读 schema。

### 13.1 `asset_search`
```json
{
  "type": "object",
  "required": ["query"],
  "properties": {
    "query": { "type": "string", "minLength": 1 },
    "regex": { "type": "string" },
    "path_prefix": { "type": "string" },
    "ext": {
      "oneOf": [
        { "type": "string" },
        { "type": "array", "items": { "type": "string" } }
      ]
    },
    "limit": { "type": "integer", "minimum": 1, "maximum": 500, "default": 50 },
    "cursor": { "type": "string" },
    "timeout_ms": { "type": "integer", "minimum": 1, "maximum": 120000, "default": 30000 }
  }
}
```

### 13.2 `blueprint_decompile`
```json
{
  "type": "object",
  "required": ["uasset_path"],
  "properties": {
    "uasset_path": { "type": "string", "pattern": ".*\\.(uasset|umap)$" },
    "max_chars": { "type": "integer", "minimum": 1000, "maximum": 500000, "default": 50000 },
    "timeout_ms": { "type": "integer", "minimum": 1, "maximum": 300000, "default": 60000 }
  }
}
```

### 13.3 `datatable_get_row`
```json
{
  "type": "object",
  "required": ["uasset_path", "row_key"],
  "properties": {
    "uasset_path": { "type": "string", "pattern": ".*\\.uasset$" },
    "row_key": { "type": "string", "minLength": 1 },
    "comparison": { "type": "string", "enum": ["ordinal", "ordinal_ignore_case"], "default": "ordinal_ignore_case" }
  }
}
```

### 13.4 `wwise_event_resolve`
```json
{
  "type": "object",
  "required": ["event_uasset_path"],
  "properties": {
    "event_uasset_path": { "type": "string", "pattern": ".*\\.uasset$" },
    "limit": { "type": "integer", "minimum": 1, "maximum": 500, "default": 100 },
    "cursor": { "type": "string" }
  }
}
```

