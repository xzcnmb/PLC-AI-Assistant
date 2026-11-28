# Antigravity 独立架构审查与网上调研报告

- **审查日期：** 2026-11-28
- **协作任务：** Octopus Collab Task `#task_480_4288` · Thread `#t_481_7ecd`（Read-Only Mode）
- **唯一原始验收依据：** [`D:\技术架构方案.md`](file:///D:/技术架构方案.md)（v1.0，2026-11-28；注：`C:\Users\18735\Desktop\任务优化方案.txt` 为空文件，0 字节）
- **审查范围与纪律：** 严格只读核查工作区 `E:\plc mcp` 真实源码（含全部 git untracked 新增文件）、Schema、测试与 ADR；未修改任何共享代码、测试、配置或原始文档；未执行构建（由主代理统一构建测试）。

---

## 一、执行摘要（Executive Summary）

对照 [`D:\技术架构方案.md`](file:///D:/技术架构方案.md)（v1.0）核实，当前仓库已在**领域模型、受限布尔/定时器/计数器子集仿真、SVG 预览持久化、持久化工程 Job 执行器与 Opt-in LLM Provider**方面建立起高质量的离线核心底座，**未触碰现场 PLC 或伪造真机/原厂编译**；但距离原始架构方案要求的“**自然语言 → 控制设计/状态机 → 厂商原生可编辑 LD → 原厂编译与有限自动修复 → 行为仿真 → 审批导出**”垂直闭环，仍存在以下核心缺口与偏离：

1. **P0 — 厂商原生梯形图工程闭环尚未形成（Phase 4 阻塞）：** 尚无 `ILadderEngineeringBackend`、无 `LadderIr → PLCopen TC6 <LD>` 导出器；本机仅装有 Inovance AutoShop 4.12.0.2（其 `.LD/.gdt` 未逆向且 `MAIN.LD` 编译不产出 `.compile`），CODESYS V3 与 Keyence KV STUDIO 均未安装。
2. **P0 — 状态机 Lowering 与 §11 输送线端到端闭环断层：** `ControlProjectPlanner` 能生成 `StateMachine` 模型，但 `DeterministicLogicGenerator` 只接收显式 `LogicRungSpecification` 布尔表达式，不消费 `StateMachine`/`Device`/`Interlock`/`Alarm`，缺少状态机到 LD/ST 的 Lowering 链与输送线完整 E2E。
3. **P0 — `BuildRepairAgent` 孤立未闭环：** `BuildRepairAgent.cs` 仅被单元测试调用，未接入 `EngineeringWorkflowJobExecutor` / MCP / 真实或模拟编译后端 / 工作副本 SHA-256 链 / 审批令牌校验，且仅支持 `LadderProgram` 全量 JSON diff。
4. **P1 — 代码契约与实现偏离（无需缺失厂商环境即可先修复）：**
   - `EngineeringWorkflowMcpHandlers.cs#L164-L169` 能力矩阵文本严重滞后（仍写未建 TOF/TP/CTU、未存 raw simulation/SVG、BuildRepairAgent 为 Planned）。
   - 双 Job 模型并存（`FileJobStateMachine` vs `EngineeringWorkflowJobStore`），且新 Job 缺少 `TimedOut`、`target`、`sourceHash`、`resultHash`、`artifactIds` 与 `plc_engineering_build`/`export` 接入。
   - `LadderValidator` 缺少环路、不可达节点、Timer 实例重复使用检查；`StPrecheckAnalyzer` 未接管通用 IR/项目静态分析，§6.5 的 15 条首批规则尚缺 9 条。
   - 缺失 `plc_engineering_run_tests(level=0)` 显式入口；缺少 `DataType.Time`/`VendorSpecific`；`schemas/*.schema.json` 无运行时校验引擎；同步落盘操作未写入 `IAuditLog`；缺少离线审查包导出；缺少有来源的本地知识库检索接口（§5.4）。

---

## 二、交付物 A：原始要求逐章逐项对照矩阵

> 状态口径：`已完成` / `部分完成` / `缺失` / `偏离` / `合理分期` / `环境阻塞`。以下行号与符号均在 2026-11-28 直接核实自当前磁盘文件。

| 章节 / 原始要求 | 状态 | 代码文件与行号实证 | 偏离 / 违背约束 / 缺口说明 | 优先级 |
|---|---|---|---|---|
| **§0 / §1.1** 不推倒重来，保留既有 `PlcMcp.Server` / `Contracts` / `Runtime` / `Adapters` / Workers | **已完成** | [PlcMcp.Engineering.csproj](file:///E:/plc%20mcp/src/PlcMcp.Engineering/PlcMcp.Engineering.csproj#L1-L13), [PlcMcp.Server.csproj](file:///E:/plc%20mcp/src/PlcMcp.Server/PlcMcp.Server.csproj#L1-L23) | 遵循渐进扩展原则；未改动协议适配器或绕过安全门。 | — |
| **§0.8 / §9.1** 禁止连接现场 PLC、下载、Force、RUN/STOP | **已完成** | [McpToolRouter.cs](file:///E:/plc%20mcp/src/PlcMcp.Server/Mcp/McpToolRouter.cs#L417-L649), [EngineeringWorkflowMcpHandlers.cs](file:///E:/plc%20mcp/src/PlcMcp.Server/Mcp/EngineeringWorkflowMcpHandlers.cs#L734-L746) | 工程工作流全程纯离线；`build`/`export` fail closed。 | — |
| **§2.1–§2.3** 新增模块分层与 `EngineeringOrchestrator` 编排层 | **部分完成 / 偏离** | [EngineeringWorkflowMcpHandlers.cs](file:///E:/plc%20mcp/src/PlcMcp.Server/Mcp/EngineeringWorkflowMcpHandlers.cs#L19-L1031) | **偏离：** 缺少统一的 `EngineeringOrchestrator` 与 `VerificationCoordinator`；编排逻辑直接落在静态 MCP Handler 中，且与 `Planning`/`Generation`/`Testing` 未贯通成单一管线。 | **P1** |
| **§2.3** 能力按“品牌+产品线+CPU+IDE+运行时+操作”声明及状态口径 | **部分完成 / 偏离** | [EngineeringWorkflowMcpHandlers.cs](file:///E:/plc%20mcp/src/PlcMcp.Server/Mcp/EngineeringWorkflowMcpHandlers.cs#L87-L195), [PlcModels.cs](file:///E:/plc%20mcp/src/PlcMcp.Contracts/Models/PlcModels.cs#L52-L58) | **偏离：** ① `plc_engineering_capabilities` 硬编码静态数组，`exactTargetValidated = false`、`localInstallationChecked = false`，未联动 `VendorDoctor`；② **描述滞后**：`#L164` 漏列 TOF/TP/CTU，`#L165` 误称 raw simulation/SVG 未存储，`#L169` 误称 BuildRepairAgent 未实现；③ `CapabilityStatus` 枚举仅含 `Supported/Unsupported/Experimental`，`Simulated/Planned` 仅存在于匿名 JSON。 | **P1** |
| **§3.1–§3.2** `EngineeringProject` 与 `Requirement` 追踪模型 | **已完成** | [EngineeringDomainModels.cs](file:///E:/plc%20mcp/src/PlcMcp.Engineering/Domain/EngineeringDomainModels.cs#L23-L39,L124-L162) | 含 `schemaVersion="1.0"`、需求追踪与 `unresolvedQuestions`。 | — |
| **§3.3** Variable / I/O 模型（含 `Time` / `VendorSpecific` 与空地址原则） | **部分完成 / 偏离** | [EngineeringDomainModels.cs](file:///E:/plc%20mcp/src/PlcMcp.Engineering/Domain/EngineeringDomainModels.cs#L41-L56), [PlcModels.cs](file:///E:/plc%20mcp/src/PlcMcp.Contracts/Models/PlcModels.cs#L23-L34), [IoPlanningService.cs](file:///E:/plc%20mcp/src/PlcMcp.Engineering/Planning/IoPlanningService.cs#L120-L150) | 未确认地址保持 `null` 已严格落实。**偏离：** `DataType` 复用 `PlcDataType`，**缺失 §3.3 要求的 `Time` 与 `VendorSpecific`**（定时器 PT/ET 与厂商专有类型受限）。 | **P1** |
| **§3.4** 10 类设备模型与模板 | **部分完成** | [EngineeringDomainModels.cs](file:///E:/plc%20mcp/src/PlcMcp.Engineering/Domain/EngineeringDomainModels.cs#L12,L58-L70), [ConveyorMotorTemplate.cs](file:///E:/plc%20mcp/src/PlcMcp.Engineering/Planning/ConveyorMotorTemplate.cs#L13-L61) | 枚举齐全，但实际模板仅实现 `Conveyor`/`Motor` 一类，缺气缸、阀、传感器、扫码、视觉、机器人握手、伺服轴、报警等模板。 | **P2** |
| **§3.5** 显式状态机模型 | **部分完成** | [EngineeringDomainModels.cs](file:///E:/plc%20mcp/src/PlcMcp.Engineering/Domain/EngineeringDomainModels.cs#L72-L102), [ConveyorMotorTemplate.cs](file:///E:/plc%20mcp/src/PlcMcp.Engineering/Planning/ConveyorMotorTemplate.cs#L625-L840) | Domain 模型与模板生成完整，但缺少向 LD/ST Lowering 的编译器（见 Phase 3）。 | **P0** |
| **§4.1–§4.2** `LadderDiagram IR`、24 种节点、序列化与 `LadderValidator` | **部分完成** | [LadderIr.cs](file:///E:/plc%20mcp/src/PlcMcp.Engineering/Ladder/LadderIr.cs#L8-L180), [LadderIrPropertyTests.cs](file:///E:/plc%20mcp/tests/PlcMcp.Engineering.Tests/LadderIrPropertyTests.cs#L12-L214) | 节点、端口、连接图与往返序列化已建。**缺口：** ① `LadderValidator` **不检查环路、不可达节点、悬空输出、Timer/Counter 参数与实例复用、分支配对**；② 无目标厂商不支持节点校验器；③ 属性测试仅测单串联，未测随机并联分支与功能块拓扑。 | **P1** |
| **§4.3 / §8** Ladder Layout / SVG Renderer 与可视化 | **已完成核心 / 合理分期** | [LadderSvgRenderer.cs](file:///E:/plc%20mcp/src/PlcMcp.Engineering/Ladder/Rendering/LadderSvgRenderer.cs#L33-L217), [EngineeringMcpHandlers.cs](file:///E:/plc%20mcp/src/PlcMcp.Server/Mcp/EngineeringMcpHandlers.cs#L69-L183) | 确定性布局、防过载预算、水印与 `persistPreview` 落盘均已完成。**区分 MUST vs 建议：** §8 对无 UI 仓库仅强制要求 SVG/JSON 产物；未单独暴露 `LadderRenderModel` JSON、错误节点标红、分页渲染、PNG 导出及交互缩放属 **P2 建议/合理分期**，非当前硬阻断。 | **P2** |
| **§4.4 / Phase 3** 状态机/设备到 LD & ST 生成器 | **部分完成 / 核心缺口** | [DeterministicLogicGenerator.cs](file:///E:/plc%20mcp/src/PlcMcp.Engineering/Generation/DeterministicLogicGenerator.cs#L9-L405) | **已实现：** 显式布尔表达式到 `LadderProgram` 与受限 Boolean ST。**核心缺口：** ① **无状态机 Lowering**，不读取 `project.StateMachines`/`Devices`/`Interlocks`/`Alarms`；② 生成器不支持输出 `TimerOn`/`Compare`/`Move` 等；③ 无完整模板库与厂商指令映射。 | **P0** |
| **§4.5 / Phase 4** `ILadderEngineeringBackend` 与首个厂商原生 LD 闭环 | **缺失 / 环境阻塞** | [PlcopenXmlParser.cs](file:///E:/plc%20mcp/src/PlcMcp.Engineering/Plcopen/PlcopenXmlParser.cs#L8-L258), [CodesysWorker.cs](file:///E:/plc%20mcp/src/PlcMcp.Engineering/Workers/Codesys/CodesysWorker.cs#L15-L21,L322), [AutoShopInjectTools.cs](file:///E:/plc%20mcp/src/PlcMcp.Server/Governance/AutoShopInjectTools.cs#L845-L855), [vendor-backend-selection-adr.md](file:///E:/plc%20mcp/docs/vendor-backend-selection-adr.md) | 无 `ILadderEngineeringBackend`、无 `BackendCapabilityReport`、无 `LadderIr → PLCopen TC6 <LD>` 导出器；CODESYS/KV STUDIO 本机缺失，AutoShop `.LD/.gdt` 未逆向且 `MAIN.LD` 不产出 `.compile`。 | **P0** |
| **§5.1–§5.3** 受控 AI 工作流、Schema 校验、LLM Provider 与模型约束 | **部分完成** | [RequirementAnalysis.cs](file:///E:/plc%20mcp/src/PlcMcp.Engineering/Requirements/RequirementAnalysis.cs#L68-L179), [OpenAiCompatibleRequirementAnalysisProvider.cs](file:///E:/plc%20mcp/src/PlcMcp.Engineering/Requirements/OpenAiCompatibleRequirementAnalysisProvider.cs#L13-L250), [EngineeringJsonSchemaTests.cs](file:///E:/plc%20mcp/tests/PlcMcp.Engineering.Tests/EngineeringJsonSchemaTests.cs#L1-L75) | Opt-in OpenAI-compatible provider 安全边界（HTTPS/loopback、脱敏、不编造地址）完备且已接 MCP。**偏离/缺口：** ① **JSON Schema 引擎缺失**：`schemas/*.schema.json` 仅被结构单测检查，运行时未执行真实 Draft 2020-12 校验（`RequirementAnalysisProposal` 也无 `.schema.json`）；② 缺统一多阶段 Orchestrator 与修复/测试生成 Prompt 管理；③ 未运行真实 API 受控测试。 | **P1** |
| **§5.4** 可追溯本地 RAG 知识库 | **缺失（合理分期）** | 无实现文件 | 文档已明确“向量库非首要阻塞”，但第一阶段要求基于文件/Markdown/JSON 的本地索引与来源/适用范围元数据过滤（防跨型号混用指令）。当前完全空白。 | **P2** |
| **§6.1** 统一工程 Job 模型（`TimedOut`/哈希/产物/工作目录） | **部分完成 / 偏离** | [EngineeringWorkflowJobStore.cs](file:///E:/plc%20mcp/src/PlcMcp.Server/Governance/EngineeringWorkflowJobStore.cs#L9-L64), [EngineeringWorkflowJobExecutor.cs](file:///E:/plc%20mcp/src/PlcMcp.Server/Governance/EngineeringWorkflowJobExecutor.cs#L41-L282), [JobStateMachine.cs](file:///E:/plc%20mcp/src/PlcMcp.Runtime/Governance/JobStateMachine.cs#L7-L37) | **偏离：** ① 存在新旧两套 Job 存储（`engjob_*` vs `job_*`）；② `EngineeringWorkflowJobState` 缺 `TimedOut`（§6.1），缺 `target`、`sourceHash`、`resultHash`、`artifactIds`、`workspacePath`、`evidence`；③ `EngineeringWorkflowJobMcpHandlers` 仅接通 `run_tests`/`generate_ladder`/`generate_st`，未接 `build`/`repair`。 | **P1** |
| **§6.2–§6.3** 统一编译诊断与 `BuildRepairAgent`（3 轮上限/diff/审批） | **部分完成 / 未闭环** | [BuildRepairAgent.cs](file:///E:/plc%20mcp/src/PlcMcp.Engineering/Generation/BuildRepairAgent.cs#L9-L357) | 核心逻辑（3 轮上限、强制重校验、独立语义变更检测 `HasSameExecutableIr`）已高质量实现。**关键缺口：** 完全孤立于 MCP/Job/真实编译器/ArtifactStore 之外；未绑定 `ApprovalBindingVerifier`；仅支持 `LadderProgram` 且 diff 为整份 JSON 拼接，无行数/节点数修改上限。 | **P0** |
| **§6.4** 仿真分级（Level 0/1/2/3）与 `VerificationScenario` | **部分完成** | [LadderSimulator.cs](file:///E:/plc%20mcp/src/PlcMcp.Engineering/Testing/Simulation/LadderSimulator.cs#L44-L250), [CompiledLadderProgram.cs](file:///E:/plc%20mcp/src/PlcMcp.Engineering/Testing/Simulation/CompiledLadderProgram.cs#L8-L440), [VerificationScenario.cs](file:///E:/plc%20mcp/src/PlcMcp.Engineering/Testing/Scenarios/VerificationScenario.cs#L9-L98), [EngineeringWorkflowMcpHandlers.cs](file:///E:/plc%20mcp/src/PlcMcp.Server/Mcp/EngineeringWorkflowMcpHandlers.cs#L346-L498) | Level 1 已覆盖 Bool + TON + TOF + 非重触发 TP + Boolean-Q-only CTU 及 3 格式报告/原始结果持久化。**缺口：** ① **Level 0 缺显式入口与统一结果**（`run_tests` 硬编码 `level = 1`）；② 缺边沿/CTD/CTUD/数值 CV/比较算术/状态机直接断言；③ Level 2/3 属合理分期且受本机无 Docker/matiec 环境限制。 | **P1**（Level 0）/ **P2**（Level 2/3） |
| **§6.5** 首批 15 条静态分析规则 | **部分完成（6/15）** | [StPrecheckAnalyzer.cs](file:///E:/plc%20mcp/src/PlcMcp.Engineering/Analyzers/StPrecheckAnalyzer.cs#L11-L321), [LadderIr.cs](file:///E:/plc%20mcp/src/PlcMcp.Engineering/Ladder/LadderIr.cs#L62-L180), [EngineeringDomainModels.cs](file:///E:/plc%20mcp/src/PlcMcp.Engineering/Domain/EngineeringDomainModels.cs#L224-L294) | 仅覆盖部分 ST 语法、未声明/类型不匹配、生成器单写者与模型基础引用。**缺失 9 条：** 通用 IR 多写者、部署目标未绑地址、互斥输出同真、定时器实例重复/缺参、状态机无默认/故障态、状态不可达、故障态未清输出、手自动共驱、缺少超时/复位定义、**需求↔测试用例覆盖**、通用网络无来源追踪。 | **P1** |
| **§9.2–§9.3 / §7** 工程副本、审计全链与审批导出包 | **部分完成** | [EngineeringProjectArtifactStore.cs](file:///E:/plc%20mcp/src/PlcMcp.Server/Governance/EngineeringProjectArtifactStore.cs#L34-L456), [ApprovalBindingVerifier.cs](file:///E:/plc%20mcp/src/PlcMcp.Runtime/Governance/ApprovalBindingVerifier.cs#L7-L60), [McpToolRouter.cs](file:///E:/plc%20mcp/src/PlcMcp.Server/Mcp/McpToolRouter.cs#L583-L584,L963-L1009) | 内容寻址 SHA-256 持久化已稳固。**缺口：** ① 同步工程工具（`create_project`、`generate_*`、`run_tests`、`render_ladder`）**未记录 `IAuditLog`**；② 缺少含 manifest/版本/需求追踪/测试报告/审批状态的离线工程审签包导出。 | **P1** |
| **§11** 单电机输送线端到端验收（8 场景 + 9 断言） | **未闭合** | [ConveyorMotorTemplate.cs](file:///E:/plc%20mcp/src/PlcMcp.Engineering/Planning/ConveyorMotorTemplate.cs#L26-L468) | `ConveyorMotorTemplate` 语义高度契合，但未串联需求分析→Lowering→生成→静态检查→SVG→Level 1 8 场景回归→导出包的 E2E 测试。 | **P0** |

---

## 三、交付物 B：未完成项官方联网调研报告

> 联网检索与访问日期：**2026-11-28**。以下严格区分官方已证事实与待实机验证事项，不从记忆推断未经确认的 API。

### 3.1 厂商原生 LD 路线 1（架构主线候选）：CODESYS Development System V3 + PLCopen TC6 XML

- **官方来源与访问日期：**
  - CODESYS Scripting API 文档（`ScriptObject` / `ScriptProject` / `ScriptApplication` / `system.get_messages`）：`https://content.helpme-codesys.com/`（经 `helpme-codesys.com` 检索核实，2026-11-28）
  - CODESYS 产品与授权说明：`https://www.codesys.com/` / `https://store.codesys.com/`（2026-11-28）
  - PLCopen TC6 XML v2.01（IEC 61131-10）官方规范与 XSD：`https://www.plcopen.org/`、`http://www.plcopen.org/xml/tc6_0201`、`http://www.plcopen.org/tc6_xml/tc6_xml_v201.xsd`（2026-11-28）
- **版本 / 许可证 / 平台适用范围：**
  - **IDE：** CODESYS Development System V3（Windows 桌面版，具体补丁决定 32/64-bit，IDE 工程编辑与离线编译本身**免费使用**，安装时接受 EULA 即可；生产目标 SoftPLC Runtime 及特定现场总线/Motion 组件需另购授权）。
  - **无头 CLI：** 内置 IronPython `ScriptEngine`，官方支持 `CODESYS.exe --profile="<ProfileName>" --noUI --runscript="<script.py>"`。
  - **交换标准：** PLCopen TC6 XML v2.01（公开标准，`tc6_xml_v201.xsd`），支持 `<LD>`（含 `contentHeader/coordinateInfo/ld/scaling`、电源轨、触点、线圈、功能块与 `localId`/`connectionPointIn` 拓扑）及 `<addData>` 厂商扩展。
- **已证事实：**
  - `ScriptObject.import_xml(dataOrPath, conflictResolve=..., import_folder_structure=..., reporter=...)`（`ScriptApplication` 继承自 `ScriptObject`）可导入 PLCopenXML 至指定 `Application` 或文件夹，`ImportReporter` 可显式处理冲突（`ConflictResolve.Replace`/`Copy`）与错误/警告收集。
  - `ScriptApplication.build()` / `clean()` / `generate_code()` 负责离线编译，`system.get_messages()` / `system.get_message_objects()` 返回结构化构建消息（含 `severity`、`text`）。
  - `ScriptProject.save_as(path, password=None)` 与 `export_xml(...)` 支持落盘保存与导出往返校验。
- **待验证事项（需目标 Windows 环境实测）：**
  - 目标设备描述包（Device Description）版本匹配与无弹窗授权运行。
  - 本平台 `LadderIr` 生成的 TC6 v2.01 `<LD>` XML 经 XSD 校验后，调用 `import_xml` 在 CODESYS 中是否形成**原生可编辑 LD 网络**（尤其并联分支布局、`TON`/`TOF`/`TP`/`CTU` 实例绑定与引脚连接），以及 `save_as` 关闭后重新 `projects.open` + `export_xml` 语义无损且 `build()` 返回 0 错误 + 阴性用例捕获精准报错。

### 3.2 厂商原生 LD 路线 2（本机唯一已安装备选）：Inovance AutoShop vs InoProShop

- **官方来源与访问日期：** 汇川技术官网产品页与文档入口：`https://www.inovance.com/`、`https://www.inovance.eu/`（2026-11-28）
- **版本 / 许可证 / 平台适用范围：**
  - **AutoShop（本机实测 V4.12.0.2 x86）：** 商业专有 Windows 软件，面向紧凑型 PLC（H3U、H5U、Easy 系列）。官方不提供公开工程编译 SDK/CLI，**不支持**面向 H3U/H5U 的标准 PLCopen XML 工程逻辑导入/导出（工程内 XML 主要为 EtherCAT/CANopen 设备描述与工程元清单）。
  - **InoProShop：** 汇川基于 CODESYS 的工程平台（Windows），面向中大型运动控制器（AM300/400/500/600、AC700），遵循 IEC 61131-3 与 PLCopen 标准；**当前本机未安装**。
- **已证事实与待验证事项：**
  - AutoShop 4.12.0.2 不可与 InoProShop 混淆。现有逆向注入链（`AutoShopInjectTools`）强绑定 4.12.0.2 x86 固定 VA，`.LD/.gdt` 二进制格式未逆向，E3 实测 `MAIN.LD` 未生成 `.compile`，且无官方编译器诊断文本提取与保存重开校验。若无独立 PoC 攻克这三项硬阻塞，**不得将其列为正式首选后端**。

### 3.3 其他候选路线（Keyence KV STUDIO & Siemens TIA Openness / SMART）

- **Keyence KV STUDIO（`https://www.keyence.com/` / `https://www.keyence.co.jp/`，2026-11-28）：** 专有商业 Windows 软件。公开资料确认**无官方工程 CLI/SDK、无标准 PLCopen XML 工程逻辑导入导出**（仅新版 KV-X 等支持运行时 OPC UA）。本机未安装且现有 `KeyenceMnmGenerator` 为 ST-only + 脆弱 UIA，列为延后候选。
- **Siemens TIA Portal Openness（`https://www.siemens.com/`，2026-11-28）：** 面向 **S7-1200 / S7-1500**（需有效 STEP 7 Basic/Professional 授权；Openness 为免费自带选件，基于 **.NET Framework 4.8** `Siemens.Engineering.dll`，支持 XML/SIMATIC SD 导入导出与自动化编译）。**与 S7-200 SMART（STEP 7-Micro/WIN SMART）为完全不同后端**，当前本机均未安装，列为后续多品牌阶段目标。

### 3.4 JSON Schema 运行时引擎（对应 §5.2）

- **官方来源与访问日期：** `https://json-schema.org/draft/2020-12`、`https://github.com/gregsdennis/json-everything`、`https://www.nuget.org/packages/JsonSchema.Net/`（2026-11-28）
- **版本 / 许可证 / 平台：** `JsonSchema.Net`（**MIT 许可证**，原生支持 `.NET 8` 与 `System.Text.Json`，完整支持 Draft 2020-12）。
- **已证事实与待验证：** 仓库 `schemas/*.schema.json` 已按 Draft 2020-12 编写，但缺少运行时执行器。引入 `JsonSchema.Net`（需同步登记 `THIRD-PARTY-NOTICES.md`）可直接对入参、LLM `RequirementAnalysisProposal` 与工程落盘工件执行真实 Schema 校验，不依赖外部环境。

### 3.5 Level 0 / Level 2 与状态机 Lowering / 静态分析规范

- **官方来源与访问日期：**
  - PLCopen Coding Guidelines（`https://www.plcopen.org/`，2026-11-28）：建议用 LD 承载布尔联锁/I/O，用显式状态变量（整型 `CASE` / SFC）表达顺序状态机并强制兜底分支、无双线圈写入、严格命名/接口边界。
  - OpenPLC / AutonomyLogic（`https://www.autonomylogic.com/`、`https://github.com/thiagoralves/OpenPLC_v3`，2026-11-28）：OpenPLC Runtime Community 为 **MIT**，而 **OpenPLC Editor 与 `matiec`（`iec2c`）为 GPL-3.0**，支持 Windows/Linux/Docker。
- **已证与边界：** Level 0 校验完全在 .NET 8 离线闭环；OpenPLC/matiec（Level 2）因 GPL-3.0 传染性及本机无 Docker/matiec，未来仅作 Opt-in 独立隔离验证器，绝不打包进核心二进制或冒充原厂编译。

### 3.6 离线审批与工程包导出路线

- **内部可复用事实：** `ApprovalBindingVerifier.cs`（`ApprovalBinding` 摘要 + 重放防护）与 `EngineeringProjectArtifactStore.cs`（SHA-256 内容寻址）。
- **方案结论：** 完全基于 .NET 8 内置 `System.Security.Cryptography` + `System.IO.Compression` 生成“离线工程审签包（`manifest.json` + 全工件哈希 + 需求追踪矩阵 + 未确认地址表 + Level 0/1 报告 + 审签状态）”，无外部许可或环境依赖。

---

## 四、交付物 C：分阶段可执行后续实施方案

### 第一批：不依赖缺失厂商环境、可立即实施的软件闭环任务（Wave 1）

#### Stage W1-A：补全核心语义与静态门禁（可与 W1-B 并行前序）
1. **领域类型与 JSON Schema 真校验（P1）**
   - **模块边界：** `src/PlcMcp.Engineering/Domain/EngineeringDomainModels.cs`、`schemas/`、`tests/PlcMcp.Engineering.Tests/`。
   - **改动内容：** 为工程领域变量增加 `Time` 与 `VendorSpecific` 支持（建议通过工程层 `EngineeringDataType` 兼容映射 `PlcDataType`，不破坏现有 `Contracts` 协议适配器）；引入 `JsonSchema.Net`（MIT，更新 `THIRD-PARTY-NOTICES.md`）并在 `schemas/` 补齐 `requirement-analysis-proposal.schema.json`，在 `EngineeringMcpHandlers` / `EngineeringWorkflowMcpHandlers` / `OpenAiCompatibleRequirementAnalysisProvider` 接入统一 Schema 校验。
   - **验收用例：** 含 `Time` 变量（如定时器 `PT`）、未知字段、错误类型、`RequirementAnalysisProposal` 非法 JSON 均被 Schema 引擎稳定拒收并返回精准 JSON Path。

2. **IR 拓扑增强 + §6.5 全量静态分析 + Level 0 显式入口（P0/P1）**
   - **模块边界：** `src/PlcMcp.Engineering/Ladder/LadderIr.cs`、`src/PlcMcp.Engineering/Analyzers/EngineeringStaticAnalyzer.cs`（新建）、`src/PlcMcp.Server/Mcp/EngineeringWorkflowMcpHandlers.cs`。
   - **改动内容：**
     - 在 `LadderValidator.Validate` 补齐环路检测、不可达节点/悬空输出检测、Timer/Counter 参数与实例重复使用检查；
     - 新建 `EngineeringStaticAnalyzer`（统一整合 `StPrecheckAnalyzer` + 工程领域规则），补齐 §6.5 全部 15 条首批规则（重点：通用 IR 多写者、设备互斥输出、状态机无故障/默认态、状态不可达、故障态未清输出、手自动共驱、缺超时/复位、需求↔测试/网络双向覆盖）；
     - 在 `plc_engineering_run_tests` 增加 `level = 0`（默认保留 `level = 1` 向后兼容），执行 Schema + Domain + LadderValidator + EngineeringStaticAnalyzer，返回统一 `SimulationResult`/Level-0 报告并支持持久化与哈希。
   - **验收用例：** 15 条规则各自具备正反单测；`run_tests(level=0)` 对非法拓扑/缺需求测试返回 `passed=false` 与完整诊断。

#### Stage W1-B：状态机 Lowering 与 §11 输送线端到端闭环（核心 P0）
1. **状态机 Lowering 与模板生成扩展（P0）**
   - **模块边界：** `src/PlcMcp.Engineering/Generation/StateMachineLowering.cs`（新建）、`src/PlcMcp.Engineering/Generation/DeterministicLogicGenerator.cs`。
   - **改动内容：** 实现从 `EngineeringProject`（`StateMachine` + `Device` + `Interlock` + `Alarm`）确定性 Lowering 到 `LadderProgram`（支持 `TimerOn` 启动超时、状态步互斥、故障锁存与条件复位、`sourceRequirementIds` 追踪）与 ST（显式 `CASE State OF ... ELSE` 兜底）的生成入口 `GenerateFromProject`。保持现有 `GenerateLadder`/`GenerateStructuredText` API 不变。
   - **验收用例：** `ConveyorMotorTemplate` 产出的 `EngineeringProject` 经 `GenerateFromProject` 直接产出通过 `LadderValidator`、`EngineeringStaticAnalyzer` 和 `LadderSvgRenderer` 的 `LadderProgram` 与 ST，Golden Test 锁定输出字节一致。

2. **统一 Orchestrator、能力矩阵对齐、Job/Repair/审计/离线包闭合（P0/P1）**
   - **模块边界：** `src/PlcMcp.Engineering/Application/EngineeringOrchestrator.cs`（新建）、`src/PlcMcp.Server/Governance/{EngineeringWorkflowJobStore,EngineeringWorkflowJobExecutor,OfflinePackageExporter}.cs`、`src/PlcMcp.Server/Mcp/{EngineeringWorkflowMcpHandlers,EngineeringWorkflowJobMcpHandlers,EngineeringMcpHandlers}.cs`。
   - **改动内容：**
     - 建立 `EngineeringOrchestrator` 串联“需求分析 → 控制规划 → 状态机 Lowering → 静态分析 → SVG 预览 → Level 0/1 仿真”；
     - 修复 `EngineeringWorkflowMcpHandlers.GetEngineeringCapabilitiesAsync` 滞后文本（对齐 TOF/TP/CTU、Result/SVG 持久化、`BuildRepairAgent` 实际状态），并支持可选只读 `VendorDoctor` 线索；
     - 补齐 `EngineeringWorkflowJobStore` 的 `TimedOut` 状态及 `target`/`sourceHash`/`resultHash`/`artifactIds` 字段，并配置执行超时；
     - 将 `BuildRepairAgent` 接入 `EngineeringWorkflowJobExecutor`（先接注入式/Mock 编译与 `EngineeringStaticAnalyzer` 闭环，支持审批确认与修复 diff 工件持久化、SHA-256 追踪）；
     - 为所有写工件的同步工程工具注入并记录 `IAuditLog`（记录 `model`、`promptVersion`、`schemaVersion`、输入输出哈希）；
     - 新增受限离线审查归档包导出（如 `plc_engineering_export` 在 `packageKind="offline_review_bundle"` 时导出受限 ZIP/目录 manifest，包含全工件哈希、需求追踪、未确认地址警告、测试报告和审批状态，明确标注 `isVendorNativePackage=false`；默认原生厂商导出仍 fail closed 为 `Unsupported`）。
     - （P2）新增 `src/PlcMcp.Engineering/Knowledge/` 本地可追溯 Markdown/JSON 关键词检索接口，带 `vendor/productLine/cpuModel/ideVersion/source/license/verifiedStatus` 元数据。
   - **验收用例与退出条件：**
     - 新增 `tests/PlcMcp.Tests/ConveyorEndToEndTests.cs`：输入 §11.1 输送线自然语言需求（使用确定性 Mock LLM 响应 + 可选真实 API 手动测试标记），端到端验证 §11.2 全部 8 个仿真场景（正常启停、过载、2s 启动超时、故障未复位禁启、人工复位、Auto/Manual 互斥、急停撤销运行命令）及 §11.3 全部 9 条断言，导出离线审查归档包并核验全部 SHA-256 与审计链。
     - **Wave 1 退出条件：** `dotnet build PlcMcp.slnx -c Release` 与全量非厂商依赖测试 0 失败；现有协议适配器与既有 MCP 工具零回归。

---

### 第二批：环境阻塞解除与 Phase 4 厂商原生 LD 闭环（Wave 2）

> 遵循 [`docs/vendor-backend-selection-adr.md`](file:///E:/plc%20mcp/docs/vendor-backend-selection-adr.md)：**不伪造原生闭环**，环境未就绪前所有集成测试明确标记 `Skipped: vendor IDE unavailable`。

#### 阻塞解除路径（按优先级）
1. **首选路线（CODESYS Development System V3）：**
   - **环境准备：** 在验证主机 / Windows CI Runner 安装 CODESYS V3（免费 IDE 授权 + 目标 Device Description），用 `plc_doctor` 与 `scripts/codesys_probe.py` 实测获取精确四元组与 `ProfileName`。
   - **Wave 2 实施顺序：**
     1. 在 `src/PlcMcp.Engineering/Vendors/Abstractions/` 定义 `ILadderEngineeringBackend` 与 `BackendCapabilityReport`（对齐 §4.5，底层委托给隔离 `IEngineeringWorker`）。
     2. 在 `src/PlcMcp.Engineering/Plcopen/PlcopenLdExporter.cs` 实现 `LadderIr → PLCopen TC6 v2.01 <LD>` 导出器，内置 `tc6_xml_v201.xsd` 校验，对未支持的节点显式报错（不静默降级）。
     3. 扩展 `CodesysWorker` 与 `scripts/codesys_worker.py`：仅面向受限 workspace 内的**一次性模板副本**，新增受控 `import_project_xml`（`ScriptApplication.import_xml` + `ConflictResolve.Replace`）、`save_as`、`build`（将 `system.get_message_objects()` 映射为 `BuildRepairDiagnostic`）与重开 `export_xml` 核验；严禁任何在线/下载/RUN/Force 操作。
     4. 将 `ILadderEngineeringBackend.BuildAsync` 接入 `BuildRepairAgent` 与 `plc_engineering_build` 异步 Job。
     5. 执行五段闭环实证：`Import → IDE 原生 LD 可编辑确认 → Compile(0错误) + 阴性故障注入(>=1错误且定位网络/符号) → Save & 干净退出 → 全新进程 Reopen + export_xml 往返核验 → SHA-256 归档`。
2. **备选兜底路线（仅在无法部署 CODESYS V3 时评估 Inovance AutoShop 4.12.0.2）：**
   - 必须先完成独立 PoC 实证：① `MAIN.LD`/`VarList.gdt` 最小可编辑二进制生成；② 解决 `MAIN.LD` 不生成 `.compile` 问题并提取结构化编译报错；③ 完成保存重开校验。未通过前严禁宣称 AutoShop 支持原生 LD 闭环。

---

## 五、构建锁与隔离 `BaseOutputPath` 验证说明（主代理实测口径区分）

以下两类构建/测试环境现象属于**执行环境与目录布局因素**，与功能实现正确性严格区分：

1. **共享 Release 输出文件锁（原位构建受阻）：**
   - 仓库根目录原位执行 `dotnet build PlcMcp.slnx -c Release` 时，因现存运行中的 `.NET Host` 进程锁定 `bin/Release` 产物，导致复制输出阶段失败（主代理已明确不终止相关现存进程）。
   - 该问题属本机进程占用，而非 C# 编译错误。
2. **隔离 `-p:BaseOutputPath` 下的目录布局误差（非实现断言失败）：**
   - 在使用隔离 `BaseOutputPath` 构建/测试时，出现的 4 个 `EngineeringJsonSchemaTests` 失败与 5 个 `PlcMcp.Tests` 失败均源于测试定位仓库根路径失败，而非业务逻辑或断言失败：
     - [`EngineeringJsonSchemaTests.cs#L63-L74`](file:///E:/plc%20mcp/tests/PlcMcp.Engineering.Tests/EngineeringJsonSchemaTests.cs#L63-L74) 中的 `SchemaPath` 从 `AppContext.BaseDirectory` 逐级向上搜索 `schemas/` 目录；
     - `PlcMcp.Tests` 中的 5 处 `profiles/` 用例（[`ConfigurationTests.cs#L11,L26`](file:///E:/plc%20mcp/tests/PlcMcp.Tests/ConfigurationTests.cs#L11-L26)、[`InovanceAdapterLoopbackTests.cs#L310`](file:///E:/plc%20mcp/tests/PlcMcp.Tests/InovanceAdapterLoopbackTests.cs#L310)、[`KeyenceAclLoopbackTests.cs#L219`](file:///E:/plc%20mcp/tests/PlcMcp.Tests/KeyenceAclLoopbackTests.cs#L219)、[`KeyenceHostLinkLoopbackTests.cs#L401`](file:///E:/plc%20mcp/tests/PlcMcp.Tests/KeyenceHostLinkLoopbackTests.cs#L401)）通过 `Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "profiles", ...)` 写死 5 层相对目录回溯。
   - 当隔离输出目录未在对应相对层级放置 `schemas/` 与 `profiles/` 时，上述 9 个用例因 `DirectoryNotFoundException` / `FileNotFoundException` 失败；将 `profiles/` 与 `schemas/` 复制到临时镜像根并保持 `tests/<project>/bin/Release/net8.0` 层级后即可消除该布局误差。
3. **工程化改进建议（可并入 Wave 1 质量项）：**
   - 建议后续在测试工程 `.csproj` 将测试所需的 `schemas/*.json` 与 `profiles/*.json` 配置为 `CopyToOutputDirectory="PreserveNewest"`（或封装公共测试根定位器，优先读 `AppContext.BaseDirectory` 下副本并回退仓库向上查找），使任意 `-p:BaseOutputPath` / CI 沙盒构建都能零配置直接通过。

---

## 六、不重叠分工与红线提醒

- 主代理负责统一构建与全量测试，以及文档同步（`docs/architecture-implementation-status.md`、`docs/vendor-engineering-capability-matrix.md`、`docs/usage.md`、`docs/engineering-workflow.md` 等）。
- 严禁触发任何物理 PLC 连接、下载、Force 或 RUN/STOP；严禁以 SVG、ST 源码或 OpenPLC/OIP PoC 冒充原厂 LD 编译闭环。
