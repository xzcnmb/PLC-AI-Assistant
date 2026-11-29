# 2026-11-29 离线工程增量验收

基线：`D:\技术架构方案.md` 1.0。变更基于主干 `225d9eb0e2a0a29f0e9020b5a0c3977c403ff1b5`。
主会话完成集成审查后，由 [Antigravity 独立对照审查](antigravity-final-review-2026-11-29.md)确认本增量无 P0/P1 合并阻塞。整体架构仍有[明确未完成项](architecture-implementation-status.md)。

## 验收结果

| 检查 | 实际结果 |
|---|---|
| 整仓 Release 非增量构建 | 0 错误，45 警告 |
| PlcMcp.Engineering.Tests | 1038 通过，0 失败，5 跳过，共1043 |
| PlcMcp.Tests | 1057 通过，0 失败，2 跳过，共1059 |
| 合计 | **2095 通过，0 失败，7 跳过，共2102** |
| 独立 framework-dependent publish | 成功，net8.0；deps/runtimeconfig 存在 |
| 发布包真实 stdio 进程 | initialize、工具注册、工程 Schema、默认原生 build 拒绝、UTF-8 点位、通知无响应、越界拒绝、只读配置检查通过 |

运行环境：Windows，.NET SDK 10，目标 net8.0；本机缺 .NET 8 Runtime，执行时显式 `DOTNET_ROLL_FORWARD=LatestMajor`，测试运行器实际使用 .NET 10.0.8。没有调用真实模型 API或连接物理 PLC。

七项跳过为既有需要本机软件/显式真实环境的测试：Engineering 的 RealInjection、RealLoop_RunStopControlWords 及三项 ClosedLoop_RealSimulator；Server 的 KeyenceDeploy_LiveScript_Smoke_OnProjectCopy 和 RealChain_GenerateOpenCompileMonitor_OnLocalAutoShop。不将跳过计为通过。

## GitHub CI 可移植性复核

首次主干合并提交 `744c0f3c71cc22bd7273fb696c2b2793a937d2ad` 的 [GitHub CI](https://github.com/xzcnmb/PLC-AI-Assistant/actions/runs/46204214722) 构建通过、测试失败，共三条：ST 完整快照的预期文本受 checkout 的 CRLF 影响；两条 Doctor/Worker 单元测试依赖执行机真实安装 MicroWIN SMART。上表及文末指纹对应此前本地冻结快照，不作为该次 CI 通过证据。

本次仅将 ST 预期文本显式规范为 LF，继续严格比较生成器的完整 LF 输出；Worker 使用已有 `IVendorDoctor` 的测试私有替身，不修改生产检测逻辑。成功路径额外核对独立只读副本及原文件/副本/解析结果三方 SHA-256；新增未安装时返回 Unsupported、不建工作目录且原字节不变的负例。真实 Doctor 测试仍核对十个厂商和免责声明，安装报告按执行机实况验证。

修复后的444文件源码快照在 `%TEMP%\plcmcp-ci-20261129-ec977b49f20a4a15b04d5dcfa7d969bd` 独立构建；两份修复测试源显式使用 CRLF，覆盖 Windows checkout 条件。结果为：

| 检查 | 本次结果 |
|---|---|
| 整仓 Release 非增量构建 | 0 错误，45 警告 |
| PlcMcp.Engineering.Tests | 1039 通过，0 失败，5 跳过，共1044 |
| PlcMcp.Tests | 1057 通过，0 失败，2 跳过，共1059 |
| 合计 | **2096 通过，0 失败，7 跳过，共2103** |
| CI 尾段独立 kv-uia Release/net48 构建 | VS MSBuild 17.4.0，0 错误，0 警告；临时 bin/obj |
| Antigravity 复审 | `task_631_c8c9` / `t_632_adf4`，0 个 P0/P1/P2 新增缺陷 |

新测试比首次本地快照增加一条未安装负例，未将任何既有测试改为跳过。生产源码未改变，发布包握手仍引用首次快照的独立实测；本次未重复发布包验收。[主干 GitHub CI](https://github.com/xzcnmb/PLC-AI-Assistant/actions/workflows/ci.yml?query=branch%3Amain) 以推送后对应提交的实际 run 为准，历史红 CI 和原始冻结证据保留。

| 本次日志/清单 | SHA-256 |
|---|---|
| ci-release-build.log | 297a5f6bb200d0f21503e7ca37d4c54998b0aed8d29203180191107a35ae5b62 |
| ci-release-tests.log | d595b71f0299c9ec4f852d0b856081856f65c14bf7f42f80c5f514e823c324a4 |
| ci-source-snapshot-manifest.json | 3a80893deea0b59c19e82c7fd337467005cd3abbd75552767923a56fc0419472 |

## 可复现构建

集中验收保留于本机 `%TEMP%\plcmcp-final-20261129-d45a068aae6442509e8675d0ad938463`，包括冻结源快照、日志、TRX 和本地发布目录；不会上传包含第三方 XSD 的二进制。默认 Server 输出被已有服务锁定，因此未覆盖默认输出或终止他人进程。

先运行 `scripts/Initialize-PlcopenTc6Schema.ps1`。独立验收目录的 Validation.props 为：

```xml
<Project><PropertyGroup>
  <BaseOutputPath>$(MSBuildThisFileDirectory)tests\$(MSBuildProjectName)\bin\</BaseOutputPath>
  <BaseIntermediateOutputPath>$(MSBuildThisFileDirectory)obj\$(MSBuildProjectName)\</BaseIntermediateOutputPath>
  <MSBuildProjectExtensionsPath>$(BaseIntermediateOutputPath)</MSBuildProjectExtensionsPath>
  <DefaultItemExcludes>$(DefaultItemExcludes);**/bin/**;**/obj/**;**/binRelease/**</DefaultItemExcludes>
</PropertyGroup></Project>
```

将 profiles/ 与 schemas/ 复制到验收根，保留 tests/项目/bin/Release/net8.0 的相对布局。从冻结源根执行（`$validationRoot` 指向独立验收目录）：

```powershell
$env:DOTNET_ROLL_FORWARD = 'LatestMajor'
dotnet build PlcMcp.slnx -c Release --no-incremental -m:1 "-p:DirectoryBuildPropsPath=$validationRoot\Validation.props"
dotnet test PlcMcp.slnx -c Release --no-build --no-restore -m:1 "-p:DirectoryBuildPropsPath=$validationRoot\Validation.props" --logger trx --results-directory "$validationRoot\frozen-test-results" --verbosity normal
dotnet publish src/PlcMcp.Server/PlcMcp.Server.csproj -c Release --no-build --no-restore "-p:DirectoryBuildPropsPath=$validationRoot\Validation.props" -o "$validationRoot\publish-frozen"
python scripts/smoke_test.py "$validationRoot\publish-frozen\PlcMcp.Server.dll"
```

共享工作树的并行变异验证曾使前两次集中测试编入临时削弱的守卫，不能作为最终结果。最终运行使用441文件的冻结快照与独立 bin/obj；该快照全量通过。通过后导出 handler 和对应测试仅校正重复键注释，主会话核对差异无执行逻辑变化。

## 实际覆盖

- 真实 MCP Router：结构化需求→规划→保存→LD/ST Lowering→完整程序八场景及 Level 0→65网络七页 SVG→PLCopen TC6 LD XML→审查 ZIP。核对真实 TC6 LD/TON、完整节点、来源及各条目 SHA-256。
- 完整工件引用保留客户端输入预算；同项目受控路径、SHA、链接、Schema/变量与全程序校验；仿真全程序/扫描/trace 总预算。
- Job JSON/深度/引用归属在入队与重放双重校验；对象型预览审计；导出坏存储与坏请求区分、分发前重复键拒绝。
- Diff 稳定摘要与生命周期身份分离；实际持久源哈希；外部人工验证器和一次消费绑定候选/目标/轮次；源变更及删除拒绝且不重建；Store 精确错误码保留。
- Schema 初始化：官方首次下载、双SHA和大小、已有正确文件幂等、错哈希拒覆盖、provenance篡改拒绝；CI 已在构建前接入。

## 日志与发布包指纹

以下 SHA-256 对应本次冻结快照验收，而不是可分发二进制许可声明：

| 文件 | SHA-256 |
|---|---|
| release-build-frozen.log | d5876ccfd2565bccfaecb12d3fc7aa5392c7238f95c3e66bf69ac1f33174a585 |
| release-tests-frozen.log | 1ed31f72a68dca6dae358436ecf2a043c2ae50481675f7f77e32b991d4d64cb9 |
| source-snapshot-manifest.json | f344925c54c721460a9314f7268e4e668a52a0920996c0b3cc29f85f13b5683f |
| PlcMcp.Server.dll | 4e7c9941f0900af2bb218431f424a03dce31efca899288d6afba02eebb708b65 |
| PlcMcp.Engineering.dll | cb1a4bb5cd140144721c09fde4e6f8eb665c763ed40e1040232cd128665279df |
| PlcMcp.Server.deps.json | ca54c9d0cce8be753e71c850c6a25131af2f985e0c7f2affe92a4a88a4439749 |
| PlcMcp.Server.runtimeconfig.json | 28329cf08f6505e73806b17558b187c02f0c1c516fe47ebfb7a013d082aaa306 |

官方 XSD 保持本地忽略，Git 只包含来源记录和校验脚本；临时检索收据已移出工作树。PLCopen XML/SVG/Mock/仿真均不是原生可编辑 LD、原厂编译或现场安全验证。默认原生 build 保持 Unsupported，审查 ZIP 保持 pending/not_verified。
