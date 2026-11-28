# 修复 Diff 的独立存证工件

`EngineeringProjectArtifactStore.SaveRepairDiffEvidence(project, target, diff)` 将一轮 `BuildRepairDiff` 保存为独立、不可变的 JSON 证据。它不执行修复、不调用厂商 IDE，也不签发或验证人工审批。`Applied=true` 只保留调用方提供的记录状态，输出仍明确为 `approvalStatus="not_verified"`、`reviewStatus="pending"`、`authorizationEffect="none"`、非原生工件和 `vendorCompile.status="not_run"`。

## 内容与哈希口径

工件类型为 `repair-diff-json`，ID 为 `repair-diff-<SHA-256>`，受控路径为对应工程的 `artifacts/repair-diff-<SHA-256>.json`，单项上限 `MaxDiffArtifactBytes=1048576` UTF-8 字节。ID 的哈希覆盖完整证据 JSON 的最终字节，与审批所绑定的 Diff 哈希是两个不同口径。

证据包含：

- `schemaVersion`、工程 ID、原始 `diff` 对象。
- `sourceProjectSha256`：一次真实 `ReadProjectSnapshot` 返回的工件哈希，覆盖实际已保存源文件字节。调用方传入的工程经存储层同样的规范序列化后必须与该文件完全相同；同 ID 不同内容拒绝保存。
- `beforeProgramSha256` / `afterProgramSha256`：严格解析、校验后的 `LadderProgram` 通过统一 `EngineeringRepairHashing.ComputeProgramSha256` 计算，覆盖 `EngineeringJson.Serialize(program)` 的 UTF-8 字节。它们描述规范模型，不是原始 JSON 字符串的字节哈希。
- `diffSha256`：直接调用审批模块同一 `EngineeringRepairHashing.ComputeDiffSha256`；覆盖 `EngineeringJson.Serialize` 的固定投影 `scheme="engineering-repair-diff-v1"`、`repairRound`、`summary`、`isSemanticChange`、`beforeJson`、`afterJson`、`diffText`、`approvalRequired`。不含 `Applied`、`ValidationPassed`。原始 JSON 的空白改变可能保持程序哈希不变，但会改变受审 Diff 哈希。
- `diffRecordSha256`：`EngineeringRepairHashing.ComputeDiffRecordSha256`，使用 `engineering-repair-diff-record-v1`，包含稳定的 `diffSha256` 与 `Applied`、`ValidationPassed`。它区分生命周期记录，不能写入审批绑定。
- 精确 `target`、统一 `EngineeringRepairTargetFingerprint` 的 `targetCanonical` 和 `targetSha256`。厂商、产品线、CPU、IDE 名称和版本及明确提供或缺省的 Runtime 都参与目标标识；不从品牌推断支持能力。
- `hashScopes`、`stateDisclosure` 及编译、原生、审查/审批状态，供审阅者理解每个摘要的准确范围。

审批时的候选通常为 `Applied=false`，后续最终记录可能为 `Applied=true`；同一受审内容的 `diffSha256` 保持不变，而 `diffRecordSha256` 和完整存证工件 ID 改变，因此批准后不会因状态翻转使审批自毁。轮次、摘要、语义标记、before/after JSON、Diff文本或审批需求标记改变仍产生新的受审摘要。记录哈希、工件文件哈希或 `Applied` 状态不能冒充审批证据。

持久化工作流的项目摘要必须采用实际 `ReadProjectSnapshot.Artifact.Sha256`。它覆盖存储层键排序、紧凑输出的真实字节，不等于 `EngineeringJson.Serialize(project)` 的缩进内存 JSON 摘要。审批前后均纯读取并比对源项目，不调用 `SaveProject`，源文件删除后不会自动重建；冲突或缺失分别保留 `E_PROJECT_CONFLICT` / `E_PROJECT_NOT_FOUND`。

工作流响应的 `sourceProgramSha256` 与兼容性明确别名 `initialSourceProgramSha256` 指最初请求程序；每轮审批事实的 `SourceProgramSha256` 指该轮 `diff.BeforeJson` 的程序。第二轮开始，它通常是上一轮候选，与初始程序摘要不能直接互比。

## 拒绝条件与提交

保存前检查轮次只能为 1..3、输入文本/Unicode 和最终序列化预算、源工程身份、精确目标与源中已确认身份的一致性。before/after 两份快照都必须通过 Ladder JSON Schema、严格字段反序列化及基于真实源变量表的 IR 结构校验；非法 JSON、未知字段、未知变量或不完整结构不会作为有效修复证据发布。文本不会静默截断。

最终文件只在同一个 `_reportSync` 锁和现有单工程工件数量预算内发布；写入临时文件后 flush，再调用共享 `CommitNewFile`，因此受 `BeginCommitScope` 的 Job 取消/截止时间 Gate 约束。失败会清理临时文件；Gate 在跨截止时间的重命名后仍可回滚新文件。相同完整记录重复保存是幂等的，重启后也重新读取并核验既有内容地址；已存在但哈希不符的文件明确拒绝，不能覆盖修复。

源文件和已存在工件使用受控文件读取，路径及其祖先的符号链接/reparse point 明确拒绝。发布前也检查目标及临时文件路径。与其他受控目录操作一样，宿主仍需限制外部并发目录替换；这里不宣称通用 .NET 路径检查能消除敌对文件系统的全部竞争窗口。

共享 catalog、工件读取和离线审签包导出通过 `repair-diff-json` 类型接线后，可将这些独立记录与项目、LD/ST 和测试报告一起审阅。导出不会把未验证审批状态升级为已批准；没有 Diff 或审批证据时也不能补造成功记录。

对应定向测试为 `EngineeringRepairDiffArtifactStoreTests`，覆盖实际源/程序/目标/Diff 哈希、并发幂等、生命周期记录差异、轮次、Schema/变量、字节与 Unicode 预算、源冲突、目标 Runtime 区分、取消/重命名后回滚、内容篡改、符号链接和总工件预算。测试通过与否以集中验收输出为准。
