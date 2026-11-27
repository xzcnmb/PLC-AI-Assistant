# PLC 品牌覆盖路线图（vendor coverage roadmap）

> 本文件是多品牌 PLC 覆盖的**分期路线图与状态口径**，与 [README.md](../README.md) 的能力总览、[docs/usage.md](usage.md) 的接口说明、[docs/vendor-integration-plan.md](vendor-integration-plan.md) 的本机实证方案互补。状态以本机证据为准：安装探测、方法名存在、端口可达都不等于可用能力。

## 一、状态口径

| 状态 | 含义 |
|---|---|
| **Verified** | 本机真实安装/模拟器上完成 handshake/doctor/闭环实证，证据可核对（版本、哈希、退出码、工件） |
| **Experimental** | 接口已实现且 localhost/模拟器夹具通过；真机（物理 CPU/固件）台架验收未完成 |
| **Simulated** | 仅内存模拟目标（`simulation` transport），用于测试与离线开发，不接触任何 PLC |
| **Unsupported** | 无执行入口；危险能力在 Runtime/Worker/安全策略层硬拒绝 |
| **Planned** | 品牌目录已收录协议描述符（VendorCatalog），适配器未实现 |

**安全门总声明**：物理写（`plc_plan_write`/`plc_apply_write`/`plc_autoshop_write_register` 对非回环目标）、Force、现场下载、真机 RUN-STOP 目前**全部不可用**——或未实现，或被回环红线/审批门 fail-closed 拒绝。本文各期目标中涉及这些动作的条目（尤其 P2）描述的是**未来需要实机与工具验证后的治理路径**，不代表当前可用。

## 二、当前覆盖矩阵（2026-11-27）

| 品牌 | 运行时协议（适配器） | 运行时状态 | 工程软件链（诊断/离线/部署） | 默认模拟目标 |
|---|---|---|---|---|
| Siemens | S7comm 只读（`S7ReadAdapter`，S7netplus 0.20.0） | Experimental | MicroWIN SMART 离线检查（SMART V→DB1）；TIA Openness 不适用 | `sim-siemens` |
| Omron | FINS/TCP 只读（`FinsTcpAdapter`） | Experimental | `plc_omron_doctor`（Verified P0）+ IEC 61131-10/AML 解析（Experimental） | `sim-omron` |
| Mitsubishi | SLMP 3E 只读（`SlmpAdapter`） | Experimental | `plc_gxworks3_doctor`（Verified P0 诊断；inspect/export/compile 未注册） | `sim-mitsubishi` |
| Inovance | Modbus TCP + 显式软元件映射（`InovanceModbusTcpAdapter`） | Experimental（模拟器端到端实证，真机待验） | **AutoShop 深度集成**：生成/打开/编译/下载/RUN-STOP/写/轴组态 12 工具（模拟器闭环 Verified，真机 Unsupported） | `sim-inovance` |
| Keyence | HostLink ASCII 8501（`KeyenceHostLinkTcpAdapter`，RD/RDS/WR 回环校准通过）；ACL 二进制 8500（`KeyenceAclTcpAdapter`，会话握手未逆向） | Experimental（KV STUDIO 12.42 模拟器实证） | `plc_keyence_doctor`/`generate_program`/`project_snapshot` + `plc_keyence_deploy_program`（ST→MNM→KV STUDIO 五关部署，`--keyence-deploy`） | `sim-keyence` |
| Generic | Modbus TCP 只读（`ModbusTcpAdapter`）；OPC UA 只读（`OpcUaReadAdapter`，OPCFoundation UA-.NETStandard NuGet 1.5.378.134，匿名身份、默认要求安全 endpoint、证书不自动信任、PKI 根可重定向；`plc_opcua_browse` 在线节点发现） | Modbus Experimental；OPC UA Experimental（仅本地 OPC Foundation 测试服务器回环，无真机台架） | — | — |
| Beckhoff | ADS（VendorCatalog `ads`，端口 48898） | **Planned**（P1） | 无 | — |
| Rockwell | EtherNet/IP CIP（VendorCatalog `ethernet-ip`，端口 44818） | **Planned**（P1） | 无 | — |
| Panasonic | MEWTOCOL-COM TCP（VendorCatalog `mewtocol-tcp`，端口 9094） | **Planned**（P1） | 无 | — |

无参数启动默认加载 **5 个模拟目标**（Siemens、Omron、Mitsubishi、Inovance、Keyence）。跨品牌工程编译/现场下载/RUN-STOP/Force/在线写：**Unsupported（除汇川 127.0.0.1 模拟器闭环）**。

## 三、P0 — 当前已落地（收尾项）

| 项 | 状态 | 说明 |
|---|---|---|
| OPC UA 只读 | 已实现（Experimental） | `OpcUaReadAdapter` + `opcua` 目录项：NodeId 校验、opc.tcp endpointUrl 规范化、匿名身份、默认要求安全 endpoint（`opcUaUseSecurity` 默认 true）、证书必须预先入信任库（`OPCUA_CERTIFICATE_UNTRUSTED` 失败而非降级）、PKI 根 `%LOCALAPPDATA%\PlcMcp\opcua-pki`（`PLCMCP_OPCUA_PKI_ROOT` 可重定向）。`plc_opcua_browse` 从 ObjectsFolder（起点 `nodeId` 默认 `i=85`）发现 NodeId/DataType（`maxDepth` 默认 1、上限 4；`maxNodes` 默认 100、上限 500；越界报错，节点预算用尽时回报 `truncated`），工具始终注册但只接受配置了 `OpcUa` 运行时的物理目标，只返回节点结构不读 Value。文档与示例已补：`profiles/opcua.example.json` + README/usage 第 3.1 节工作流。收尾：真机/网关（如 Siemens PLC 内建 OPC UA Server、KEPServerEX）台架验证。capability 矩阵已分列两项：`browse_symbols`=Supported 且 manifest-only（只列配置在 profile 里的标签，不浏览服务端地址空间）、`browse_address_space`=Experimental（有界只读浏览，默认 ObjectsFolder `i=85`、`depth<=4`、`nodes<=500`，仅回环证据、硬件未验）。 |
| 品牌目录（VendorCatalog） | 已实现 | 12 个目录条目 = 11 个协议描述符（8 个 available：s7comm/fins/slmp/modbus-tcp/inovance-h-easy/kv-comm-tcp/kv-hostlink-tcp/opcua + 3 个 planned：ethernet-ip/ads/mewtocol-tcp）+ simulation；能力矩阵经 `plc_get_capabilities`/`plc_get_capabilities_report` 暴露 |
| Keyence 模拟目标 | 已实现 | `sim-keyence`（KV-8000）作为第 5 个默认模拟目标 |
| Keyence HostLink 8501 | 已实现（Experimental） | RD/RDS/WR 回环校准；连续地址合并 RDS（≤125 字/帧）；KV STUDIO 模拟器 `ACCommServer2.exe` 实证 |
| Keyence KV STUDIO 自动部署 | 已实现（Experimental） | `plc_keyence_deploy_program` 五关（MNM 生成→导入→变量登记→编译→保存），`--keyence-deploy` 门控，真机行为需 `KV_DEPLOY_LIVE=1` 冒烟校准 |
| 汇川模拟器闭环 | Verified（模拟器） | generate→open→compile→download→run→monitor 六步闭环，仅 127.0.0.1 |

P0 剩余动作：OPC UA 只读示例已以新文件 `profiles/opcua.example.json` 落地（`readonly.example.json` 保持不变），README 与 usage 第 3.1 节的浏览工作流同本路线图同批完成；`plc_opcua_browse` 已合入（`targetId`/`nodeId`/`maxDepth`/`maxNodes`），文档参数与 capability 说明已按实现核对。仍待办：真机/网关（Siemens 内建 OPC UA Server、KEPServerEX 等）台架验证。

## 四、P1 — 新品牌运行时只读接入（下一批）

原则：全部先做**只读**适配器，localhost/模拟器夹具先行，真机台架验收后才能标 Experimental→后续再谈写路径。每品牌走 VendorCatalog 描述符 → 适配器 → profiles 示例 → 集成测试 四步。

| 品牌/协议 | 技术选型（候选） | 无实机验证途径 | 备注 |
|---|---|---|---|
| Beckhoff ADS | NuGet `Beckhoff.TwinCAT.Ads`（官方客户端库） | **SoftBeckhoff**（TwinCAT 3 在无专用硬件上的安装/运行形态）作台架 | 符号变量名寻址；TwinCAT 运行时与适配器同机时注意 AMS NetId 路由 |
| Rockwell EtherNet/IP | EEIP.NET（C# 原生实现）或 libplctag.NET（跨协议标签抽象） | OpenPLC 不原生说 EtherNet/IP；优先找 CompactLogix/模拟器或社区 CIP 模拟端点；无端点时仅 localhost 帧夹具 | CIP symbolic tag；盘点/不盘点（logged/unlogged）读路径需按库能力定 |
| CODESYS 家族 profile（WAGO / Schneider / Delta 等 CODESYS 运行时厂商） | 复用已 Verified 的 CODESYS ScriptEngine 离线链 + 现有 Modbus TCP 适配器做运行时只读 | OpenPLC（支持 CODESYS 风格开发）或 CODESYS Win V3 模拟运行时 | 主要工作是把「运行时协议=Modbus + 工程链=CODESYS ScriptEngine」的 profile/映射文档化，新增适配器代码少 |
| Schneider | Modbus TCP 为主（M221/M241 等原生 Modbus），收敛为 profile | 任意 Modbus 模拟器/EcoStruxure 模拟 | 多数 Schneider 中小型 PLC 直接说 Modbus TCP，可大量复用 `ModbusTcpAdapter` |
| Delta（台达） | Modbus TCP / DVP 串口派生协议；TCP 侧优先 Modbus profile | DVP 模拟器或 Modbus 模拟器 | 同上，profile + 映射表路线，与汇川映射表同构；工程侧无开源参考（DIAStudio DCAT 专有），运行时通信走已有 Modbus 即可 |
| Panasonic MEWTOCOL | 自研帧适配器（协议文本公开，MEWTOCOL-COM 官方手册）；pypanasonic 可作帧格式参考实现 | OpenPLC 不支持；找 MEWTOCOL 兼容模拟器或仅帧夹具 | MEWTOCOL-COM over TCP 端口 9094（目录已收录 `mewtocol-tcp`） |

P1 验收门槛沿用 [vendor-integration-plan.md §四](vendor-integration-plan.md)：精确版本、doctor/handshake 证据、工作副本 hash 不变、夹具/模拟器全绿、无设备时如实 `Unsupported`。

## 五、P2 — 工程链深化与物理动作（需实机/工具验证）

这些条目**当前全部不可用**，列出是为了明确依赖与治理前提，不构成承诺：

| 方向 | 依赖 | 前置条件 |
|---|---|---|
| 厂商工程 IDE 深度集成（西门子 TIA、三菱 GX Works3 工程 API、Omron Sysmac 编译） | 厂商 SDK/ServiceBus 可安全独立初始化的证据 | 本机实证（同 CODESYS/GXW3 P0 路线）；无法实证就维持 Unsupported |
| 真实下载（非回环） | 对应品牌下载协议逆向或厂商 SDK；`--autoshop-allow-physical-download` 类显式开关 + 动作级外部审批 | 真机台架；先从汇川真机下载状态机验证开始（当前深层回环红线拒绝非回环发包） |
| Force / 在线元件写 | 品牌运行时写协议（当前适配器全部 read-only）；写路径审批（外部签名 attestation + replay 验证器） | 汇川路线已定义审批契约（`AutoShopWriteRegister`），当前 CLI 未配置 provider，非回环写始终 fail-closed |
| 真机 RUN-STOP | 品牌控制字/模式切换通道 | 真机验证 + 审批；汇川物理 CPU RUN/STOP 路径未逆向 |
| OPC UA 安全会话/订阅 | 用户名/证书认证会话、Monitored Items 订阅通道 | 当前 OPC UA 适配器仅匿名只读、无订阅（`subscribe` Unsupported） |

P2 一律要求：目标租约、CPU/工程 hash 锚定、备份/回读、审计哈希链（治理基座已有）逐项落实后才允许从 Unsupported 升级，且升级只到 Experimental。

## 六、可复用来源清单

> 按任务要求未做商业许可筛选，但标明每项是**可直接集成**（NuGet/源码接入适配器）还是**参考实现/台架**（读代码对帧、当验证目标）。集成前仍以当期许可证条款为准。

| 来源 | 用途 | 类型 | 备注 |
|---|---|---|---|
| [OPCFoundation/UA-.NETStandard](https://github.com/OPCFoundation/UA-.NETStandard) | OPC UA 客户端 | **直接集成（已用）** | NuGet `OPCFoundation.NetStandard.Opc.Ua.Client/Configuration` 1.5.378.134，P0 已接入。注意：`Opc.Ua.Types.Schemas.dll`（NodeSet 生成物）为 OPC Foundation R 许可、禁逆向，非会员有未知类型节点数限制——客户端两包主体 MIT，此例外不影响本仓库只读用法 |
| [Beckhoff/TwinCAT.Ads](https://github.com/Beckhoff/TwinCAT.Ads) | Beckhoff ADS .NET 客户端 | **直接集成** | MIT；NuGet `Beckhoff.TwinCAT.Ads`（当前 7.x，net8.0 可用），配官方样例库 TF6000_ADS_DOTNET_V5_Samples，P1 ADS 适配器首选 |
| SoftBeckhoff（TwinCAT 3 模拟器安装 + 试用许可） | TwinCAT 3 无专用硬件运行形态 | **台架（P1 验证目标）** | 不是单一开源仓库，指 TwinCAT 3 免费安装方案：7 天试用许可可续期（CreateTrialLicense.cmd）、Package Simulator、纯 PC 安装形态；用于无实机 ADS 回环验证 |
| [EEIP.NET](https://github.com/rossmann-engineering/EEIP.NET) | Rockwell EtherNet/IP C# 客户端 | **直接集成候选** | MIT；NuGet 包 ID 为 `EEIP`（1.6.0），纯 C#，CIP 显式报文，活跃维护，P1 CIP 适配器候选 |
| [libplctag](https://github.com/libplctag/libplctag) / [libplctag.NET](https://github.com/libplctag/libplctag.NET) | 多协议标签读写抽象 | 直接集成候选 | MPL-2.0（文件级 copyleft）；C 库（P/Invoke）+ .NET 包装，支持 Allen-Bradley + Modbus，跨协议备选 |
| [pypanasonic](https://github.com/hy1stax/pypanasonic) | Panasonic MEWTOCOL Python 库 | **参考实现（不集成）** | MIT 但项目极小（串口 MEWTOCOL 基本读写），只读源码对帧格式，不自托管运行时 |
| Panasonic MEWTOCOL-COM 官方手册（公开 PDF，ACD5D/ACD6D 系列） | MEWTOCOL 协议规范 | 规范（厂商版权文档，免费下载） | P1 自研帧适配器的第一依据；官方 FP 系列下载门户动态分发 |
| [Autonomy-Logic/openplc-runtime](https://github.com/Autonomy-Logic/openplc-runtime)（现役 v4）/ [thiagoralves/OpenPLC_v3](https://github.com/thiagoralves/OpenPLC_v3)（已归档） | 开源 PLC 运行时 | **台架（P1/P2 验证目标）** | GPL-3.0；自带 Modbus TCP slave，可直接喂现有 `ModbusTcpAdapter` 做无实机只读验证；仅作外部目标运行不触发 GPL 义务 |
| FluentModbus / NModbus | C# Modbus 库 | 参考（现有自研适配器已覆盖） | 现有 `ModbusTcpAdapter` 自研，无需引入；若替换/加固优先 [FluentModbus](https://github.com/APSIMinitiative/FluentModbus)（MIT，活跃），NModbus（MIT）已归档弃维护 |
| Schneider Control Expert 官方 Python 脚本包（se.com 免费下载） | Schneider 工程自动化唯一正式通道 | 半开放参考 | 无成熟第三方开源工程链；SW-PROG-SCRIPTS 文档包付费；GitHub [SchneiderElectric](https://github.com/SchneiderElectric) org 有 Modbus/DTM 库可作运行时参考 |
| WAGO GitHub org / Delta DIAStudio DCAT | WAGO PFC200（CODESYS 3.5 运行时可选）；Delta 工程自动化 | WAGO 开源集中在 OS/固件层（无工程桥级参考）；**Delta 无开源参考**（DCAT 专有），工程侧走自研或厂商通道，运行时走已有 Modbus | |
| [KV STUDIO / KV Simulator](keyence-simulator-protocol-calibration-2026-11-04.md) | Keyence 模拟器校准记录 | 本仓库文档 | HostLink 8501 / ACL 8500 帧证据 |

**结论性备注**：CODESYS 家族（WAGO/Schneider/Delta profile）工程侧没有可当作成熟参考的开源项目——社区仓库多为零散脚本（仅灵感级），本仓库自研的 CODESYS ScriptEngine 离线链（Verified）就是当前最强的 CODESYS 工程自动化资产；P1 该方向的工作量在 profile 文档化与映射表，不在新工程桥。

## 七、维护说明

- 本文件随品牌接入进度更新；每次状态变化须给出证据链（本机安装版本、夹具/模拟器测试、真机台架报告）。
- 状态升级路径：Planned → Experimental（模拟器/夹具实证）→ Verified（真机台架）。降级同样要记录原因（如版本升级导致逆向失效）。
- 文档改动只涉及 README.md / docs/usage.md / 本文件；实现代码改动走各自分支与 case 流程。
