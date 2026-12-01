# PLC-AI-Assistant 全局交接与异机验收

交接日期：2026-12-01。本文面向接手工程师和修复智能体，不依赖聊天历史。

**当前工程具备跨品牌只读通信、若干厂商离线工作副本工具，以及需求→规划→LD/ST→静态分析/受限仿真→审查工件的离线工程链；技术架构尚未全部完成。** 本轮完成主线兼容集成和离线验证，没有启动厂商 IDE、软件模拟器或连接实体 PLC。原厂原生 LD、零错误编译、保存重开、生成程序执行和实机验收均须按目标单独收集证据。

## 1. 交付基线与阅读顺序

本轮以远端主线 `2a4dbe3d3bf19f5e746a7f02713ad1571836c4f4` 为基线，在 `review/global-handoff-20261201` 集成汇川工作及必要修复，通过 GitHub PR 交付。拉取后以 `git rev-parse HEAD` 和实际 PR 合并提交为准，不把下列来源提交当成最终发布提交。

| 来源 | 身份与处理 |
|---|---|
| 原主工作区 | `main`，HEAD `78b6be8ae9c9495fb34d1c42bad7a7bf0682a7dc`，含汇川 WIP；保留原目录、分支、索引及文件，不在此目录执行集成覆盖 |
| 汇川 WIP 快照 | 本地独立快照 `19d308ff718d236d2815ef5ed0eb80de23efed56`；90 个修改/新增文件建立 SHA-256 清单，兼容内容合入本轮候选 |
| 32 模块工程层汇总 | 本地 `feat/vendor-engineering-layer`，`3e9871a1366c61cae14806dd6554c48013ad3ed8`；作为 `reference/vendor-engineering-layer-20261201` 独立参考快照保存，不直接覆盖当前主线 |
| 用户指定架构 | 实际文件为仓库外的 `D:\技术架构方案.md`，不是 `D:\技术架构文档.md`；SHA-256 `4507d1f6685f9aec3bea385bffce7aba7865552b775392daa54005bc15580af1`。未将外部原文件擅自复制入仓库 |

阅读优先级：**当前提交的源码/工具 Schema 与本机新证据 → 本文及当前实施状态 → 模块专项交接 → 历史设计和测试报告**。设计说明、接口存在、mock、仿真和调用 ACK 均不能自动提升厂商能力等级。

- [架构实施状态](architecture-implementation-status.md)：当前主线 Phase 0–6 的功能边界；其中 2026-11-29 测试计数是历史结果。
- [工程应用服务](engineering-application.md)、[完整输送机 MCP 工作流](conveyor-artifact-mcp-workflow.md)：当前工程链和服务边界。
- [主线初始基线](ai-engineering-baseline.md)、[早期架构](ai-engineering-architecture.md)：保留历史背景；其中“尚无需求分析/仿真/Job”等早期描述，不能覆盖当前实现状态。
- [汇川专项历史基线](inovance-verification-baseline.md)：原主工作区 1197 通过等结果及旧 IDE/模拟器记录，不能作为本轮集成版本的全项目验收。

仓库不携带厂商安装/许可证、厂商 DLL、私有 profile、真实设备配置、原电脑 scratch 日志、TRX 或临时 harness。模块文档中的旧绝对路径只用于追溯，不能直接作为新电脑配置。

## 2. 与技术架构的逐阶段对照

| 阶段 | 当前主线已实现 | 仍需完成/单独验证 |
|---|---|---|
| Phase 0 基线与架构 | 模块职责、后端选择 ADR、离线 PoC、隔离工作目录、来源/许可、审查与测试记录 | 精确 CPU/IDE/Runtime/设备描述的厂商原生证据；架构全量完成验收 |
| Phase 1 Domain/IR | 需求、变量、设备、状态机、联锁/报警、版本化 Schema；引用/类型/拓扑校验、序列化往返、确定性 SVG | 完整 Time/VendorSpecific 映射及各厂商指令语义 |
| Phase 2 需求与规划 | 结构化 proposal、可选 OpenAI-compatible provider、版本/大小/超时约束、澄清/追踪、I/O 与输送机规划 | RAG、完整设备模板库、真实生产模型 API 的质量及端到端证据 |
| Phase 3 LD/ST 生成 | Boolean/显式 TON、受限状态机 Lowering、常量动作/超时、输送机五态、手自动互斥、报警锁存和人工复位、不可变修订 | 气缸/扫码/视觉握手等模板、更多数据及指令；未支持依赖形状仍拒绝 |
| Phase 4 厂商后端 | 后端/目标/诊断/哈希契约、mock 生命周期、受限 PLCopen TC6 v2.01 LD 导出与固定 XSD 校验；厂商专用 Worker | 同一生成程序的真实 Worker 导入、原生可编辑 LD、正向零错误与阴性编译、save/close/新进程重开；离线 XML 不是上述证据 |
| Phase 5 分析/仿真/修复 | 15 条规则逐项状态、Level 0 零扫描；Level 1 Boolean/TON/TOF/TP/Boolean-Q-only CTU、场景/trace/报告；最多 3 轮修复、独立 diff、外部人工审批绑定 | 部分规则 NotEvaluated、数值 CV/CTD/CTUD、Level 2/3、真实厂商诊断驱动修复闭环 |
| Phase 6 MCP/Job/工件 | 应用编排服务、受控工件 ID、完整程序验证/分页预览、项目/LD/ST/报告/SVG/XML/ZIP 持久化、同步入口审计；Job 截止时间/取消/恢复/Commit Gate | 跨阶段单任务全自动链、默认 build 对接真实后端、原生工程及真实编译验收；当前输送机示例仍是客户端串联多个工具 |

PLCopen XSD 初始化和双哈希核验见 [设置说明](plcopen-schema-setup.md)。缺失时应报告 `E_PLCOPEN_SCHEMA_MISSING`，不能删除正向断言。审批摘要/源修订/候选/diff/目标的绑定见 [diff 存证](engineering-repair-diff-artifacts.md) 和 [人工审批](engineering-repair-approval-binding.md)；审批不授权设备下载、Force 或 RUN/STOP。

## 3. 模块入口与接手边界

| 模块 | 主要源码/文档入口 | 接手注意事项 |
|---|---|---|
| 共享契约/能力目录 | `src/PlcMcp.Contracts`、`src/PlcMcp.Core` | 状态、目标身份、质量和错误码保持真实；不得把默认零值标为读取成功 |
| 读协议适配器 | `src/PlcMcp.Adapters`；[品牌路线图](plc-vendor-coverage-roadmap.md) | S7/FINS/SLMP/HostLink/Modbus/OPC UA 各自校准；loopback 不等于型号/固件现场验收 |
| Runtime/治理 | `src/PlcMcp.Runtime`；Server `Governance` | 保留策略、审计、租约、持久 Job、取消及恢复；不以工程工具绕过设备权限 |
| 主线离线工程 | Engineering `Domain`、`Requirements`、`Ladder`、`Application` 等；Server `Engineering*` 与 `McpToolRouter` | 使用当前 JSON/工件 ID/修订契约；按完整程序验证、哈希和预算读回；前述当前实施状态为入口 |
| 汇川新复用层 | `src/PlcMcp.Engineering/Inovance`、`McpToolRouter.InovanceReuse.cs`；[汇川交接](inovance-handoff.md)、[契约](inovance-reuse-contracts.md)、[用法](inovance-reuse-usage.md) | 显式 `--inovance-reuse-config` 注册四个工具；H3U 固定 fingerprint 与 InoProShop 驱动分别验证；默认关闭离线 build |
| 既有 AutoShop/H5U | `AutoShopInjectTools`、`AutoShopLoopbackMonitor`、`tools/AutoShopInjectBridge` | `--autoshop-bridge` 是独立入口，路径配置与新复用层不同；GUI 编译工件不证明完整程序/零错误；vendor monitor 无值交付保持 Unsupported |
| CODESYS | `src/PlcMcp.Engineering/Workers/Codesys`；[后端选择 ADR](vendor-backend-selection-adr.md) | Worker、精确安装/profile/脚本哈希与通用 IR 后端分层；本轮未在真实 IDE 验证 LD 闭环 |
| Siemens SMART | `Workers` 内 Siemens 实现、既有工程工具；[使用说明](usage.md) | Micro/WIN SMART 工作副本能力与通用 S7 读数分开验收；不推导 TIA 原生工程已支持 |
| 三菱 GX Works3 | `src/PlcMcp.GxWorks3.Worker`、`Workers/GxWorks3`；[交接单](gxworks3-agent-handoff.md) | net48 隔离 Worker/安装探针；ServiceBus 候选不等于独立服务已可用，不宣称能打开/编译任意 GX 工程 |
| 欧姆龙 | `Workers/Omron`；[交接单](omron-agent-handoff.md) | PLCopen/AutomationML 交换与 Sysmac 原生编译、CX-Server 在线读数是不同能力；internal broker 不能强行反射绕过 |
| Keyence | `Workers/Keyence`、`tools` 内 KV 自动化；[专项交接](HANDOFF-2026-11-03-keyence.md) | 文末 2026-11-04 补充优先于旧 P0 状态；历史局部 MNM 导入编译不代表通用 LD 或本轮 IDE 实测；ACL 未校准字节不能发给设备 |
| 测试 | `tests/PlcMcp.Engineering.Tests`、`tests/PlcMcp.Tests` | 无厂商环境时保留 opt-in 跳过；不能全局打开模拟器开关后运行全量测试 |

### 三类工具入口不能混用

1. 当前主线 `plc_engineering_*`：本轮默认注册 19 个，属于当前需求/规划/工件/分析仿真工作流。
2. 既有 `plc_autoshop_*`：仅显式启用旧桥后出现，服务 AutoShop GUI/H5U 路径。
3. 新 `plc_inovance_submit`、`plc_inovance_get_job`、`plc_inovance_cancel_job`、`plc_inovance_list_jobs`：仅显式配置后出现，使用独立持久化作业与证据契约。

实际名称和参数以当前 `tools/list` 为准；不得套用另一分支的同名工具 JSON。旧工程层的 `--engineering-enable` 也不是当前主线的通用启用开关。

## 4. 32 模块参考分支的处置

32 个模块已汇总在本地 `feat/vendor-engineering-layer`，不是 32 份待无条件合并的独立功能。远端当前主线已存在另一套 Domain/IR、需求/仿真/审批和 MCP 工作流；二者有同名类型、Schema、工具及不同启用方式。直接叠加会重复实现或覆盖已工作的契约。

参考快照以旧共同基线 `627227dbab1364a91c14d078286f3d5228ae8866` 保存源码差异，排除两个历史 `.pyc`；它不是当前 main 的后继发布，也不保证继承其全部新修复。接手时在独立 clone/worktree 查看参考分支的 `docs/vendor-engineering-handover.md`、`docs/engineering-layer-handover-draft.md` 和 Schema/样例；本地全部模块 worktree 均保留。

参考分支本轮独立结果：Release build 成功；Engineering 1233 通过/5 跳过、Server 440 通过/1 跳过，合计 **1673 通过、0 失败、6 跳过**；`scripts/engineering_stdio_smoke.py` 的 10 组离线检查通过。其 14 个工程工具与当前主线 19 个工具不是同一验收对象。

只读 QA 在旧分支发现的后续项仍需保留：project-only `validate` 不校验嵌入 programs；模板注释、示例报告及限制披露需要收敛。不能把旧分支 build/test 通过写成上述问题已修复，也不能把这次旧分支 QA 写成当前集成候选的独立审查认证。未来迁移应逐项映射契约、补冲突回归，再决定复用算法/测试，而不是整体覆盖。

## 5. 本轮集成与修复

- 保留当前主线 README/工程全项目基线、需求/审批/工件功能、Keyence 参数和退出清理；兼容装配汇川配置/四个工具/持久化作业。
- 将汇川专项基线另存为 `docs/inovance-verification-baseline.md`，修正专项文档链接和历史“未提交/未推送”状态说明。
- 两类 Job store 已有记录更新改用 `File.Replace`，初次创建仍禁止覆盖，保留原子发布及失败清理约束；本轮回归覆盖状态转换、并发容量与临时文件清理。
- 两个安全测试创建符号链接前规范化完整路径；继续断言工件读取拒绝链接，未放松生产代码安全校验。
- 保持 `UPSTREAM.md` 记录的 21 个固定上游文件原始字节，用局部 `.gitattributes` 的 `upstream/** -text` 防止 checkout 改换行；新增来源大小/SHA-256 测试，未重算或绕过 pin。
- 新增 `scripts/global_handoff_smoke.py`，验证真实 stdio 默认/显式注册、危险操作拒绝、持久只读 Doctor 及 EOF 退出。

固定 H3U profile SHA-256 为 `156ccb3094b2fa59f148a8af54b2eaa5a9dab3e32e6893c9c29b10a19318d7f0`。空安装目录应返回 `native_runtime_unavailable`、`nativeCompiled=false`；该预期失败是门禁测试通过，不能写成原生编译成功。`profile_fingerprint_mismatch` 时先查 checkout/文件变化，不修改 pin 迁就现有安装。

## 6. 2026-12-01 集成候选验证

环境：Windows PowerShell；.NET SDK **10.0.300**，本机缺 .NET 8 runtime，以进程级 `DOTNET_ROLL_FORWARD=Major` 在 **10.0.8** runtime 执行；Python **3.11.9**。因此本轮不声称已在 .NET 8 runtime 验收。原生桥用现有 VS2022 x86 工具链，输出放在会话 scratch。

| 检查 | 本轮结果 |
|---|---|
| `dotnet build PlcMcp.slnx -c Release --nologo -m:1 -nodeReuse:false -v minimal` | 成功，0 编译错误；仍有既有 nullable/平台/analyzer 警告，不声明 warning-free |
| `dotnet test PlcMcp.slnx -c Release --no-build --no-restore --nologo -m:1 -v minimal --logger trx` | Engineering **1348 通过/5 跳过**；Server **1097 通过/2 跳过**；合计 **2445 通过、0 失败、7 跳过** |
| AutoShop Python `unittest discover` | **36 通过**，含 21 个上游文件来源字节核验 |
| InoProShop Python `unittest discover` | **60 通过**，未调用真实 ScriptEngine |
| `cmd.exe /d /c tools\AutoShopInjectBridge\build.cmd` | 成功；只构建，无注入/IDE/设备操作 |
| `py -3 scripts/global_handoff_smoke.py --output-root <本轮日志根>` | 成功；默认 37 工具/19 工程工具，显式 Keyence+汇川配置后 42 工具；只读 Doctor 失败关闭符合预期，EOF 正常退出 |
| `py -3 scripts/smoke_test.py` | 成功；原有 stdio 行为保留 |

7 个跳过用例属于 AutoShop 真实注入/模拟器链及 Keyence live script 等 opt-in 环境用例，未执行不算通过。`PLCMCP_LOCAL_SIMULATOR`、`PLCMCP_SIMULATOR_RESULT_PATH` 未启用；未设置真实模型调用配置。

本地证据在原会话 scratch 中的 `review-final-summary.json`、`review-final-*.log`、`review-final-trx`、`review-reference-*` 和原工作区 SHA-256 清单；这些不随 GitHub 同步。复核应在新电脑重新生成日志和工件，不能以不可访问的旧路径代替新证据。主线既有 2026-11-29 独立审查报告也不自动覆盖本次新增汇川集成。

## 7. 新电脑拉取、离线复测及实机验证顺序

先保护已有 clone 的本地修改。干净 clone 示例：

```powershell
git clone https://github.com/xzcnmb/PLC-AI-Assistant.git C:\work\PLC-AI-Assistant
Set-Location C:\work\PLC-AI-Assistant
git rev-parse HEAD
git status --short
dotnet --info
py -3 --version
```

已有干净 main 可 `git pull --ff-only`；不能 fast-forward 时先检查分支，不强制覆盖。原电脑 `D:\PLCmcp` 仍含用户 WIP，**不要在该目录直接 pull 期待自动得到干净交付版**；使用新 clone 或独立 worktree。

1. 准备合法的 SDK、匹配的 .NET 8 runtime、net48 targeting pack；厂商/原生工具另行按需准备。缺依赖先报告，不擅自安装或改框架。XSD 初始化：`powershell -NoProfile -ExecutionPolicy Bypass -File scripts\Initialize-PlcopenTc6Schema.ps1`，脚本只下载固定官方 Schema 并核验哈希。
2. 选择短、规范化的独立 TEMP/日志目录；只改当前进程环境。不要把 8.3 别名与真实长路径混用于 InoProShop 导出，驱动会按路径不一致拒绝；Windows 符号链接测试仍需环境权限，不能删安全断言。
3. 清除当前进程的 `PLCMCP_LOCAL_SIMULATOR`、`PLCMCP_SIMULATOR_RESULT_PATH`，设置 `PYTHONDONTWRITEBYTECODE=1`；仅缺 .NET 8 且明确复现本轮环境时用进程级 `DOTNET_ROLL_FORWARD=Major` 并记录运行时。
4. 依次 restore、Release build、完整 test/TRX，再运行上表两套 Python 单测与新旧 stdio 冒烟。初次 checkout 不能先加 `--no-restore`。Python 命令分别为 `py -3 -m unittest discover -s tools/InovanceAutoShop/tests -p 'test*.py' -v` 和对应 `tools/InoProShopReuse/tests`。
5. 先用无设备配置的内存目标核对 MCP，再按[输送机工作流](conveyor-artifact-mcp-workflow.md)核对当前主线的修订、工件 ID、完整源哈希、仿真、分页与审查包。不要使用参考分支的样例 JSON。
6. 厂商软件阶段先只读 Doctor：记录实际 exe/DLL/profile/脚本版本、位数、哈希和组件；不匹配就报告 Unsupported。汇川按[专项交接第 4–7 节](inovance-handoff.md)配置，`enableOfflineBuild=false` 起步；不要复用原电脑默认绝对路径。
7. 在操作者明确授权后，只操作全新工程副本。对同一生成程序收集 import→正向零错误→缺变量等阴性编译→save/close→全新进程 reopen/export，逐项核对工件与语义。模板工程能打开或生成 `.compile` 不代表这些门槛完成。
8. 软件模拟器和实体 PLC 验证是后续独立阶段。先核对目标型号/固件、地址和访问范围，实体阶段默认只读。写入、下载、Force、RUN/STOP、设备复位和参数变更必须另获明确授权，不能通过全局打开 opt-in 测试间接执行。

每一步失败即保留原始输出、错误码和输入/工件哈希，先判断环境门禁还是实现缺陷；不得靠修改 pin、伪造诊断、删除断言或使用默认值补齐证据。只终止本轮拥有并核验身份的进程，不结束用户既有 IDE/服务。

## 8. 下一轮实施优先级与反馈模板

优先完成一个精确厂商目标的原生闭环，再扩展其他目标：只读探针锁定版本→用 IDE 自导出 LD 校准方言→副本导入/编译/保存重开→接入现有 Job/诊断/修复/审批→单独评估模拟器与设备读数。RAG、设备模板、数值指令和 Level 2/3 按独立任务补齐，不能先宣称全架构完成。

将以下内容交给接手智能体即可定位，不需要提供生产敏感信息：

```text
提交号/分支/工作区是否有修改：
Windows、SDK、实际 Runtime、Python 版本：
厂商/CPU/固件/IDE/profile/位数/相关文件 SHA-256：
本轮授权范围：离线 / 工程副本 / 软件模拟器 / 实体只读（分别注明）
失败阶段和准确工具名/参数（脱敏）：
jobId、最终 state、success/code/message/outcomeUnknown/nativeCompiled：
最小复现步骤、期望与实际行为：
完整 stdout/stderr、退出码、TRX 或诊断/工件清单及 SHA-256：
是否改动厂商安装/模板，是否保留源副本，cleanup 结果：
```

接手者先读本文和对应模块交接，查当前源码与 Schema，做最小修复并跑相关及必要全量回归；保留用户 WIP、其他模块 worktree、原有审计和安全门禁。报告应分别列出离线生成、静态校验、IR 仿真、原厂编译、保存重开和实体证据，未验证项继续明确保留。
