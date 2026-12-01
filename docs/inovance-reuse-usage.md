# 汇川离线复用使用说明（AutoShop/H3U 与 InoProShop）

适用修订：`INV-REUSE-20261130`（契约见 `docs/inovance-reuse-contracts.md`，调研见 `docs/inovance-mcp-reuse-research.md`）。

**状态声明**：本说明只覆盖"可复用的离线工程功能 + 显式本地配置 + 只读门禁"这一层。它**不**表示整体技术架构完成，也**不**表示任何真机、原厂 IDE 或原生编译已经验收。启用配置只代表"用户显式允许在本机尝试"，不代表 IDE/CPU 被认证。

## 1. 复用的源码范围

| 类别 | 位置 | 性质 |
|---|---|---|
| AutoShop/H3U 社区实现 | `tools/InovanceAutoShop/upstream/**`（21 个文件） | MIT 源码**原样**导入，未修改 |
| AutoShop 受约束包装器 | `tools/InovanceAutoShop/autoshop_worker.py` | 本项目新增；只暴露离线工程操作白名单 |
| InoProShop 单次离线驱动 | `tools/InoProShopReuse/offline_driver.py` | **行为复用 + 重写**，未逐字复制上游文件 |
| LIMIT bundle | 未导入 | 无明确开源许可，**不复制**，只在 `tools/InoProShopReuse/NOTICE.md` 记录其来源链 |
| C# 适配层 | `src/PlcMcp.Engineering/Inovance/**`、`src/PlcMcp.Server/Governance/InovanceReuseConfigurationFile.cs`、`src/PlcMcp.Server/Mcp/McpToolRouter.InovanceReuse.cs` | 本项目新增 |

不安装上游 MCP Server、不引入上游运行时依赖、不下载任何二进制。

### 1.1 被包装器禁止暴露的上游能力

`autoshop_worker.py` 只转发 18 个离线工程 operation，**不**暴露 `serve`、`native_compile_probe`/native probe、任意代码执行；原厂 DLL 只由上游原生 host 在子进程中调用，指纹门不降低。

## 2. 来源、版本与哈希

### 2.1 固定修订

| 上游 | 修订 | 许可 | 本地许可文件 |
|---|---|---|---|
| `JonathanChan-geek/autoshop-mcp` | `3b511a9be8b7b814223d96f1a84feb73181977a4`（0.4.0） | MIT，Copyright (c) 2026 JonathanChan-geek | `tools/InovanceAutoShop/LICENSE` |
| `x2124824695-stack/inoproshop-mcp` | `78a8f0caaabd63c4a73e3820f7c9006bffb61b8b`（标题 Improved 1.1，`package.json` 1.1.2） | MIT，Copyright (c) 2025 | `tools/InoProShopReuse/LICENSE`（上游 `NOTICE.md` 逐字保留在 `tools/InoProShopReuse/NOTICE.md`） |
| `LIMIT-LMT/InoProShop_LIMIT_MCP` | `292bd557dbd39d89acbc6913a49967dcecf348ce` | 无明确开源许可 | 无（**不复制**任何文件） |

`tools/InoProShopReuse/NOTICE.md` 同时保留了上游声明的更早来源链（`luke-harriman/Codesys-MCP` / `codesys-mcp-persistent` 0.6.3），MIT 条件要求该链条继续保留，不得删除。

### 2.2 已复算的哈希（本次交付前，只读计算）

| 对象 | SHA-256 |
|---|---|
| `tools/InovanceAutoShop/upstream/**` 全部 21 个文件 | 与 `tools/InovanceAutoShop/UPSTREAM.md` 清单逐项比对：**21/21 一致**（大小 + SHA-256，0 差异） |
| `tools/InovanceAutoShop/upstream/src/autoshop_mcp/native/profile.json` | `156ccb3094b2fa59f148a8af54b2eaa5a9dab3e32e6893c9c29b10a19318d7f0` |
| `tools/InovanceAutoShop/autoshop_worker.py` | `4747e32ed7b600d50ec913b65f60c3e9cee7a817fe1e7848efcde33d01a02591` |
| `tools/InoProShopReuse/offline_driver.py` | `fcfbd821f74000a260f1ae18f1634b949da75a5be6d30b4c40a94aff59f581b0` |

`InoProShopDriverSha256` **必须**填实际文件哈希；`offline_driver.py` 一旦被修改（例如升级），必须重新计算并同步配置，否则 doctor 报 `inoproshop_driver_*` 失败。

### 2.3 H3U profile 与版本门禁

- profile 文件：`tools/InovanceAutoShop/upstream/src/autoshop_mcp/native/profile.json`（即导入目录内的相对路径 `upstream/src/autoshop_mcp/native/profile.json`，配置里必须写成绝对路径）。
- profile 标识：`h3u-4.10.2.4-local-1`；`AutoShopRuntimeDoctor` 要求 profile SHA-256 精确等于固定值 `156ccb3094b2fa59f148a8af54b2eaa5a9dab3e32e6893c9c29b10a19318d7f0`，再解析 model/version，并要求 profile 声明四个 DLL 和可解析的 `mfc90.dll`。
- 任何改过的 profile（包括改版本字符串或 DLL 哈希）都会以 `profile_fingerprint_mismatch` 拒绝；本机四个 DLL 与 MFC runtime 均须再通过逐文件哈希门。
- **本机现状：四个 DLL 全部不匹配**（AutoShop 显示版 V4.12.0.2，候选 profile 为 4.10.2.4）。因此原生操作在本机预期返回 `unsupported`。这是设计行为，**不允许**通过改 profile 哈希、改版本字符串或替换 profile 文件绕过。
- 本机 InoProShop 安装证据：调研阶段未在注册表/常见安装路径找到，**未确认**存在可用 IDE。

## 3. 启用方式

```text
PlcMcp.Server [--config <readonly-targets.json>] ... --inovance-reuse-config <absolute-json-file>
```

- 只有提供 `--inovance-reuse-config` 才会注册 `plc_inovance_*` 工具并创建作业服务；缺省完全不暴露，也不读任何全局设置。
- 配置路径必须**完全限定**（绝对）；文件必须存在且 ≤ 1 MiB。
- 加载规则（`src/PlcMcp.Server/Governance/InovanceReuseConfigurationFile.cs:15-36`）：JSON 根必须是对象；**重复字段**和**未知字段**一律拒绝（`JsonUnmappedMemberHandling.Disallow`）。
- 校验规则（同文件 `Validate`，第 38-83 行）：

| 规则 | 要求 |
|---|---|
| 路径 | `WorkspaceRoot`、`StateRoot` 必需；其余路径字段非空时必须绝对 |
| 目录不重叠 | `WorkspaceRoot` 与 `StateRoot` 不得相同或互相包含 |
| 至少一组后端 | `AutoShopWorkerPath` 或 `InoProShopExecutablePath` 至少配置一个 |
| AutoShop 组完整性 | 配了 `AutoShopWorkerPath` 就必须同时有 `PythonExecutablePath`、`AutoShopProfilePath`、`AutoShopInstallDirectory` |
| AutoShop 组反向约束 | 未配 `AutoShopWorkerPath` 却配了 `AutoShopProfilePath`/`AutoShopInstallDirectory` 时拒绝 |
| InoProShop 组完整性 | 配了 `InoProShopExecutablePath` 就必须有 `InoProShopDriverPath`、非空 `InoProShopProfile`、非空 `InoProShopVersion`、64 位十六进制 `InoProShopDriverSha256` |
| InoProShop 组反向约束 | 未配 exe 却配了 driver/profile/version/sha 时拒绝 |
| 取值范围 | `TimeoutSeconds` ∈ [1, 3600]；`MaxOutputBytes` ∈ [1024, 4194304] |
| 默认值 | `EnableOfflineBuild=false`，`TimeoutSeconds=120`，`MaxOutputBytes=4194304` |

`WorkspaceRoot` 不存在时由 `ReuseWorkspace` 创建（`src/PlcMcp.Engineering/Inovance/Workspace/ReuseWorkspace.cs:66-77`）；`StateRoot` 由作业服务持久化使用，必须可写，并且配置校验要求它与 workspace 不重叠。文件/安装是否存在**不由配置校验判断**，而是由 doctor 判断。

### 3.1 配置字段（与 `ReuseConfiguration` 一一对应）

| JSON 字段 | 含义 | 何时必需 |
|---|---|---|
| `workspaceRoot` | 所有源工程与工作副本的唯一根；路径参数必须落在其内 | 必需 |
| `stateRoot` | 服务端状态目录（作业记录等），不得与 workspace 重叠 | 必需 |
| `pythonExecutablePath` | 运行包装器的解释器；实际以 `-I -B <worker>` 启动 | AutoShop 组必需 |
| `autoShopWorkerPath` | `tools/InovanceAutoShop/autoshop_worker.py` | 启用 AutoShop 后端 |
| `autoShopProfilePath` | H3U profile JSON（见 2.3） | AutoShop 组必需 |
| `autoShopInstallDirectory` | 原厂 AutoShop 安装目录（DLL 指纹基准） | AutoShop 组必需 |
| `inoProShopExecutablePath` | InoProShop IDE 可执行文件 | 启用 InoProShop 后端 |
| `inoProShopProfile` | 传给 IDE 的 `--profile=` 值，必须与安装版本匹配 | InoProShop 组必需 |
| `inoProShopVersion` | 期望的 exe **文件版本**（与 `FileVersionInfo.FileVersion` 精确比较，忽略大小写） | InoProShop 组必需 |
| `inoProShopDriverPath` | `tools/InoProShopReuse/offline_driver.py` 绝对路径 | InoProShop 组必需 |
| `inoProShopDriverSha256` | 上述 driver 的 64 位 SHA-256 | InoProShop 组必需 |
| `enableOfflineBuild` | 是否允许任何**变更/构建**操作；默认 `false` | 可选 |
| `timeoutSeconds` | 单次子进程超时 | 可选 |
| `maxOutputBytes` | 单次子进程输出上限 | 可选 |

## 4. 推荐示例配置（仅 AutoShop 完整组，默认关闭变更）

`profiles/inovance-reuse.example.json`（可直接作为 `--inovance-reuse-config` 的起点）：

```json
{
  "workspaceRoot": "D:\\PLCmcp-work\\inovance\\workspace",
  "stateRoot": "D:\\PLCmcp-work\\inovance\\state",
  "pythonExecutablePath": "E:\\my_project\\AI\\jobs\\Python311\\python.exe",
  "autoShopWorkerPath": "D:\\PLCmcp\\tools\\InovanceAutoShop\\autoshop_worker.py",
  "autoShopProfilePath": "D:\\PLCmcp\\tools\\InovanceAutoShop\\upstream\\src\\autoshop_mcp\\native\\profile.json",
  "autoShopInstallDirectory": "D:\\Inovance Control\\AutoShop",
  "enableOfflineBuild": false,
  "timeoutSeconds": 120,
  "maxOutputBytes": 4194304
}
```

说明：

- 示例**不含** InoProShop 组，因此 `plc_inovance_submit` 的 `backend` 只能是 `autoshop-h3u`。
- `workspaceRoot`/`stateRoot` 是占位目录：`workspaceRoot` 由 `ReuseWorkspace` 在首次使用时创建；`stateRoot` 供作业服务持久化状态，需保证目录可写（其创建由作业服务负责，未在配置加载阶段创建）。两者都不应位于任何真实工程内部。
- `autoShopInstallDirectory` 是调研时确认存在的本机安装目录（`D:\Inovance Control\AutoShop`），仅用于只读指纹比对；本机 DLL 不匹配，原生操作预期 `unsupported`。
- `pythonExecutablePath` 为本机 `py -3` 解析到的 3.11.9 解释器；换机器必须改成该机实际路径。
- `enableOfflineBuild=false` 时所有变更/构建操作返回 `offline_build_disabled`，只有只读 operation 可用。需要变更时再显式改 `true`。

## 5. InoProShop 完整组（文档示例，需替换占位值）

```json
{
  "workspaceRoot": "D:\\PLCmcp-work\\inovance\\workspace",
  "stateRoot": "D:\\PLCmcp-work\\inovance\\state",
  "inoProShopExecutablePath": "D:\\<InoProShop 安装目录>\\InoProShop.exe",
  "inoProShopProfile": "<安装版本对应的 profile 名，原样传给 --profile=>",
  "inoProShopVersion": "<上述 exe 的 FileVersion，必须逐字符匹配>",
  "inoProShopDriverPath": "D:\\PLCmcp\\tools\\InoProShopReuse\\offline_driver.py",
  "inoProShopDriverSha256": "fcfbd821f74000a260f1ae18f1634b949da75a5be6d30b4c40a94aff59f581b0",
  "enableOfflineBuild": false,
  "timeoutSeconds": 300,
  "maxOutputBytes": 4194304
}
```

- 尖括号项**必须**替换为真实值，不得猜测：`inoProShopVersion` 来自 `FileVersionInfo.FileVersion`（`src/PlcMcp.Engineering/Inovance/InoProShop/InoProShopInstallationInspector.cs:249-250`），`inoProShopProfile` 必须是该安装实际接受的 profile 名。
- 该组启用后 `backend` 可为 `inoproshop`；但**所有** InoProShop operation（含 `inspect`、`read_pou`、`compile`）都会启动 IDE 并受 `enableOfflineBuild` 门控，示例中先留 `false`，确认门禁行为后再按需开启。
- driver SHA 随 `offline_driver.py` 变化必须同步更新（当前值见 2.2）。

## 6. MCP 工具

只有配置成功后才会注册以下 4 个工具（`src/PlcMcp.Server/Mcp/McpToolRouter.InovanceReuse.cs`）：

| 工具 | 参数 | 语义 |
|---|---|---|
| `plc_inovance_submit` | `backend`（`autoshop-h3u` \| `inoproshop`）、`operation`、可选 `arguments`（对象，≤64 KiB 文本） | 入队一个离线作业并立即返回 `jobId`、`state`、`pollWith`；**不等待** IDE/编译 |
| `plc_inovance_get_job` | `jobId`（也接受 `job_id`） | 只读查询状态与结果；不重跑、不启动 IDE |
| `plc_inovance_cancel_job` | `jobId` | 请求取消，返回观察到的状态；**取消不是回滚** |
| `plc_inovance_list_jobs` | 无 | 按创建顺序列出作业 |

工具层硬约束：`backend` 只接受两个冻结 id；`operation` 只接受小写字母/数字/下划线（≤64 字符），并拒绝 `download`/`upload`/`online`/`force`/`run`/`stop`/`start`/`reset`/`serve`/`attach`/`connect`/`session`/`exec`/`script`/`python`/`shell`/`cmd`/`powershell` 等名字；未知顶层参数一律拒绝。权威白名单仍在后端/包装器内（失败关闭）。

### 6.1 AutoShop（`backend=autoshop-h3u`）可用 operation

只读：`capabilities`、`project_inspect`、`il_read`、`project_search`、`project_xref`、`project_audit`、`project_diff`、`symbols_read`（最后一项需 DLL 门禁）。

变更/构建（需 `enableOfflineBuild=true`，且都写入**新副本**）：`il_patch_copy`、`il_batch_patch_copy`、`package_project`、`project_export`、`native_compile_copy`、`ld_to_il_copy`、`il_to_ld_copy`、`symbols_patch_copy`、`project_build_copy`、`project_convert_all_copy`。

参数角色（`src/PlcMcp.Engineering/Inovance/AutoShop/AutoShopOperationCatalog.cs`）：

- 源目录：`project`（`project_diff` 用 `before` + `after`），必须是 workspaceRoot 内已存在的目录。
- 新路径：`dest`（或 `package_project` 的 `out_zip`），必须在 workspaceRoot 内、**尚不存在**、且与源分离。
- `file` 只能是不含路径的工程内文件名（basename）。
- `install_dir` 由配置决定，调用方传入会被丢弃。

### 6.2 InoProShop（`backend=inoproshop`）可用 operation

`inspect`、`read_pou`、`set_pou_code`、`compile`、`export`，以及只读别名 `doctor`。

- 每个 operation 的 `arguments` **都必须**包含 `project`（workspaceRoot 内以 `.project` 结尾的源工程文件）和 `dest`（新建、与源目录不重叠的工作副本目录）。
- `read_pou`/`set_pou_code` 需要 `pouPath`（`/` 分隔，如 `Application/PLC_PRG`）。
- `set_pou_code` 还需 `expectedHash`（64 位 SHA-256）以及 `declaration` 和/或 `implementation`。
- `export` 还需 `outputPath`（相对工作副本内部，且必须尚不存在）。
- 未知参数键直接拒绝，不会透传给 IDE。

## 7. doctor 的只读语义（含当前实现差异）

- `backend=autoshop-h3u` 或 `inoproshop` + `operation=doctor` 都由持久化作业层路由到该后端的 `DoctorAsync`；只读且不启动 IDE/原生 host。AutoShop 逐次核对固定 profile 与 DLL/MFC runtime 的 SHA-256；InoProShop 逐次检查 exe 版本、profile 参数及 driver SHA。全部静态检查通过仅表示本地指纹/配置匹配，不表示 IDE 或编译器通过。
- 任一 native AutoShop operation 在进程启动前也会重新执行同一个静态 doctor；结果不缓存。失败时返回 `unsupported` 并携带 doctor 证据。

## 8. 预期失败（不要当成缺陷）

| code | 触发条件 | 处置 |
|---|---|---|
| `operation_rejected` | operation 不在对应后端白名单 | 改用第 6 节的 operation 名 |
| `offline_build_disabled` | 变更/构建操作遇到 `enableOfflineBuild=false` | 确认风险后显式开启 |
| `profile_fingerprint_mismatch` | AutoShop profile 不等于审查过的固定 profile 文件 | 恢复仓库固定 profile；不要修改哈希 |
| `unsupported` | AutoShop DLL/MFC SHA-256 与固定 profile 不匹配（本机即此情形） | 换合法匹配的安装；**不得改哈希绕过** |
| `path_rejected` | 路径逃逸 workspace、指向链接、目标已存在或与源重叠 | 用 workspace 内的新目录 |
| `workspace_not_configured` | workspaceRoot 不可用 | 修配置 |
| `source_changed` | 变更操作改动了源工程 | 视为失败，检查包装器/上游行为 |
| `build_evidence_failed` | 上游声称成功但证据不足（未观察到完成信号/诊断不全） | 视为失败，不采信退出码 |
| `outcome_unknown` | 超时或输出超限 | **不重放**，见第 9 节 |
| `project_not_project_file` / `project_required` / `dest_required` | InoProShop 参数缺失或源不是 `.project` | 补参数 |
| `working_copy_failed` / `working_copy_incomplete` | 工作副本创建失败或缺工程文件 | 检查磁盘/权限 |
| `output_path_conflict` | `export` 的 `outputPath` 已存在 | 换新路径 |
| `runner_not_configured` | 宿主未接进程运行器 | 配置/接线问题 |
| `inoproshop_*` | doctor 的静态检查失败 | 按 7 节逐项修正 |

## 9. 超时、取消与"未知作业不重放"

- 超时或输出超限 → 结果 `outcomeUnknown=true`，**不自动重试**、**不自动重放**；已写出的工作副本/证据保留供人工检查。
- `plc_inovance_cancel_job` 只是请求取消；取消**不是回滚**，不保证源工程/工作副本恢复原状。
- 作业服务为单后端串行；服务重启后**不会**重放未知请求，未知状态的作业只能人工核对。
- 任何自动重试、脚本化重试循环都违反本契约。

## 10. 状态与轮询

- `plc_inovance_submit` 立即返回 `jobId`/`state`/`createdAt`；随后用 `plc_inovance_get_job` 轮询，`completedAt` 非空即表示该作业已结束，`result` 为 `ReuseResult`（`success`/`code`/`message`/`data`/`outcomeUnknown`/`nativeCompiled`）。
- `state` 是服务端作业簿记字段，只描述排队/执行/结束的簿记过程；**不得**用它推断硬件、CPU 或原厂编译结果。
- `plc_inovance_list_jobs` 只反映本服务进程已知的作业。

## 11. 工作目录与工作副本

- 所有源工程必须位于 `workspaceRoot` 之内；工作副本由服务端在 `workspaceRoot` 内新建，源工程**永不**被修改（变更操作前后都会快照比对）。
- `dest`/`out_zip` 必须不存在；服务端从不覆盖已有目录/文件。
- 真实工程请**复制**进 workspace 后再操作，不要直接把生产工程目录配成 `workspaceRoot`。
- 配置目录（`workspaceRoot`、`stateRoot`）不应位于 IDE 安装目录或工程目录内部。

## 12. 合成验收 vs 真实验收

**已完成的（合成/静态）**

- 配置加载与校验、后端白名单、路径守卫、超时/取消和证据门禁均有源码与单测覆盖。
- 最终 Release 构建成功；`PlcMcp.Tests` 441 通过/1 跳过，`PlcMcp.Engineering.Tests` 756 通过/5 跳过，合计 1197 通过、0 失败、6 跳过。AutoShop wrapper Python 测试 35 通过，InoProShop driver 测试 60 通过。
- 独立只读 QA 未发现 P0–P3 缺陷；少量 P4 防御/一致性建议不阻断本轮交付。

**已实测（本机离线）**

- AutoShop H3U 只读 doctor 对固定 4.10.2.4 profile 返回 `native_runtime_unavailable`；本机四个 DLL 摘要不匹配。因此新复用后端的 H3U native operation 未执行，必须保持 `unsupported`，不得改 profile 绕过。
- 本机 AutoShop V4.12.0.2 使用只读模板 `Template A1.hcpp`，在 scratch 新工程上完成生成、打开、编译并重开；观察到新的稳定解密 `.compile` 工件。工件 SHA-256、模板哈希和安装二进制前后哈希已记录在 `docs/inovance-verification-baseline.md` 对应补充段。
- H5U daemon 从完整安装目录副本在 scratch 启动；双 loopback 端口健康，Modbus probes、D100/M0/X0/R100 读取质量均为 `Good`。vendor monitor 收到调用回执但 `Delivered=0`，继续明确返回 `Unsupported`。
- 测试只用工作副本和本机模拟器副本；未连接实体 PLC、写寄存器、下载、Force 或 RUN/STOP。AutoShop/daemon 均由 ownership cleanup 停止，端口释放。

**仍未验证（不得声称通过）**

- H3U 固定 profile 对应的原生复用编译；当前安装不满足指纹门。
- IDE 编译器零错误诊断、完整程序块覆盖、原生 LD 语义/机器码正确性和生成程序实际执行。GUI 编译证据只证明观察到工件。
- InoProShop：本机未确认安装；真实 IDE/CODESYS ScriptEngine 联测未执行，Python 2.7/IronPython 目标未执行。
- 物理 PLC 行为及任何实体设备验收。新复用后端的 `nativeCompiled=true` 不得由历史 mock 结果推出。

## 13. 明确不做的事

不连接 PLC、不下载/上传、不 Force、不 RUN/STOP、不启用在线模式、不附加已打开的 IDE 会话、不执行任意脚本/代码、不安装系统依赖或第三方 MCP、不写注册表、不修改厂商安装目录。生产数据库与真实设备默认只读且不在本功能范围内。
