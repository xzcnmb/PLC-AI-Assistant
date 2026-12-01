# 汇川社区功能复用实施契约 / INV-REUSE-20261130

状态：实施中。用户已明确授权实施与并行开发。范围是技术架构 Phase 4/5/6 中可复用的离线工程功能及其通用治理，不代表整份 Phase 1–7 全部完成。不得更改其他厂商模块、现有用户未提交改动或物理设备权限。

## 决策

- 保留现有 .NET 工程、MCP Router、历史 AutoShop/H5U 代码；不另起 MCP 平台。
- MIT AutoShop 源码以固定修订导入，只通过受约束 CLI 使用，不安装上游 MCP Server。
- MIT Improved 只选取离线工程脚本/行为，保留 LICENSE/NOTICE；不导入在线 PLC、任意 Python 或连接已有 IDE 能力。
- LIMIT 无明确授权，不复制 bundle；只通过 Improved 的明确来源链复用可授权部分。
- AutoShop/H3U 与 InoProShop 后端分离；本机 DLL 不匹配或 IDE 缺失是明确的 Unsupported，不能改哈希绕过。
- 不安装系统依赖，不访问真实 PLC，不下载/Force/RUN-STOP，不启用在线功能。

## 共享类型

`src/PlcMcp.Engineering/Inovance/ReuseContracts.cs` 是主 Agent 独占的冻结接口。所有新 C# 使用 namespace `PlcMcp.Engineering.Inovance`，不改公共旧接口。

- `IReuseBackend`：`Id`, `DoctorAsync(ct)`, `ExecuteAsync(operation, JsonElement arguments, ct)`，结果 `ReuseResult`。
- backend ID：`autoshop-h3u` / `inoproshop`。
- `ReuseConfiguration`：显式 WorkspaceRoot / StateRoot / Python / 两后端路径及版控参数；`EnableOfflineBuild=false`。
- `IReuseProcessRunner` / `ReuseProcessRequest`：绝对 exe、ArgumentList、cwd、stdin、进程环境、超时、输出上限；取消抛 OperationCanceledException，超时/输出超限用结果旗标。
- `ReuseWorkspace(string root)`：`string Root {get;}`；`ResolveReadPath(string path)` / `ResolveNewPath(string path)`（拒绝路径逃逸和链接，后者必须不存在）；`Task<ReuseDirectorySnapshot> CaptureDirectoryAsync(string path, CancellationToken ct=default)`；`Task<ReuseDirectorySnapshot> CopyDirectoryAsync(string source,string destination,CancellationToken ct=default)`；`Task VerifyAsync(ReuseDirectorySnapshot snapshot,CancellationToken ct=default)`。
- `ReuseProcessRunner : IReuseProcessRunner`：唯一默认实现。
- `AutoShopRuntimeDoctor.InspectAsync(string installDir,string profileJsonPath,CancellationToken ct=default)` 为 static，返回 `ReuseResult`，只读文件/哈希，不启动进程。
- `ReuseBuildEvidenceVerifier.VerifyAsync(string backend, JsonElement report, string artifactRoot,CancellationToken ct=default)` 为 static，返回 `ReuseBuildEvidence`；失败关闭、不信任上游退出码。
- 两后端构造：`AutoShopReuseBackend(ReuseConfiguration config,IReuseProcessRunner? runner=null)`，`InoProShopReuseBackend(ReuseConfiguration config,IReuseProcessRunner? runner=null)`。
- `ReuseJobService(ReuseConfiguration configuration,IEnumerable<IReuseBackend> backends)`；`Task<ReuseJobInfo> SubmitAsync(string backend,string operation,JsonElement arguments,CancellationToken ct=default)`；`Task<ReuseJobInfo?> GetAsync(string jobId,CancellationToken ct=default)`；`Task<ReuseJobInfo?> CancelAsync(string jobId,CancellationToken ct=default)`；`Task<IReadOnlyList<ReuseJobInfo>> ListAsync(CancellationToken ct=default)`；`IAsyncDisposable`。单后端串行，持久重启不重放未知请求。

## AutoShop Python CLI 契约

位置 `tools/InovanceAutoShop/autoshop_worker.py`，Python 标准库调用，`python -I -B <absolute wrapper>`，stdin UTF-8 JSON：`{"operation":"...","arguments":{},"installDir":"..."}`，stdout 一个 JSON，camelCase 对应 ReuseResult：`success/code/message/data/outcomeUnknown/nativeCompiled`。`data` 为上游原样结果。原厂 DLL 仅上游原生 host 调用，指纹门不降低。

允许 operation（上游原名）：`capabilities`, `project_inspect`, `il_read`, `project_search`, `project_xref`, `project_audit`, `project_export`, `project_diff`, `il_patch_copy`, `il_batch_patch_copy`, `package_project`, `native_compile_copy`, `ld_to_il_copy`, `il_to_ld_copy`, `symbols_read`, `symbols_patch_copy`, `project_build_copy`, `project_convert_all_copy`。包装器不暴露 serve/native probe/任意代码。精确参数按固定上游 TOOL_SPECS 校验；C# 二次检查所有路径。

C# 需要 project/before/after 为工作区内源目录，dest/out_zip 位于工作区内且不存在、与源分离；参数 file 只能工程内 basename。变更操作要求新副本且受 `EnableOfflineBuild` 门控原生编译/转换/符号写回。读取符号也需兼容 DLL 门。提交前后记录源目录快照；取消/超时不自动重试。

## InoProShop 单次离线驱动契约

位置 `tools/InoProShopReuse/offline_driver.py`，由已配置 IDE `--noUI --noConsole --profile=<exact> --runscript=<absolute driver>` 启动。只消费环境 `PLCMCP_INOPROSHOP_REQUEST` 的 JSON 文件，原子写到 `PLCMCP_INOPROSHOP_RESULT` 路径。

请求：`{"operation":"inspect|read_pou|set_pou_code|compile|export","projectPath":"<working-copy .project>","arguments":{...}}`。参数：read/set 的 `pouPath`; set 的 `declaration` / `implementation`（至少一个）、`expectedHash`（必填）；export 的 `outputPath` 限工作副本。只打开 projectPath，不接已有会话，不在线。

结果：camelCase ReuseResult；data 至少包含 operation、实际 projectPath、版本证据；compile 返回 `completionObserved:true`, `diagnosticsComplete:true`, `diagnostics:[{severity,message,file,line,rawDiagnostic}]`, `errorCount`，并给出验证工件。缺诊断/API/未知严重性/错误均失败。无编译不可 `nativeCompiled=true`。

C# 所有 IDE 操作使用工作副本；arguments 包含 project（源 .project 路径）和 dest（新目录）以供持久交付。版本/driver SHA 必须先静态匹配。超时结果未知，不自动重试。source projectPath 不传给 IDE。

## MCP 接线

- 主 Agent 将 `McpToolRouter` 改为 partial，并在 RegisterTools 调用 `RegisterInovanceReuseTools()`。
- 主 Agent 为 `ServerGovernanceServices` 增加可选 `ReuseConfiguration? inovanceReuseConfiguration`（末尾参数），属性 `ReuseJobService? InovanceReuse`。
- task10 只新增 `src/PlcMcp.Server/Mcp/McpToolRouter.InovanceReuse.cs` 和专属 tests。
- 仅配置后注册：`plc_inovance_submit`（backend、operation、arguments），`plc_inovance_get_job`（jobId），`plc_inovance_cancel_job`（jobId），`plc_inovance_list_jobs`。doctor 也通过 submit 的 `operation=doctor`，不在工具调用中阻塞 IDE。
- 主 Agent CLI 增加 `--inovance-reuse-config <json>`，配置只读加载、路径显式绝对化、无全局设置。

## 文件所有权与验收

1. AutoShop upstream+wrapper+Python测试：`tools/InovanceAutoShop/**`。
2. Improved curated driver+Python测试：`tools/InoProShopReuse/**`。
3. 工作副本/manifest/导出：`Inovance/Workspace/**`, `tests/.../InovanceReuseWorkspaceTests.cs`。
4. 进程调用：`Inovance/Process/**`, `tests/.../InovanceReuseProcessTests.cs`。
5. AutoShop .NET适配：`Inovance/AutoShop/**`, `tests/.../InovanceAutoShopReuseTests.cs`。
6. InoProShop .NET适配：`Inovance/InoProShop/**`, `tests/.../InovanceInoProShopReuseTests.cs`。
7. 编译证据：`Inovance/Evidence/**`, `tests/.../InovanceReuseEvidenceTests.cs`。
8. DLL doctor：`Inovance/Doctor/**`, `tests/.../InovanceReuseDoctorTests.cs`。
9. 作业：`Inovance/Jobs/**`, `tests/.../InovanceReuseJobTests.cs`。
10. MCP partial+专属MCP测试。
11. 文档/示例配置/根 THIRD-PARTY-NOTICES：`docs/inovance-reuse-usage.md`, `profiles/inovance-reuse.example.json`, `THIRD-PARTY-NOTICES.md`。
12. 最后一次只读 QA：scratch 报告；不得修改业务代码。

所有 task 默认禁止 build/test 整个 .NET 项目以免并发输出冲突；各自提供有意义测试源码，Python 独立测试可自行执行；主 Agent 统一构建/全量测试及一次独立验收。各任务必须先读本文件、共享类型和项目 contracts，现有 YCE gate 已通过且结果读到 EOF，副本在会话 scratch `inovance-parallel-yce.xml`。不得递归委派、装依赖、提交、推送。仅修改授权文件，报告实际结果和未验证项。
