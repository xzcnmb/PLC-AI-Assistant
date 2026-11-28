# 使用说明与接口参考

## 1. 运行环境要求

- .NET 10 SDK（或 `.NET 9.0.200+`，用于识别 `PlcMcp.slnx` 解决方案格式；`.NET 8 SDK` 不支持 `.slnx`）与 .NET 8 运行时（用于直接运行 `net8.0` 目标程序与测试；缺少 .NET 8 运行时时可设置 `DOTNET_ROLL_FORWARD=Major`）
- Windows 10/11 x64 环境
- 编码支持：UTF-8 终端输入与输出

## 2. 编译与运行

在项目根目录构建解决方案：

```cmd
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\Initialize-PlcopenTc6Schema.ps1
dotnet build PlcMcp.slnx -c Release
```

首次构建前初始化固定官方 PLCopen TC6 XSD；该文件不随 Git 分发。已有正确文件可离线校验，缺失时导出保持关闭，详见 [Schema 设置](plcopen-schema-setup.md)。

运行全部测试（包含适配器契约、模拟状态机、安全策略与 MCP 协议测试）：

```cmd
dotnet test PlcMcp.slnx -c Release
```

启动 MCP 服务（采用默认配置，加载 Siemens、Omron、Mitsubishi、Inovance、Keyence 五个模拟目标）：

```cmd
dotnet src\PlcMcp.Server\bin\Release\net8.0\PlcMcp.Server.dll
```

## 3. 只读配置模式

若要连接真实物理设备，需通过 `--config` 指定只读配置文件，示例如下：

```cmd
dotnet src\PlcMcp.Server\bin\Release\net8.0\PlcMcp.Server.dll --config profiles\readonly.example.json
```

在只读配置模式下：
- 所有物理目标的 `canWrite` 属性必须显式设置为 `false`；
- 写操作工具 `plc_plan_write` 与 `plc_apply_write` 将不会在工具列表中注册；
- 目标发生连接失败时，将诚实返回错误信息，绝不会静默回退至模拟目标。

当前可用传输：`S7Comm`、`Fins`、`Slmp`、`ModbusTcp`、`KvHostLinkTcp`/`KvCommTcp`（Keyence 8501/8500）、`ModbusTcp`（Inovance 显式映射）、`OpcUa`。OPC UA 目标填 `transport: "OpcUa"`（默认端口 4840），标签 `nativeAddress` 填 NodeId；匿名只读会话、每批独立会话，服务器证书必须已在本机信任库（PKI 根默认 `%LOCALAPPDATA%\PlcMcp\opcua-pki`，可用 `PLCMCP_OPCUA_PKI_ROOT` 重定向），未知证书以 `OPCUA_CERTIFICATE_UNTRUSTED` 失败而非自动降级；不支持写、订阅与用户名/证书身份认证会话（endpoint 安全为默认要求，浏览与读取流程见第 3.1 节）。分品牌状态见[品牌覆盖路线图](plc-vendor-coverage-roadmap.md)。

### 3.1 OPC UA 浏览与读取工作流（`plc_opcua_browse`）

只读示例配置：[profiles/opcua.example.json](../profiles/opcua.example.json)。其中 `host`、`endpointUrl` 与全部 NodeId 均为文档保留占位值，未经现场验证。完整链路分四步：

1. **配置 endpoint**：`transport: "OpcUa"`（默认端口 4840）。可选 `endpointUrl` 填绝对 `opc.tcp://` URI 并保留路径后缀（网关常见 `/UA/Server` 形态），此时 `host`/`port` 仍须填写用于校验与端口规范化。`opcUaUseSecurity` 默认 `true`，即默认要求安全 endpoint；服务端只解析到未加密 endpoint 时直接失败，不会降级。
2. **在线浏览**：调用 `plc_opcua_browse` 并传入 OPC UA 目标的 `targetId`。起点 `nodeId` 可选，默认 `i=85`（ObjectsFolder）；`maxDepth` 默认 1、上限 4，`maxNodes` 默认 100、上限 500，越界取值直接报错（不会被静默夹紧）。返回的每个节点行含 NodeId、父节点、BrowseName、DisplayName、NodeClass、相对层级与 DataType（变量节点给出内置类型名，目录节点为空），并以 `truncated` 标记如实说明节点预算是否用尽。结果只含**结构信息**：不读取 Value，不执行 Method。模拟目标与非 `OpcUa` 目标在建立会话前就被拒绝。
3. **写入标签表**：把选定变量原样填进 `tags[].nativeAddress`（`ns=N;i=<数值>` 与 `ns=N;s=<字符串>` 两种 NodeId 写法都接受），`dataType` 按浏览到的 DataType 取 `Bool`/`Int16`/`UInt16`/`Int32`/`UInt32`/`Real`/`Double`/`String` 之一；物理目标 `canWrite` 必须为 `false`。
4. **读取 Value**：调用 `plc_read_tags`（每批最多 128 个标签，每批独立会话）；短窗口连续采样用 `plc_monitor_window`。`plc_browse_symbols` 只读取配置清单里的标签，在线节点发现必须走 `plc_opcua_browse`。

身份与信任：会话使用**匿名**身份（不支持用户名或证书用户身份）；服务器证书必须**预先**加入本机受信库，未知证书以 `OPCUA_CERTIFICATE_UNTRUSTED` 失败，绝不自动信任或自动降级。Browse 与读值是两件事：浏览成功不代表变量可读，反之亦然。

状态：OPC UA 只读链仅在本地 OPC Foundation 测试服务器（同 SDK 版本的内存回环 endpoint）通过，无真机台架，能力状态 `Experimental`；写与订阅 `Unsupported`。参考 [OPCFoundation/UA-.NETStandard](https://github.com/OPCFoundation/UA-.NETStandard)。

## 4. 目标与变量定义

每个目标具备唯一 `id`、对应厂商 `vendor`、通信端点 `endpoint` 及支持的运行时协议列表。
变量支持规范名称（Canonical Name）与中英文别名（Aliases）。在工具调用中传入别名会自动映射至底层物理地址。

## 5. 模拟写入计划与消费流

针对模拟目标，写入流程分为两阶段：
1. `plc_plan_write`：规划写入意图，校验数据类型与量程，计算当前目标状态哈希，生成一次性消费凭证 `approvalToken`。
2. `plc_apply_write`：消费凭证，比对状态哈希防止并发漂移，若通过则逐项写入模拟存储（不保证整批原子提交或自动回滚）。

## 6. 在线采样窗口 (`plc_monitor_window`)

用于有限时长与频次的只读变量采样，参数范围：
- `intervalMs`：采样周期，物理目标不得小于 200 ms；
- `durationSeconds`：单次最长采样窗口（当前 stdio 最大 15 秒）；
- `maxSamples`：单次最多采样数量（最大 20 次）。

服务返回每次采样的质量码、时间戳与变化摘要。`snapshotGuarantee` 恒为 `none`，不保证单次采样为 PLC 单个扫描周期的一致快照。

## 工程 IR 校验与预览

`plc_engineering_validate` 接受 `schema`（`project` 或 `ladder`）和最多 65,536 字符、JSON 深度最多 32 的内联 `payload`。未知字段会被拒绝；非法 JSON、结构或 IR 会在 `diagnostics` 中返回带 `code`、`message`、`path` 和 `severity` 的机器可读诊断。对 Ladder IR，可调用独立工具 `plc_engineering_render_ladder` 获取 preview-only SVG；预览失败也会返回诊断。默认只在响应中返回 SVG；如需将成功预览存入现有项目，可设置 `persistPreview: true` 并提供已持久化的 `projectId`，之后可通过 `plc_engineering_get_artifacts` 查看内容哈希工件。此功能只保存预览 SVG，不生成厂商工程；`vendorCompile.status` 始终为 `not_run`，不会启动厂商 IDE 或操作 PLC。

```json
{"tool":"plc_engineering_validate","arguments":{"schema":"project","payload":"{\"schemaVersion\":\"1.0\",\"projectId\":\"demo\",\"name\":\"Demo\"}"}}
```

```json
{"tool":"plc_engineering_render_ladder","arguments":{"schema":"ladder","payload":"{\"schemaVersion\":\"1.0\",\"programId\":\"demo\",\"networks\":[]}","persistPreview":true,"projectId":"existing-project"}}
```

结构化工程工作流工具使用有界 `payload` 字符串（最大 131,072 字符，未知字段拒绝），另有 `get_artifacts` 支持项目 ID 查询：

- `plc_engineering_create_project`：验证 Project Model 后，将不可覆盖的草稿 JSON 写入 Server 配置的数据根目录；相同 `projectId` 和内容可幂等提交，不同内容会返回 `E_PROJECT_CONFLICT`。
- `plc_engineering_capabilities`：输入 `vendor`、`productLine`，可补充 `cpuModel`、IDE 名称/版本和 `runtimeVersion`；返回仓库证据支持的能力状态，不探测本机安装，也不把产品线名称推断成精确目标验证。
- `plc_engineering_analyze_requirements` / `plc_engineering_get_questions`：默认输入 `{ "request": ..., "proposal": ... }` 使用显式结构化提案。也支持 `{ "analysisMode": "llm", "request": ... }`：必须先设置 `PLC_MCP_LLM_ENABLED=true`、`PLC_MCP_LLM_ENDPOINT`、`PLC_MCP_LLM_MODEL` 和 `PLC_MCP_LLM_API_KEY`，且每次请求显式指定 `analysisMode=llm`；默认不会调用外部模型。兼容 API 地址使用远程 HTTPS 或本机回环 HTTP，模型输出经 Schema 和领域校验后仍为需工程师复核的草稿，不推断物理地址。
- `plc_engineering_generate_io`：输入 `IoPlanningRequest`，未确认地址保持 `null`。
- `plc_engineering_generate_logic`：输入 `ControlProjectPlanRequest`，输出设备、状态机、联锁、报警、I/O 和追踪。
- `plc_engineering_generate_ladder` / `plc_engineering_generate_st`：payload 中 `request`（Boolean 梯级及显式 `timers`）和 `lowering`（`machineId/programId/sourceRequirementIds/variablePrefix`）二选一。支持 Boolean 与字面量 TON（1..3600000ms），每扫描调用并在失能时复位。Lowering 返回扩展项目、状态变量与未编译对象清单。`persistArtifact: true` 要求源项目与不可变已存模型完全匹配；Lowering 会另存含来源哈希的确定性 `-lowered-...` 修订，再绑定 LD/ST 工件，不覆盖源项目。详见[输送机离线工作流](conveyor-offline-workflow.md)。
- `plc_engineering_run_tests`：`level` 默认 1，payload 输入 `{ "program": ..., "scenario": ..., "variables": [...] }`。受限 Boolean 仿真支持 TON/TOF/TP（`variable` 为 Boolean Q、`presetMs` 为非负整数，时间按扫描边界推进）和 CTU（Boolean Q、唯一参数 `PV`、CU 上升沿、可选 R 且复位优先/饱和计数）；数值 CV、CTD/CTUD 和厂商 CPU 语义不支持。`level: 0` 改为 `{ "project": ..., "program": ..., "testedRequirementIds": [...] }`，执行 Schema/Domain/IR/静态分析并返回零扫描结果及逐条 Evaluated/NotEvaluated 状态，不需要 scenario。Level 1 的 `reportFormat` 可选 none/json/markdown/html；`persistReport: true` 要求非 none 格式与已持久化 projectId，`persistResult: true` 可保存原始 Level 0/1 结果。工件按内容哈希命名，重复保存幂等；预算越限明确失败。
- `plc_engineering_start_job`：传 `workflowKind`（run_tests/generate_ladder/generate_st）、已保存的 `projectId`、对应 `payload`，返回异步 jobId。测试 Job 可透传 `level: 0|1`、报告/结果持久化选项；生成 Job 可透传 persistArtifact。`timeoutMs` 默认 120000，范围 1..600000，截止时间与源/结果 SHA-256 持久化。
- `plc_engineering_get_job_status` / `plc_engineering_cancel_job`：按 jobId 查询进度/事件/有哈希校验的结果，或请求取消；查询不重复执行。超时返回 timed_out 终态，迟到响应不改写终态。对不配合取消的委托，保留并发名额和执行器租约直至其退出。
- `plc_engineering_compare`：对内联 JSON 返回规范化比较和哈希证据。
- `plc_engineering_get_artifacts`：传 `projectId` 返回已持久化项目 JSON、可选 Ladder/ST、报告、原始仿真结果、SVG 和离线审查 ZIP 的路径、大小和 SHA-256；传 `payload` 时只对内联 JSON 计算哈希。
- `plc_engineering_export`：payload 为 `{ "packageKind": "offline_review_bundle", "projectId": "...", "artifactIds": [...] }` 时，将选定工件及必含项目源打包成受控目录中的 ZIP（持久化上限 16000000 字节），返回工件描述和 manifest 哈希。审签仍为 pending/not_verified，不自动证明需求覆盖或报告与当前源码匹配。旧 ZIP 不能作为新包输入。详见[离线审查包](engineering-offline-review-bundles.md)。
- `plc_engineering_build` 与厂商原生导出：未配置经验证的原生后端时继续返回 `capabilityStatus: Unsupported`。

`plc_engineering_capabilities` 返回静态仓库能力证据。`vendor` 和 `productLine` 必填，`cpuModel`、IDE 名称/版本及 `runtimeVersion` 可选；缺少精确目标字段时报告身份不完整。该工具不会探测本机 IDE，也不会把名称匹配当成目标兼容性验证。

这些工具不会连接 PLC、启动厂商 IDE 或执行物理写入。Level 1 结果是布尔 IR 的模拟，不等于原厂 CPU 行为；SVG/ST/JSON 产物也不等于可编辑的厂商工程。

同步 create_project/generate_ladder/generate_st/render_ladder/run_tests/export 记录操作前后审计及输入输出哈希，不将源码正文写入日志；前置审计失败会阻止执行。后置审计故障会返回错误，但不回滚已写入工件。

完整程序可以使用已保存的工件：run_tests 的 payload 为 `{ "projectId": "修订ID", "programArtifactId": "LD工件ID", "scenario": ... }`，Level 0 可省略 scenario。该形式与内联 project/program/variables 互斥，服务从同一工程读取完整变量和程序并验证来源哈希，客户端输入上限保持不变。测试仍受扫描、执行工作量和 trace 预算限制。

render_ladder 也接受同样引用（JSON 字符串或对象），增加 `networkOffset`、`networkLimit`（默认10、最多20）和可选 `viewportWidth`（默认4096、512..8192）。完整模型验证后按网络分页，page 中保留源程序哈希；文本缩短和几何省略分别披露。参照[完整输送机 MCP 工作流](conveyor-artifact-mcp-workflow.md)串联需求、规划、生成、八场景测试、七页 SVG 和审查 ZIP。

export 的另一种显式 packageKind 为 `plcopen_ld_xml`，payload 包含 projectId、programArtifactId 和可选 pouName。初始化[官方 TC6 Schema](plcopen-schema-setup.md)后可导出受限 Boolean/TON LD XML，返回实际 XML/XSD SHA-256、schemaValidated 和持久化工件；vendorImport/vendorCompile 仍为 not_run。XML 可以加入 offline_review_bundle，详见[导出范围](plcopen-ld-export.md)。

宿主注入的 BuildRepair 工作流可持久化[修复 diff 工件](engineering-repair-diff-artifacts.md)，并将每轮语义修复绑定至实际持久源、候选程序、diff、精确目标及轮次，由既有外部人工验证器签名验证并一次性消费。未配置时拒绝该路径，默认 MCP build 仍为 Unsupported。参照[审批哈希绑定](engineering-repair-approval-binding.md)。这不授权设备下载或 RUN/STOP。

## 7. 厂商软件诊断 (`plc_doctor`)

只读检测本机安装的厂商工程软件（MicroWIN SMART、TIA Portal、GX Works3、Sysmac Studio、CODESYS、InoProShop、PLCSIM、GX Simulator、CX-Server）。该工具仅执行无副作用的文件路径与注册表检查，绝不启动 IDE，不加载受保护的厂商程序集，不连接物理设备。

## 8. 有限只读监控与离线 HMI 组态

调用 `plc_monitor_window` 并传入 `targetId`、`tags`，可选 `intervalMs` (50～60000，真实目标最少 200)、`durationSeconds` (当前 stdio 单次最多 15 秒)、`maxSamples` (最多 20)。长采样可能阻塞同一 stdio 服务的其他请求，因此该工具仅用于短窗口检查；运行时底层的 10 分钟会话 API 尚未作为 MCP 后台订阅开放。返回每次采样的质量码、时间、变化标记与摘要。服务绝不保证多个点位处于同一个 PLC 扫描周期，因此 `snapshotGuarantee` 始终为 `none`；这不是持续 SCADA 采集服务。

HMI 组态输入是厂商中立 JSON manifest，文件必须放在已配置的 `--smart-project-root` 工程目录里（该选项在此也作为离线工程根目录）。`plc_hmi_validate` 将它与 MCP 目标的标签表比对；`plc_hmi_generate` 校验通过后，向 Server 的 `data/workspaces/hmi/<id>` 新目录输出 JSON/CSV 及 SHA-256。目标厂商必须与 HMI manifest 一致，不能用空 PLC 标签集合跳过绑定检查。它不是 WinCC/GOT/NA 原生工程，也不会发布至触摸屏。

## 9. CODESYS 离线 ScriptEngine worker

本机已验证 CODESYS Development System 3.5.22.30 / SP22 Patch 3 的真实启动方式。CODESYS 的旧命令行解析器要求使用保留引号的 raw command line，不能用 .NET `ArgumentList` 代替：

```text
CODESYS.exe --noUI --noConsole --skipProjectRecovery --skipUnlicensedPlugins --profile="CODESYS V3.5 SP22 Patch 3" --runscript="<path-to-repo>\scripts\codesys_worker.py"
```

`codesys_worker.py` 在 CODESYS IronPython 2.7 ScriptEngine 内提供行 JSON-RPC：`handshake`、`doctor`、`submit`、`status`、`artifacts`、`cancel`、`shutdown`。真实验收已确认 `projects/system/online` 全局对象存在，ScriptEngine 4.2.0.0 返回 handshake，脚本不会调用 `ScriptOnline`，并能优雅退出。宿主固定 CODESYS 可执行文件、Profile、脚本 SHA-256 和受限工程根目录；工程操作只使用一次性工作副本，结果工件必须存在并通过 SHA-256 回读验证，信任等级最高为 `Experimental`。

启用入口需要同时提供：`--codesys-exe`、`--codesys-profile`、`--codesys-version`、`--codesys-script`、`--codesys-script-sha256`、`--codesys-project-root`。配置后 `plc_codesys_doctor` 返回只读版本/Profile/脚本/握手证据；握手通过才注册 `plc_codesys_inspect`、`plc_codesys_export`、`plc_codesys_compile`。compile 仅允许 `build`、`clean`、`rebuild`。任何 login/logout/start/stop/reset/force/download/upload/save/import/delete/move、真实 PLC 连接和在线操作都在宿主与脚本双层硬拒绝。

CODESYS ScriptEngine 是 IDE 内 IronPython 入口；本机没有公开可核实的 `CODESYSScriptEngine.dll` COM 外部自动化宿主，所以接入采用受控 `--runscript` 子进程与 stdin/stdout RPC，而不是猜测 COM API。真实工程编译/导出还需要在临时 scratch 或用户授权副本上单独验收，不能把安装文件或方法名当作厂商编译证据。

更多边界见 [架构设计](research-and-architecture.md) 和 [厂商接入计划](vendor-integration-plan.md)。

## 10. 当前不能做的操作

跨品牌程序自动编译下载、厂商原生硬件/HMI 组态、在线编辑、真实写参数、CPU RUN/STOP、强制 IO、OPC UA 安全认证会话和持续订阅均未完成。OPC UA 匿名只读（节点浏览与 NodeId Value 读）已可用（Experimental，见第 3.1 节），但不代表存在写或订阅能力。多协议参数写帧只在 localhost 回环测试，`canWrite` 对物理目标仍须 false。SMART 工程离线分析不代表现场程序下载能力。物理写/Force/下载/RUN-STOP 仍受安全门治理（显式开关 + 动作级审批），当前除汇川 127.0.0.1 模拟器闭环外没有任何可用入口。

使用问题可在仓库提交 Issue，附软件版本、已脱敏配置、错误信息、复现步骤和期望行为。也欢迎加入 QQ 群 **462720530** 交流。

## 11. 汇川运行时（Inovance runtime）

`profiles/inovance.example.json` 是汇川 H5U/H3U 的只读示例（文档保留地址）。目标 `vendor` 为 `Inovance`、`transport` 为 `ModbusTcp`，`unit` 为 Modbus 从站地址（1～255）。未设置 `model` 时按 `family` 命中软元件映射表，当前表只收录 `H3U`/`H5U`；型号缺失时加载即报错并列出受支持型号，不会回退猜测。

软元件地址经**显式映射表**（代码 `InovanceSoftAddress`，型号 → Modbus 区域/基址）转换为 Modbus TCP，不做隐式换算：

| 软元件 | 种类 | Modbus 区域 | 基址 | 编号进位 | 编号上限 |
|---|---|---|---|---|---|
| X | 位 | 离散输入（FC2） | 0 | 八进制 | 1023 |
| Y | 位 | 线圈（FC1） | 0 | 八进制 | 1023 |
| M | 位 | 线圈（FC1） | 1024 | 十进制 | 8191 |
| S | 位 | 线圈（FC1） | 9216 | 十进制 | 4095 |
| T | 位 | 线圈（FC1） | 13312 | 十进制 | 1023 |
| C | 位 | 线圈（FC1） | 14336 | 十进制 | 1023 |
| D | 字 | 保持寄存器（FC3） | 0 | 十进制 | 32767 |
| R | 字 | 保持寄存器（FC3） | 32768 | 十进制 | 32767 |
| DD | 双字 | 保持寄存器（FC3，D 区） | 0 | 十进制 | 32767 |

- `HR/IR/DI` 是 Modbus 原生零基地址，直通不转换，也不查映射表。注意 `C` 前缀在汇川目标上按汇川计数器软元件解析（见上表），不是通用 Modbus 线圈简写；通用线圈写法请在 Generic 厂商目标上使用。
- 位软元件配 `Bool`，字/双字配数值类型；`DD` 只接受 32/64 位类型。类型不匹配、软元件编号越界、映射后的 Modbus 地址越界都会在连接前明确报错。
- 端序沿用四协议约定：16 位值无需指定；32/64 位值必须显式 `byteOrder`（`BigEndian`/ABCD、`LittleEndian`/DCBA、`WordSwap`/CDAB、`ByteSwap`/BADC），不按型号猜测。
- 上表是随代码发布的**未在真机验证的文档默认值**。上线前必须对照目标工程里的 Modbus 地址映射逐项核对；不一致时以工程为准，并同步修改代码中的表（`InovanceSoftAddress`）。因此该通道能力标注 `Experimental`：localhost 协议夹具通过，型号/固件台架待验。
- 与其它物理协议一致：所有标签 `canWrite=false`，配置模式不注册 plan/apply 写工具；`plc_probe_target` 的 `TCP_CONNECTED` 只表示 TCP 可达，不代表 CPU RUN。协议目录中对应条目为 `inovance-h-easy`。

## 12. 汇川 AutoShop 桥与本地模拟器（Inovance AutoShop bridge & simulator）

AutoShop（V4.12.0.2）集成所用接口为**逆向所得、无厂商背书、版本锁定 4.12.0.2**。工具默认全部不注册，须在 MCP 客户端 args 中显式加 `--autoshop-bridge` 才注册（可再加 `--autoshop-bridge-path` 指定 ITP 注册路径、`--autoshop-compile-rva <hex>` 覆盖注入桥的编译入口槽，默认为 F1 实证地址 0x15A2EC0、`--autoshop-allow-physical-write` 显式放开物理目标写——默认关，打开后真机写仍需运维审批、`--autoshop-allow-physical-download` 显式放开物理目标下载/RUN-STOP——默认关，打开后仍需运维审批，且本版 D1 协议客户端的**深层回环红线仍拒绝对非回环端点发包**，故该开关实际只改变治理层拒绝文案，真机下载路径依旧不可达、未验证）：

```json
{
  "mcpServers": {
    "plc-ai-assistant-autoshop": {
      "command": "dotnet",
      "args": [
        "<path-to-repo>\\src\\PlcMcp.Server\\bin\\Release\\net8.0\\PlcMcp.Server.dll",
        "--autoshop-bridge"
      ]
    }
  }
}
```

启用后注册十二个工具（前四个为环境/模拟器证据，后八个为阶段三注入桥工程/运行工具）：

- `plc_autoshop_inspect`：本机 AutoShop 安装与 InoVarSharedService 的只读环境证据（exe 路径/版本、服务进程、注册表端口、TCP 监听、ITP register 握手）。
- `plc_autoshop_read_shared_variables`：经 ITP 握手做受控只读观察，只统计推送报文数量；变量值解码为 `Unsupported`（二进制推送布局未验证，也不注册发布方），任何情况下不写、不强制、不下载、不编译、不控 RUN/STOP。
- `plc_autoshop_status`：聚合只读状态——环境检测 + ITP 握手 + 本机 H5U 软件模拟器发现（`h5u_daemon` 进程与回环 127.0.0.1:502（Modbus TCP）/127.0.0.1:12939（AutoShop 原生协议）探活）+ 能力矩阵（诚实标注 `Experimental`/`Unsupported` 与原因）。
- `plc_autoshop_simulator`：管理本机 H5U 软件模拟器进程（仅限本地 Windows 进程，不是 PLC 动作）：`{action:'status'}` 只读发现；`{action:'start'}` 在 daemon 未运行时以 Simulator 目录为工作目录启动 `h5u_daemon.exe`（已有实例运行时不再启动第二个，带重复启动防护与有界启动验证，日志落盘 Server 数据目录 `data/autoshop-simulator/simulator.log`）；`{action:'stop'}` 只能停止本服务自己启动并记录在案的 PID（PID 归属保护，先核对进程名与记录的 exe 路径，禁止裸 taskkill；外部启动的 daemon 一律拒绝）。本版 start/stop 使用最小进程管理实现（代码中留有指向 P2 `SimulatorLauncher` 接口的 TODO），stop 的 PID 归属保护在 `data/autoshop-simulator/ownership.json` 持久化。

阶段三注入桥工程工具（同样默认不注册，须先 `tools/AutoShopInjectBridge/build.cmd` 构建原生注入器/桥 DLL，产物在 `%LOCALAPPDATA%\AutoShopInjectBridge-run\`）：

- `plc_autoshop_generate_project`（`readOnlyHint=false`）：在指定本地目录离线构造"可打开工程"（E3 构造法）：按 Template A1 实测结构生成工程 XML（`Version=1`、`GCMModal`、默认声明 MAIN.LD/VarList.gdt/Config.sdt）→ UCodeCrypt 加密为 `<名>.hcp` → 声明文件写入同目录（磁盘内容=含 31 字节 AutoShop 头的完整字节）→ HcppWriter 打包 `.hcpp` 容器 → 离线往返校验（容器解析 + 解密 + XML 解析）。传 `sourceHcpp` 时按字节忠实解包真实工程包（复用其 Main blob 与文件内容，如厂商模板副本）。能力 `Experimental`：文件内容占位符能否被 AutoShop 接受未验证，打开验证由 open_project 负责。
- `plc_autoshop_open_project`（`readOnlyHint=false`）：打开本地工程目录（E3 方法）：目录含 `.hcpp` 时每次打开前重新解包**全新 `.hcp`**（AutoShop 打开时会原地解密消费 `.hcp`）→ 以 `AutoShop.exe <绝对路径>.hcp` 启动**自启、记账、握手核验**的实验实例（注入桥由启动器统一负责）→ 有界轮询主窗口标题/模态对话框。失败对话框按逆向错误串映射为六态（属性 7596 / 版本 7597 / 文件列表 7598 / 打开工程失败 62220 / 文件不存在 / 打开文件出错），失败即停止该实例；成功保留实例供 monitor/compile 使用。工程目录禁止位于 AutoShop 安装目录内（app 会在工程旁写 BackUP/Temp/config.ini）。
- `plc_autoshop_compile`（`readOnlyHint=false`，能力 `Experimental`）：对**当前已打开工程**（open_project 成功后的会话门）经注入桥在 AutoShop 进程内执行 **F1 实证的编译链**：工程门 0x161B620（this=*(root+0x24)，经访问器 0x1581C20；调用形态由厂商调用点反汇编实证）先行检查——无工程时返回明确错误（rc=-32002），避免厂商的 62220 模态弹窗路径——随后 root 0x1581A70 → cmpMgr 0x1581CA0 → 编译入口 0x15A2EC0（无参 `__thiscall` 异步提交）。地址可用 `--autoshop-compile-rva <hex>` 覆盖（注入器另有 `--compile-rva none` 关闭编译面）。桥先做 exe 基址（0x400000，RELOCS_STRIPPED 无 ASLR，升级即失效）与 PE 边界校验，**每个厂商调用独立 SEH 隔离**并把步进标记/异常码写进错误返回（F3 冒烟曾用此定位并修正一处地址算术 bug：配置值是 VA，须按 `base+(VA-0x400000)` 解析）。→ 轮询 `<工程目录>\Compile\*.compile` 与 `<名>.foid` → 用 UCodeCrypt 解密每个 `.compile` 给出解密摘要。**编译是离线 IDE 行为，零 PLC 动作**；旧版桥 DLL/显式关闭/工程门拒绝时工具如实转述逐字原因、不伪装成功。
- `plc_autoshop_monitor_read`（`readOnlyHint=true`，只读）：经注入桥 set_target 到回环 127.0.0.1（固定端口，工具无目标参数）→ 转述 `read_status` 调用回执 + **进程内元件读取**：桥用非桩原语（tagSoftAddr 5 参构造 + `CMap::SetAt`，AutoShop 自用的填表函数）在 AutoShop 进程内真实填元件表（M/X/Y/S=位 type 1、D/R/T/C=字 type 4）→ `ReadElemValue(mode=0,level=0)` 受理（rc=0）→ settle 窗口内**双槽轮询**：厂商应答实际写入的 **tag+0x0C CString 交付槽** 与 +0x20 double 镜像，并以 **delivered=N** 判别（任一交付槽变化 = 应答读闭合）。**如实裁决（G1，docs/inovance-autoshop-monitor-values.md）**：值回传路径已完全定位（结构→字段→回调全链路）；此前"裸 HWND 投递实验崩溃"的根因已解释——是把 HWND 句柄值误当 `CWnd*` 解引用（+0x20），shim 形态无故障但同样无回传；**当前卡点收敛为：进程内会话建立未逆向**（注入的 AutoShop 进程内以太网 worker 一根字节都不上网，12940 回环代理零连接记录）。因此当前后端矩阵下 delivered 恒 0，返回的 values 只是**调用级证据**（map 填表 + 受理回执），**不是 PLC 数据**，0 值既可能是"寄存器为 0"也可能是"无应答"；若未来任何回环后端 delivered>0，同一调用面自动给出厂商栈读到的真值（仍 Experimental，非真机）。
- `plc_autoshop_download`（`readOnlyHint=false`、`destructiveHint=true`，G2/G3）：把**重打包的编译产物 `.hcpp`（PPCH 容器）**经 D1 12939 原生协议（登录→type2 会话→type5 分块 ACK→0x0F 完成）下载进**回环 H5U 软件模拟器工作区**，随后触发装载（0xFF000010←1）并发 RUN 控制字（0xFF000020←1），即 `AutoShopDownloadClosedLoop.RunAgainstDaemonAsync` 编排的最小闭环；入参 `projectDir`（绝对路径、不得在安装目录内）——含编译产物时取**最新 `.hcpp`**（重打包下载件），无编译产物时如实注明"可能是未编译源容器"；非 PPCH magic 的裸件被拒绝。返回**逐步骤证据**：payload 路径/长度/md5、登录与传输回执、装载步的诚实裁决（模拟器 `load_down_file_start` 为桩，应答 status **0x82**——下载件**不会被激活为运行程序**，工具绝不宣称装载成功）、RUN/STOP 应答（RUN 实证让寄存器变活：G2 记录 Modbus D100 0→4660，那是出厂默认 app 在跑）。`includeStop` 可选（默认 false：保持运行以便监视）。**治理**：下载是 PLC 动作——目标**硬限 127.0.0.1**（两个协议客户端构造即拒非回环，红线不随开关解除）；真机目标需 `--autoshop-allow-physical-download`（默认关）+ 运维审批，且真机装载链（非桩 + 完整下载状态机）未验证，如实标 **Experimental(真机待验)**；传输失败绝不发 RUN；厂商进程内 `CCommunicateEth::Download` 导出已被 G2 实证为死通道（受理但零帧），桥门默认关、导出不实调。
- `plc_autoshop_run_stop`（`readOnlyHint=false`、`destructiveHint=true`，G2/G3）：`{action:'run'|'stop'}` 向回环模拟器寄存器链写 **0xFF000020←1/0** 控制字，返回**精确线帧 hex**、daemon 应答裁决（[06] ACK）与 **Modbus D100 前后值**（127.0.0.1:502 读回，`readRegisterEvidence` 默认开）作为"寄存器变活"证据——G2 实证 RUN 后 D100 由 0→4660；STOP 同样 ACK 且模拟器**保持末值**（不是清零，如实记录）。证据读失败只降级为注记（裁决以原生协议 ACK 为准），不伪装也不撤销。**仅本地模拟器演示**：硬限回环，物理 CPU RUN/STOP 未被逆向、维持 Unsupported；非法 action 直接拒绝并零发包。与 download 同受 `--autoshop-allow-physical-download`（默认关）+ 审批治理。
- `plc_autoshop_axis_config`（`readOnlyHint=false`）：读写本地 `.hcpp` 工程包内的轴组态（`xml\axis.xml` 成员，F2 离线管线 `AxisPackageEditor`）：不带 `edits` 时返回轴列表（结构级视图，RE 推断 schema）；带 `edits`（键格式 `"<轴名>.<字段>"`，如 `X1.ForwardLimitValue`；支持字段：Name/AxisType/OutputDev/InputDev/SlaveName=字符串、Mode/Row=int、EnableLimitSet/IsVirtual/IsContour=bool、ForwardLimitValue/NegativeLimitValue/RotationPeriod=double）时执行 读→改→重打包→读回校验，可选 `open=true` 在自启实例上重开验证。**只写工程文件，零 PLC 动作**。容器无 `xml\axis.xml` 成员时如实报 "无轴工程"（H3U 类工程常态），带 edits 拒绝执行。能力 `Experimental`：结构级——轴 schema 为逆向所得（无真实 H5U 轴样本），厂商对编辑值的消费未验证。
- `plc_autoshop_write_register`（`readOnlyHint=false`、`destructiveHint=true`）：对**已配置的运行时目标**（`targetId`，须为 Inovance + ModbusTcp）经 Modbus TCP 写单个软元件并回读闭环证据：FC5（单线圈：M/X/Y/S/T/C 位元件）或 FC6（单寄存器：D/R 字元件，原始值 0..65535），地址经**显式汇川软元件映射表**转换（不猜测；DD 双字需 FC16，本工具不支持）。**物理写默认禁止**：默认仅允许 `IsSimulation` 且 host 在 127.0.0.0/8 的目标（本机 H5U 软件模拟器）；非回环目标必须同时满足 `--autoshop-allow-physical-write`、针对目标/地址/值绑定的外部签名人工审批 `approvalBinding`，以及已消费的一次性 replay 记录。当前 CLI 未配置外部验证器，因此非回环写始终在打开 socket 前拒绝；loopback 模拟器写无需审批。映射表是**未经真机验证的文档默认值**——物理使用前必须对照目标工程的 Modbus 地址映射逐项核对；模拟器结果不证明真机行为。

工程闭环流程示例（六步闭环：生成 → 打开 → 编译 → 下载 → 运行 → 监视，全程仅本机 IDE 实例与 127.0.0.1 模拟器）：

```
0. 前置：{tool:"plc_autoshop_simulator", action:"start"}
   → 启动本机 h5u_daemon（127.0.0.1:502 Modbus + 127.0.0.1:12939 原生协议），下载/运行/监视的共同后端
1. {tool:"plc_autoshop_generate_project", projectDir:"<path-to-projects>\\e4demo", model:"H3U"}
   → 返回 .hcp/.hcpp 路径、文件清单与离线往返校验摘要
   （如需已知可打开的内容：projectDir 指向含厂商模板 .hcpp 副本的目录，或传 sourceHcpp 指向模板副本）
2. {tool:"plc_autoshop_open_project", projectDir:"<path-to-projects>\\e4demo"}
   → 自启实验实例 + 注入桥 + 轮询窗口标题；成功返回 pid 与主窗口标题，失败返回映射后的错误态与对话框证据
3. {tool:"plc_autoshop_compile"}
   → 进程内编译链（异步提交）+ Compile 目录产物轮询/解密摘要（实验实例 pid 需保持，产物 25–40 s 内收取；
     编译同时重打包出可下载的 project.hcpp——下一步的载荷）
4. {tool:"plc_autoshop_download", projectDir:"<path-to-projects>\\e4demo"}
   → D1 协议把重打包 .hcpp 下载进回环模拟器工作区（G2 实证字节一致落盘）+ 装载触发（如实回 0x82 桩态：
     模拟器不激活下载件）+ RUN（寄存器变活实证）；逐步骤证据原样返回；真机需 --autoshop-allow-physical-download + 审批（本版深层回环红线仍拒绝非回环发包）
5. {tool:"plc_autoshop_run_stop", action:"run"}（下载步已含 RUN；此处可独立 run/stop）
   → 0xFF000020 控制字 + 线帧 hex + [06] ACK + Modbus D100 前后值证据（G2：RUN 后 D100 0→4660；STOP 保持末值不清零）
6. {tool:"plc_autoshop_monitor_read", addresses:"D100,M0"}
   → 回环 set_target + read_status 回执 + 进程内元件读取（双槽轮询 + delivered 判别；当前后端 delivered=0，
     值为调用级证据，见上文 G1 如实裁决）
```

辅助工具（不在六步闭环内）：

```
- {tool:"plc_autoshop_axis_config", projectDir:"<path-to-projects>\\e4demo",
    edits:{"X1.ForwardLimitValue":4321.5}, open:true}
  → 轴组态读→改→重打包→读回 + （可选）自启实例重开验证；无轴工程时如实报"无轴工程"
- {tool:"plc_autoshop_write_register", targetId:"sim-inovance", address:"D100", value:1234}
  → Modbus FC6 写 + FC3 回读（默认仅回环模拟器目标；当前 CLI 未配置外部审批验证器，非回环目标始终拒绝）
```

产物位置：`.hcp`/`.hcpp`/声明文件在 `projectDir`；编译产物在 `<工程目录>\Compile\<名>.compile`（UCode 加密，解密摘要见返回值）与 `<工程目录>\<名>.foid`；实验实例记账在 `%TEMP%\plcmcp-handoff\inject-bridge\owned-instances.jsonl`；工具日志落盘 Server 数据目录 `data/autoshop-inject/autoshop-inject.log`（JSONL，含动作/成败/pid/工程目录/消息）。

注入桥工程工具的限制：只注入**本工具自启**的实验实例（注入器无"注入已有 PID"动词；PID 归属核验 + 整树终止 + 日志落盘，服务关闭时清理）；工程路径与 `sourceHcpp` 须为绝对路径、不得位于安装目录内（打开工程允许读取安装目录内的厂商模板副本作 `sourceHcpp`，生成物只写工程目录；容器成员允许 `xml\axis.xml` 这类**工程目录内**的相对子目录名，拒绝根路径/`..`/盘符逃逸）；注入器把 AutoShop 命令行经 ANSI 转换，**非 ASCII 路径会被改写**——非 ASCII 工程名时工具自动改用 ASCII 安全的 `.hcp` 文件名（project.hcp），工程目录本身须 ASCII；`.hcp` 每次打开被原地解密消费，须 `.hcpp` 源或重新生成；打开会把工程路径追加到 `HKCU\...\Recent File List`（良性副作用，本工具不做注册表回滚）；**经 AutoShop 进程内的元件写/强制本版不注册工具**（厂商以太网写导出为桩 0xF390、Force 实弹崩宿主——F1 实证；桥写/强制/下载三层门默认关、厂商导出永不实调——G2 实证进程内 Download 为死通道）；**程序下载与模拟器 RUN/STOP 走 D1 12939 协议层**（`plc_autoshop_download` / `plc_autoshop_run_stop`，注册即硬限 127.0.0.1，与注入桥写面无关）；模拟器元件写走 Modbus TCP 502（`plc_autoshop_write_register` / `plc_plan_write`+`plc_apply_write`）。

本机冒烟实证（F3，2026-10-28，AutoShop V4.12.0.2 x86 + 重建后的注入器/桥 DLL 1.1.0，全程零物理 PLC 动作、实例自启自清）：generate（Template A1 副本为 sourceHcpp，字节忠实 11 文件，往返校验通过）→ open（11 s 窗口取证 `AutoShop V4.12.0.2 <工程目录> - [MAIN]`，注入桥握手核验通过）→ **compile 成功**（桥受理编译链提交 `submitted`，随即 `Compile\SBR_001.compile`（480 B）+ `ecttrans.foid`（9 B）+ 重打包 `project.hcpp`（15 711 B）落盘，`.compile` 用 UCodeCrypt 解密摘要 `53410300020001500001500F27000007`（与 E3 ×3 的产物形态一致））→ monitor_read（set_target 127.0.0.1:12939 stored；read_status execMode=0/gcmState=0 rc=0；read_elements count=2 **受理但值回填未闭环**——Modbus 502 基线 FC6 写 D100=0x1234 回读一致后，进程内读值仍为 0；frame-HWND 投递实验触发结构化异常，桥 SEH 兜住宿主存活）→ stop（归属核验 + 整树终止成功，无残留进程；实验实例/daemon 全部清理）。`plc_autoshop_write_register` 本体在离线测试中用注入的假 Modbus 服务端验证（回环模拟器目标 FC5/FC6 写+回读一致、物理目标默认拒绝、`--autoshop-allow-physical-write` 打开后放行）；本冒烟的 Modbus 基线由等价的裸 FC6/FC3 回环收发完成（FC6 写 D100=4660 回读一致）。证据文件：`%TEMP%\plcmcp-handoff\f3-smoke\run-final5.txt`（同链 xunit 版 `RealChain_GenerateOpenCompileMonitor_OnLocalAutoShop`，`PLCMCP_LOCAL_SIMULATOR=1` 下通过）。

闭环下载/运行冒烟实证（G2，2026-10-29，全程仅 127.0.0.1，实验 daemon 用 Simulator 目录的**工作区副本**、安装目录零写入并有 md5+mtime 复核，daemon/抓包代理干净退出；G3 集成不再重复实跑，直接引用该证据，详见 docs/inovance-autoshop-download-closedloop.md §三）：D1 协议把编译产物重打包 `project.hcpp`（15,745 B）下载进工作区——**daemon 侧 md5 与源字节完全一致**（f463cbaa…），旧件自动改名 `project_backup.hcpp`（备份舞蹈），daemon 日志记录 `Download project\project.hcpp start./finished.`；装载触发 `0xFF000010←1` 应答 **status 0x82（桩，如实：下载件不激活）**；`RUN 0xFF000020←1` 应答 **[06] ACK 且 Modbus D100 由 0→4660、R100 0→4660——寄存器变活首次实证**（出厂默认 app 执行）；`STOP←0` 同样 ACK、末值保持不清零。G3 将这两段接入 MCP：`plc_autoshop_download` 编排同一序列并逐步骤原样回执（0x82 桩态不会被说成装载成功），`plc_autoshop_run_stop` 附带 D100 前后值证据；离线测试以注入假通道重放上述实测帧/应答（帧字节锚定 + 回环硬拒 + 物理开关默认关）。

模拟器端到端示例：`plc_autoshop_simulator {action:'start'}`（或自行手动启动 daemon）确认 127.0.0.1:502 监听后，加载 `profiles/inovance.simulator.example.json`（指向 127.0.0.1:502 的本机模拟器演示配置，含协调人实证过的 D100/M0/X0/R100 只读点位），再对 `plc_probe_target` / `plc_read_tags` / `plc_monitor_window` 使用该目标。**该配置仅用于本机模拟器演示**：连接实体 PLC 前必须把 host 换成真机地址并逐项核对软元件→Modbus 映射；模拟器上验证通过不代表真机已验证。

能力矩阵与限制（诚实声明，均可在 `plc_autoshop_status` 中实时查看）：

| 能力 | 状态 | 原因 |
|---|---|---|
| 环境检测 / 模拟器发现 | `Experimental` | 仅本机文件系统/注册表/TCP/进程证据；无厂商背书 |
| ITP register 握手 | `Experimental`（应答时）/ `Unsupported` | 端点不可达或未应答时无验证证据 |
| Modbus TCP 运行时读取 | `Experimental` | 模拟器 502 监听时经现有 `plc_read_tags` 可用；仅本机模拟器实证，真机待验 |
| 有限只读监控 | `Experimental` | 依赖已配置且可达的目标；非原子扫描快照 |
| 注入桥工程打开（open_project） | `Experimental` | E3 构造法在本机对模板类工程实证打开；自启/记账/清理实例，非 PLC 动作 |
| 注入桥工程生成（generate_project） | `Experimental` | 离线构造 + 离线往返校验通过；生成内容能否被 AutoShop 接受未验证 |
| 注入桥只读监视（monitor_read） | `Experimental` | 进程内读已实证受理（map 经非桩原语真实填表、ReadElemValue rc=0）+ G1 双槽轮询与 delivered 判别；但**值回填未闭环**——回传路径已定位（tag+0x0C 交付槽），裸 HWND 误用已解释（CWnd* vs HWND），**卡点=进程内会话建立未逆向**（注入进程零线流量实证）——当前 delivered 恒 0，返回值是调用级证据，不是 PLC 数据 |
| 模拟器下载传输（download，D1 协议） | `Experimental`（仅回环模拟器）/ 真机 `Unsupported` | G2 实证 project.hcpp 字节级落盘（md5 一致）+ 逐步骤回执；目标硬限 127.0.0.1（协议客户端构造即拒非回环）；真机需 `--autoshop-allow-physical-download`（默认关）+ 审批，且真机下载状态机未验证——本版开关打开也仍被深层红线拒绝 |
| 模拟器 RUN/STOP（run_stop） | `Experimental`（仅回环模拟器）/ 真机 `Unsupported` | G2 实证控制字 0xFF000020←1 ACK [06] 且 **Modbus D100 0→4660 寄存器变活**（出厂默认 app）；STOP ACK 且保持末值；硬件 CPU RUN/STOP 路径未逆向 |
| 程序装载（program load） | `Unsupported` | 模拟器 `load_down_file_start` 为桩：装载触发应答 status **0x82**，下载件不激活为运行程序（G2+D1 实证）；真机装载链未验证；工具绝不宣称装载成功 |
| 经厂商导出的进程内下载 | `Unsupported` | G2 独立 harness 实证 `CCommunicateEth::Download` 受理但零传输帧（哨兵不变），DownloadPlcSoft 独立实调段错误危及宿主；桥 download 门默认关、导出不实调，闭环只走 D1 协议层 |
| 注入桥编译（compile） | `Experimental` | F1 实证编译链进程内放行（本机冒烟：提交受理 + SBR_001.compile/ecttrans.foid/重打包 hcpp 落盘 + 解密摘要）；离线 IDE 行为零 PLC 动作；版本锁定 4.12.0.2 |
| 注入桥轴组态（axis_config） | `Experimental` | 结构级读写（F2 管线离线往返 + 打开级验证）；轴 schema 为逆向推断，厂商对编辑值的消费未验证（无真实 H5U 轴样本）；无轴工程如实上报 |
| 模拟器写寄存器（write_register） | `Experimental`（仅模拟器）/ 真机 `Unsupported` | Modbus FC5/FC6 写+回读闭环；非回环还需 `--autoshop-allow-physical-write` 与绑定精确操作的外部审批；当前 CLI 未配置 provider，故始终 fail-closed；映射表为未验证文档默认值 |
| 共享变量值读取 | `Unsupported` | ITP 二进制推送布局未验证，未实现值解码 |
| 经 AutoShop 的元件写 / 强制 | `Unsupported` | 厂商以太网写导出为桩（0xF390，F1 实证）、Force 实弹崩宿主（不可捕获）；本版不注册经 AutoShop 的写/强制工具，桥三层门默认关；模拟器元件写走 Modbus TCP 502（见 write_register 行），程序下载/运行走 D1 12939 协议层（见 download/run_stop 行） |
| 真机 PLC 下载 / 真机 CPU RUN-STOP / 真机元件写 | `Unsupported` | 一切实验仅 127.0.0.1：D1 协议客户端与 Modbus 写服务均硬拒非回环目标（物理开关默认关且打开后深层红线仍拒）；真机下载状态机、装载链、CPU RUN/STOP 通道与映射表均未验证 |
| 插件框架 / 原生通信栈直调 | `Unsupported` | 仅归档情报/证据；布局与版本强绑定，本版无 MCP 工具 |

## 13. 基恩士运行时（Keyence runtime）

基恩士 KV 系列支持两种 TCP 适配器：
1. **8501 端口上位链路 ASCII 协议**（`keyence-hostlink-tcp`，对应 `KvHostLinkTcp` 或 `KvCommTcp` 指定端口 8501）：
   - 通信机制：直接使用 TCP 连接 8501 端口，发送以 `\r` (CR) 结尾的文本命令，读回文本行应答；
   - 指令集支持：`RD DM{addr}\r`（单字读，5 位十进制应答）、`RDS DM{addr} {count}\r`（多字连续读，空格分隔 5 位十进制）、`WR DM{addr} {val}\r`（单字写，支持负数如 `-567`，成功应答 `OK`）；
   - 连续地址合并：多个连续 DM 软元件自动合并为一条 `RDS` 帧批量读取（单帧上限 125 字），应答按 tag 顺序正确映射；
   - 容错解析：应答容忍以 `\r\n` 或 `\r` 结尾以及尾随空白；
   - 实测证据：已在 KV STUDIO 12.42 模拟器（`ACCommServer2.exe`，HostLinkPortNo 8501）实测校准通过；在物理配置下 `canWrite=false`。
2. **8500 端口 ACL 二进制协议**（`keyence-acl-tcp`，对应 `KvCommTcp` 端口 8500）：
   - 帧结构：10 字节大端头 + ACL 体，携带校验和；
   - 状态：纯直连裸帧在模拟器上无响应（需会话级握手逆向），当前定位为 Experimental。


治理边界：模拟器 start/stop 属本地软件进程操作（非 PLC 动作），无需审批 token，但有重复启动防护、日志落盘、有界超时，失败不会伪装成功；所有探活仅限 127.0.0.1，任何非回环连接都被拒绝。`plc_autoshop_download`/`plc_autoshop_run_stop` 属 PLC 动作（destructive）：**默认仅回环模拟器目标可达**，真机目标须 `--autoshop-allow-physical-download`（默认关）+ 运维审批，且本版协议客户端的深层回环红线对非回环端点一律拒发——真机下载/RUN-STOP 在本 Server 实际不可达、维持未验证声明；经 AutoShop 的元件写/强制仍无任何执行入口。注入实例与实验 daemon 一律自启自清；下载载荷只落模拟器工作区副本，安装目录零写入（G2 复核）。

## 13.1 KV 自动部署（plc_keyence_deploy_program）

对标汇川 `plc_autoshop_download` 所在的 Smart200MCP smart_deploy 思路：一次 MCP 调用完成「ST 源码 → MNM 生成 → 驱动 KV STUDIO 导入/变量登记/编译/保存 → 五关报告」。C# 侧只做编排与静态把关（`src\PlcMcp.Engineering\Workers\Keyence\KeyenceDeployProgram.cs`），真正操作 KV STUDIO 界面的是 `scripts\kv_studio_deploy.ps1`（独立实现，双方按冻结契约对接：参数数组传参、`%OUTDIR%\kv-deploy-result.json`、stdout 末行 `KV-DEPLOY-RESULT <code> import=… variables=… compile=… persist=…`、退出码 0/1/2/3/10/20/30/40/50）。

**开关（默认全部不注册，绝不静默）**：MCP 客户端 args 加 `--keyence-deploy` 才注册 `plc_keyence_deploy_program`；可选 `--keyence-kvs-exe <绝对路径>`、`--keyence-kv-uia <绝对路径>`、`--keyence-script <绝对路径>` 固定脚本/IDE 位置（工具级 `kvsExe`/`kvUia` 参数可逐次覆盖）。

```json
{
  "mcpServers": {
    "plc-ai-assistant-keyence-deploy": {
      "command": "dotnet",
      "args": ["...\\PlcMcp.Server.dll", "--keyence-deploy"]
    }
  }
}
```

**入参**：`source`（ST 可执行语句，红线同 `plc_keyence_generate_program`：无 VAR/PROGRAM 包装、无容器行）、`moduleName`（`^[A-Za-z_][A-Za-z0-9_]{0,47}$`）、`deviceCode`（0..255，取自目标工程自己的 MNM 导出；已知 60 KV-X520 / 59 KV-X310 / 63）、`category`（scan|function_block）、`projectDir`（.kpr 工程目录绝对路径）、可选 `variables`（`[{name,dataType}]`，编译前由脚本写入变量表）、`kvsExe`/`kvUia`/`waitCompileSeconds`（默认 40）/`outDir`（默认 `%TEMP%\kv-deploy`）/`dryRun`。

**五关含义**：
1. `mnm`——纯本机静态预检 + MNM 容器生成（复用 `KeyenceMnmGenerator`，行为未改）；此关失败即返回，不调脚本。
2. `import`——脚本在 KV STUDIO 里导入 .mnm（覆盖/插入对话框处理、模块树核验）。
3. `variables`——变量表登记（TSV 粘贴路线，即 P0 闭环的 Alt+L→Shift+Tab→Ctrl+Home 网格路线）；未传 `variables` 时为 SKIP。
4. `compile`——Ctrl+F9 转换；报告带 `state`（OK/NG）、错误/警告计数与逐条错误（含 `[错误 1232]` 未登记、`[错误214]` FB 实例未登记等实测语义）。
5. `persist`——工程保存落盘；脚本指纹判 changed，C# 侧再独立计算工程目录关键文件（*.kpr/*.prgx/*.kstx/*.mnm）清单指纹交叉佐证——**以脚本结果为准**，不一致只写入 messages 提示。

**输出**：`passed`、逐关 `stages`（PASS/FAIL/SKIP，null=未执行/未决）、编译摘要与错误列表、messages、文件路径（`mnmPath`/`outputDir`），成功精简、失败带足诊断（importDetail、persist、脚本回显尾部）。非法输入抛参数错误；流程失败返回报告不抛异常。

**红线**：只操作传入的**工程目录**（强烈建议使用副本；`projectDir` 位于 KV STUDIO 安装目录内会被直接拒绝——IDE 会在工程旁写 BackUP/Temp）；本工具**不连接 PLC、不下载、不 RUN/STOP、不写运行时变量**——那是 8501/8500 运行时通道与未来下载链的工作，且仍受各自红线约束。脚本缺失/环境缺失/KV STUDIO 起不来分别按 `KV_DEPLOY_SCRIPT_MISSING`、退出码 2/3 诚实上报，绝不伪装成功；真机行为需 `KV_DEPLOY_LIVE=1` 门控冒烟单独校准（离线测试全部用 FakeRunner 与临时假脚本）。

