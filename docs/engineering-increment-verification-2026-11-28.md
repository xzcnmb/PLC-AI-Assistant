# 工程增量验收记录（2026-11-28）

基线：`D:\技术架构方案.md`；独立审查见 [反重力增量报告](antigravity-architecture-audit-followup.md)。这是软件切片验收，不代表整份架构任务已经完成。

## 本轮结果

| 验证 | 结果 |
|---|---|
| 整仓 Release 非增量构建 | 0 错误，46 警告 |
| Engineering 全量 | 837 通过，5 跳过，0 失败（共 842） |
| Server/Runtime/Adapter/MCP 全量 | 704 通过，2 跳过，0 失败（共 706） |
| 合计 | **1541 通过，7 跳过，0 失败** |
| 工程增量组合定向 | 97/97 |
| MCP/Level 0/LLM/Job/BuildRepair 定向 | 52/52 |
| 能力清单文字同步后重新构建、MCP 定向及 Server 全量 | 定向 52/52；Server 704 通过/2 跳过/0 失败 |
| git diff --check | 通过 |

7 个跳过项为需要显式开启的 AutoShop/Keyence 真实环境或模拟器集成用例，未当作成功。没有在本轮连接现场 PLC、下载、Force、切换 RUN/STOP 或调用收费模型 API。46 个既有告警包含平台分析、可空性和旧测试分析告警；本轮新增核心文件没有新增编译告警。

## 验收覆盖

- 旧 MCP 的版本号、必填、未知字段、空项响应与新 Schema 强制约束并存；遗漏 node.kind 不会因模型默认值而被接受。
- LLM 提案可省略默认空集合，显式错误类型、未知字段与非法枚举继续拒绝。
- Level 0 无 scenario / 无扫描，包含 Schema 和逐条静态规则状态；无法证明的规则保持 NotEvaluated。
- 单状态机初始化、快照、优先级、单扫描一次转移、动作顺序/恢复、未编译外部对象清单、ST 初值与仿真 seed 边界。
- Backend Mock 的精确目标、未知节点/非法结构拒绝、生成/构建/保存/重开/导出、取消与模拟证据。
- BuildRepairWorkflow 在真实持久化 Executor 中执行 Mock 后端，覆盖成功响应/哈希/重启、静态失败阻止构建、语义修复审批/拒绝/独立副本和取消。
- Job 持久截止时间/源与结果哈希；超时/取消保持终态；迟到响应丢弃；最终工件 Move 在 Job 提交门禁内复查并在超期时回滚；最终 CompleteJob 再查截止时间。

BuildRepair 的 diff 当前包含在持久化 Job 响应中，尚无独立 diff 工件或 ApprovalBindingVerifier 集成。默认 MCP build/export 仍 Unsupported，不能将模拟 Job 视为厂商原生闭环。

## 可复现执行

运行时：`DOTNET_ROLL_FORWARD=LatestMajor`（目标 net8.0）。

在临时镜像根放置 profiles/、schemas/，使用以下 MSBuild props 保持测试相对目录布局：

```xml
<Project>
  <PropertyGroup>
    <BaseOutputPath>$(MSBuildThisFileDirectory)tests\$(MSBuildProjectName)\bin\</BaseOutputPath>
  </PropertyGroup>
</Project>
```

```powershell
dotnet build PlcMcp.slnx -c Release --no-incremental -m:1 "-p:DirectoryBuildPropsPath=<镜像根>\Validation.props"
dotnet test PlcMcp.slnx -c Release --no-build --no-restore -m:1 "-p:DirectoryBuildPropsPath=<镜像根>\Validation.props" --logger trx --results-directory "<镜像根>\results"
```

本轮原始日志/TRX 目录：`C:\Users\18735\AppData\Local\Temp\plcmcp-review-wave1-711e6ee60f354765a3f36d1b0034d7a8`。隔离输出没有覆盖运行中的 Server bin/Release 文件。

## 最终源码 SHA-256

下表为能力文字同步后验收对应的源码。完整回归后仅调整了能力清单说明，已重新构建，并再次通过 MCP 52 项定向与 Server 全量 704 项测试。

| 文件 | SHA-256 |
|---|---|
| [EngineeringWorkflowJobStore.cs](../src/PlcMcp.Server/Governance/EngineeringWorkflowJobStore.cs) | `0d8d6e6de5f1ce7aaa581ea2633ecddca20db62a81fbdd885dd5ac9b72217eca` |
| [EngineeringWorkflowJobExecutor.cs](../src/PlcMcp.Server/Governance/EngineeringWorkflowJobExecutor.cs) | `7298efef16bbf511a1d10ac3b9886e9c5a9b99e987a6b0ad56143b6c96601b6d` |
| [EngineeringProjectArtifactStore.cs](../src/PlcMcp.Server/Governance/EngineeringProjectArtifactStore.cs) | `059cdb111d4c6d281bfa479eb7800b0068d39ae50922633f1a28f8fe3c2e3808` |
| [EngineeringBuildRepairWorkflow.cs](../src/PlcMcp.Server/Governance/EngineeringBuildRepairWorkflow.cs) | `8f71a9a3cd82bd0bf745e0e9b59faa015a9147aec42b3d6d57af36b7c81e4569` |
| [EngineeringMcpHandlers.cs](../src/PlcMcp.Server/Mcp/EngineeringMcpHandlers.cs) | `82613c7acfab855f1092f8c9fea822f662591a1fa12ba3c54dfcee2b87f40c7e` |
| [EngineeringWorkflowMcpHandlers.cs](../src/PlcMcp.Server/Mcp/EngineeringWorkflowMcpHandlers.cs) | `15ca550bad6c67a97210aed10e31edd602ca0b9fbe3d72018a92cd7f2a40da1c` |
| [EngineeringWorkflowJobMcpHandlers.cs](../src/PlcMcp.Server/Mcp/EngineeringWorkflowJobMcpHandlers.cs) | `1188daedc4af5ebff8f9ba21c0eb6bfc124e4a33731c285b45edc0f7f460c4f7` |
| [StateMachineLowerer.cs](../src/PlcMcp.Engineering/Generation/StateMachineLowerer.cs) | `e07c9976319c220a0ba1380918412fa7f34a1b168d5899d3b954fe66dfdc3ffb` |
| [EngineeringJsonSchemaValidator.cs](../src/PlcMcp.Engineering/Domain/EngineeringJsonSchemaValidator.cs) | `dc8e9ffd6d76b21de995e001802fc0d63e142551dbd3ad702d7a1356056cf2eb` |
| [EngineeringStaticAnalyzer.cs](../src/PlcMcp.Engineering/Analyzers/EngineeringStaticAnalyzer.cs) | `5682afbfc07dc057cb3ec872d8026d3645cfb28943e1ff956d673d0ef2da745c` |
| [ILadderEngineeringBackend.cs](../src/PlcMcp.Engineering/Vendors/Abstractions/ILadderEngineeringBackend.cs) | `4af5958dcf5d5ea22674cbe1aad4a0e789a510b17d689d0a629da5a4dbb6fb00` |
| [MockLadderEngineeringBackend.cs](../src/PlcMcp.Engineering/Vendors/Abstractions/MockLadderEngineeringBackend.cs) | `ea704bc5fb327f300ea18773f08b62b83c1d35008b0a6e90b88b1f8dae63ca0e` |

## 未完成主项

完整 Conveyor timer Lowering / 八场景 / 九条断言；同步写工件审计、修复审批绑定与离线审签包；PLCopen LD 导出和真实 CODESYS/厂商 Worker 生命周期验证；工程 Time/VendorSpecific 类型与部分静态规则。具体实施顺序见反重力报告与 [实施状态](architecture-implementation-status.md)。
