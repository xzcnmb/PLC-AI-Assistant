# 技术架构实施状态

核对日期：2026-11-29。验收基线：`D:\技术架构方案.md` 1.0。
独立审查：[初次审查](antigravity-architecture-audit.md)、[反重力增量复核](antigravity-architecture-audit-followup.md)。

## 完成范围

**技术架构尚未全部完成。** 当前增量补齐受控工件读取、完整输送机 MCP 多工具链、分页 SVG、PLCopen TC6 LD XML/XSD 校验、应用编排服务、独立修复 diff 存证及外部人工审批哈希绑定。原生厂商后端、真实 IDE 编译保存重开、完整模板库和 RAG 等仍有缺口。

Experimental/Simulated 只描述实测的软件范围；Schema 通过、Mock、SVG、XML 和 Level 1 仿真均不能将厂商能力晋升为 Verified。旧轮次测试计数保留在历史验收报告中，本轮以新验收报告为准。

## 分阶段对照

| 阶段 | 已实现 | 仍缺少 |
|---|---|---|
| Phase 0 基线/架构 | 模块基线、架构与后端 ADR、开源 PoC、独立审查、隔离构建策略。 | 精确 IDE/CPU/Runtime 的原生证据。 |
| Phase 1 Domain/IR | Project、需求、变量、设备、状态机、联锁/报警；版本化 Schema、IR/引用/类型/拓扑校验、往返及拓扑测试、确定性 SVG。 | 工程层 Time/VendorSpecific 的完整映射和厂商语义。 |
| Phase 2 需求/规划 | 默认结构化 proposal、显式 opt-in OpenAI-compatible provider、Prompt 版本/大小/超时、澄清与追踪、I/O 和电机输送机模板。 | RAG、全部设备模板、生产模型质量和真实模型 API 端到端证据。 |
| Phase 3 LD/ST | Boolean/显式 TON；受限单状态机 Lowerer、常量动作与超时；可执行输送机五态、手自动互斥、报警原因锁存及人工复位；不可变派生修订。 | 气缸、扫码/视觉握手等完整模板库、更多数据/指令；未支持的状态机和计时依赖形状仍拒绝。 |
| Phase 4 厂商后端 | ILadderEngineeringBackend、精确目标、能力/诊断/哈希契约、Mock 生命周期；离线 TC6 v2.01 LD 导出及固定官方 XSD 校验。 | 真实 Worker 导入、原生可编辑 LD、0 错误和阴性编译、保存及全新进程重开。当前环境无 CODESYS，此项保持 Unsupported/not_verified。 |
| Phase 5 分析/仿真/修复 | 15 条静态规则的逐条评估状态；Level 0 零扫描；Level 1 Boolean/TON/TOF/TP/Boolean-Q-only CTU、场景/trace/报告；最多3轮修复、独立 diff 和一次性人工审批绑定。 | 部分静态规则 NotEvaluated；数值 CV、CTD/CTUD、Level 2/3；真实厂商诊断驱动的修复闭环。 |
| Phase 6 MCP/Job | Application 编排服务接入需求/规划/生成；受控工件 ID 驱动完整仿真和分页预览；项目/LD/ST/报告/SVG/XML/ZIP 持久化；六同步入口审计；Job 截止时间/取消/恢复；真实 Router 完整输送机链。 | 默认 build 未接原生后端；完整跨阶段单任务自动编排、原生工程导出和原厂编译证据仍缺。 |

## 当前完整示例

[完整输送机 MCP 工作流](conveyor-artifact-mcp-workflow.md)通过真实 Router 执行需求→规划→保存→LD/ST Lowering→完整工件八场景测试及 Level 0→65网络七页 SVG→PLCopen LD XML→离线审查 ZIP。每次引用核对同一持久化修订、完整程序 SHA-256 和完整模型验证，ZIP 中逐项核对清单与文件哈希。结构化 proposal 不调用外部模型。

原有[库级输送机示例](conveyor-offline-workflow.md)与 `examples/engineering/conveyor/` 继续保留。MCP 示例是一组多工具调用，客户端或宿主传递修订/工件 ID；不能描述为单次工具完成全部阶段。

## 关键边界与预算

- 内联输入仍为验证/预览 65536 字符、工作流 131072 字符。引用不接受路径或跨项目回退，完整存储字节经大小、链接和 SHA-256 校验后读取；变量只来自被引用工程。Job 在入队及执行重放时校验项目归属。
- 引用预览先验证完整程序，再按网络分页（默认10、最多20）；显式页面宽度512..8192、默认4096。完整来源哈希、几何省略和文本缩短分别披露。页面哈希不替代源程序哈希。
- 仿真保留扫描/trace/事件上限；增加全程序总节点20000、节点×扫描10000000、总扫描工作量20000000、trace存储值1000000预算，执行前超限拒绝且scanCount=0。
- Lowerer 只编译选定状态机；其他设备、联锁、报警对象继续列为未编译。TON为1..3600000ms，每扫描调用；初态计时与未支持依赖/回跳明确拒绝。cold_start_idle 是当前可执行模板策略。
- 受控 PLCopen 导出支持Boolean/TON子集，100网络、总节点2048等独立预算。官方 XSD 由[初始化脚本](plcopen-schema-setup.md)获取并双哈希核对后在本机构建嵌入；Git不附该文件，缺失时明确 E_PLCOPEN_SCHEMA_MISSING，不跳过正向测试冒充成功。
- [修复 diff 工件](engineering-repair-diff-artifacts.md)区分稳定受审内容摘要和完整记录身份。Applied/ValidationPassed 不进入审批摘要。持久项目摘要以 snapshot.Artifact.Sha256 为准，不能与缩进内存JSON哈希互换。
- [审批绑定](engineering-repair-approval-binding.md)绑定实际源、候选、diff、精确目标、轮次与有效期，复用外部人工验证器及一次性消费；未配置时关闭该路径。它不授权下载、Force或RUN/STOP，不构成原生已验证证据。
- 六同步入口记录前后审计和有界输入/输出哈希，不记录正文。后置日志失败不会回滚已经发布的同步文件。Job独立Commit Gate拒绝超时/取消后的迟到发布，最终完成再次检查deadline。
- Level 0 保留 NotEvaluated；Level 1 仅模拟已支持的IR。ZIP审签保持pending/not_verified；报告附件不能自动证明需求覆盖、当前源码或人工批准。LLM的HTTP替身不代表生产模型验收。

## 本轮验收

本轮完整隔离 bin/obj 的 Release 非增量构建为0错误、45警告；Engineering 1038通过/5跳过，Server 1057通过/2跳过，合计2095通过、0失败、7跳过。独立 publish 与真实 MCP initialize/只读烟测通过；[独立架构审查](antigravity-final-review-2026-11-29.md)确认本增量0个P0/P1阻塞。详见[2026-11-29验收记录](engineering-increment-verification-2026-11-29.md)。未覆盖已运行Server输出，未终止他人服务。

## 后续实施顺序

1. 在具备CODESYS及目标设备描述的Windows机执行只读探针，锁定精确Profile/CPU/IDE/Runtime；用IDE导出含TON、并联、变量和注释的LD样本校准方言。
2. 在授权模板副本中接入受控 import_xml→build→save→close→新进程open/export。保留正向0错误、缺变量阴性错误、日志和SHA-256；达到全部门槛后才晋升对应目标能力。
3. 将真实编译接入现有Job/诊断/最多3轮修复及审批链，并补Level 2/3验证；设备环境缺失必须报告未验证或跳过。
4. 继续按独立模板增加气缸、扫码及视觉握手，扩充Time/数值语义、静态规则和有来源/版本的RAG；不得用模板覆盖或Mock计数替代实际能力。
