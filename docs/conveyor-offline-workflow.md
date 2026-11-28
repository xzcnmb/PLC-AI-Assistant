# 输送机离线验收示例

此示例对照 `D:\技术架构方案.md` §11，使用确定性 Mock 结构化需求提供方，实际执行需求分析、规划模板、状态机 Lowering、Schema/Domain/IR 校验、SVG 预览、Level 1 仿真和报告生成。它是库级离线验收；没有调用收费模型、厂商 IDE 或物理 PLC。

对应测试为 `PlcMcp.Engineering.Tests.ConveyorWorkflowEndToEndTests`。八个主场景分别验证正常启动、正常停止、过载、启动反馈超时、未复位禁止重启、人工复位、自动/手动互斥、急停状态输入撤销普通运行命令。附加测试覆盖独立报警原因、无效复位、复位后的新计时窗口、唯一输出写入者、需求追踪、后端不支持指令拒绝及确定性回放。

## 运行与导出实际证据

普通测试默认只在内存执行，不写示例或报告文件。只有显式设置 `PLC_MCP_CONVEYOR_EVIDENCE_DIR` 后，证据测试才会在指定根目录下新建 `conveyor-<GUID>` 子目录。每个文件使用 `CreateNew` 写入，不覆盖已有文件。

在仓库根目录使用主验收流程已经构建的隔离输出：

```powershell
$env:DOTNET_ROLL_FORWARD = 'LatestMajor'
$env:PLC_MCP_CONVEYOR_EVIDENCE_DIR = Join-Path $env:TEMP ('plcmcp-conveyor-evidence-' + [Guid]::NewGuid().ToString('N'))
dotnet test tests/PlcMcp.Engineering.Tests/PlcMcp.Engineering.Tests.csproj -c Release --no-build --no-restore -m:1 '-p:DirectoryBuildPropsPath=<验收输出根>\Validation.props' --filter 'FullyQualifiedName=PlcMcp.Engineering.Tests.ConveyorWorkflowEndToEndTests.Architecture_evidence_bundle_contains_actual_eight_scenario_results_and_hash_manifest'
Remove-Item Env:\PLC_MCP_CONVEYOR_EVIDENCE_DIR
```

`Validation.props` 的配置与隔离目录层级见主验收记录；首次运行应先按该流程构建。这里的 `--no-build` 必须使用包含最新测试的程序集。

证据目录包含：

- `source-request.txt`、`analysis.json`、`plan.json`：实际请求、分析结果及 I/O/设备/状态机/联锁/报警规划结果。
- `source-project.json`、`expanded-project.json`：Lowerer 输入与包含生成内存的实际展开模型；未确认地址保持 `null`。
- `ladder-ir.json`、`structured-text.st`、`preview.svg`：同一真实管道的 LD IR、ST 和预览。
- `scenarios/`、`results/`、`reports/`：每个主场景的实际输入、原始仿真结果及 JSON/Markdown/HTML 报告。原始结果保留 Trace；格式报告省略 Trace 表格，但保留实际 Trace 哈希。
- `requirements-to-tests.json`、`static-analysis.json`、`scope.json`、`timing.json`：逐场景需求映射、规则评估状态、未编译对象和计时口径。
- `manifest.json`：每项工件的字节数、SHA-256、非原生标识、编译未运行及部分编译范围；另含实际场景结果、断言计数及 MCP 紧凑 JSON 输入长度测量。
- `manifest.sha256`：`manifest.json` 自身的 SHA-256。清单不将自身列入其工件哈希，避免循环引用。

证据 Fact 会先确认八场景全部通过，再生成清单；显式落盘后还会读取文件重新验证所有哈希。检查清单的 `scenarios[].passed`、实际断言计数、`scope` 和 `inlinePayloadLimits`，不要仅凭文件存在认定验收成功。提交到 `examples/engineering/conveyor` 的示例应来自这次真实执行，而不能手写通过结果。

## 扫描与计时口径

模板必须显式启用 `Executable=true` 和 `PowerLossPolicy="cold_start_idle"`。启动扫描先初始化 Idle 并撤销输出；后续扫描采用按钮电平语义，不宣称实现松开再按的边沿检测。自动和手动模式必须互斥，活动模式切换和手动 Jog 松开会停止；故障恢复要求实际故障清除、无运行反馈、无启动/Jog 请求，并人工复位。

超时场景使用 10ms 周期：运行命令和 TON 在 `t=10ms` 同扫描开始；`t=2000ms` 时经过 1990ms，仍运行；`t=2010ms` 时经过 2000ms，进入 Fault 并置启动超时报警。计时不会额外延后一个周期。反馈恰在截止扫描到达时，优先级较高的成功转移生效。此时钟只描述受限 Level 1 行为，不证明厂商 CPU 时间精度。

## MCP Lowering 与不可变修订

`plc_engineering_generate_ladder` 与 `plc_engineering_generate_st` 的 `payload` 是 JSON 字符串，内部必须提供 `project`，并在 `request` 和 `lowering` 中二选一。两者都提供或都缺少会被拒绝；未知字段继续严格拒绝。已有 `request` 形式保持兼容。

Lowering 内部对象示意：

```javascript
const payload = JSON.stringify({
  project: plannedProject,
  lowering: {
    machineId: "SM-ConveyorMotor",
    programId: "MAIN",
    sourceRequirementIds: plannedProject.requirements.map(r => r.id),
    variablePrefix: "control"
  }
});
// 工具参数为 { payload, persistArtifact: true }。
```

`persistArtifact=true` 要求源模型已通过 `plc_engineering_create_project` 持久化且内容完全相同。源工程保持不可变：服务将来源 ID/规范 JSON SHA-256 写入展开模型的来源元数据，按包含该来源信息的展开内容哈希派生 `<源ID前缀>-lowered-<16位哈希>` 工程修订，再将 LD/ST 存在这个修订下。相同输入的两种生成工具使用同一修订，重复请求幂等；同 ID 不同源内容仍报冲突。调用方应保留响应中的 `sourceProjectId`、`sourceProjectSha256`、`expandedProject`、`expandedProjectArtifact` 和生成物 `artifact`。

不持久化时只返回展开模型，不创建修订。两种模式都返回 `compiledMachineId`、`stateVariables` 和未编译对象列表。后续校验或仿真必须采用展开模型变量，不能用原始变量表校验生成内存。`start_job` 的 `generate_ladder` / `generate_st` 工作流复用相同处理器。

## 离线审签 ZIP

已经持久化的工件可用 `plc_engineering_get_artifacts` 查询。`plc_engineering_export` 的 `payload` 可传入以下对象序列化得到的字符串：

```javascript
const payload = JSON.stringify({
  packageKind: "offline_review_bundle",
  projectId: generated.expandedProject.projectId,
  artifactIds: [generated.artifact.artifactId]
});
```

`artifactIds` 必须显式选择该工程目录中的工件 ID；工程 JSON 源总会纳入包中。服务输出含清单和 SHA-256 的 ZIP 工件描述及清单哈希，状态保持 `reviewStatus=pending`、`approvalStatus=not_verified`、`isVendorNativePackage=false`、`vendorCompile.status=not_run`。ZIP 在服务受控工件根目录落盘，不能传入任意输出路径，也不能递归把审签 ZIP 再打包为输入。它用于离线审查，不代表审批通过或厂商可编辑工程。

## 当前边界

完整输送机生成图当前仍超过 MCP 内联输入上限；紧凑 JSON 的实际长度和 131072 字符限制在证据清单中逐项记录。库级管道及较小模型的 MCP Lowering 可以测试，但当前没有统一的需求→生成→大图按工件引用仿真→导出 Orchestrator，因此不能将本示例称为完整 MCP 端到端实现。

Lowerer 只编译显式选择的一台状态机，设备/联锁/报警描述对象仍列为未编译；模板的实际联锁、模式及报警位行为来自已生成的条件和动作。静态检查的 `NotEvaluated` 保留原状态。SVG 是预览，ST/IR、Mock、离线审签 ZIP 和 Level 1 仿真均不构成原生可编辑 LD、真实厂商编译、IDE 保存重开或真机验证证据。默认厂商 build/export 继续明确拒绝。
