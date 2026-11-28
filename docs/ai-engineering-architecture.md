# AI Engineering Architecture

对照版本：`D:\技术架构方案.md` 1.0（2026-11-28）。本文描述当前仓库真实边界；“计划”项不代表已经实现。

## 分层

```text
MCP client
  -> PlcMcp.Server / McpToolRouter
  -> structured engineering workflow handlers
  -> PlcMcp.Engineering
       Domain + Requirements + Planning + Generation
       Ladder IR + Validator + SVG Renderer
       Testing/Simulation (Level 1)
       existing Workers / Workspace / Runtime JobStateMachine
  -> vendor worker or external tool (only when explicitly configured)
```

`PlcMcp.Contracts` 保存 PLC、能力、审计和既有 Job 契约。`PlcMcp.Runtime` 的 `FileJobStateMachine` 提供既有运行时任务状态和崩溃恢复。`PlcMcp.Server` 另有持久化工程 Job 状态存储，但其 MCP 启动、查询、合作式取消和审计接线仍在实施中；业务语义留在 Engineering 层。

## 当前实现

- `Domain/EngineeringDomainModels.cs`：可序列化的工程、需求、变量、设备、状态机、联锁和报警模型，以及跨引用校验。
- `Requirements/RequirementAnalysis.cs`：结构化 Provider 边界、确定性归一化、澄清问题和需求追踪。当前 MCP 入口使用内联结构化 proposal，不调用外部 LLM。
- `Planning/**`：显式 I/O 建议、确认地址冲突检查和 conveyor/motor 模板。未确认地址保持为空。
- `Generation/DeterministicLogicGenerator.cs`：受限 Boolean 表达式生成 Ladder IR 和 IEC ST 子集；包含稳定排序、预算、需求追踪和 IR 校验。
- `Ladder/LadderIr.cs`：版本化 Ladder IR、端口/连接模型、变量类型和拓扑诊断。
- `Ladder/Rendering/LadderSvgRenderer.cs`：预算受限、确定性 SVG 预览。输出明确为 preview-only，不是厂商工程。
- `Testing/Simulation/**`：Level 1 布尔扫描解释器、限定 TON 和 Boolean-Q-only CTU、场景、断言、trace 和 SHA-256 回放证据。TOF/TP、CTD/CTUD、数值 CV 接线、边沿触点和厂商指令拒绝执行。
- `Mcp/EngineeringWorkflowMcpHandlers.cs`：`create_project`、需求分析、问题、IO、逻辑、LD、ST、Level 1 测试、比较、内联产物哈希入口；项目草稿、显式请求的生成器输出、报告和原始仿真结果可持久化；build/export 在无后端时 fail closed。

## 数据和安全边界

所有新增工作流都接收有界 JSON 字符串，拒绝未知字段、非法 JSON、超长 payload 和未声明变量。物理地址、CPU、IDE 版本和 vendor mapping 不由生成器推测。工程输出不会覆盖原始工程。安全相关需求必须人工审核；普通逻辑中的急停输入不等于安全回路。

## 尚未实现

- SVG 预览产物持久化与完整工程生成 Job 编排（项目草稿、显式请求的 Ladder/ST、Level 1 报告和原始仿真结果已可持久化；新工程 Job 尚待 MCP 接线）。
- 真实 LLM Provider、Prompt 版本管理、RAG 知识库和需求到测试报告的完整 E2E。
- 确定性模板库的完整设备覆盖，以及所有 LD/ST 语法。
- 已验证的 Ladder IR 到 Keyence/Inovance/CODESYS/Siemens 原生工程后端。
- 厂商 IDE 导入、真实编译、诊断修复、保存重开和硬件证据。
- Level 2/3 仿真、PNG/交互式 UI、分页渲染。

这些能力在 MCP 中返回 `Planned` 或 `Unsupported`，不会以 SVG、ST 或开源工具 PoC 冒充厂商编译成功。
