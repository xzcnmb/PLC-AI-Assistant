# Vendor Engineering Capability Matrix

核对日期：2026-11-29。验收基线与完整缺口见 [architecture-implementation-status.md](architecture-implementation-status.md)。

Implemented 表示列出的仓库切片已有代码/测试；Experimental/Simulated 是离线证据；Unsupported 是入口明确拒绝；Blocked 表示尚缺环境实证。它们都不自动等同于 Verified。

| 目标/模块 | 现有能力和证据 | 状态与限制 |
|---|---|---|
| 通用 Engineering Domain / JSON Schema | Project/领域校验、嵌入式 Draft 2020-12 Schema、Project/Ladder/LLM 提案运行时校验。 | Implemented；Time/VendorSpecific 工程类型仍缺。 |
| 需求分析与控制规划 | 结构化 proposal 默认；显式开启的 OpenAI-compatible HTTP Provider、版本化 Prompt、澄清、追踪、I/O/设备模板。 | Experimental；HTTP 替身测试不等于真实模型质量验收。 |
| Ladder IR / SVG | 序列化、连接/端口/类型校验、确定性预算布局、SVG 显式持久化。 | Implemented / Preview；不代表厂商节点语义。 |
| Boolean/TON LD/ST 生成 | 确定性梯级、每扫描调用的显式 TON、稳定 ID/文本/追踪、生成物可保存。 | Experimental；TON 为 1..3600000ms，其他 FB/厂商指令仍受限。 |
| 单状态机 Lowerer / 输送机 | 布尔条件、常量状态及转移动作、one-hot、受限 TimeoutMs、cold_start_idle；输送机八场景/九断言，MCP 可选 lowering 与独立持久化修订。 | Experimental；拒绝定时初态/依赖链/直接回跳等形状；不自动编译外部对象；真实 MCP 多工具链已通过工件引用覆盖完整输送机；单任务全流程编排仍缺。 |
| Level 0 / 静态分析 | Schema + Domain + IR + 15 条规则评估状态，零扫描，可保存结果。 | Experimental；NotEvaluated 规则明确列出，不能算全部分析通过。 |
| Level 1 仿真 | Boolean 触点/线圈/分支、TON/TOF/TP、严格 Boolean-Q-only CTU、场景/断言/trace/哈希。 | Simulated；数值 CV、CTD/CTUD、厂商 CPU 行为不支持。 |
| 报告与 Artifact Store | 项目 JSON、Ladder/ST、JSON/Markdown/HTML 报告、原始结果、SVG 和离线审查 ZIP；项目冲突/内容寻址/哈希与同步审计。 | Experimental；ZIP 审签 pending/not_verified，包内报告不自动证明源码/需求覆盖绑定，原生导出仍 Unsupported。 |
| 受控工件输入/分页 | 同项目完整字节/SHA校验；run_tests完整程序；SVG验证后分页；跨网络执行/trace总预算。 | Experimental；保留客户端大小预算和执行边界。 |
| PLCopen LD XML | 固定官方TC6 v2.01 XSD；Boolean/TON受限导出、XML/XSD哈希及MCP工件持久化。 | Experimental；初始化Schema后可用，未执行厂商导入/编译/重开，不是原生Verified。 |
| 工程异步 Job | start/status/cancel、进度/响应持久化/重启恢复、默认 120s 且最多 600s、TimedOut、源/结果哈希、Level 0/1 透传。 | Experimental；现有 MCP 工作种类为 run_tests/generate_ladder/generate_st。 |
| BuildRepairAgent / Job 适配器 | 注入式构建/修复/静态分析、最多 3 轮、语义修复审批、诊断与有界 diff；MockBackend 经真实持久化 Executor 完成生命周期与响应哈希验证。 | Experimental/Simulated；独立 diff 工件与每轮外部人工签名哈希绑定已接入宿主工作流；没有真实厂商编译证据，默认 build 工具仍 Unsupported。 |
| ILadderEngineeringBackend / Mock | 精确 vendor/productLine/CPU/IDE/runtime、支持节点清单、生成/构建/保存/重开/导出契约、统一诊断与 SHA-256。 | Mock 为 Simulated，内存 JSON/未落盘/非原生/不执行 vendor compile；真实实现未接线。 |
| 工程能力矩阵 MCP | 返回静态仓库证据与目标身份完整度。 | Experimental；不探测本机 IDE，不证明 CPU 兼容。 |
| Keyence KV STUDIO | 既有 Worker/脚本工程辅助链。 | Experimental；新 Ladder 原生后端未验证。 |
| Inovance AutoShop | 既有版本锁定 Worker 和本地工程辅助能力。 | Experimental；MAIN.LD 编译/保存重开实证尚缺，不能替代新 IR 后端。 |
| CODESYS | ScriptEngine Worker 可复用，首选原生 LD 验证路线。 | Planned/Blocked；尚无当前精确目标导入/0 错误编译/保存/全新进程重开证据。 |
| Siemens SMART/TIA | 既有 SMART Worker。 | Planned；不能混同 TIA Openness；新 LD 后端未实现。 |
| OIP / Beremiz / OpenPLC PoC | 既有开源集成 PoC 报告。 | Experimental/Simulated/Blocked，按报告区分；不是原厂编译或真机验证。 |

当前没有任何新工程目标满足原文的“原生可编辑 LD + 真实 IDE 零错误及阴性用例 + 保存 + 新进程重开 + 哈希归档”完整 Verified 条件。
