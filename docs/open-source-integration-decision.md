# 开源 PLC 项目集成架构决策

- **决策日期：** 2026-11-28
- **适用基线：** `PLC-AI-Assistant`（`PlcMcp.slnx`，.NET 8 MCP 服务）
- **决策状态：** 静态调研与架构边界定稿；已对 SemaPLC / OIP / Beremiz 完成隔离 PoC（构建、单测、MCP stdio 握手、PLCopen-LD 往返），见 [open-source-integration-poc-report.md](open-source-integration-poc-report.md)；但**不代表任何外部能力已集成或通过验收**，Docker OpenPLC 仿真、matiec 编译、OIP Electron 桌面 MCP、KronEditor/NiRuLogic 运行态仍未验证
- **证据来源：** 见 [open-source-integration-assessment.md](open-source-integration-assessment.md)（已核查各官方仓库固定 Commit SHA 与许可证原文）与 [open-source-integration-poc-report.md](open-source-integration-poc-report.md)（三项目实测）。
- **本轮范围：** 任务规定"先只做调研和三个 PoC，不修改现有生产模块"。因此第四阶段要求的统一适配层在本文件中保持为**设计基线**（见第四节），`src/` 下无新增或修改代码；第五阶段要求的架构图、自研模块清单、维护成本与端到端验证结果汇总补入第四至第七节。

---

## 一、总体决策结论

维持 `PLC-AI-Assistant` 现有 .NET 8 分层不变（`PlcMcp.Contracts`、`PlcMcp.Core`、`PlcMcp.Adapters`、`PlcMcp.Runtime`、`PlcMcp.Engineering`、`PlcMcp.Server`），不将多语言外部工程系统源码整体并入 .NET 解决方案，不改造现有运行时协议适配器去承担工程编译，也不允许外部开源编译器/仿真器的“通过”结果替代真实厂商 IDE 或真机验收。

| 项目 | 决策结论 | 定位与允许方式 | 明确禁止事项 |
|---|---|---|---|
| **SemaPLC** (`fea1b87`) | **MCP/CLI 外部容器验证候选** | 仅在固定版本后，作为隔离的 localhost OpenPLC ST 编译与行为验证目标，经白名单 CLI 或隔离 MCP stdio 子进程接入 | 禁止将 `plc_forceVariables` / `plc_upload` / `plc_start` 指向非本机一次性容器；禁止宣称 OpenPLC 编译等价于商用厂商编译；禁止在打包发布中混入其镜像内 GPL/LGPL 二进制而不履行源码披露 |
| **Open Industry Project** (`94142e4`) | **首选 PLCopen/LD 互操作与 3D 虚拟调试候选** | 作为独立运行的 PLCopen TC6 (`<LD>`) 往返检验目标与 3D 场景行为测试台；必要时参考其 MIT 核心 `src/plc/` 映射规则 | 禁止启用其桌面壳连接真实现场 PLC；禁止将其 IEC 子集解释器当成厂商编译器；禁止引入 `occt-import-js` (LGPL-2.1)、`libplctag` (MPL-2.0) 或使用 OIP 商标/Logo |
| **Beremiz** (`b857b7f` / `v1.6.2`) | **仅限用户自装外部 CLI 离线互操作** | 仅在用户本机自行安装并接受其许可前提下，通过受限 Worker 调用 `Beremiz_cli.py`（只开 `clean`/`build`）与 `tc6_tree_convert` 做离线 PLCopen 检验 | 禁止复制/移植其 GPLv2+/GPLv3+/LGPLv2.1+ 源码进本仓库；禁止随本产品打包分发 IDE/Runtime；Worker 硬拒绝 `transfer`/`run`/`stop`/`connect` |
| **KronEditor** (`8518d0f`) | **不建议使用（当前阻断）** | 仅可人工阅读设计思路（状态结构体 FNV-1a 指纹、PLCopen Motion 规范对照表），不注册任何 Worker 或工具 | **禁止集成、禁止代码移植、禁止分发**：根目录 `LICENSE` 为 **GPL-3.0** 而 `README.md`/`server/LICENSE` 写 **MIT**，存在直接许可证冲突；且无 MCP/PLC CLI、使用自有 JSON-in-CDATA XML、本地仿真仅限 Linux |
| **NiRuLogic** (`4ed28d6`) | **仅作独立隔离学习/教学演示参考** | 若有教学/单板验证需要，仅由用户在隔离本机网络自行启动原版 `nirulogic-ce` 并配合浏览器客户端直连测试 | **禁止复制任何 AGPL-3.0 源码**；禁止基于其改造提供网络服务（避免触发 AGPL §13）；禁止默认全网卡 `:8081` 暴露；Arduino 编译结果不得冒充工业 PLC 厂商编译 |

---

## 二、按八大评估维度的规范边界

### 1. 可直接调用（受控进程封装前提）
当前仓库中**没有任何**开源项目达到 `Verified` 可直接调用状态。未来若确需引入外部可执行校验，只允许以下两类以**独立进程 + 绝对路径 + 参数数组（禁止 shell 拼接）**调用，且默认处于 `Unsupported` 直到通过本地实证：
- **SemaPLC 独立 CLI**（`sema-plc-tools/dist/cli.js`，仅 `detectIO`、`compile`、`verify`，且仅允许连接本机隔离 OpenPLC Docker 容器）。
- **Beremiz 离线 CLI**（用户本机安装的 `Beremiz_cli.py` 与 `tc6_tree_convert`，仅限一次性临时工作副本目录，且不绑定运行时 URI）。

### 2. MCP / CLI 接入方案
- **SemaPLC**：具备原生 **MCP stdio**（`sema-plc-tools/src/server.ts`，16 工具）与 Node CLI；最符合本仓库子进程托管模式，但若仅做离线/只读验证应优先使用 `--lite` 或关闭无容器工具，防止执行无约束的 `forceVariables`。
- **Open Industry Project**：MCP 仅存在于 Electron 桌面壳（`apps/desktop/mcpServer.cjs`），为 **Streamable HTTP POST (`http://127.0.0.1:5189/mcp`)**，默认关闭且依赖交互式桌面窗口存活；自动化批处理更适合走其源码仓的 `npm run validate-project`、`npm run check-st`、`npm run test-project`、`npm run st-oracle:xml`（需 Node `>=24`）。
- **Beremiz**：**无 MCP Server**；只能通过 `Beremiz_cli.py`（基于 `fake_wx` 无头适配）或 `python -m tc6_tree_convert` 以 CLI 方式调用。
- **NiRuLogic**：暴露 `/mcp/sse`、`/mcp/http`、`/mcp/ws`，但源码（`platform/core_mcp.go`）实证其为**浏览器页面中继**，必须有已打开的浏览器前端页面在线，无法纯粹作为后端无头 Worker 运行，不纳入本平台自动流水线。
- **KronEditor**：**无 MCP Server，无独立 PLC 工程 CLI**（仅 `:7171` 面向自有浏览器的 HTTP 服务），不具备接入条件。

### 3. 可移植代码边界
**原则：不跨语言整包搬运 TypeScript / Python / Go 代码进 .NET 8 工程；所有移植必须保留上游 MIT 版权与声明，且经人工逐行重实现/审计。**
- **允许评估参考/轻量移植（仅限 MIT 核心模块）：**
  - 来自 **OIP (`src/plc/`，MIT)**：PLCopen TC6 `<LD>` 拓扑规则（`ladderXml.ts` 中 `leftPowerRail` / `connectionPointIn` / `IMPORT_PIN_ALIASES` 标准块引脚别名规则）与显式拒收不丢弃策略（`importXml.ts`），可用于加固本仓库 `PlcMcp.Engineering/Plcopen` 与未来 `LadderIr` -> PLCopen TC6 导出器。
  - 来自 **SemaPLC (`sema-plc-tools/`，MIT)**：`findUnassignedOutputs`（已声明 `%Q` 未赋值死输出检查）和 `detectIO`（`AT %...` 映射提取）规则，可补充到本仓库 `StPrecheckAnalyzer.cs`。
- **严禁代码移植：**
  - **Beremiz**（GPLv2+ / LGPLv2.1+ / GPLv3+）
  - **NiRuLogic**（AGPL-3.0）
  - **KronEditor**（根 `LICENSE` GPL-3.0 与 README MIT 冲突，视为不可移植）
  - **OIP 非 MIT 依赖**（`occt-import-js` LGPL-2.1、`libplctag` MPL-2.0、`jolt-physics` 仅在保留完整 MIT 声明时可用且本项目无需 3D 物理引擎）与 **SemaPLC 容器层**（`matiec` GPL-3.0、`rusty` LGPL-3.0、`OpenPLC` GPL-3.0）。

### 4. 仅可借鉴的设计模式
- **SemaPLC**：声明式 `verify` 计划与 JSON 结果信封、`pulseScans`（按运行时扫描计数验证脉冲而非墙上时钟 sleep）、工具收面（`LITE_TOOLS` / `OFFLINE_TOOLS` 防模型在基础设施缺失时误改代码）。
- **OIP**：`eslint.config.js` 的 `gplOracleBan` 静态依赖隔离机制；`oracle-plcopen.mjs` 用独立 XSD (`tc6_xml_v201.xsd`) 做导出格式门控；`agentSession` 对人机共同编辑的差异审计与回退栈。
- **Beremiz**：`tc6_tree_convert` 在项目存在磁盘并发修改时拒绝写回、遇未知扩展元素立刻失败的安全策略。
- **KronEditor**：`fnv1a64Hex` 对热更新状态结构体做布局指纹校验；`Standards/plcopen.md` 将第三方标准逐条写成可执行测试契约的做法。
- **NiRuLogic**：用类 Python 文本（NiRuScript）作为 LLM 生成/编辑梯形图的中介表达式，再确定性映射到格点拓扑（供 `PlcMcp.Engineering/Ladder` 与提示词层参考，但不采用其私有格式替代 `LadderIr`）。

### 5. 不建议使用范围
1. **不替代厂商原生工程链：** 任何开源项目都**不能**替代 Keyence KV STUDIO、Inovance AutoShop、CODESYS、Siemens TIA Portal / MicroWIN SMART、Omron Sysmac Studio 或 Mitsubishi GX Works3 的原生工程导入、编译和产物签名。
2. **不介入物理设备通信与控制：** 禁止通过 OIP 桌面壳、Beremiz `transfer/connect`、SemaPLC `upload/force` 或 KronEditor SSH/EtherCAT 通道触碰任何现场真实 PLC。
3. **KronEditor 整体不建议使用：** 在其解决 `LICENSE` (GPL-3.0) 与 `README.md`/`server/LICENSE` (MIT) 矛盾、明确标准工程格式与稳定无头接口之前，不列入后续集成路线。

### 6. 许可证风险汇总
| 风险级别 | 涉及项目 | 核心风险点 |
|---|---|---|
| **阻断级（冲突/未澄清）** | **KronEditor** | 根 `LICENSE` 为 **GPL-3.0**，README 与 `server/LICENSE` 为 **MIT**，`package.json` 标记 `private: true` 无 license 字段，存在直接法律歧义。 |
| **强传染（网络服务披露）** | **NiRuLogic** | **AGPL-3.0** §13 要求修改版对外提供网络交互时必须开放源码；另含 `CLA.md` 单向商业再许可条款。 |
| **强/弱传染（组件拆分与容器分发）** | **Beremiz** | IDE/CLI 为 **GPLv2+**、Python runtime 为 **LGPLv2.1+**、C++ runtime 为 **GPLv3+**，外加 **matiec (GPL-3.0)**；不可源码引入或默认捆绑分发。 |
| **镜像/插件间接传染** | **SemaPLC** | 自身源码为 **MIT**，但默认工具链运行依赖 **matiec (GPL-3.0)**、**rusty (LGPL-3.0)**、**OpenPLC (GPL-3.0)**；若再分发构建好的 Docker 镜像，须履行相应源码提供义务。 |
| **混合资产与商标边界** | **OIP** | 主体 **MIT**，但分发完整构建包含 **occt-import-js (LGPL-2.1)**、桌面 **libplctag (MPL-2.0)**、Electron **FFmpeg (LGPL-2.1+)**；MIT 亦不授权使用 OIP 名称与 Logo。 |

### 7. 与本仓库现有架构的推荐集成边界
任何后续可选集成必须落入本仓库已有工程与治理边界，不得绕过：
1. **Worker 契约复用**：复用 `src/PlcMcp.Engineering/Jobs/EngineeringJobs.cs` 中的 `IEngineeringWorker` / `EngineeringJobRequest` / `EngineeringExecutionResult` 与 `src/PlcMcp.Engineering/Workers/External/ExternalEngineeringWorker.cs` 的隔离模式（可执行白名单、只读/一次性副本、输入输出 SHA-256、输出字节限额、超时强杀进程树、危险在线操作硬拒绝）。
2. **工具注册与门控**：通过 `src/PlcMcp.Server/Governance/ServerGovernanceServices.cs` 与 `src/PlcMcp.Server/Mcp/McpToolRouter.cs` 显式开关条件注册（类似 `--autoshop-bridge` / `--keyence-deploy`），默认关闭；缺少本地安装或配置校验失败时明确返回 `CapabilityStatus.Unsupported`。
3. **能力状态诚实口径**：对照 `src/PlcMcp.Contracts/Models/PlcModels.cs`（`CapabilityStatus`：`Supported` / `Experimental` / `Unsupported`）与 `docs/plc-vendor-coverage-roadmap.md` 状态体系：
   - 开源仿真器 / OpenPLC / OIP 测试结果**永远不得**将商用品牌条目提升为 `Verified` 或 `Supported`，必须严格标注为外部模拟证据（`Experimental` / `Simulated`），并附工具名、固定 commit/tag、目标、退出码与输入输出 SHA-256。
4. **网络安全边界**：外部服务（如 OIP MCP `127.0.0.1:5189`）仅允许 loopback；像 NiRuLogic 默认绑定 `:8081` 且 `CheckOrigin` 全放行的服务，禁止在非隔离网络启动或接入默认 MCP 路由。

### 8. 尚未在本机 IDE / PLC 验证的能力（强制红线）
截至 2026-11-28，以下能力**均尚未在本机验证**，任何后续文档或工具输出不得伪称其已验证：
1. **外部项目运行态（部分 PoC 已完成，其余未验证）：** SemaPLC / OIP / Beremiz 已完成构建、单测、MCP stdio 握手与 PLCopen-LD 往返（见 [PoC 报告](open-source-integration-poc-report.md)）；但 **Docker OpenPLC 容器仿真、matiec 编译、OIP Electron 桌面 MCP 握手、KronEditor 与 NiRuLogic 的构建/运行**均**尚未在本机实测**。
2. **商用厂商原生工程与 PLC 能力**：如 `README.md` 与 `docs/plc-vendor-coverage-roadmap.md` 所述，真实 PLC 现场读写、下载、RUN/STOP、Force IO 均未验证且默认禁用；TIA Openness、GX Works3 工程编译、Sysmac 交叉编译与 Keyence/CODESYS 从统一 `LadderIr` 生成并编译重开的闭环均尚未完成本机端到端实证。

---

## 三、推荐落地顺序（Opt-in，不阻塞主线）

在 `PlcMcp.Engineering` 的 `Domain` / `LadderIr` 主线之外，若需要外部开源辅助校验，建议顺序如下：
1. **第一步（无外部进程依赖）**：借鉴 OIP (`ladderXml.ts` / `importXml.ts`) 与 SemaPLC (`detectIO` / `findUnassignedOutputs`) 的 MIT 规则，增强本仓库 `PlcopenXmlParser` 与 `StPrecheckAnalyzer`（需独立单测与 golden 测试）。
2. **第二步（Opt-in 独立外部对照）**：优先在隔离环境中评估 **OIP**（`npm run st-oracle:xml` + `test-project`）或 **SemaPLC**（固定镜像摘要的隔离 OpenPLC Docker `verify`）作为纯行为/格式交叉验证工具，接入 `ExternalEngineeringWorker` 门控并补全 fake-worker 测试。
3. **暂缓/冻结**：**Beremiz** 仅作用户自装离线转换/编译备选；**NiRuLogic** 不进自动化流水线；**KronEditor** 维持冻结与 `Unsupported`。

---

## 四、集成后的架构图（设计基线，本轮未编码）

本节回答任务第四阶段"新增统一适配层"与第五阶段"集成后的架构图"。它描述**未来正式集成时**的目标形态；本轮未新增任何 `.cs` 文件，因为任务明确限定"不修改现有生产模块"。

### 4.1 分层与调用边界

```
              MCP 客户端（Codex / Claude / 其它 Agent，stdio）
                                │
      ┌─────────────────────────▼──────────────────────────┐
      │ PlcMcp.Server                                       │
      │  McpToolRouter + EngineeringMcpHandlers             │
      │  ServerGovernanceServices（开关 / 审批 / 审计）      │
      │  外部工具开关默认关闭；本机未安装 → fail closed，     │
      │  返回 CapabilityStatus.Unsupported                  │
      └─────────────────────────┬──────────────────────────┘
                                │
      ┌─────────────────────────▼──────────────────────────┐
      │ PlcMcp.Engineering（自有语义层，外部工具不可替代）    │
      │  Domain · Ladder/LadderIr · Plcopen/PlcopenXmlParser│
      │  Analyzers/StPrecheckAnalyzer · Jobs/IEngineering-  │
      │  Worker · Doctor/VendorDoctor ·                     │
      │  Workspace/ProjectWorkspaceManager                  │
      └─────────────────────────┬──────────────────────────┘
                                │ IEngineeringWorker
      ┌─────────────────────────▼──────────────────────────┐
      │ Workers/External（既有隔离基线，直接复用）           │
      │  ExternalEngineeringWorker                          │
      │   · ExternalWorkerClient（JSON-RPC over stdio）     │
      │   · ExternalWorkerSecurityPolicy（路径白名单/限额）  │
      │   · WorkerHandshakeResponse（名称/版本/协议/能力）   │
      │   · WorkerTrustLevel：Untrusted / Experimental /    │
      │     Verified（外部结果永不自动升级为厂商证据）        │
      └────────┬────────────────┬────────────────┬─────────┘
               │ 独立进程        │ 独立进程        │ 独立进程
    ┌──────────▼───────┐ ┌──────▼─────────┐ ┌────▼─────────────────┐
    │ OIP 对照         │ │ SemaPLC CLI    │ │ Beremiz（用户自装）   │
    │ Node >= 24 源码   │ │ node dist/cli. │ │ python -m             │
    │ st-oracle:xml /  │ │ js detectIO /  │ │ tc6_tree_convert /    │
    │ test-project /   │ │ compile /      │ │ Beremiz_cli.py 仅允许 │
    │ vitest(src/plc)  │ │ verify         │ │ clean / build         │
    │ 库层，无 Electron │ │ 需 Docker +    │ │ 需 matiec/GCC；硬拒绝 │
    │                  │ │ 固定镜像摘要    │ │ transfer/run/stop     │
    └──────────────────┘ └────────────────┘ └───────────────────────┘

    冻结区：KronEditor（根 LICENSE GPL-3.0 与 README/server/LICENSE MIT 冲突）
            NiRuLogic（AGPL-3.0；MCP 为浏览器页面中继；默认 0.0.0.0:8081）
```

### 4.2 任务要求的六个适配层组件的归属

| 第四阶段要求组件 | 设计归属 | 已存在可直接复用的实现 | 本轮状态 |
|---|---|---|---|
| `ExternalToolRegistry` | `PlcMcp.Engineering` 下新增注册表，按工具 id 解析可执行路径、版本 pin、工作目录根 | `Workers/External/VendorProfileDetectorRegistry.cs`（安装探测）＋ `PlcMcp.Adapters/{Default,Configured}PlcComposition.cs`（组合注册）＋ `McpToolRouter.cs` 条件注册（类比 `--autoshop-bridge` / `--keyence-deploy`） | 仅设计 |
| `ExternalToolCapability` | 工具能力声明：操作名、输入输出契约、信任等级、能力证据 | `WorkerHandshakeResponse.Capabilities` / `CapabilityEvidence`、`WorkerTrustLevel`、`PlcMcp.Contracts` 的 `CapabilityStatus`（`Supported`/`Experimental`/`Unsupported`） | 契约已存在，仅缺面向外部工具的聚合视图 |
| `ExternalToolProcess` | 独立进程托管：参数数组、超时、取消、进程树强杀、输出限额 | `IProcessRunner` / `IExternalProcess` / `DefaultProcessRunner`、`ExternalWorkerClient`（`RpcTimeout`、`MaxProcessLifetime`、`MaxOutputBytes`、`KillProcessTree`、`StderrTail`、`ExitCode`） | **生产实现已存在** |
| `ExternalToolJob` | 作业生命周期：提交、状态轮询、结果信封、取消 | `EngineeringJobRequest` / `EngineeringExecutionResult` / `EngineeringJobType`（`InspectProject`、`ExportPou`、`ValidatePou`、`CompileProject`、`DiffProjects`）、`WorkerSubmitJobRequest`、`WorkerJobStatusResponse`（`state`、`progress`、`exitCode`） | **生产实现已存在** |
| `ExternalArtifact` | 产物描述与完整性：路径、类型、大小、SHA-256 | `WorkerArtifactDescriptor`（`name`/`relativePath`/`artifactType`/`sizeBytes`/`sha256`）、`WorkerArtifactsResponse`、`ProjectWorkspaceManager.ComputeSha256` / `VerifyIntegrity` | **生产实现已存在** |
| `ExternalToolDiagnostics` | 健康检查与失败原因：安装状态、工具链版本、逐项检查、stderr 尾部、退出码 | `WorkerDoctorReport` / `WorkerDoctorCheckItem`、`Doctor/VendorDoctor.cs`、`EngineeringExecutionResult.Details`（含 `Worker x version (bitness)`、`ExitCode`、`Stderr`） | **生产实现已存在** |

结论：六个组件中四个（进程、作业、产物、诊断）在本仓库已有生产实现，正式集成阶段主要是补 `ExternalToolRegistry` 与 `ExternalToolCapability` 两个聚合层，属增量小改动，符合任务"避免重复造轮子"的要求。

### 4.3 外部工具八项强制操作要求的落点

| 任务要求 | 现有机制落点（已实证存在于源码） |
|---|---|
| 独立工作目录 | `ExternalWorkerSecurityPolicy.AllowedWorkspaceRoots` + `ValidateWorkspaceRoot` + `ProjectWorkspaceManager.SanitizePath` + `CreateWorkingCopy(sourcePath, targetDirectory, readOnly)` |
| 超时和取消 | `ExternalEngineeringWorkerConfig.TimeoutSeconds` → `RpcTimeout`（下限 5 秒）、`MaxProcessLifetime`（默认 300 秒）、`Kill(entireProcessTree: true)`、`CancellationToken` 贯穿 `ExecuteAsync` |
| 捕获 stdout/stderr | `ExternalWorkerClient` 读取双管道并保留 `StderrTail`，超出 `MaxOutputBytes`（默认 10 MiB）即强杀进程树 |
| 保存工具版本 | `WorkerHandshakeResponse` 的 `workerName`/`workerVersion`/`protocolVersion`/`bitness`/`runtimeEnvironment`，配合 `ExpectedWorkerName`/`ExpectedWorkerVersion`/`ExpectedProtocolVersion` 与 `RequirePinnedIdentity`；上游仓库 commit SHA 记入产物与本文档 |
| 记录输入/输出文件哈希 | 输入侧 `ProjectSnapshot.Sha256` / `ByteLength`（`ComputeSha256`、`VerifyIntegrity`）；输出侧 `ExternalWorkerSecurityPolicy.ValidateAndVerifyArtifact(constrainedWorkingDirectory, descriptor)` 按 `WorkerArtifactDescriptor.Sha256` 逐件复核 |
| 检查退出码 | `ExternalWorkerClient.ExitCode` 与 `WorkerJobStatusResponse.ExitCode` 均写入结果 `Details`；`CompileProject` 报告 completed 但零产物时直接判失败 |
| 保留工程副本 | `CreateWorkingCopy(sanitizedProjectPath, readOnly: WorkingCopyReadOnly)` 生成一次性副本；外部进程只收到 `snapshot.WorkingPath`，原始工程路径不下传 |
| 安全路径检查 | 可执行文件绝对路径白名单全等匹配（`AllowedExecutablePaths.Contains(Path.GetFullPath(...))`）、工作目录根校验（`ValidateWorkspaceRoot`）、产物相对路径不得逃逸受限工作目录、参数以数组传入不做 shell 拼接 |

在此之上，`ExternalWorkerSecurityPolicy.IsHardRejectedOperation` 对作业名与作业参数执行硬拒绝：操作属于 Download/RunStop/Force/HmiPublish 类，或任一 option 的键/值包含 `download`、`run`、`stop`、`force`、`hmipublish`/`hmi_publish`、`plc_write`、`flash`，直接返回 `CapabilityStatus.Unsupported` 且不启动进程。任务"禁止用开源仿真替代原厂编译/禁止触碰真机"的约束由该层保证，因此正式集成阶段无需在外部工具侧另建安全门。

---

## 五、必须自主开发的模块

以下模块没有可用的开源等价物，或因其承载平台的责任边界，必须由本仓库自研，外部项目只能作为交叉验证目标或设计参考。

| 自研模块 | 必须自研的原因 | 现有落点 |
|---|---|---|
| 厂商工程格式读写与加密处理（AutoShop HCPP/MainBlob、Keyence 项目快照与 `mnm` 生成、GX Works3 元数据、TIA/Sysmac 工程对象） | 私有格式、版本与授权绑定，五个开源项目均不产出这些格式；PLCopen TC6 交换在这些 IDE 中支持度不完整 | `Workers/AutoShop/ProjectFormat/`、`Workers/Keyence/`、`Workers/GxWorks3/`、`Workers/Siemens/`、`Workers/Omron/` |
| 现场协议适配器与地址模型（S7、MC/SLMP、FINS、Keyence HostLink/ACL、Modbus TCP、OPC UA） | 涉及真实设备语义与安全门；开源项目全部不含这些通道 | `PlcMcp.Adapters/Protocols/` |
| 治理、审批、审计与能力状态诚实口径 | 平台对外承诺"什么已验证"的唯一责任层，不能委托给外部进程自述 | `PlcMcp.Runtime/{Governance,Policy}`、`PlcMcp.Server/Governance/`、`PlcMcp.Contracts` 的 `CapabilityStatus` |
| 统一梯形图 IR（`LadderIr`）与其 SVG 渲染 | 任务是"不允许把 ST 转换后的图片冒充原生 LD 工程"；IR 与原生 LD 的判定标准必须由本仓库定义 | `PlcMcp.Engineering/Ladder/` |
| `LadderIr → PLCopen TC6 <LD>` 导出器 | 本仓库当前无该导出器；OIP/SemaPLC/Beremiz 各自的实现语言与运行时不可直接并入 .NET，只能按 MIT 规则重实现 | `PlcMcp.Engineering/Plcopen/`（现仅有解析侧 `PlcopenXmlParser.cs`，导出器待建） |
| ST 预检与死输出/IO 映射检查 | 需要在无 Docker、无厂商 IDE 的环境下先给 Agent 反馈；容器内 `iec2c` 不可作为唯一门 | `PlcMcp.Engineering/Analyzers/StPrecheckAnalyzer.cs` |
| 证据链规范（工具名+commit/镜像摘要+退出码+输入输出 SHA-256） | 下游审计与"未验证不得宣称已验证"红线依赖此格式统一 | `EngineeringExecutionResult.Details` + `artifacts/`（已被 .gitignore 忽略） |
| 跨工具 PLCopen 一致性测试台（同一份 `<LD>` 喂 OIP / Beremiz / 本仓库解析器比对） | 三项目各自内部往返已通，但跨实现等价只能由本仓库编排 | 待建（建议 `tests/PlcMcp.Engineering.Tests/` 下 golden 用例） |

同时明确不重复实现：图形化 LD 编辑器 UI、3D 物理仿真、CAD/STEP 导入、HMI 运行时、Arduino 工具链、`matiec`/`rusty` 编译器本体，一律通过外部进程调用或仅借鉴设计。

---

## 六、维护成本

估算口径：单位为"人日/季度"，假设每季度跟随上游 bump 一次；均含回归验证与文档更新，不含新功能开发。数字是本项目基于当前 PoC 实测的工程量判断，尚未在实际长期运维中计量。

| 集成对象 | 新增依赖面 | 版本锁定方式 | 每次 bump 必须重跑 | 估算维护量 | 主要成本来源 |
|---|---|---|---|---|---|
| **OIP（库层/CLI 对照）** | Node `>= 24` + 完整源码检出 + `npm ci`（693 包）+ `xmllint` | 固定 commit SHA（当前 `94142e4`） | `npx vitest run src/plc/ladder src/plc/exchange`、`npm run st-oracle:xml`、自建往返用例哈希对比 | 约 0.5 人日/季度 | 上游提交频率高（本次快照日期为核查前 1 天）；`tc6_xml_v201.xsd` oracle 依赖外部仓库路径 |
| **SemaPLC（Docker 容器验证）** | Docker（`linux/amd64` 强制）、自建镜像链：`rusty v0.5.0`（需 LLVM 21）、`matiec v4.0.11`、`xml2st v4.0.3`、OpenPLC Runtime 固定 commit `f1a70e9`、`librecorder` 插件 | 固定镜像摘要（digest）优先于 tag | 镜像重建、`compile` 成功/失败用例、`verify` 行为闭环、`forceVariables`/`trace` 输入输出用例 | 约 2–4 人日/季度 | 本机无 Docker，当前完全 Blocked；构建失败多为工具链版本联动（LLVM/MatIEC/OpenPLC 三方 pin），排障成本最高；容器默认凭据 `admin/admin123` 必须限定在一次性容器 |
| **Beremiz（用户自装离线 CLI）** | Python（上游基线 3.14）、`wxPython 4.2.4`、`lxml 6.1.1`、MatIEC + GCC 目标链 | 固定 tag `v1.6.2` / commit `b857b7f` | `tc6_tree_convert` 自带 5 组测试 + 46 工程往返脚本；正式集成后需补 `Beremiz_cli.py build` 产物哈希 | 约 1–2 人日/季度 | 转换层轻量可维护，`build` 需 Linux 或已装工具链主机，Windows 本机不可复现；GPL 家族使任何"打包分发"改动都需法务复核 |
| **跨实现 PLCopen 一致性测试台（自研）** | 无外部新依赖（本仓库 C# + golden 语料） | golden XML 文件本身入版本库 | 三方解析/往返等价断言 | 约 0.5 人日/季度 | 语料随上游方言漂移需人工归因（区分本仓库缺陷 vs 上游变更） |
| **许可证复核** | 无 | 每次 bump 记录 commit SHA | 复核根 `LICENSE`、`THIRD_PARTY*`、子包 `LICENSE`；跟踪 KronEditor 冲突是否澄清 | 约 0.2 人日/次 | 5 个项目许可证组合（MIT/GPL-3.0/LGPL-3.0/GPLv2+/LGPLv2.1+/GPLv3+/AGPL-3.0/MPL-2.0）+ OIP 商标边界 |
| **KronEditor / NiRuLogic** | 无（不集成） | 不适用 | 仅年度复查许可证与接口是否变化 | 约 0.1 人日/年 | 维持 `Unsupported` 判定并避免误引用 |

合计可控成本：不引入 SemaPLC 容器时约 **2–3 人日/季度**（OIP 0.5 + Beremiz 1–2 + 测试台 0.5 + 许可证复核 0.2）；引入 Docker 全链后升至约 **4–7 人日/季度**，且需要一台具备 Docker 与 matiec 的验证主机常驻。

退出策略：任一外部工具连续两次 bump 造成不可归因的往返语义漂移，或上游许可证文本发生变化，立即降级为 `Unsupported` 并从 MCP 路由摘除，只保留其产物作为历史证据。

---

## 七、端到端验证结果汇总

| 集成对象 | 本轮端到端验证到那一层 | 结论口径 |
|---|---|---|
| OIP | ST `LADDER` → `toPlcopenXml`（7693 字节 TC6 `tc6_0201`，含 `<LD>`）→ `importPlcopenXml` → `compile` → 5 组输入逐扫描 `Motor/Alarm` 相等（`equal=true`、`importNotes=[]`） | 已实证（库层，`Simulated/Experimental`）；证据：`artifacts/open-source-poc/oip/` |
| Beremiz | `plc.xml` → 文本树 → `plc.xml` 规范化比较，46/46 `canonical_diff=null`、`all_equal=true`；`iec61131_lang_test/CounterLD.ld` 重建出 `rebuilt.plc.xml`（155634 字节） | 已实证（交换格式层）；**编译 Blocked**（无 matiec/GCC）。注意：本轮证明的是交换格式规范化等价，扫描级行为等价仅由 OIP 侧证明 |
| SemaPLC | `npm ci` + `tsc` 构建、`npm test` 554/555、MCP stdio `initialize`/`tools/list` 返回 16 工具、`detectIO` 正确解析 `%IX0.0`/`%QX0.0` | 部分实证；**自然语言→编译→仿真→行为验证整链 Blocked**（本机无 Docker） |
| 本仓库 `PlcopenXmlParser` / `LadderIr` ↔ 外部工具 | 未做 | 未验证，属下一步最高优先缺口 |

当前端到端状态：**没有任何一条从"自然语言需求"到"可下载产物"的链路在本轮通过验收**。本轮只建立格式与库层互操作证据，厂商 IDE 编译与真机下载仍由既有 Worker 与治理层负责，开源工具结果一律标注 `Simulated` / `Experimental`。

---

## 八、权威参考来源索引（核查日期：2026-11-28）

- **SemaPLC**：<https://github.com/midea-ai/SemaPLC>（commit `fea1b87a112bf947197f501168ee35771fdc6377`；`LICENSE`、`THIRD_PARTY_NOTICES.md`、`sema-plc-tools/package.json`、`sema-plc-tools/src/server.ts`、`sema-plc-tools/src/cli.ts`、`sema-plc-tools/src/compiler.ts`、`sema-plc-tools/src/config.ts`、`sema-plc-tools/runtime/Dockerfile.plc-dev`、`sema-plc-web/package.json`、`sema-plc-web/src/transformer/st-to-ladder.ts`）。
- **Open Industry Project**：<https://github.com/Open-Industry-Project/Open-Industry-Project>、官网 <https://www.openindustryproject.org/>（commit `94142e4095abace349af9231b159b4ae6f0df31b`；`LICENSE`、`THIRD_PARTY_NOTICES.md`、`package.json`、`apps/desktop/package.json`、`apps/desktop/mcpServer.cjs`、`docs/agent-tools.md`、`src/editor/agent/tools.ts`、`src/plc/ladder/ladderXml.ts`、`src/plc/ladder/ladderXml.test.ts`、`src/plc/exchange/importXml.ts`、`scripts/oracle-plcopen.mjs`、`scripts/validate-project.mjs`、`scripts/check-st.mjs`）。
- **Beremiz**：<https://github.com/beremiz/beremiz>、官网 <https://beremiz.org/>（`master` / tag `v1.6.2`，commit `b857b7f7552de165a3755022aac30c6624feb412`；`README.md`、`COPYING_for_IDE`、`COPYING_for_Python_Runtime`、`COPYING_for_C_Runtime`、`requirements.txt`、`requirements_pinned.txt`、`doc/install.rst`、`Beremiz_cli.py`、`CLIController.py`、`tc6_tree_convert/README.md`）。
- **KronEditor**：<https://github.com/Krontek/KronEditor>（commit `8518d0ff2c3b3f9c2ee11a50803b5ea891abbda0` / tag `v1.1.2` `128ac3c68d6915784e1f2a6ed423b18690f2e0f1`；`README.md`、`LICENSE`、`server/LICENSE`、`package.json`、`host-agent/go.mod`、`host-agent/main.go`、`server/go.mod`、`src/services/XmlService.js`、`src/services/CTranspilerService.js`、`Standards/plcopen.md`）。
- **NiRuLogic**：<https://github.com/NiRuLabs/NiRuLogic>（commit `4ed28d6f70ef7ed6643953aa7d5c16433c09db39`；`README.md`、`LICENSE`、`CLA.md`、`THIRD_PARTY_LICENSES.md`、`platform/go.mod`、`platform/main_ce.go`、`platform/core_routes.go`、`platform/core_mcp.go`、`platform/core_compile.go`、`platform/core_app.go`）。
- **本仓库对照基线**：[`README.md`](../README.md)、[`THIRD-PARTY-NOTICES.md`](../THIRD-PARTY-NOTICES.md)、[`docs/research-and-architecture.md`](research-and-architecture.md)、[`docs/plc-vendor-coverage-roadmap.md`](plc-vendor-coverage-roadmap.md)、[`docs/vendor-integration-plan.md`](vendor-integration-plan.md)、[`src/PlcMcp.Engineering/Jobs/EngineeringJobs.cs`](../src/PlcMcp.Engineering/Jobs/EngineeringJobs.cs)、[`src/PlcMcp.Engineering/Workers/External/ExternalEngineeringWorker.cs`](../src/PlcMcp.Engineering/Workers/External/ExternalEngineeringWorker.cs)、[`src/PlcMcp.Server/Mcp/McpToolRouter.cs`](../src/PlcMcp.Server/Mcp/McpToolRouter.cs)、[`src/PlcMcp.Server/Governance/ServerGovernanceServices.cs`](../src/PlcMcp.Server/Governance/ServerGovernanceServices.cs)。
