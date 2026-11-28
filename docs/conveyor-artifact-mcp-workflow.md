# 通过工件引用执行完整输送机 MCP 工作流

该工作流通过真实 MCP Router 依次执行结构化需求分析、可执行模板规划、源工程保存、状态机 Lowering、完整 LD 工件仿真、Level 0 校验、分页 SVG 预览、PLCopen LD XML 及离线审签 ZIP 导出。测试入口是 `PlcMcp.Tests.ConveyorArtifactWorkflowMcpTests.Structured_requirements_to_full_artifact_simulation_paged_preview_and_review_zip_preserve_evidence`。

成功的控制图全部来自需求→规划→Lowering，测试不拼接最终 IR。需求分析显式使用 `analysisMode="structured"` 和确定性提案，因此不调用收费 LLM。这里验证的是离线工程工具链；厂商编译状态始终为 `not_run`，审签状态仍是待审查。

## 顺序与工程身份

1. `plc_engineering_analyze_requirements` 的 `payload` 包含 `request`、结构化 `proposal`、`analysisMode:"structured"`。保存规范化的八项需求及来源哈希链接，检查 CPU/IDE 和物理地址未被猜测。
2. `plc_engineering_generate_logic` 接收 `ControlProjectPlanRequest`，传入规范化需求与 `ConveyorMotorTemplateOptions`：`Executable=true`、`PowerLossPolicy="cold_start_idle"`、启用自动/手动、过载、急停普通状态输入和故障指示输出。
3. 将规划响应 `project` 原样提交给 `plc_engineering_create_project`；保留其 `projectSha256`。
4. `plc_engineering_generate_ladder` / `plc_engineering_generate_st` 的 `payload` 包含源 `project` 和 `lowering`，并设置顶层 `persistArtifact:true`。`request` 与 `lowering` 必须二选一，未知字段继续拒绝。
5. 两种生成工具得到同一个不可变展开修订 `expandedProject.projectId`。源 ID 和源哈希在响应及修订元数据中保留，源模型不被替换。保留 LD 的 `artifact.artifactId`、`artifact.sha256` 和展开模型 `expandedProjectArtifact.sha256`。

后续引用必须使用展开修订 ID，不能使用原始源 ID 配合修订目录中的工件。Lowering 的状态内存已经属于展开模型；工件仿真从服务端读取该模型变量，不允许调用方传入另一份变量表覆盖它。

## 工件引用仿真与校验

`plc_engineering_run_tests` 的顶层参数仍保留 `level`、报告及持久化选项。`payload` 是以下对象序列化后的 JSON 字符串：

```javascript
const payload = JSON.stringify({
  projectId: revisionId,
  programArtifactId: ladderArtifactId,
  scenario,
  testedRequirementIds: ["REQ-004"]
});
const args = {
  payload,
  level: 1,
  reportFormat: "json",
  persistResult: true,
  persistReport: true
};
```

引用形式与内联 `program` / `project` / `variables` 字段互斥。服务读取并核对本工程目录内的完整 LD 工件以及对应展开工程，验证 Schema、领域引用、IR/变量和静态规则后执行仿真；展开内容不再重新受请求字符串的 131072 字符限制。请求本身仍有原大小上限，工件仍受存储及执行预算约束。

响应 `source` 返回 `kind:"artifact_reference"`、修订 `projectId`、`programArtifactId`、`projectSha256`、`programArtifactSha256`、`validatedScope:"complete_program"` 和 `isVendorNative:false`。测试将它们与实际持久化描述逐项匹配，并要求仿真 `result.programHash` 等于完整 LD 工件 SHA-256。

八个主场景分别验证启动、停止、过载、启动反馈超时、未复位禁止重启、合法/非法人工复位、模式互斥、急停状态输入撤销运行命令。每个场景仅关联其实际验证的一项需求，八项合起来覆盖全部需求；过载和启动超时报警位单独断言。周期为 10ms，Trace 每 50ms 采样以保留默认报告预算；断言仍在其指定扫描边界执行。超时用例固定 `t=10ms` 启动并开始计时，`t=2000ms` 尚未到期，`t=2010ms` 进入 Fault，没有多放宽一周期。

Level 0 使用同样引用，无需 `scenario`，顶层设置 `level:0,persistResult:true`，`testedRequirementIds` 传入实际执行过场景的八项需求 ID。响应应为 `validated`、`scanCount=0`，未能评估的静态规则仍明确标记，不能将结构校验当作行为证明。

## 完整程序的分页预览

`plc_engineering_render_ladder` 接收：

```javascript
const args = {
  schema: "ladder",
  payload: JSON.stringify({
    projectId: revisionId,
    programArtifactId: ladderArtifactId,
    networkOffset: 0,
    networkLimit: 10,
    viewportWidth: 8192
  }),
  persistPreview: true
};
```

`networkOffset` 为从零开始的网络偏移，默认每页 10 个，单页上限 20。`viewportWidth` 是显式可选的单页宽度预算，默认 4096，接受 512..8192，硬上限 8192；本输送机复杂梯级显式使用 8192，其他节点、网络、高度和输出预算继续生效。引用工程 ID 同时确定预览存储归属。服务先验证完整程序，然后在 IR 原顺序上切片绘制；每页 `source` 保留完整程序的来源哈希，不能把页面切片的哈希冒充完整程序哈希。

`page` 包含 `totalNetworks`、`offset`、`count`、`hasMore`、`sourceArtifactSha256`；`svgPreview.networkIds` 列出本页网络 ID，`isComplete` 表示没有几何省略。`isTruncated` 和 `textTruncated` 另行披露标签等文本缩短，文本缩短不会被解释为节点或网络缺失，原文字段保留在 SVG `title` 中。逐页读取直至 `hasMore=false`，检查页 ID 与源程序顺序一致、无重复、无遗漏。当前输送机样例的 65 个网络以 10 个一页形成七页；测试解析实际 SVG 的 `data-network-id`、`data-node-id`，逐网络核对所有节点，无 `data-omitted-node-count` 非零项，并检查操作数完整保留在各节点 `title` 中。

## 导出与逐项哈希核对

初始化[官方 Schema](plcopen-schema-setup.md)后，先调用 `plc_engineering_export`，payload 为 `{ "packageKind":"plcopen_ld_xml", "projectId":revisionId, "programArtifactId":ladderArtifactId }`。核对 schemaValidated、XML/XSD 哈希、非原生标志及导入/编译 not_run；测试还检查真实 TC6 LD 中的触点、线圈和 TON。

所有仿真原始结果、JSON 报告、页面 SVG 和 PLCopen LD XML 都由上述工具显式持久化。用 `plc_engineering_get_artifacts` 查询修订目录并选取实际产生的工件 ID，然后调用：

```javascript
const args = {
  payload: JSON.stringify({
    packageKind: "offline_review_bundle",
    projectId: revisionId,
    artifactIds: selectedArtifactIds
  })
};
```

展开工程 JSON 会自动作为必需源加入 ZIP。返回 ZIP 工件 SHA-256 和 `manifestSha256`。集成测试读取实际服务工件目录中的 ZIP，核对 ZIP 字节哈希、清单哈希、每个非压缩条目的字节数和 SHA-256，再检查 ZIP 工程中的来源源 ID/哈希、未确认地址、Level 0/1 实测结果与需求追踪。审签清单对需求测试覆盖保留 `not_verified`，调用方仍需审查，不能把已附报告解释为审批通过。

## 运行与边界

在仓库根目录使用包含本次代码的集中隔离构建运行：

```powershell
$env:DOTNET_ROLL_FORWARD = 'LatestMajor'
dotnet test tests/PlcMcp.Tests/PlcMcp.Tests.csproj -c Release --no-build --no-restore -m:1 '-p:DirectoryBuildPropsPath=<集中验收根>\Validation.props' --filter 'FullyQualifiedName~ConveyorArtifactWorkflowMcpTests'
```

此入口是多次工具调用组成的自动集成测试。当前仍没有一个统一工具完成全部需求→规划→生成→仿真→导出编排；宿主或客户端需要按顺序传递源工程、修订和工件 ID。工件引用和分页解决的是完整 LD 超过内联输入预算及单次预览网络预算的问题，没有关闭预算。

模板中的实际布尔条件和动作实现所验证的普通控制行为，Lowerer 仍仅编译选定的一台状态机，并显式列出描述性设备/联锁/报警等未单独编译对象。SVG 是预览，ST/IR 和 Level 1 结果不是原生可编辑 LD、厂商编译、IDE 保存重开或真机验证证据。ZIP 保持 `isVendorNativePackage=false`、`vendorCompile.status=not_run`、`reviewStatus=pending`、`approvalStatus=not_verified`。急停输入只参与普通命令撤销，不构成安全回路实现。
