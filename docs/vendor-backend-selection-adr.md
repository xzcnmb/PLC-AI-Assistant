# ADR-001：首个厂商原生梯形图工程后端选型决策记录（Vendor Backend Selection ADR）

- **状态：** `Pending Environment Evidence`（待补充环境与闭环实证；当前不锁定、不宣称任何已验收的首选后端）
- **决策日期：** 2026-11-28
- **适用基线：** `PLC-AI-Assistant`（`PlcMcp.slnx`，.NET 8）、[`D:\技术架构方案.md`](file:///D:/技术架构方案.md) 1.0（Phase 0 / Phase 4）
- **文件所有权：** 本文档为独立 ADR（仅新建 `docs/vendor-backend-selection-adr.md`），不修改既有源码、测试或能力矩阵。

---

## 1. 背景与决策问题

按照 [`D:\技术架构方案.md`](file:///D:/技术架构方案.md) 第十部分 Phase 4 的要求，平台必须先在开发/验证主机上选定**一个**可真实完成垂直闭环的厂商梯形图（LD）后端，而不是同时铺开所有品牌。[`docs/architecture-implementation-status.md`](architecture-implementation-status.md) 将“缺少基于当前可用 IDE/许可证/CPU 的首个 Ladder 后端选择 ADR”列为 Phase 0 遗留缺口。

> 说明：任务指派提及的 `C:\Users\18735\Desktop\任务优化方案.txt` 在本机核查时为空文件（0 字节）；本 ADR 依据 [`D:\技术架构方案.md`](file:///D:/技术架构方案.md)（1.0 版，Phase 4 候选审查清单与验收标准）、仓库现有代码/文档以及 2026-11-28 本机实测环境完成比对。

本 ADR 需要回答三个问题：
1. 在**当前主机真实安装环境**与**仓库既有 Worker 能力**下，CODESYS、Keyence KV STUDIO、Inovance AutoShop 三者各自的事实基线是什么？
2. 现有 Worker 能力与 Phase 4 要求的 **Import（生成/导入）→ Edit（原生 LD 可编辑）→ Compile（0 错误编译与诊断）→ Save（保存）→ Reopen（重开完整性核验）** 闭环之间存在哪些明确差距？
3. 基于可核验事实，当前是否足以选定首个后端；若不足，应给出怎样的 `Pending Environment Evidence` 结论与可复现验证清单？

---

## 2. 本机真实环境实测（2026-11-28 实查，不从文档反推）

> 遵循仓库核查纪律：历史交接文档中提到的其它主机路径（如参考机上的 CODESYS `3.5.22.30` 或 KV STUDIO `12.42`）**不代表本机已安装**。以下全部为 2026-11-28 在本机执行的只读文件系统、注册表、服务、进程与 PATH 实查结果。

| 检查对象 | 实查路径 / 注册表 / 服务 | 2026-11-28 本机实测结果 | 备注 |
|---|---|---|---|
| **CODESYS V3** | `C:\Program Files\CODESYS*`、`C:\Program Files (x86)\CODESYS*`、`C:\Program Files (x86)\3S CODESYS*`、`C:\ProgramData\CODESYS`、`C:\Users\18735\CODESYS`；注册表 `HKLM:\SOFTWARE\CODESYS`、`HKLM:\SOFTWARE\3S-Smart Software Solutions GmbH`、Uninstall 表；PATH `codesys`/`CODESYS.exe` | **未安装（Missing）** | [`docs/vendor-integration-plan.md`](vendor-integration-plan.md) 曾记录 `3.5.22.30`，但当前本机不存在任何 CODESYS 安装或 `CodesysMCPBridge.exe` |
| **Keyence KV STUDIO** | `C:\Program Files (x86)\KEYENCE\KVS12G\KVS12\KVS\Kvs.exe`、`KvsLauncher.exe`、`C:\Program Files (x86)\Common Files\KEYENCE`、`C:\KEYENCE`、`D:\KEYENCE`、`E:\KEYENCE`、`%LOCALAPPDATA%\KEYENCE`；注册表 `HKLM:\SOFTWARE\KEYENCE`、`HKLM:\SOFTWARE\WOW6432Node\KEYENCE`、Uninstall 表；PATH `KV_STUDIO.exe` | **未安装（Missing）** | 本仓库内已构建辅助工具 `tools/kv-uia/bin/Release/net48/kv-uia.exe`（8,192 B，FileVersion `1.0.0.0`），但目标 IDE `Kvs.exe` 与通信服务端在本机均不存在；[`docs/HANDOFF-2026-11-03-keyence.md`](HANDOFF-2026-11-03-keyence.md) 对应此前参考机 |
| **Inovance AutoShop** | `D:\Inovance Control\AutoShop\AutoShop.exe`、`InterfaceMgr.dll`、`STCompiler.dll`、`Simulator\h5u_daemon.exe`；安装包 `D:\Autoshop4.12.0.2\Autoshop4.12.0.2\AutoShop V4.12.0.2 Setup.exe`；Uninstall 注册表；Windows 服务 `InoVarSharedService`；注入桥 `%LOCALAPPDATA%\AutoShopInjectBridge-run\` | **已安装（Installed）** | `AutoShop.exe` 存在（55,592,960 B，`FileVersion=4, 12, 0, 0`，`ProductVersion=4, 12, 0, 0`）；Uninstall 项显示 `AutoShop 版本 V4.12.0.2`；`InoVarSharedService` 状态 `Running`；`h5u_daemon.exe`（628,652 B）与已编译注入桥 `AutoShopInjectBridge.dll`（183,296 B）/ `AutoShopInjectBridgeInjector.exe`（187,392 B）存在 |
| **Inovance InoProShop** | `C:\Program Files (x86)\Inovance\InoProShop\InoProShop.exe`、`C:\Program Files\Inovance\InoProShop\InoProShop.exe` | **未安装（Missing）** | CODESYS OEM 路线产品，按 [`docs/contracts.md`](contracts.md) 与标准 CODESYS / AutoShop 分离，当前本机未安装 |
| **其他本机对照项** | `SysmacStudio.exe`、`GXW3.exe`、`.NET SDK/Runtime`、`docker`、`matiec`/`iec2c` | IDE 均缺失；.NET 仅安装 SDK `7.0.100`/`10.0.300`（无 .NET 8 Runtime）；无 `docker`/`matiec`/`iec2c` | — |

**本机环境事实结论：** 三家待审厂商 IDE 中，**仅 Inovance AutoShop V4.12.0.2 在当前主机真实安装**；CODESYS V3 与 Keyence KV STUDIO 在当前主机均缺失。

---

## 3. 核心区分：现有 Worker 能力 vs. Phase 4 五段闭环要求

在做出选型判断前，必须严格区分**“仓库现有 Worker 已具备什么”**与**“Phase 4 首个原生梯形图后端要求验证什么”**。两者的混淆是伪造闭环声明的主要来源：

| 阶段 / 能力面 | Phase 4 目标要求（[`D:\技术架构方案.md`](file:///D:/技术架构方案.md) §10） | 仓库当前通用基线与 Worker 实况 | 关键差异（不可混淆） |
|---|---|---|---|
| **通用模型 / IR / 预览** | Domain Model + `LadderIr` + Validator + SVG 预览 | **已实现**：`EngineeringDomainModels.cs`、`LadderIr.cs`、`DeterministicLogicGenerator.cs`（Boolean 子集）、`LadderSvgRenderer.cs`、Level 1 受限仿真 | `LadderSvgRenderer` 仅产 preview-only SVG；`PlcopenXmlParser.cs` 仅解析/比对，**尚无 `LadderIr → PLCopen TC6 <LD>` 导出器**；`plc_engineering_capabilities` 对 `native_ladder_project_generation` 和 `vendor_ide_compile_and_reopen` 均硬编码返回 `Unsupported` |
| **1. Import（导入 / 生成原生工程）** | 从 `LadderIr` 确定性生成目标厂商可识别工程副本或标准导入文件，写入隔离工作副本，原工程零改动 | **CODESYS**：无 `LadderIr→TC6` 导出器，且 `CodesysWorker` / `codesys_worker.py` 明确禁止 `import`。<br>**Keyence**：`KeyenceMnmGenerator` 仅做 **ST → `.mnm`**，硬拒绝 LD 指令（`FBEXEC`/`FBEAND`），且需已有 `.kpr` 与 `deviceCode`。<br>**AutoShop**：`HcppReader`/`HcppWriter` + `AutoShopProjectCrypt` 仅处理 `.hcpp`/`.hcp` 元数据容器；`.LD`/`.gdt` 二进制格式**未逆向**，仅写占位或调用方透传字节 | ST 容器导入（Keyence `.mnm`）≠ 原生梯形图网络生成；`.hcp` 元数据 XML 读写（AutoShop）≠ 梯形图程序 `.LD` 合成 |
| **2. Edit（原生梯形图可编辑性）** | 在厂商 IDE 中打开后是原生梯形图网络（节点、分支、触点/线圈/FB、变量引用与注释可继续编辑），而非图片或只读文本 | **三者均未验证**：无任何一条由本平台 `LadderIr` 生成并经厂商 IDE 确认“原生梯形图可编辑”的实证记录 | 即使通过 CLI/开源 PoC（OIP / Beremiz）验证了 TC6 XML 往返，也不等于商用厂商 IDE 打开后原生 LD 可编辑 |
| **3. Compile（离线编译与诊断）** | 调用原厂 IDE/编译器对生成的 LD 工程做离线编译，返回错误数 = 0，并输出结构化诊断（文件/网络/行/严重性/原文） | **CODESYS**：`codesys_worker.py` 已实现 `build/clean/rebuild` + `system.get_messages()`（仅对已有 `.project` 有效，且本机无 IDE）。<br>**Keyence**：`kv_studio_deploy.ps1` 经 UIA `Alt+A, C` 触发转换并右键复制错误树（仅对 ST MNM 验证过，本机无 IDE）。<br>**AutoShop**：`AutoShopInjectTools.CompileAsync` 通过 x86 DLL 注入调用 `0x15A2EC0`；E3 实测中仅 `SBR_001.compile` 落盘，**`MAIN.LD`/`INT` 未生成 `.compile`（原因未解）**，且无结构化编译器错误解析（仅靠 `.compile` 文件出现与弹窗观测） | “已有工程能触发编译动作” ≠ “生成的 `MAIN.LD` 已被原厂编译器完整编译通过且可返回精准网络级诊断” |
| **4. Save（保存落盘）** | 编译通过后保存工程并干净关闭，记录工作副本与输出工件 SHA-256 | **CODESYS**：`codesys_worker.py` 禁止 `save`/`saveas`。<br>**Keyence**：`kv_studio_deploy.ps1` 发送 `Ctrl+S` 并校验标题 `*` 清除及关键文件指纹变化。<br>**AutoShop**：`AutoShopInjectTools` 打开时会原地解密改写 `.hcp` 并在关闭时重打包，但**未实现“导入/修改 LD → 保存工程 → 干净关闭”验证门** | 未触发显式保存或仅检测进程目录变化，不等于保存后工程结构一致 |
| **5. Reopen（重开完整性校验）** | 关闭 IDE 后重新打开保存后的工作副本工程，验证变量、网络、功能块、注释、文件完整性保持不变 | **三者均未验证**：仓库与测试中均无“生成/导入 LD → 编译 → 保存关闭 → 重新打开并核验对象树/LD 语义未丢失”的端到端实证 | 这是防止“看似导入成功实则未持久化或重开报错损坏”的强制验收门 |

> **开源 PoC 口径重申：** 按 [`docs/open-source-integration-decision.md`](open-source-integration-decision.md)，OIP 与 Beremiz 的 PLCopen TC6 XML / `<LD>` PoC 仅证明格式与开源解释器层互操作（`Simulated` / `Experimental`），**绝对不可替代**上述任何一家商用厂商 IDE 的原生编译、保存与重开验证。

---

## 4. 三家候选后端横向对比

| 评估维度 | CODESYS（Development System V3） | Keyence KV STUDIO | Inovance AutoShop |
|---|---|---|---|
| **本机安装实况（2026-11-28）** | **未安装**（`CODESYS.exe` 与注册表项均缺失） | **未安装**（`Kvs.exe`、`KvsLauncher.exe`、`AcCommServer2.exe` 与注册表项均缺失） | **已安装**：`D:\Inovance Control\AutoShop\AutoShop.exe`（V4.12.0.2，x86，55,592,960 B）+ `InoVarSharedService` 运行中 + `Simulator\h5u_daemon.exe` |
| **官方公开自动化接口与开放度** | **官方支持**：内置 `ScriptEngine`（IronPython 2.7，CLI `--noUI --noConsole --runscript`），公开文档提供 `projects.open/create/save/save_as`、`import_xml`/`export_xml`（PLCopen TC6 XML）、`application.build/clean/rebuild` 与 `system.get_messages()` | **无官方自动化接口**：公开资料与手册表明 KV STUDIO **无官方 CLI、无公开工程 SDK/API、不支持标准 PLCopen XML 工程导入导出**（仅支持部分表类 CSV/TXT 导出与交互式编辑器辅助）；自动化高度依赖私有 `.mnm` 与桌面 UIA | **无官方自动化接口**：公开资料与本机 PE 逆向证实 AutoShop **无公开工程 SDK/API、无无头批量编译 CLI**（`AutoShop.exe` 仅 `-downprj`/`-offlinedebug`/`-downfile` 下载类开关，不存在 `-open`/`-Debug`）、**H3U/H5U 不支持标准 PLCopen XML 工程逻辑导入导出**（PLCopen XML 属 CODESYS 系 InoProShop） |
| **许可证与厂商背书边界** | 官方 ScriptEngine 属正式产品功能，但需目标主机安装带有效许可的 CODESYS Development System 及对应设备描述包（Device Description） | 商业软件专有授权；当前 `.mnm` 格式与 `kv-uia` 流程均为逆向/UI 测绘所得，**无基恩士厂商背书** | 当前 `.hcpp`/`.hcp`/UCodeCrypt/x86 DLL 注入全部为逆向所得，**无汇川厂商背书**；编址与 RVA 强绑定 `4.12.0.2 / x86`（`RELOCS_STRIPPED`），升级即失效 |
| **仓库现有 Worker 资产** | `CodesysWorker.cs`、`CodesysWorkerConfig.cs`、`CodesysProfileDetector`、`scripts/codesys_worker.py`、`scripts/codesys_probe.py`（复用 `ExternalEngineeringWorker` 隔离、SHA-256 校验与进程树超时强杀） | `KeyenceInstallationDoctor.cs`、`KeyenceMnmGenerator.cs`、`KeyenceProjectSnapshot.cs`、`KeyenceDeployProgram.cs`、`scripts/kv_studio_deploy.ps1`、`tools/kv-uia` | `AutoShopEnvironmentDetector.cs`、`AutoShopBridgeServices.cs`、`ProjectFormat/{HcppReader,HcppWriter,MainBlobScanner}.cs`、`AutoShopProjectCrypt.cs`、`InjectBridge/*`、`AutoShopInjectTools.cs`（含 12 个 `--autoshop-bridge` 门控工具） |
| **当前覆盖范围（仅当前能力）** | 仅支持对**已有** `.project` 执行 `InspectProject`、`ExportPou`、`ValidatePou`、`CompileProject`；**硬拒绝 `import`/`save`/`saveas`** | 仅支持 **ST → `.mnm`** 生成 + 五关 UIA 部署（导入/变量/转换/保存）；`KeyenceMnmGenerator` 明确拒绝 LD 指令（`FBEXEC`/`FBEAND`） | 支持 `.hcpp`/`.hcp` 容器解包打包、`.hcp` XML 加密解密、注入启动打开、触发全编译（`0x15A2EC0`）、读回 `SBR_001.compile`、轴配置读取、127.0.0.1 H5U 模拟器下载（`0xFF000010` 装载为桩 `0x82`）/RUN-STOP/Modbus 读回 |
| **原生 LD（Import / Edit / Compile / Save / Reopen）现状** | **未验证**：缺 `LadderIr → PLCopen TC6 <LD>` 导出器、缺 `import_xml` 开放与 LD 节点映射验证、缺 `save_as` + 重开校验、**本机无 IDE** | **未验证**：无 LD MNM/原生工程生成能力；依赖 owner-drawn 局部变量网格剪贴板操作与中文 UIA；缺 close+reopen 验证；**本机无 IDE** | **未验证且存在结构性阻塞**：`MAIN.LD` 与 `VarList.gdt` 二进制内部格式**未逆向**；E3 实测 `0x80E1` 编译后 **`MAIN.LD` 未产出 `.compile`**；无编译器文本诊断提取；缺保存重开核验 |
| **主要工程风险** | 环境依赖（IDE/授权/设备描述包采购与安装）、CODESYS 不同设备/库版本兼容性、PLCopen TC6 方言与 `addData` 差异 | 无官方 API、UI 自动化极脆弱（输入法 CapsLock、中文模态标题、`owner-drawn` 网格）、ST-only 路线无法直接承载原生 LD 节点 | 依赖 x86 `CreateRemoteThread` DLL 注入（杀软/权限/版本脆性高）、`.LD` 二进制格式逆向成本与正确性风险极高、`MAIN.LD` 编译产物缺失未解 |

### 4.1 逐项事实核实摘要

1. **CODESYS：**
   - **代码实证：** [`CodesysWorker.cs`](../src/PlcMcp.Engineering/Workers/Codesys/CodesysWorker.cs) 第 15–21 行仅允许 `InspectProject`、`ExportPou`、`ValidatePou`、`CompileProject`；第 322 行与 [`scripts/codesys_worker.py`](../scripts/codesys_worker.py) 第 17–25 行将 `"save"`、`"saveas"`、`"import"` 列入硬拒绝名单。[`CodesysProfileDetector`](../src/PlcMcp.Engineering/Workers/External/VendorProfileDetectors.cs#L212-L262) 仅做只读路径/注册表探测，在本机未发现任何安装。
   - **官方公开文档核实：** CODESYS 官方 ScriptEngine 文档确认 `ScriptObject` / `ScriptProject` 原生提供 `import_xml(dataOrPath, conflictResolve=..., import_folder_structure=...)`、`export_xml(...)`、`project.save()`、`project.save_as(path)` 及应用构建命令（配合 `projects.open` / `create` 与 `system.get_messages()`）。这意味着**架构接口通路在官方层面是存在的**，但本仓库尚未对其开放写副本路径，且当前主机未安装环境。

2. **Keyence KV STUDIO：**
   - **代码与文档实证：** [`KeyenceDeployProgram.cs`](../src/PlcMcp.Engineering/Workers/Keyence/KeyenceDeployProgram.cs) 与 [`scripts/kv_studio_deploy.ps1`](../scripts/kv_studio_deploy.ps1) 实现五关部署（`mnm` → `import` → `variables` → `compile` → `persist`），但 [`KeyenceMnmGenerator.cs`](../src/PlcMcp.Engineering/Workers/Keyence/KeyenceMnmGenerator.cs) 明确是**面向 ST 正文的 MNM 容器生成器**（遇到 `FBEXEC`/`FBEAND` 即报错），依赖从目标工程自身导出的 `deviceCode` 与预先存在的 `.kpr` 目录，并通过 `kv-uia.exe` 操控中文菜单、Alt+A+C、剪贴板 TSV 粘贴及 `WM_CONTEXTMENU` 复制错误树。
   - **官方公开文档核实：** Keyence 官方未提供 KV STUDIO 的 CLI 编译器、公开 COM/NET 工程自动化 API 或 PLCopen XML 工程导入/导出接口；`.mnm` 重导入在官方公开资料中亦非面向外部程序生成器的公开标准化 API。

3. **Inovance AutoShop：**
   - **本机与代码实证：** AutoShop V4.12.0.2 是当前唯一在本机真实可用的 IDE（`D:\Inovance Control\AutoShop\AutoShop.exe`）。仓库已有丰富的逆向工程资产（[`AutoShopInjectTools.cs`](../src/PlcMcp.Server/Governance/AutoShopInjectTools.cs)、[`HcppReader.cs`](../src/PlcMcp.Engineering/Workers/AutoShop/ProjectFormat/HcppReader.cs)、[`HcppWriter.cs`](../src/PlcMcp.Engineering/Workers/AutoShop/ProjectFormat/HcppWriter.cs)、[`AutoShopProjectCrypt.cs`](../src/PlcMcp.Engineering/Workers/AutoShop/InjectBridge/AutoShopProjectCrypt.cs)），可实现 `.hcpp`/`.hcp` 解密生成、自启实例注入打开与 `0x15A2EC0` 触发编译。
   - **关键阻塞：** [`AutoShopInjectTools.cs`](../src/PlcMcp.Server/Governance/AutoShopInjectTools.cs#L845-L855) 明文注释 `(the .LD/.gdt internal format is not reverse-engineered)`；[`docs/inovance-autoshop-project-encryption.md`](inovance-autoshop-project-encryption.md) §4.5 记录 `.LD/.mon/.dev` 内部二进制（`"CLVTItem"` 等结构）未逆向；[`docs/inovance-autoshop-open-and-compile.md`](inovance-autoshop-open-and-compile.md) §5.4 & §7.3 实测记录 `0x80E1` 编译只产出 `Compile\SBR_001.compile` 与 `.foid`，**`MAIN.LD` 未产出 `.compile`（原因未解）**，且无结构化编译器报错抓取通道。此外官方公开资料确认 AutoShop 面向 H3U/H5U 无公开 SDK/CLI 或标准 PLCopen XML 逻辑导入。

---

## 5. 架构决策结论

### 正式决定：`Pending Environment Evidence`（暂不锁定首个正式后端）

基于 2026-11-28 本机环境核查与仓库实证证据，**当前没有任一候选后端同时满足“本机环境就绪 + 原生 LD 生成/导入可行 + 编译/保存/重开闭环可实证”**，因此做出如下精确裁决：

1. **维持诚实能力状态：** 保持 `native_ladder_project_generation` 与 `vendor_ide_compile_and_reopen` 为 **`Unsupported`**（见 [`EngineeringWorkflowMcpHandlers.cs`](../src/PlcMcp.Server/Mcp/EngineeringWorkflowMcpHandlers.cs#L155-L156)），不将任何候选提升为 `Verified` 或宣称已选定可交付后端。
2. **确立后续准入优先级与分支决策规则：**
   - **首选架构推进目标（待补本机环境）：CODESYS Development System V3**
     - *理由：* 三者中**唯一**拥有官方无头脚本接口（`ScriptEngine` `--noUI --runscript`）、官方 PLCopen TC6 XML 双向接口（`import_xml`/`export_xml`）、官方结构化编译器消息（`system.get_messages()`）与官方保存/重开接口（`save_as`/`projects.open`）的平台，且与仓库现有 [`PlcopenXmlParser.cs`](../src/PlcMcp.Engineering/Plcopen/PlcopenXmlParser.cs)、[`CodesysWorker.cs`](../src/PlcMcp.Engineering/Workers/Codesys/CodesysWorker.cs) 及 OIP/Beremiz PLCopen PoC 路线天然契合，长期维护与合规风险显著低于 DLL 注入或 owner-drawn UIA。
     - *当前阻断：* **本机缺少 CODESYS V3 安装与许可证/目标设备包**，且尚未开发 `LadderIr → PLCopen TC6 <LD>` 导出器及开放 `CodesysWorker` 的隔离副本 `import_xml`/`save_as`/`reopen` 链路。
   - **本机已有环境备选（仅作受限 PoC 评估，不建议直接作为首期主线）：Inovance AutoShop V4.12.0.2**
     - *理由：* 唯一在本机已安装并具备本地模拟器（`h5u_daemon.exe`）与既有注入桥二进制的候选。
     - *阻断条件（必须先过 PoC 才可考虑）：* 若无法在任何可用开发/CI 主机提供 CODESYS V3，必须先独立攻克并实证：(a) `MAIN.LD` / `VarList.gdt` 最小可编辑二进制生成规则，(b) `MAIN.LD` 触发编译后确定产出 `.compile` 且错误数可解析判定，(c) 关闭后重开 LD 网络/变量/注释完整保留。在此之前，**不得**仅凭“本机已装 AutoShop”就强行将其定为 Ladder IR 首选后端。
   - **延后候选：Keyence KV STUDIO**
     - *理由：* 本机未安装，无官方 CLI/API/PLCopen XML，且现有 5 关部署链仅覆盖 ST `.mnm` 与脆弱 UIA，不满足 Phase 4 对原生可编辑 LD 工程闭环的工程稳定性要求。

---

## 6. 可复现验证清单（解除 `Pending Environment Evidence` 的准入门槛）

任一候选要从 `Pending Environment Evidence` 晋升为 **“已选定且完成 Phase 4 闭环验证的首个后端”**，必须在目标 Windows 主机上按顺序完成并留存以下可复现证据；任何一项缺失或依赖人工补救即维持 `Pending` / `Unsupported`：

### 阶段 A：主机环境与工具链身份锚定（只读探测）
1. **实际文件与版本校验：** 记录目标 IDE 可执行文件路径、PE 位数、`FileVersion`/`ProductVersion`、SHA-256、Profile/设备描述包精确名称与版本号（精确到四元组：`vendor` / `productLine` / `cpuModel` / `ideVersion` + `runtimeVersion`）。
   - *CODESYS 检查命令参考：* 在目标主机执行 `VendorDoctor.CheckSoftware(VendorSoftwareKind.Codesys)` 与 `scripts/codesys_probe.py`（`--noUI --profile="..." --runscript=".../codesys_probe.py"`），验证 `hasProjects=true`、`hasSystem=true` 且无未授权插件阻塞。
   - *AutoShop 检查命令参考：* 确认 `D:\Inovance Control\AutoShop\AutoShop.exe`（`4.12.0.2`）与 `%LOCALAPPDATA%\AutoShopInjectBridge-run\` 握手通过。
2. **许可证与离线边界确认：** 确认 IDE 无试用/授权弹窗阻断无头执行，且全程不连接任何物理 PLC（`ExternalWorkerSecurityPolicy` 拒绝在线操作）。

### 阶段 B：Import & Edit（`LadderIr` → 厂商原生 LD 可编辑性）
1. **输入基线：** 使用 Phase 1/3 的受限 `LadderIr` 最小闭环用例（至少涵盖串联触点、并联分支、常开/常闭触点、输出线圈、`TON` 定时器、变量声明与网络注释；对齐 [`D:\技术架构方案.md`](file:///D:/技术架构方案.md) 第 11 节单电机输送线子集）。
2. **工作副本隔离：** 由模板空白工程复制一次性工作副本到受限 workspace，记录源模板与工作副本**导入前 SHA-256**（保证源模板前后 SHA-256 一致）。
3. **导入/生成：**
   - *若走 CODESYS：* 通过 `LadderIr → PLCopen TC6 <LD>` 导出 XML（先经 XSD 校验），在隔离副本中调用 `project.import_xml(..., conflictResolve=ConflictResolve.Replace)`。
   - *若走 AutoShop：* 生成有效 `.hcp` + `MAIN.LD` + `VarList.gdt` 并调用 `AutoShop.exe <workcopy>.hcp` 打开。
4. **原生可编辑性实证：** 核验导入后的 POU 在厂商模型中为 **LD（梯形图）**而非 ST/图片；变量表符号、数据类型、网络注释、功能块实例全部存在且可修改（非只读占位）。

### 阶段 C：Compile（原厂编译与结构化诊断）
1. **0 错误通过用例：** 在同一隔离工作副本上触发原厂离线编译（CODESYS `application.build()` / AutoShop `0x15A2EC0` 或等效官方入口），捕获退出码、`errorCount == 0` 与完整编译器输出日志。
2. **阴性故障用例（必做）：** 故意注入 1 个确定性错误（如未声明变量或类型不匹配），复现原厂编译器**明确报出 Error（`errorCount >= 1`）**，且错误能定位到 POU/网络/符号并映射回统一诊断模型，而不是静默成功或只靠超时期盼文件出现。
   - *AutoShop 专项门：* 必须实证 `MAIN.LD` 变更确实反映在编译产物与编译报错中，解决 E3 文档 §5.4 中 `MAIN.LD` 未生成 `.compile` 的未解缺口。

### 阶段 D：Save & Reopen（保存关闭与重开完整性）
1. **保存并关闭：** 显式执行工程保存（如 CODESYS `project.save_as(...)` 或 `save()`），干净关闭 IDE 进程（非 `taskkill` 强杀导致未刷盘），记录保存后工程文件及衍生文件的 **SHA-256 清单**。
2. **全新进程重开：** 重新启动独立 IDE 进程打开保存后的工程副本（确保不依赖内存缓存）。
3. **往返语义比对：** 再次读取/导出工程对象树、LD 网络结构、变量表与注释（CODESYS 可调 `export_xml` 对比规范化 XML；AutoShop 需对比重新打开后的工程成员与再次编译结果），证明**变量、网络、功能块与注释 100% 保持且重开后仍可 0 错误编译**。

### 阶段 E：工程化集成与测试门禁
1. **隔离集成测试：** 在 `tests/PlcMcp.Engineering.Tests/` 新增带有本机环境探针的集成测试——**当目标 IDE 未安装时明确标记 `Skipped`（不得伪报 Pass）**；另外补充 fake-worker 单元测试覆盖超时、取消、工作副本路径防穿越、SHA-256 篡改检测与危险在线动作硬拒绝。
2. **状态更新门：** 仅当阶段 A–D 在真实主机全部通过并归档日志、编译器输出及输入/输出 SHA-256 证据后，才允许更新 `docs/vendor-engineering-capability-matrix.md`、`docs/architecture-implementation-status.md` 与 `plc_engineering_capabilities` 中的对应精确四元组条目。

---

## 7. 具体证据来源索引

### 7.1 仓库与架构基准文件
- 架构方案与验收标准：[`D:\技术架构方案.md`](file:///D:/技术架构方案.md)（1.0 版，第 4.5、10、11 节）
- 实施状态与能力矩阵：[`docs/architecture-implementation-status.md`](architecture-implementation-status.md)、[`docs/vendor-engineering-capability-matrix.md`](vendor-engineering-capability-matrix.md)、[`docs/ai-engineering-baseline.md`](ai-engineering-baseline.md)、[`docs/ai-engineering-architecture.md`](ai-engineering-architecture.md)、[`docs/contracts.md`](contracts.md)、[`docs/ladder-ir-spec.md`](ladder-ir-spec.md)
- 开源生态评估与决策：[`docs/open-source-integration-assessment.md`](open-source-integration-assessment.md)、[`docs/open-source-integration-decision.md`](open-source-integration-decision.md)
- 厂商集成文档：[`docs/vendor-integration-plan.md`](vendor-integration-plan.md)、[`docs/plc-vendor-coverage-roadmap.md`](plc-vendor-coverage-roadmap.md)、[`docs/HANDOFF-2026-11-03-keyence.md`](HANDOFF-2026-11-03-keyence.md)、[`docs/inovance-integration-plan.md`](inovance-integration-plan.md)、[`docs/inovance-autoshop-cli.md`](inovance-autoshop-cli.md)、[`docs/inovance-autoshop-project-format.md`](inovance-autoshop-project-format.md)、[`docs/inovance-autoshop-program-blob.md`](inovance-autoshop-program-blob.md)、[`docs/inovance-autoshop-project-encryption.md`](inovance-autoshop-project-encryption.md)、[`docs/inovance-autoshop-open-and-compile.md`](inovance-autoshop-open-and-compile.md)、[`docs/inovance-autoshop-inject-bridge.md`](inovance-autoshop-inject-bridge.md)、[`docs/inovance-autoshop-download-closedloop.md`](inovance-autoshop-download-closedloop.md)

### 7.2 仓库 Worker 与服务端源码实证
- **CODESYS：** [`src/PlcMcp.Engineering/Workers/Codesys/CodesysWorker.cs`](../src/PlcMcp.Engineering/Workers/Codesys/CodesysWorker.cs)、[`CodesysWorkerConfig.cs`](../src/PlcMcp.Engineering/Workers/Codesys/CodesysWorkerConfig.cs)、[`scripts/codesys_worker.py`](../scripts/codesys_worker.py)、[`scripts/codesys_probe.py`](../scripts/codesys_probe.py)、[`src/PlcMcp.Engineering/Workers/External/VendorProfileDetectors.cs`](../src/PlcMcp.Engineering/Workers/External/VendorProfileDetectors.cs)
- **Keyence：** [`src/PlcMcp.Engineering/Workers/Keyence/KeyenceInstallationDoctor.cs`](../src/PlcMcp.Engineering/Workers/Keyence/KeyenceInstallationDoctor.cs)、[`KeyenceMnmGenerator.cs`](../src/PlcMcp.Engineering/Workers/Keyence/KeyenceMnmGenerator.cs)、[`KeyenceProjectSnapshot.cs`](../src/PlcMcp.Engineering/Workers/Keyence/KeyenceProjectSnapshot.cs)、[`KeyenceDeployProgram.cs`](../src/PlcMcp.Engineering/Workers/Keyence/KeyenceDeployProgram.cs)、[`scripts/kv_studio_deploy.ps1`](../scripts/kv_studio_deploy.ps1)
- **Inovance AutoShop：** [`src/PlcMcp.Engineering/Workers/AutoShop/AutoShopEnvironmentDetector.cs`](../src/PlcMcp.Engineering/Workers/AutoShop/AutoShopEnvironmentDetector.cs)、[`AutoShopBridgeServices.cs`](../src/PlcMcp.Engineering/Workers/AutoShop/AutoShopBridgeServices.cs)、[`InjectBridge/InjectBridgeWorker.cs`](../src/PlcMcp.Engineering/Workers/AutoShop/InjectBridge/InjectBridgeWorker.cs)、[`InjectBridge/InjectBridgeServices.cs`](../src/PlcMcp.Engineering/Workers/AutoShop/InjectBridge/InjectBridgeServices.cs)、[`InjectBridge/AutoShopDownloadClosedLoop.cs`](../src/PlcMcp.Engineering/Workers/AutoShop/InjectBridge/AutoShopDownloadClosedLoop.cs)、[`NativeBridge/NativeBridgeWorker.cs`](../src/PlcMcp.Engineering/Workers/AutoShop/NativeBridge/NativeBridgeWorker.cs)、[`src/PlcMcp.Server/Governance/AutoShopInjectTools.cs`](../src/PlcMcp.Server/Governance/AutoShopInjectTools.cs)、[`tools/AutoShopInjectBridge/src/bridge/BridgePipeServer.cpp`](../tools/AutoShopInjectBridge/src/bridge/BridgePipeServer.cpp)、[`tools/AutoShopInjectBridge/src/bridge/VendorComm.cpp`](../tools/AutoShopInjectBridge/src/bridge/VendorComm.cpp)
- **通用能力门控与诊断：** [`src/PlcMcp.Engineering/Doctor/VendorDoctor.cs`](../src/PlcMcp.Engineering/Doctor/VendorDoctor.cs)、[`src/PlcMcp.Engineering/Plcopen/PlcopenXmlParser.cs`](../src/PlcMcp.Engineering/Plcopen/PlcopenXmlParser.cs)、[`src/PlcMcp.Server/Governance/ServerGovernanceServices.cs`](../src/PlcMcp.Server/Governance/ServerGovernanceServices.cs)、[`src/PlcMcp.Server/Mcp/EngineeringWorkflowMcpHandlers.cs`](../src/PlcMcp.Server/Mcp/EngineeringWorkflowMcpHandlers.cs)

### 7.3 本机实时探测与公开官方资料核查（2026-11-28）
- **本机文件系统 / 注册表 / 服务 / 进程实查：**
  - 证实 `D:\Inovance Control\AutoShop\AutoShop.exe`（`FileVersion=4, 12, 0, 0`，55,592,960 B）、`Uninstall` 注册表 `AutoShop 版本 V4.12.0.2`、服务 `InoVarSharedService` (`Running`)、`D:\Inovance Control\AutoShop\Simulator\h5u_daemon.exe`、`%LOCALAPPDATA%\AutoShopInjectBridge-run\{AutoShopInjectBridge.dll, AutoShopInjectBridgeInjector.exe}` 及 `tools/kv-uia/bin/Release/net48/kv-uia.exe` 存在。
  - 证实 CODESYS、Keyence KV STUDIO、Inovance InoProShop、Omron Sysmac Studio、Mitsubishi GX Works3、Docker、MatIEC 均未安装于当前主机。
- **公开官方技术资料核查：**
  - CODESYS Scripting / `ScriptObject` & `ScriptProject` 官方文档（`import_xml`、`export_xml`、`save`、`save_as`、`clean_all`、application build 与 message 机制，经 `helpme-codesys.com` 公开文档核对）。
  - Keyence KV STUDIO 公开手册与产品说明（确认无官方工程 CLI/SDK 与标准 PLCopen XML 工程导入导出；PLCopen 仅指运动控制功能块）。
  - Inovance AutoShop / H3U / H5U 公开手册与产品说明（确认面向 H3U/H5U 无公开工程编译 CLI/SDK 与标准 PLCopen XML 工程逻辑导入导出；CODESYS 路线位于独立的 InoProShop 线）。
