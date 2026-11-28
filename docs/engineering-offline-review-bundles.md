# 工程离线审签包使用说明

`plc_engineering_export` 支持 `packageKind="offline_review_bundle"`：把同一已持久化工程的源模型和显式选择的已有工件，归档为有大小限制的 ZIP，供离线核对、评审和人工审签。

该能力当前为 `Experimental`。归档成功只表示工件已按哈希归档并持久化；它不是厂商原生工程、厂商可执行包、审批凭证或真机验证证据。默认原厂导出仍为 `Unsupported`。

## 1. 导出前准备

1. 工程源模型必须已经持久化。仅有内联 JSON 或内存中的工程对象不能通过此接口导出。
2. 如需 IR、ST、SVG 或测试报告，先通过各自生成/测试接口显式持久化；export 不运行生成器、仿真器或厂商 IDE，也不会补造缺失文件。
3. 调用 `plc_engineering_get_artifacts` 获取该工程的真实工件 ID，按需选择。不同工程或不同派生修订的 ID 不能混用。

列出已持久化工件的调用参数：

```json
{
  "name": "plc_engineering_get_artifacts",
  "arguments": {
    "projectId": "project-1"
  }
}
```

这里的对象是 MCP `tools/call` 的 `params`。示例 `project-1` 必须替换为实际已持久化的工程 ID。返回 `status="available"` 时，从 `artifacts` 列表选取工件；返回 `not_found` 时先持久化工程。内联 payload 查询得到的 `persisted=false` 工件不能作为本导出的输入。

## 2. MCP 请求格式

export 的 `arguments` 只接受 `payload`，且 **`arguments.payload` 必须是 JSON 字符串**，不是直接嵌套的 JSON 对象。该字符串解析后的对象包含：

| 字段 | 类型 | 规则 |
| --- | --- | --- |
| `packageKind` | string | 精确填写 `offline_review_bundle`。 |
| `projectId` | string | 已持久化工程 ID；非空，最多 128 个字符。 |
| `artifactIds` | string[] | 必须显式提供数组。允许 `[]`；不允许省略、`null` 或用字符串代替数组。 |

仅导出工程源模型的完整 MCP 请求示例：

```json
{
  "jsonrpc": "2.0",
  "id": 1,
  "method": "tools/call",
  "params": {
    "name": "plc_engineering_export",
    "arguments": {
      "payload": "{\"packageKind\":\"offline_review_bundle\",\"projectId\":\"project-1\",\"artifactIds\":[]}"
    }
  }
}
```

选择更多工件时，先从 `get_artifacts` 取得真实 ID，再构造 payload。例如以下客户端代码中的 `selectedArtifactIds` 是用户从目录中明确选出的 ID 数组：

```javascript
const params = {
  name: "plc_engineering_export",
  arguments: {
    payload: JSON.stringify({
      packageKind: "offline_review_bundle",
      projectId: persistedProjectId,
      artifactIds: selectedArtifactIds
    })
  }
};
```

工件 ID 按目录中的精确大小写匹配。重复 ID 或仅大小写不同的重复项会被拒绝，不会静默去重；显式选中源模型 ID 可以，但不会产生第二份源文件。

不能把绝对路径、相对路径或 ZIP 输出路径当作 ID。请求中也不接受 `artifactRoot`、`controlledRoot`、`outputPath`、预算配置或审签状态等附加字段。

## 3. ZIP 中包含什么

**工程源模型是必选项（mandatory source）**：无论 `artifactIds` 是否为空，归档都包含对应工程的 `project/project.json`。其余文件只来自显式选择的、同工程目录中实际存在且通过校验的工件。

```text
manifest.json
project/project.json
artifacts/<artifactId>.json
artifacts/<artifactId>.st
artifacts/<artifactId>.svg
artifacts/<artifactId>.md
artifacts/<artifactId>.html
```

上面的 `artifacts` 文件是允许的文件形式，不代表每次导出都会包含全部形式。当前允许的工件种类为：

| kind | 内容 |
| --- | --- |
| `engineering-project-json` | 必选的工程源 JSON。 |
| `ladder-ir-json` | 已持久化的厂商中立 Ladder IR JSON。 |
| `structured-text` | 已持久化的 ST 源文本。 |
| `simulation-preview-svg` | 已持久化的 SVG 预览。 |
| `simulation-result-json` | 已持久化的 Level 0/1 结果 JSON。 |
| `simulation-report-json` | 已持久化的报告 JSON。 |
| `simulation-report-markdown` | 已持久化的 Markdown 报告。 |
| `simulation-report-html` | 已持久化的 HTML 报告。 |

未选中的工件、任意目录文件及未知种类不会被加入 ZIP。选中不存在或不属于该工程的 ID 会失败；缺少 IR、ST、SVG 或可识别的 Level 0/1 JSON 证据会在 manifest 中告警，不会临时生成这些工件。

## 4. 哈希、manifest 与审签边界

manifest 使用 `schemaVersion="1.0"`，记录 `projectId`、源模型 schema 版本、`sourceSha256`、导出组件/版本/运行时、声明的工程软件信息、工件清单、需求追踪、地址告警和报告摘要。声明的工程软件信息来自工程模型，不等于已检测或运行了该软件。

哈希对应实际字节：

- `manifest.artifacts[].sha256`：对应 ZIP 条目解压后原始内容的 SHA-256；`size` 是该内容的字节数。
- `manifestSha256`：`manifest.json` 实际 UTF-8 字节的 SHA-256，在导出结果中单独返回。
- ZIP 工件描述符中的 SHA-256：整个持久化 ZIP 文件的 SHA-256。

manifest 不把自身哈希写入自身，避免自引用。导出器在目录查找后重新读取所选内容，复核大小与 SHA-256；内容变化、损坏或超限时失败，不返回部分归档。同一运行环境、相同工件快照的导出使用固定条目顺序与 ZIP 时间戳，可用于重复核对；不要据此推断不同工具链版本生成的 ZIP 必然逐字节相同。

manifest 固定声明：

```json
{
  "isVendorNativePackage": false,
  "containsVendorExecutablePackage": false,
  "isVendorBehaviorEquivalent": false,
  "vendorCompile": "not_run",
  "reviewStatus": "pending",
  "approvalStatus": "not_verified",
  "assignedAddressVerification": "not_verified"
}
```

`requirementCoverage` 从源模型中的变量、联锁、报警及所选 IR 节点提取需求追踪，另保留模型声明的 `declaredTraceLinks`。这些链接**不能证明 requirement-test 绑定、测试覆盖率、报告与当前工程/程序版本的完整绑定，也不能证明测试已由导出器重跑**。因此每条需求的 `testCoverage` 为 `not_verified`，并产生 `W_TEST_COVERAGE_UNVERIFIED`。

`testResults` 记录可从所选 JSON 中识别的仿真层级及报告声称的结果，`verificationStatus` 为 `stored_evidence_only`。非 JSON 报告或缺少可识别字段时，层级/结果可能未知。报告里的 `passed` 不能提升厂商编译、真机行为等价性或审批状态。

`unconfirmedAddresses` 列出非 Internal 且地址为空的变量；地址保持未填写。已有地址也只被原样归档，导出器不确认其物理正确性。需求无模型/所选 IR 追踪、引用未知需求、存在未解决问题或缺少报告证据时，查看 manifest 的 `warnings`。即使有告警，合法且在预算内的归档仍可能成功；不能只看 `status="exported"` 就认定通过审签。

## 5. MCP 返回结果与再次查询

成功响应包含 `status="exported"`、`capabilityStatus="Experimental"`、`packageKind`、`projectId`、已持久化的 `artifact` 描述符和 `manifestSha256`，并带有 `reviewStatus="pending"`、`approvalStatus="not_verified"`、`isVendorNativePackage=false`。

MCP 响应中的 `vendorCompile` 是 `{ "status": "not_run" }`；manifest 中同名字段是字符串 `"not_run"`。两者均不表示执行过厂商编译。

**MCP 不内联返回 ZIP 字节或 Base64**。`artifact` 为 `StoredEngineeringArtifact` 描述符，携带工件 ID、kind、受控相对路径、SHA-256、大小及持久化状态。ZIP 使用内容寻址：

```text
artifactId: offline-review-bundle-<ZIP的SHA-256>
kind:       offline-review-bundle-zip
file:       offline-review-bundle-<ZIP的SHA-256>.zip
```

调用 `plc_engineering_get_artifacts` 并传入同一 `projectId`，目录会包含该 ZIP；默认 Store API `GetArtifacts(projectId)` 也包含它。描述符的相对路径是宿主受控存储信息，不是允许调用方任意指定路径的接口，也不代表公开下载 URL。

旧 ZIP **禁止递归打包**。导出器使用 `GetArtifacts(projectId, includeReviewBundles: false)`，不会为了构建新包整读旧 ZIP。preflight 也跳过其内容读取，但仍检查目录数量及链接。若 `artifactIds` 显式包含 `offline-review-bundle-` 前缀的 ID，提前返回 `E_BUNDLE_ARTIFACT_KIND`。重新导出时应重新选择源工件 ID，不要把上次归档 ID 加入数组。

## 6. 大小与目录限制

下表区分 MCP 处理器/持久化上限与独立 C# 导出器默认值。`16_000_000` 表示十进制字节数；`64 MiB` 表示 `67_108_864` 字节，两者不能混为一谈。

| 项目 | 当前限制 |
| --- | --- |
| MCP `payload` 字符串 | 最多 131,072 个字符。 |
| 工程源 JSON | 最多 1,048,576 字节，并受宿主设定的更低单文件/总预算约束。 |
| 输入工件单文件 | 默认及硬上限为 16,000,000 字节，宿主可下调。 |
| 归档工件数 | 默认最多 64 项，包含必选源模型；宿主配置的硬上限为 256 项。 |
| 总未压缩内容 | 默认及硬上限为 64 MiB，最终包含 manifest。 |
| manifest | 默认及硬上限为 1 MiB。 |
| **MCP 生成 ZIP** | `MaxZipBytes=EngineeringProjectArtifactStore.MaxReviewBundleBytes`，即 **16,000,000 字节**。 |
| **Store 持久化 ZIP** | `SaveOfflineReviewBundle` 同样限制为 **16,000,000 字节**。 |
| **独立 exporter ZIP** | 未传 options 时默认最多 **64 MiB**，硬上限也是 64 MiB；不自动放宽 Store 限额。 |

压缩后 ZIP、未压缩总内容、单文件、manifest 与文件数分别受限，不能靠高压缩率绕过输入限制。预算由受信宿主配置，不接受 MCP 调用方传入。

导出前会对同工程目录中的非归档候选文件做有界预检；即使某候选文件未被选择，其大小或候选总量超限也可能阻止导出。已有 ZIP 虽不被读作新包输入，仍计入受控目录数量检查。Store 另有每工程最多 256 项已存工件的限制；归档发布也会检查持久化容量。

## 7. 宿主 API 与路径控制

宿主侧公开入口：

```csharp
var exporter = new EngineeringOfflineReviewBundleExporter(
    store,
    controlledArtifactRoot,
    new EngineeringOfflineReviewBundleOptions(
        MaxZipBytes: EngineeringProjectArtifactStore.MaxReviewBundleBytes));

EngineeringOfflineReviewBundle bundle =
    exporter.Export(projectId, artifactIds, cancellationToken);

StoredEngineeringArtifact artifact =
    store.SaveOfflineReviewBundle(projectId, bundle);
```

`EngineeringOfflineReviewBundle` 包含 `ZipBytes`、`Sha256`、`ManifestSha256`。构造 exporter 时不传 options 会使用独立导出器的默认预算；若随后需要 Store 持久化，宿主应像 MCP 处理器一样把 ZIP 上限对齐至 16,000,000 字节。

`controlledArtifactRoot` 必须来自宿主配置，并与注入的 `EngineeringProjectArtifactStore` 使用同一个根目录；它不能来自请求 payload。当前 MCP 路由使用宿主 `DataRoot` 下的 `engineering-projects`。

导出器按 projectId 的 SHA-256 推导受控工程目录，校验工件种类、精确目录布局、内容寻址 ID、大小与哈希，拒绝路径穿越、重复/大小写碰撞以及路径祖先中的链接或重解析点。源文件只读，归档由 Store 作为新工件发布，最终发布复用 Store 的 CommitGate。宿主仍须限制外部进程并发篡改该根目录：可移植 FileStream 路径检查不能消除恶意目录替换的竞态。

## 8. 常见失败与原厂导出

失败通常返回 `status="not_exported"`，详情在 `diagnostics`；不要把它当作空包成功。常见代码：

| 代码 | 含义/处理 |
| --- | --- |
| `E_WORKFLOW_PAYLOAD_REQUIRED` / `E_WORKFLOW_PAYLOAD_SIZE` | 检查外层参数和 payload 字符串类型、长度。 |
| `E_WORKFLOW_SCHEMA` / `E_BUNDLE_REQUEST` | 检查 payload JSON、必填字段和显式 ID 数组；不要添加路径或配置字段。 |
| `E_BUNDLE_PROJECT_NOT_FOUND` / `E_PROJECT_NOT_FOUND` | 先持久化对应源模型，确认项目 ID。 |
| `E_BUNDLE_ARTIFACT_ID` / `E_BUNDLE_ARTIFACT_NOT_FOUND` | 使用同工程目录返回的真实 ID，不能提供路径或跨项目 ID。 |
| `E_BUNDLE_ARTIFACT_KIND` | 不能把旧离线 ZIP 作为新包输入。 |
| `E_BUNDLE_DUPLICATE` | 移除重复或大小写碰撞的 ID。 |
| `E_BUNDLE_COUNT` / `E_BUNDLE_SIZE` | 触及目录、工件数或字节预算；缩小归档范围并检查候选目录。 |
| `E_BUNDLE_CHANGED` / `E_ARTIFACT_CORRUPT` | 工件变化、哈希不一致或存储损坏；停止使用该归档输入并核对源工件。 |
| `E_BUNDLE_IO` | 受控快照读取或归档发布失败。 |
| `E_ARTIFACT_SIZE` / `E_ARTIFACT_BUDGET` | Store 持久化大小或工程工件数上限。 |

`packageKind` 不是 `offline_review_bundle`（包括未提供该值）时，合法 JSON 请求会转入现有原厂导出失败关闭路径，返回 `status="unsupported"`、`capabilityStatus="Unsupported"` 和 `E_VENDOR_BACKEND_UNAVAILABLE`。离线审签包不会把原生工程生成、厂商编译/保存/重新打开等能力提升为可用或 `Verified`。

实现依据：`src/PlcMcp.Server/Mcp/EngineeringOfflineReviewBundleMcpHandlers.cs`、`EngineeringWorkflowMcpHandlers.GetArtifactsAsync`、`src/PlcMcp.Server/Governance/EngineeringOfflineReviewBundleExporter.cs`、`EngineeringProjectArtifactStore`。本说明不代表新增厂商环境验证。
