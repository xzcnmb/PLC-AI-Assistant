# 反重力增量审查与后续实施方案

审查日期：2026-11-28。基线：`D:\技术架构方案.md`；前次完整审查见 [antigravity-architecture-audit.md](antigravity-architecture-audit.md)。本报告整理自反重力的 Octopus 只读复核任务 `task_496_abea` / `t_497_d91b`。调研引用是技术依据，不代表当前主机已验证相应厂商 API。

## 审查结论

反重力确认运行时 JSON Schema、Level 0、静态分析、MCP 契约兼容、工程 Job 超时/哈希、单状态机 Boolean Lowerer 和后端抽象/Mock 的增量代码已经落地。主线仍符合原方案，但尚未形成完整输送线或原生厂商 LD 闭环。旧状态文档对 LLM Provider、TOF/TP、SVG/生成物持久化和 Job 集成的描述已经过期，必须同步。

## 实施顺序

1. 冻结当前软件切片，统一隔离 Release 构建和全量非厂商依赖测试，更新状态/使用文档。
2. 补齐输送线计时器生成与八场景验收：显式 TimerOn 生成规格 → StateMachineLowerer 定时转移 → 模板严格可执行选项 → 需求/规划/LD/ST/静态分析/预览/仿真 E2E。
3. 接通 BuildRepair、Job、审计和离线审签归档包。
4. 实现 PLCopen LD 导出，再用具备精确目标证据的 CODESYS 环境验证原生 LD 生命周期。

## 输送线的精确断点

`ConveyorMotorTemplate` 当前产出 `StartTimeoutTimer(...)` / `ResetStartTimeoutTimer()` 字符串，以及 `TimeoutMs`、`FailureBehavior`、`PowerLossPolicy`、`ManualAutoConstraint`。Boolean Lowerer 会明确拒绝这些未建模语义；不能把已有手写 Boolean 状态机测试计作输送线验收。

建议为生成器增加显式 TimerOn 规格（驱动表达式、presetMs、Boolean Q），使定时转移依赖已初始化/有效/当前状态快照及显式条件。模板的可执行模式应让 TimeoutMs 唯一承载超时，说明性文本仅保留为注释；手自动互斥必须编码为实际布尔条件，不能只删去约束字段。只接受明确支持的冷启动策略，未知策略继续拒绝。最后逐项覆盖原文 §11.2 八场景与 §11.3 九项断言。

## 反重力补发的后续技术建议

补发 Step 3 剩余、Step 4 与官网 URL/环境前提（精简版，防截断）：

### Step 3 剩余项（纯离线收口，不触碰原生编译）
1. **同步 MCP 审计闭环（§9.3）**：为 `create_project`、`generate_ladder`、`generate_st`、`run_tests`、`render_ladder` 注入并记录 `IAuditLog`（记录操作名、`projectId`、输入/输出 SHA-256、schema/prompt 版本及 `isVendorNative=false`）。
2. **离线审签归档包导出（§7 / §9.2）**：在 `plc_engineering_export` 增加 `packageKind="offline_review_bundle"`，用 .NET 8 `ZipArchive` 打包 `manifest.json`、全工件 SHA-256、需求追踪与未确认地址告警、Level 0/1 报告与审签状态，强制标注 `isVendorNativePackage=false`；默认原生厂商导出继续 fail closed（`Unsupported`）。
3. **BuildRepair/Backend 协同注意点**：若后续衔接 §11 输送线超时梯级，需同步在 `MockLadderEngineeringBackend.AcceptedNodes` 放行 `TimerOn`（校验 `presetMs`）；Job 产物继续通过 `ApprovalBindingVerifier` 绑定 diff SHA-256，`capabilities` 维持 `native_ladder_project_generation` / `vendor_ide_compile_and_reopen = Unsupported`。

### Step 4：CODESYS V3 + PLCopen TC6 XML v2.01 原生 LD 闭环（Wave 2）
1. **纯离线先行（无需 IDE）**：在 `src/PlcMcp.Engineering/Plcopen/` 实现 `PlcopenLdExporter`（`LadderIr → TC6 v2.01 <LD>`），内置 `XmlSchemaSet` 校验 `tc6_xml_v201.xsd`；使用 `<leftPowerRail>`、`<rightPowerRail>`、`<contact>`、`<coil>`、`<block>` 与 `localId`/`connectionPointIn`/`connectionPointOut`/`refLocalId` 映射拓扑，对不支持节点显式报错、不静默降级。
2. **CODESYS 后端接入（需 IDE 环境）**：实现 `CodesysLadderEngineeringBackend : ILadderEngineeringBackend`，复用 `CodesysWorker` 与 `scripts/codesys_worker.py`；仅面向受限 workspace 内的**一次性模板副本**开放 `import_xml`、`build`、`save_as`、`export_xml`，继续硬拒绝所有 `online`/`download`/`run`/`stop`/`force`。
3. **五段实证准入门（缺一项不晋级 `Verified`）**：① 隔离副本 `import_xml` 成功且在对象树为原生可编辑 `<LD>`；② `ScriptApplication.build()` 0 错误；③ 阴性故障注入用例报 ≥1 个编译 Error 并通过 `system.get_message_objects()` 映射回 `BuildRepairDiagnostic`；④ `save_as` 保存并干净关闭；⑤ 全新进程 `projects.open` + `export_xml` 往返核验无损与 SHA-256 归档。无 IDE 时测试标记 `Skipped: vendor IDE unavailable`。

### 官网一手 URL 与技术/环境前提
1. **CODESYS Development System V3（Scripting API）**
   - 官方文档与产品入口：`https://content.helpme-codesys.com/`、`https://www.codesys.com/`
   - 关键已证 API：无头 CLI `CODESYS.exe --profile="<Profile>" --noUI --runscript="<script.py>"`；`projects.open(path)`；`ScriptObject.import_xml(dataOrPath, conflictResolve=..., import_folder_structure=..., reporter=...)`（含 `'<'` 判为 XML 字符串，否则为路径）；`ScriptApplication.build()`（仅限 primary project）；`system.clear_messages(CompileCategory)` + `system.get_message_objects(category, Severity.FatalError | Severity.Error | Severity.Warning)`（读取 `severity`/`prefix`/`number`/`text`/`object`）；`ScriptProject.save_as(path)`；`ScriptApplication.export_xml(path=..., recursive=True)`；`proj.close()`。
   - 环境前提：Windows 验证主机已安装 CODESYS V3（IDE 离线编辑/编译遵循免费 EULA）及目标 Device Description，并通过 `scripts/codesys_probe.py` 实测获取精确 `--profile`、IDE/CPU/Runtime 四元组且无授权弹窗阻塞。
2. **PLCopen TC6 XML v2.01（IEC 61131-10）与 Coding Guidelines**
   - 命名空间与官方 XSD：`http://www.plcopen.org/xml/tc6_0201`、`http://www.plcopen.org/tc6_xml/tc6_xml_v201.xsd`
   - 官方下载与指南入口：`https://www.plcopen.org/downloads/`、`https://www.plcopen.org/`、`https://www.plcopen-japan.jp`
   - 前提：在 `contentHeader/coordinateInfo/ld/scaling` 声明有效坐标比例，并核实目标 CODESYS 版本对 TC6 v2.01 `<LD>` 布局及 `<addData>` 的方言要求。
3. **Level 2 开源补充校验边界（P2，不阻断主线）**
   - 官网入口：`https://autonomylogic.com/`
   - 前提：传统 `matiec`（`iec2c`）与 OpenPLC Editor 为 **GPL-3.0**（v4 正转向 `STruC++`），仅可作为外部容器化/Opt-in 辅助测试器，严禁打包入核心发行物或替代原厂编译。
