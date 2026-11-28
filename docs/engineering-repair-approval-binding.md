# 修复审批哈希绑定（EngineeringRepairApprovalBinding）

模块位置：`src/PlcMcp.Server/Governance/EngineeringRepairApprovalBinding.cs`
测试位置：`tests/PlcMcp.Tests/EngineeringRepairApprovalBindingTests.cs`

状态：`Experimental`。本模块是纯离线计算，不开启 socket、不启动进程、不读写文件、不连接 PLC。它只解决一件事：把工程师的一次人工审批，密码学地绑定到"她被审签的那一份修复"上。

## 1. 它解决什么问题

`BuildRepairAgent` 的语义修复审批入口是一个返回 `bool` 的委托：

```csharp
Func<BuildRepairProposal, BuildRepairDiff, CancellationToken, Task<bool>>? approve
```

这个 `bool` 只能说明"调用方声称已批准"，不能说明"某位工程师批准了眼前这份候选程序"。修复审批哈希绑定把审批收紧为：审批必须绑定到一个内容寻址摘要，任何一份输入变化都会让摘要变化，从而让审批失效。

```text
EngineeringRepairApprovalBinding（不可变、构造即校验）
  projectId
  target            → EngineeringRepairTargetFingerprint（vendor/productLine/cpuModel/ideName/ideVersion/runtimeVersion）
  sourceProjectSha256
  sourceProgramSha256
  candidateProgramSha256
  diffSha256
  repairRound / maxRepairRounds（硬上限 3）
  approvalId / reviewer / issuedAt / expiresAt
        │
        ├── CanonicalPayload（长度前缀规范化文本）
        └── BindingSha256（SHA-256，小写十六进制）
                    │
                    └──→ 写入现有 ApprovalBinding.ProjectHash
```

签名链路复用 `PlcMcp.Runtime.Governance.ApprovalBindingVerifier` 现有机制：该 Verifier 的 `ComputeCanonicalBindingPayload` 已经把 `ProjectHash` 纳入被签名文本，因此一次外部人工签名就间接覆盖了整份修复绑定。`target_serial` 与 `nonce` 同样在被签名文本内，模块用 `target_serial` 承载目标指纹摘要，实现目标的二次密码学承诺。

## 2. 公开 API

| 类型 | 作用 |
|---|---|
| `EngineeringRepairCanonical` | 规范化工具。每个字段写成 `name(u8=&lt;UTF-8字节数&gt;):&lt;值&gt;`，缺省字段写成 `name=#absent`。字节长度前缀使编码是单射的：字段值无法模仿字段边界或 domain 边界。另提供 UTF-8 严格性闸口：`StrictUtf8`（`UTF8Encoding(false, true)`）、`HasUnpairedSurrogate`、`RequireWellFormedUnicode`、`Utf8ByteLength`、`SerializeForDigest`（见 §2.3）。 |
| `EngineeringRepairHashing` | 全部摘要定义。`NormalizeSha256`（只接受 64 位十六进制，统一转小写，其余一律抛异常）、`IsNormalizedSha256`、`ComputeContentSha256`、`ComputeProjectSha256`、`ComputeProgramSha256`、`ComputeDiffSha256`、`ComputeDiffRecordSha256`。 |

### 2.1 摘要编码分工（冻结规范）

两种编码器各司其职，避免与既有工件哈希不一致：

**A. 必须与现有已持久化哈希对齐的 → 复用 `EngineeringJson.Serialize` + 小写十六进制 SHA-256**

| 函数 | 序列化内容 |
|---|---|
| `ComputeProjectSha256(EngineeringProject)` | `EngineeringJson.Serialize(project)`（缩进、camelCase、声明序）—— **不等于**工件存储的 `Artifact.Sha256` |
| `ComputePersistedProjectSha256(byte[])` | `SHA-256(落盘字节)`，即 `StoredEngineeringArtifact.Sha256` —— **接了工件存储时审批必须用这个** |

**项目摘要有两个不可互换的取值。** `EngineeringProjectArtifactStore.SerializeCanonicalProject` 把工程 JSON 的键按 Ordinal 重排并输出紧凑形式后才落盘，因此 `StoredEngineeringArtifact.Sha256` ≠ `SHA-256(EngineeringJson.Serialize(project))`。`EngineeringBuildRepairWorkflow.cs:118-123` 正是先算后者、在 `_projects is not null` 时用 `snapshot.Artifact.Sha256` 覆盖前者。所以：workflow 接了工件存储时，审批必须绑定 `snapshot.Artifact.Sha256`（经 `CreateForRepair(..., persistedProjectSha256:)` / `Observe(..., persistedProjectSha256)` / `Create(...)` 显式传入），否则绑定里的 `sourceProjectSha256` 与 job 响应、与存证记录都对不上。两个入口默认回落到内存形态，仅在未接工件存储时使用。
| `ComputeProgramSha256(LadderProgram)` | 程序对象本身，与 `EngineeringBuildRepairWorkflow` 的 `sourceProgramSha256`/`resultProgramSha256` 逐字节一致 |
| `ComputeDiffSha256(BuildRepairDiff)` | 见下方的固定字段匿名对象 —— **审批绑定用这个** |
| `ComputeDiffRecordSha256(BuildRepairDiff)` | `EngineeringJson.Serialize(new { scheme="engineering-repair-diff-record-v1", diffSha256, applied, validationPassed })` —— **仅工件记录身份用这个** |

### 2.2 双摘要分工（避免"记录要区分状态、审批不能区分状态"的冲突）

| 摘要 | 含生命周期状态 | 用途 |
|---|---|---|
| `ComputeDiffSha256` | 否 | 审批绑定的 `diffSha256`。必须对 `Applied` false→true 翻转保持稳定，否则审批在"批准后、落盘前"自毁。 |
| `ComputeDiffRecordSha256` | 是（`Applied`、`ValidationPassed`） | diff 工件的记录身份，使"受审快照"与"已应用快照"可作为两条不同记录共存。 |

`ComputeDiffRecordSha256` 内部包含 `ComputeDiffSha256` 的结果，所以受审内容任何改动同样会改变记录身份；反向则不成立。**绝不可**把 `ComputeDiffRecordSha256` 写进 `EngineeringRepairApprovalBinding`。

`ComputeDiffSha256` 的规范形式（字段顺序即声明顺序，序列化选项为 `EngineeringJson.Options`）：

```csharp
EngineeringJson.Serialize(new
{
    scheme           = "engineering-repair-diff-v1",   // EngineeringRepairHashing.DiffDigestScheme
    repairRound      = diff.RepairRound,
    summary          = diff.Summary,
    isSemanticChange = diff.IsSemanticChange,
    beforeJson       = diff.BeforeJson,
    afterJson        = diff.AfterJson,
    diffText         = diff.DiffText,
    approvalRequired = diff.ApprovalRequired,
})
// → SHA-256 → ToHexString → ToLowerInvariant
```

**受审内容**进摘要，**生命周期状态**不进摘要。`Applied` 与 `ValidationPassed` 被刻意排除：`BuildRepairAgent` 以 `Applied=false` 调用 approve 委托，随后把同一条 diff 以 `Applied=true` 写入 `BuildRepairResult.Diffs`（以及持久化的 job 响应）。若这两个标志参与摘要，审批绑定会在"批准之后、落盘之前"自行失配。排除之后，从委托入参算出的摘要与从持久化结果算出的摘要相同，同一审批可贯穿审批与落盘两个时点。

改动 `RepairRound`、`Summary`、`IsSemanticChange`、`BeforeJson`、`AfterJson`、`DiffText`、`ApprovalRequired` 任一项仍会改变摘要（已单测锁定）。

### 2.3 UTF-8 严格性（冻结规范）

摘要必须在"不同受审内容 ⇒ 不同摘要"上成立，而默认的 `Encoding.UTF8` 做不到这一点：它是 `EncoderReplacementFallback`，任何非法 UTF-16 序列都会被替换成同一个字符 `U+FFFD`。实测（本仓库 .NET 运行时）：

| 输入 | `Encoding.UTF8.GetBytes` | 结果 |
|---|---|---|
| `"\uD800"`（孤立高位代理项） | `EF BF BD` | 与下一行同字节 ⇒ **摘要相同** |
| `"\uDC00"`（孤立低位代理项） | `EF BF BD` | 与上一行同字节 ⇒ **摘要相同** |
| `"a\uD800b"` / `"a\uDC00b"` | `EF BF BD 61 62 63`… | 同样相同 |

`System.Text.Json` 有同一问题，而且更早：`JsonSerializer.Serialize("\uD800x")` 直接输出 ASCII 转义文本 `"\uFFFDx"`，与 `Serialize("\uDC00x")` 完全相同。也就是说**在交给哈希之前信息就已经丢了**，仅把编码器换成严格版并不能发现它。因此本模块有三道闸：

1. **严格编码器**：`EngineeringRepairCanonical.StrictUtf8 = new UTF8Encoding(false, true)`（无 BOM、非法字节抛错）。`ComputeContentSha256` 只用它产出摘要字节，不再使用 `Encoding.UTF8`。
2. **显式代理项扫描**：`EngineeringRepairCanonical.RequireWellFormedUnicode` / `HasUnpairedSurrogate` / `Utf8ByteLength`。不依赖 `GetByteCount` 在各运行时是否校验（其语义微妙），扫描结果直接决定错误码。落在：`Builder.Field`（含字段名与长度前缀）、`Builder.Append`、`ValidateText`（标识符/reviewer/nonce 等）、`ComputeContentSha256`、`ToApprovalBindingProjection` 的 `signature` 与许可身份声明值（这些字符串会进入既有外部 Verifier 自己的载荷编码，那条路径不由本模块控制，只能在此拒绝）。
3. **序列化后替换字符检测**：`EngineeringRepairCanonical.SerializeForDigest` 用既有 `EngineeringJson.Serialize` 序列化后，检查输出是否含 `U+FFFD` 字符或转义文本 `\uFFFD`，含则拒绝。这既覆盖直接写入的孤立代理项，也覆盖 `BeforeJson`/`AfterJson` 这类"内层 JSON 已经替换过"的双重转义。`ComputeProjectSha256`、`ComputeProgramSha256`、`ComputeDiffSha256`、`ComputeDiffRecordSha256` 全部走此入口。

统一拒绝码：`EngineeringRepairApprovalCodes.InvalidUnicode = "E_REPAIR_INVALID_UNICODE"`。

策略是 fail-closed：内容里真的存在 `U+FFFD`（上游读取时已经乱码）同样拒绝绑定，因为它与"被折叠的非法代理项"在摘要层面不可区分。合法非 ASCII 文本不受影响 —— 成对代理项（例如 emoji `U+1F600` → `F0 9F 98 80`）与中日韩文本照常哈希，已单测锁定。

命名对照：`ComputeDiffSha256` 就是 root 所说"排除运行状态的稳定受审摘要"，无需另建 `ComputeReviewedDiffSha256`；要记录含 `Applied`/`ValidationPassed` 的完整记录身份，用 `ComputeDiffRecordSha256`。

**B. 纯内部内容地址（既有代码中无对应物）→ `EngineeringRepairCanonical` 长度前缀编码**

仅用于 `EngineeringRepairTargetFingerprint.Canonical` 与 `EngineeringRepairApprovalBinding.CanonicalPayload`。选择长度前缀而非 JSON 是为了单射性：字段值无法模仿字段边界或 domain 边界（`name(u8=<字节数>):value`，缺省字段 `name=#absent`）。这两个值是绑定自身的地址，不与任何既有工件哈希比较，因此不存在排序不一致的风险。
| `EngineeringRepairTargetFingerprint` | 精确目标指纹。`Create` / `From(EngineeringTarget)` / `ToTarget()` / `Canonical` / `TargetSha256`。校验规则与 `EngineeringBuildRepairWorkflow.ValidateTarget` 一致。 |
| `EngineeringRepairApprovalBinding` | 已审批的绑定。`Create`（逐字段传入）、`CreateForRepair`（直接传入 `EngineeringProject`/`LadderProgram`/`BuildRepairDiff`/`EngineeringTarget`，摘要就地计算）、`ToApprovalBindingProjection`、`IsWithinValidityWindow`。 |
| `EngineeringRepairApprovalFacts` | 执行期实测事实。`Create` / `Observe` / `With`（走同一校验工厂，不提供 `with` 克隆）。 |
| `EngineeringRepairApprovalDecision` | 判定结果，含稳定原因码 `ReasonCode`、`Findings`、`ProviderName`。 |
| `EngineeringRepairApprovalBindingVerifier` | 唯一授权入口 `VerifyAndConsumeAsync`。 |
| `EngineeringRepairApprovalCodes` | 拒绝码常量，供审计与上层判定使用。 |

判定入口签名：

```csharp
// 显式传入实测事实
Task<EngineeringRepairApprovalDecision> VerifyAndConsumeAsync(
    EngineeringRepairApprovalBinding binding,      // 已审批的绑定
    EngineeringRepairApprovalFacts observed,       // 执行期实测
    ApprovalBinding? humanApproval,                // 外部签发的审批；null 即拒绝
    DateTimeOffset? asOfUtc = null,
    CancellationToken cancellationToken = default)

// 便捷重载：就地从活动对象观测，调用方不手抄任何 hash
Task<EngineeringRepairApprovalDecision> VerifyAndConsumeAsync(
    EngineeringRepairApprovalBinding binding,
    EngineeringProject project,
    LadderProgram sourceProgram,
    LadderProgram candidateProgram,
    BuildRepairDiff diff,
    EngineeringTarget target,
    int maxRepairRounds,
    ApprovalBinding? humanApproval,
    DateTimeOffset? asOfUtc = null,
    CancellationToken cancellationToken = default)
```

第二个重载内部调用 `Observe` 计算摘要；观测值本身不合规范（例如目标字段越界）时返回 fail-closed 判定（`E_REPAIR_TARGET_FORMAT`），不把异常抛进授权路径。

参数表中没有 `bool`。整个授权面不存在可以"由客户端置真"的入参。

## 3. 拒绝语义

`EngineeringRepairApprovalBindingVerifier.VerifyAndConsumeAsync` 按下列顺序判定，任一步失败即拒绝。

| 触发条件 | ReasonCode |
|---|---|
| 无绑定 / 无实测事实 | `E_REPAIR_BINDING_MISSING` / `E_REPAIR_FACTS_MISSING` |
| 工程 ID 变化 | `E_REPAIR_PROJECT_MISMATCH` |
| 目标任一成分变化（vendor、产品线、CPU、IDE 名、IDE 版本、运行时版本） | `E_REPAIR_TARGET_MISMATCH` |
| 源工程摘要变化 | `E_REPAIR_SOURCE_PROJECT_HASH_MISMATCH` |
| 源程序摘要变化 | `E_REPAIR_SOURCE_PROGRAM_HASH_MISMATCH` |
| 候选程序摘要变化（为 A 审批却交付 B） | `E_REPAIR_CANDIDATE_HASH_MISMATCH` |
| diff 摘要变化（含轮次改标、语义标记改标、前后快照替换） | `E_REPAIR_DIFF_HASH_MISMATCH` |
| 执行轮次与审批轮次不一致 | `E_REPAIR_ROUND_MISMATCH` |
| 审批后轮次上限被改动 | `E_REPAIR_ROUND_CEILING_MISMATCH` |
| 已过期 / 尚未生效 | `E_REPAIR_BINDING_EXPIRED` / `E_REPAIR_BINDING_NOT_YET_VALID` |
| reviewer 是自签、本地或自动化标识 | `E_REPAIR_REVIEWER_SELF_MINTED` |
| 未提供外部审批 | `E_REPAIR_APPROVAL_MISSING` |
| 外部审批未承诺本绑定摘要 | `E_REPAIR_APPROVAL_DIGEST_MISMATCH` |
| 外部审批的目标、动作、审批号、审批人或有效窗与本绑定不符 | `E_REPAIR_APPROVAL_TARGET_MISMATCH` / `E_REPAIR_APPROVAL_ACTION_MISMATCH` / `E_REPAIR_APPROVAL_ID_MISMATCH` / `E_REPAIR_APPROVAL_REVIEWER_MISMATCH` / `E_REPAIR_APPROVAL_WINDOW_MISMATCH` |
| 审批 metadata 缺失、缺 `nonce` 或 `target_serial` 不符 | `E_REPAIR_APPROVAL_METADATA_MISSING` / `E_REPAIR_APPROVAL_TARGET_MISMATCH` |
| 审批自述来源是客户端 bool、自制、非人类，或自称厂商原生证据 | `E_REPAIR_APPROVAL_CLIENT_AUTHORIZED` |
| 现有 Verifier 拒绝（签名无效、外钥签发、缺人工认证、无外部验证器） | `E_REPAIR_APPROVAL_VERIFIER_REJECTED` |
| 审批已被消费（重放） | `E_REPAIR_APPROVAL_REPLAYED` |
| 对称密钥 integrity-only 结果 | `E_REPAIR_APPROVAL_INTEGRITY_ONLY` |
| 结果未标记 `IsPhysicalApprovalValid`（非消费式预检） | `E_REPAIR_APPROVAL_NOT_PHYSICAL` |
| 外部 Verifier 抛异常 | `E_REPAIR_APPROVAL_VERIFIER_UNAVAILABLE` |

构造期违规抛 `EngineeringRepairApprovalBindingException`（属 `ArgumentException` 家族），携带同一套 `Code`：摘要格式 `E_REPAIR_DIGEST_FORMAT`、目标格式 `E_REPAIR_TARGET_FORMAT`、轮次 `E_REPAIR_ROUND_INVALID`、生命周期 `E_REPAIR_LIFETIME_INVALID`、标识符 `E_REPAIR_IDENTIFIER_FORMAT`、预算 `E_REPAIR_CANONICAL_BUDGET` / `E_REPAIR_HASH_INPUT_BUDGET`。

## 4. 严格规范化与预算

| 约束 | 取值 |
|---|---|
| 摘要形态 | 恰好 64 位十六进制；大写输入转小写存储；非十六进制、长度不符、含空白一律拒绝 |
| 存储形态 | 一律小写，`IsNormalizedSha256` 拒绝大写 |
| 绑定/目标规范化文本预算 | `EngineeringRepairCanonical.MaxBindingPayloadBytes` = 16,384 字节 |
| 内容哈希输入预算 | `EngineeringRepairCanonical.MaxContentHashInputBytes` = 4,194,304 字节；空输入拒绝 |
| 修复轮次上限 | `EngineeringRepairApprovalBinding.MaxRepairRoundsCeiling` 直接取 `BuildRepairAgentOptions.MaximumAllowedRepairRounds` = 3 |
| 审批生命周期 | 必须为正，且不超过 `MaxApprovalLifetime` = 24 小时 |
| 标识符长度 | projectId ≤ 128、approvalId ≤ 128、reviewer ≤ 256、目标各成分 ≤ 128；均禁控制字符 |
| 规范化字段名 | 禁含 `(`、`=`、`:`、`;` |

超限是抛异常，不是截断，也不是"哈希部分内容"。

## 5. 与现有实现的关系

复用，未重复实现：

- 签名验证、人工认证、重放消费全部由 `PlcMcp.Runtime.Governance.ApprovalBindingVerifier` / `IApprovalBindingVerifier` 完成。本模块只是它的适配器，与 `AutoShopWriteRegisterService.AuthorizeNonLoopbackAsync` 同一姿势：把操作摘要放进 `ApprovalBinding.ProjectHash`，只接受 `VerifyAndConsumeAsync`，只接受 `IsPhysicalApprovalValid`。
- `ComputeCanonicalBindingPayload` 未做任何修改；本模块通过把绑定摘要放入 `ProjectHash`、把目标指纹放入 `target_serial` 来搭现有签名的便车。
- 程序与工程摘要沿用 `EngineeringJson.Serialize` + 小写十六进制 SHA-256，与 `EngineeringBuildRepairWorkflow` 输出的 `sourceProgramSha256`/`resultProgramSha256` 字节级一致。
- 目标校验规则沿用 `EngineeringBuildRepairWorkflow.ValidateTarget`。
- 轮次上限引用 `BuildRepairAgentOptions.MaximumAllowedRepairRounds`，不另立数字。

未改动任何现有文件：`BuildRepairAgent.cs`、`EngineeringBuildRepairWorkflow.cs`、`EngineeringProjectArtifactStore.cs`、`EngineeringWorkflowJobStore.cs`、`McpToolRouter.cs`、`ApprovalBindingVerifier.cs` 保持原样。

## 6. 证据边界

`EngineeringRepairApprovalDecision` 的下列成员是只读表达式常量，没有 backing field，也没有 setter，因此对象初始化器与 `with` 都无法把它们置真：

- `IsNativeVerifiedEvidence` = false
- `VendorCompileEvidence` = false
- `PhysicalActionPermitted` = false
- `AuthorizesDownloadOrRunStop` = false

`EvidenceFlags` 额外恒定输出 `nativeVerifiedEvidence=false`、`vendorCompileExecuted=false`、`physicalActionPermitted=false`、`offlineOnly=true` 以及 `evidenceBoundary` 文本，报告层无法丢弃这段声明。

`EngineeringRepairApprovalBinding.ToApprovalBindingProjection` 只产出"待外部签名的投影"：`Signature` 默认为空串，未经外部私钥签名时现有 Verifier 会直接拒绝，因此自制对象不构成授权。该方法还会在合并调用方 `identityClaims` 之后覆写 `approval_channel`、`repair_binding_sha256`、`offline_only`、`is_vendor_native_evidence` 等审计字段，调用方无法通过传入同名键伪造这些声明。

本模块证明的只是：某个外部人工身份，针对这组摘要、这个精确目标、这一轮修复，在这个有效窗内签了名，并且该签名已被一次性消费。它不证明厂商编译器运行过、不证明存在厂商原生工程、不授予下载、RUN/STOP 或 Force 权限。

### 7.1 投影 metadata 是闭集

`ToApprovalBindingProjection` 只接受固定的一组键，调用方无法借投影夹带自定义 claim：

- 模块自填、调用方不可覆盖：`target_serial`（目标指纹摘要）、`nonce`、`approval_channel`、`repair_schema_version`、`repair_binding_sha256`、`repair_project_id`、`repair_source_project_sha256`、`repair_source_program_sha256`、`repair_candidate_program_sha256`、`repair_diff_sha256`、`repair_round`、`repair_max_rounds`、`offline_only`、`is_vendor_native_evidence`。
- 调用方可填、且仅限 `PermittedIdentityClaimKeys` = `idp_token`、`is_human`、`source`、`issuer`、`claims`。前三者正是现有 `ApprovalBindingVerifier` / `ExternalHumanAttestationValidator` 实际读取的键，后两者是既有认证回调约定（与 `JobApprovalHardeningTests` 一致）。传入其它键即抛 `E_REPAIR_APPROVAL_METADATA_KEY_REJECTED`。

模块没有引入任何独立身份体系：身份与签名的判定权完全在现有 `IApprovalBindingVerifier`，本模块只做绑定一致性比对与一次性消费。

## 7. 测试

`tests/PlcMcp.Tests/EngineeringRepairApprovalBindingTests.cs`，126 个用例（含 `Theory` 展开），全部离线。人工审批由内存 RSA 密钥对加内存假 IdP 回调产生，`RsaPublicKeySignatureVerifier` 只持公钥，与 `JobApprovalHardeningTests` 同一套做法。

覆盖分组：

1. 规范化：长度前缀格式、缺省字段标记、分隔符位移注入、字段名歧义、字节预算。
2. 摘要规范化：大写转小写、非十六进制/长度不符/空白拒绝、内容哈希预算、空输入拒绝。
3. 目标指纹：确定性、`EngineeringTarget` 往返、六个成分逐一变动、越界与控制字符拒绝、未定义 vendor 拒绝。
4. 绑定构造：内容寻址、同范围重建得同摘要、逐字段变动得不同摘要、三轮上限继承自 `BuildRepairAgentOptions`、生命周期窗口、16 种非人类 reviewer 标识、畸形摘要与标识符拒绝、无可写成员。
5. 摘要口径：`ComputeProgramSha256` 与 `EngineeringJson.Serialize` + SHA-256 逐字节相符；`ComputeDiffSha256` 覆盖 scheme/轮次/摘要文本/语义标记/前后快照/diffText/approvalRequired，并单独有用例证明其对 `Applied`、`ValidationPassed` 翻转**保持不变**（审批与落盘同一摘要）；`ComputeDiffRecordSha256` 则随这两个状态变化，二者互不串用；`ComputePersistedProjectSha256` 与 `ComputeProjectSha256` 对同一工程得到不同值，并有专用例证明绑错取值会被拒。
6. 授权基线：外部 RSA 签名 + 人工认证 + 一次性消费 → 授权；同一审批二次提交 → `E_REPAIR_APPROVAL_REPLAYED`；投影可被现有 `ApprovalBindingVerifier.Verify` 直接消费（证明是适配而非重写）。
7. 逐项拒绝：四类摘要各变一次、目标四种变动、轮次变动、上限变动、工程 ID 变动、过期、未来生效、到期边界时刻。
8. 外部审批承诺：为另一绑定真实签名的审批不可用、未提供审批、未签名投影、外钥伪造、签名篡改、动作/审批号/审批人/目标/签发时刻漂移、`ProjectHash` 非规范化、`target_serial`/`nonce`/`idp_token` 缺失、审计声明自相矛盾、metadata 为 null。
9. 客户端 bool 与自制审批不可替代人工授权：`approval_channel`/`source`/`origin` 自称客户端或自签、大小写与 `-`/`_`/空格填充变体（`SELF-MINTED`、`self_minted`、`  auto  `、`MCP-CLIENT`、`Client-Bool`）同样被识别、`is_human=false`、自称厂商原生证据、授权面不含任何 `bool` 参数且验证器无可写属性、缺外部 Verifier 时构造即失败、HMAC integrity-only 不授权、非消费式预检不授权、缺人工认证提供方时经委托链 fail closed、外部 Verifier 抛异常时 fail closed、取消令牌穿透。
10. 绑定摘要自洽：用反射绕过工厂造出"内容真实但摘要来自另一范围"的绑定，验证器按重算摘要拒绝，说明摘要不是仅凭传入值采信。
11. 预算与栈安全：超长 caller 可控 metadata 值走堆缓冲，既不崩溃；数千个分隔符包裹的自签标记仍被识别（堆/栈选择不构成绕过），超长普通值既不崩溃也不会自行放宽授权。
12. 证据边界：授权成功后四项证据标志仍为 false、这些成员无可写访问器、拒绝路径同样携带完整 `evidenceBoundary`。
13. 投影闭集：`PermittedIdentityClaimKeys` 内五键可传，其余任意键抛 `E_REPAIR_APPROVAL_METADATA_KEY_REJECTED`；模块自填键始终为权威值。
14. live-object 重载：不手抄 hash 即可授权同一修复；换候选后拒绝且一次性 token 未被烧掉；观测值畸形（目标字段越界）返回 fail-closed 判定而非抛出。
15. UTF-8 严格性（§2.3）：先固定"旧口径确实碰撞"（`Encoding.UTF8` 下 `"\uD800"` 与 `"\uDC00"` 摘要相同，`JsonSerializer` 下两者序列化为同一 ASCII 文本），再证明 `ComputeContentSha256`、`Builder.Field`、目标指纹、`ComputeDiffSha256`、`ComputeDiffRecordSha256`、`ComputeProgramSha256`、投影的 `signature`/`nonce`/声明值一律以 `E_REPAIR_INVALID_UNICODE` 拒绝；同时锁定 `StrictUtf8` 确为 `UTF8Encoding(false, true)`（无 BOM、非法字节抛 `EncoderFallbackException`），并证明合法非 ASCII（中文、成对代理项 emoji）仍正常哈希且不同 astral 字符得到不同指纹，即守卫不是"禁用非 ASCII"。

变异验证（临时削弱守卫后重跑，已完整还原并复核无残留；还原后文件哈希与削弱前逐字节一致）：

| 被削弱的守卫 | 失败用例数 |
|---|---|
| 候选摘要比对 + 轮次上限比对 + 过期比对 | 4 |
| 自签 reviewer 名单（`selfminted` 改名） | 2 |
| 绑定摘要自洽重算比对 | 1 |
| 外部审批 `TargetId` 承诺比对 | 1 |
| `ProjectHash` 承诺的两处独立守卫同时移除 | 2 |
| 投影 metadata 闭集白名单 | 1 |
| `RequireWellFormedUnicode` 代理项扫描（恒假） | 4 |
| `SerializeForDigest` 的 `U+FFFD` 检测（恒假，扫描仍生效） | 3 |

两组分别击穿不同的闸：前者管规范编码与直接哈希，后者管 `EngineeringJson.Serialize` 已折叠的情形，二者互不覆盖。

定向执行命令：

```powershell
$env:DOTNET_ROLL_FORWARD = "LatestMajor"
dotnet test tests/PlcMcp.Tests/PlcMcp.Tests.csproj -c Debug `
  --filter "FullyQualifiedName~EngineeringRepairApprovalBindingTests"
```

冻结时的实测（`DOTNET_ROLL_FORWARD=LatestMajor`，运行时为 .NET 10）：

- `dotnet build PlcMcp.slnx`：**0 Error(s)**；本模块两个新增文件零编译警告。
- `--filter "FullyQualifiedName~EngineeringRepairApprovalBindingTests"`：**126 通过、0 失败、0 跳过**。
- 更宽的 `Governance|Repair|Approval|Engineering` 过滤：**444 通过、2 失败、446 合计**。两处失败均在本模块之外，且已核实与本模块无关：
  - `EngineeringRepairDiffArtifactStoreTests.A_lifecycle_state_change_is_a_new_evidence_record_not_an_approval_for_the_previous_record`（该文件 `:86` 仍断言被取代的旧口径，即 `ComputeDiffSha256` 应随 `Applied` 变化）。owner 已收到改用 `ComputeDiffRecordSha256` 的通知。
  - `EngineeringArtifactInputMcpTests.The_same_large_program_inline_still_exceeds_the_unchanged_client_payload_budget`：失败方向是"本该出现的拒绝没有出现"，而本模块只会**增加**拒绝。把本模块三道 UTF-8 闸全部移除后重跑，该用例同样失败，故属既有失败，落在 payload 预算路径（`EngineeringWorkflowMcpHandlers.MaxPayloadChars`）。

## 8. 尚未接入

本模块当前没有调用方，属于刻意分期：

- `EngineeringBuildRepairWorkflow` 仍以 `BuildRepairAgent` 的 `bool` 委托做语义修复审批。
- MCP 层没有新增工具，`McpToolRouter` 未改动。
- 审批绑定尚未写入审计链，也未与独立 diff 工件（`EngineeringRepairDiffArtifactStore`）串成一条链。

接线方式见仓库内 root 集成建议；`docs/engineering-workflow.md` 与能力矩阵行的更新应在实际接线那一轮一并完成，本轮不改共享文档。
