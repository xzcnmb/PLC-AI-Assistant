# 汇川功能交接：GitHub 拉取、异机实测与智能体修复

本文用于接手当前汇川离线工程复用工作。阅读者不需要本次聊天历史；先确认代码版本，再在新电脑重新收集证据。**旧机器通过不等于新机器通过，mock 测试不等于厂商 IDE 验收。**

基线实测日期：2026-11-30。交接编写时分支为 `main`，工作树基础 HEAD 为 `78b6be8ae9c9495fb34d1c42bad7a7bf0682a7dc`，存在大量本轮未提交变更；该 HEAD **不是包含本轮实现的交付提交**。提交并推送后，应在新电脑记录实际拉到的提交号。

2026-12-01 全局集成补充：本文的“未提交/未推送”描述保留为 2026-11-30 历史背景。当前交付以 [全局交接文档](global-handoff.md) 及实际 GitHub main 提交为准；汇川专项历史证据独立保存在 [汇川核验基线](inovance-verification-baseline.md)，避免覆盖主线的全项目基线。

## 1. 在原电脑准备 GitHub 交付

当前助手仅编写和修改本地文件，未执行 Git 提交、推送或发布。其他电脑只能 clone/pull 已提交并推送的内容；只提交本文、遗漏下面的未跟踪源码，会导致交接不可复现。

在原电脑由操作者审查并提交本轮所需文件，避免把无关工作一并提交：

| 需核对纳入提交的内容 | 作用 |
|---|---|
| `src/PlcMcp.Engineering/Inovance/**` | AutoShop/H3U、InoProShop、Doctor、Process、Workspace、Evidence、Jobs |
| `src/PlcMcp.Server/Governance/InovanceReuseConfigurationFile.cs`、`ServerGovernanceServices.cs` | 本地显式配置、后端装配 |
| `src/PlcMcp.Server/Mcp/McpToolRouter.InovanceReuse.cs`、`McpToolRouter.cs`、`Program.cs` | 四个 MCP 工具、启动开关、退出清理 |
| `src/PlcMcp.Server/Governance/AutoShopInjectTools.cs`、`AutoShopLoopbackMonitor.cs` | 工件证据、读取来源、同工程重开文件锁修复 |
| `tests/PlcMcp.Engineering.Tests/Inovance*Tests.cs`、`tests/PlcMcp.Tests/Inovance*Tests.cs`、`AutoShopEvidenceTests.cs`、`AutoShopInjectToolsTests.cs` | 单测、集成边界、mock 和 opt-in 用例 |
| `tools/InovanceAutoShop/**`、`tools/InoProShopReuse/**` | 受约束 Python 包装器/驱动、固定上游源码、许可与来源 |
| `tools/AutoShopInjectBridge/build.cmd`、`tools/AutoShopInjectBridge/src/injector/AutoShopInjectBridgeInjector.cpp` | 原生桥构建与新 TEMP 目录初始化修复 |
| `profiles/inovance-reuse.example.json`、`THIRD-PARTY-NOTICES.md` | 默认关闭示例配置、第三方许可 |
| 本文、`docs/inovance-verification-baseline.md`、`docs/inovance-reuse-*.md`、`docs/inovance-mcp-reuse-research.md`、README 入口 | 契约、结果、使用与交接说明 |

表中的路径模式用于审查，不是要求无差别 `git add .`。可用以下命令核对；修改/未跟踪状态与真正进入提交的文件是两回事：

```powershell
git status --short
git diff --stat
git diff --check
git ls-tree -r --name-only HEAD -- src/PlcMcp.Engineering/Inovance tools/InovanceAutoShop tools/InoProShopReuse docs/inovance-handoff.md
```

**不会随代码自动迁移的内容：**

- AutoShop/InoProShop 安装、许可证和厂商 DLL；由新电脑操作者自行准备合法软件。
- `%LOCALAPPDATA%\AutoShopInjectBridge-run` 等目录中的本机原生桥二进制；应从已审查源码在新电脑构建。
- 本次会话 scratch 中的临时工程、C# smoke harness、日志、TRX、原始证据 JSON；仓库仅记录结果摘要，不应假定这些文件可从 GitHub 取得。
- `profiles/local*.json`、`data/`、`artifacts/`、`bin/obj` 等被忽略的配置、状态和产物。不要提交真实用户工程、厂商二进制、凭据或本机私有配置。
- 原电脑外部的 `D:\技术架构方案.md` 不在仓库内；继续工作的工程约束以仓库契约和本文为入口，不能假定该外部路径存在。

## 2. 已完成什么，哪些仍未完成

| 项目 | 原电脑实际结果 | 新电脑应如何判断 |
|---|---|---|
| Release 构建 | 成功，无编译错误；仍有 nullable/xUnit analyzer 等警告 | 新电脑重新 restore/build，保留完整日志 |
| .NET 全量回归 | 1197 通过、0 失败、6 跳过；其中 Server 测试 441/1，Engineering 测试 756/5 | 测试数是此快照参考值；新提交可能增减，跳过不算实测通过 |
| Python 单测 | AutoShop wrapper 35 通过，InoProShop driver 60 通过 | `py -3`，原电脑 Python 3.11.9；不要求 `python` 已在 PATH |
| AutoShop 4.12 GUI 离线链 | 模板复制生成、打开、编译工件、同目录重开通过 | 只对新工作副本测试；工件出现不证明完整块覆盖/零错误诊断 |
| H5U daemon | 完整 Simulator 副本启动；502/12939 健康；probe 与 D100/M0/X0/R100 读取为 Good | 只连接新启动副本的回环端口，结束后清理自有 PID |
| vendor monitor | 调用回执成功，`Delivered=0`，返回 Unsupported | 继续保留 Unsupported，不把默认 0 当成已交付值，不静默转为 Modbus |
| 新 AutoShop/H3U native 后端 | 本机四个 DLL 与固定 4.10.2.4 profile 不匹配，Doctor 返回 `native_runtime_unavailable` | 正常门禁结果；原生操作必须拒绝，不能改哈希绕过 |
| InoProShop | 驱动与 mock/单元测试完成；未确认可用本机 IDE，真实 ScriptEngine 未验 | 先确认实际安装、版本、profile 和 driver hash，再做工作副本联测 |
| 原生 LD 语义、编译器零错误、生成程序执行、实体设备 | 未验收 | 不得从模板、工件、ACK 或历史文档推导通过 |

本轮还修复了实测发现的 `.hcp` 文件锁问题：同目录重开必须先结束当前自有 IDE 会话，再从 `.hcpp` 生成新 `.hcp`。回归用例 `OpenProject_SecondCall_StopsPreviousInstance` 以独占句柄模拟文件锁。

独立只读 QA 对主要复用模块未发现 P0–P3 缺陷；少量 P4 建议包括属性查询异常时的更严格路径拒绝、可选空文本参数的一致性和注释编号。这不是对所有厂商/版本的认证，也未覆盖后来由主智能体修复的文件锁改动的独立二次审查。

详细历史及最新追加段见 [汇川核验基线](inovance-verification-baseline.md)，配置/操作语义见 [复用使用说明](inovance-reuse-usage.md)，强制约束见 [复用契约](inovance-reuse-contracts.md)。README 和更早逆向报告存在范围更宽的历史描述；跨机验收以当前提交、实际返回和新证据为准。

## 3. 两套 AutoShop 入口必须分清

| 入口 | 启用方式 | 实现位置与用途 |
|---|---|---|
| 新离线复用工具 `plc_inovance_*` | `--inovance-reuse-config <绝对配置路径>` | H3U 固定社区 profile、InoProShop 驱动、持久化作业、失败关闭的编译证据 |
| 既有 AutoShop GUI/H5U 工具 `plc_autoshop_*` | `--autoshop-bridge` | AutoShop 4.12.0.2 x86 注入桥、离线工程、模拟器、显式来源监控 |

`autoShopInstallDirectory` 只配置新复用后端的安装位置；**不会**改变旧 GUI/H5U launcher 的默认路径。`--autoshop-bridge-path` 是 ITP 注册路径，不是 AutoShop.exe 路径。`PLCMCP_INJECT_RUN` 只控制构建输出目录，不会让运行时自动使用新的路径。

旧 GUI/H5U 默认路径仍含 `D:\Inovance Control\AutoShop`。换路径时应通过 `AutoShopInjectToolsOptions.AutoShopExecutablePath`、`InjectorExecutablePath`、`BridgeDllPath`，以及 `AutoShopSimulatorOptions.DaemonPathCandidates` / `SimulatorLauncherOptions.ExecutablePath` 显式配置临时 harness。当前 CLI 没有对应的任意安装路径参数；不要虚构开关，不要为迁就旧路径移动/覆盖厂商安装。

## 4. 新电脑环境准备

原仓库 README 给出的地址是 `https://github.com/xzcnmb/PLC-AI-Assistant`。新目录可按下面的示例获取；如本轮代码推送到其他仓库/分支，以操作者实际发布位置为准。

```powershell
git clone https://github.com/xzcnmb/PLC-AI-Assistant.git 'C:\work\PLC-AI-Assistant'
```

已有 clone 时先进入该目录并检查 `git status --short`，确认本地修改已妥善保存后再执行 `git pull --ff-only`。若拉取不能 fast-forward，先查明分支关系，不执行强制覆盖。拉取后检查第 1 节的交付文件确实位于当前提交中。

推荐 Windows x64 的普通交互式桌面会话。AutoShop 注入链本身为 x86；无桌面/服务会话的窗口探测不能视为 GUI 实测。不要预先以管理员权限运行来掩盖路径/权限问题。

| 环境 | 使用范围 |
|---|---|
| Git | 拉取源码并记录提交、分支和本地改动 |
| .NET SDK | 主工程 net8.0，方案为 `.slnx`；原电脑 SDK 10.0.300。优先使用同代已验证 SDK，较旧 SDK 不识别 `.slnx` 属工具链问题 |
| .NET 8 runtime | 建议匹配目标框架；缺失时可在本次进程设置 `DOTNET_ROLL_FORWARD=Major` 重现原电脑测试条件，并记录实际运行时 |
| .NET Framework 4.8 targeting pack | 完整方案含既有 net48 x86 GX Works3 worker；缺失会影响全方案构建，不要因此改动三菱模块或升级框架 |
| Python 3 | 原电脑 3.11.9；包装器/驱动 Python 单测用标准库 unittest，正常流程不需安装上游 MCP 服务 |
| VS2022 C++ v143、x86 工具和 SDK | 仅构建 AutoShop 原生注入桥等工具时需要 |
| 厂商软件 | 真实 IDE/模拟器测试需要；普通离线单测不需要安装厂商软件 |

以下命令均为 **Windows PowerShell**，先进入新电脑仓库根目录。变量只作用于当前会话；关闭窗口即可结束本轮环境覆盖。

```powershell
# 换成你的实际 clone 目录；不要照搬原电脑盘符。
Set-Location 'C:\work\PLC-AI-Assistant'
$repo = (Resolve-Path '.').Path
$runRoot = Join-Path ([IO.Path]::GetTempPath()) ('plcmcp-validation-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $runRoot | Out-Null
$env:TEMP = Join-Path $runRoot 'tmp'
$env:TMP = $env:TEMP
New-Item -ItemType Directory -Path $env:TEMP | Out-Null
$env:PYTHONDONTWRITEBYTECODE = '1'

# 保持本轮为离线回归，不全局启用厂商实测用例。
Remove-Item Env:PLCMCP_LOCAL_SIMULATOR -ErrorAction SilentlyContinue
Remove-Item Env:PLCMCP_SIMULATOR_RESULT_PATH -ErrorAction SilentlyContinue

git rev-parse HEAD
git status --short
dotnet --info
py -3 --version
```

把提交号、工作树差异、系统版本、`dotnet --info`、Python 版本和 `$runRoot` 写入你的测试记录。若缺 .NET 8 runtime 且已决定重现原电脑条件，再执行 `$env:DOTNET_ROLL_FORWARD = 'Major'`；不要用 `setx` 改全局环境。安装缺失工具由操作者决定，不应由修复智能体擅自安装。

## 5. 第一步：构建与离线回归

新 checkout 必须先 restore，再用 `--no-restore`；不能照搬已有 obj/cache 的原电脑命令顺序。

```powershell
dotnet restore .\PlcMcp.slnx --nologo 2>&1 | Tee-Object (Join-Path $runRoot 'restore.log')
if ($LASTEXITCODE -ne 0) { throw 'restore failed; inspect restore.log' }

dotnet build .\PlcMcp.slnx -c Release --no-restore --nologo 2>&1 | Tee-Object (Join-Path $runRoot 'build.log')
if ($LASTEXITCODE -ne 0) { throw 'build failed; inspect build.log' }

dotnet test .\PlcMcp.slnx -c Release --no-build --no-restore --nologo --results-directory (Join-Path $runRoot 'test-results') --logger trx 2>&1 | Tee-Object (Join-Path $runRoot 'tests.log')
if ($LASTEXITCODE -ne 0) { throw 'tests failed; inspect tests.log and TRX' }

py -3 -m unittest discover -s .\tools\InovanceAutoShop\tests -p 'test*.py' -v 2>&1 | Tee-Object (Join-Path $runRoot 'python-autoshop.log')
if ($LASTEXITCODE -ne 0) { throw 'AutoShop wrapper tests failed' }

py -3 -m unittest discover -s .\tools\InoProShopReuse\tests -p 'test*.py' -v 2>&1 | Tee-Object (Join-Path $runRoot 'python-inoproshop.log')
if ($LASTEXITCODE -ne 0) { throw 'InoProShop driver tests failed' }
```

如果只因 net48 targeting pack 缺失而阻塞全方案，可单独构建 `src/PlcMcp.Server/PlcMcp.Server.csproj`，并分别运行两个测试项目以收集汇川结果；报告必须注明“未完成全方案构建”，不可将局部成功写成全量成功。

普通单测先通过，再运行真实软件。修复单项问题时可用 `--filter 'FullyQualifiedName~具体测试名'` 聚焦，修复后重跑相关测试和必要回归。不要删断言、改 expected 值或跳过失败用例来制造通过。

## 6. 第二步：生成新电脑本地配置，先跑 Doctor

新后端完整说明见 [复用使用说明](inovance-reuse-usage.md)。`profiles/inovance-reuse.example.json` 内的 D:/E: 路径属于原电脑样例，不能直接用。以下生成的 `profiles/local.inovance-reuse.json` 被现有 `.gitignore` 忽略。

```powershell
# 改成实际安装目录。只读检查，不移动/修改厂商文件。
$installDir = 'C:\Inovance Control\AutoShop'
if (-not (Test-Path -LiteralPath (Join-Path $installDir 'AutoShop.exe'))) {
    throw 'Set installDir to the actual AutoShop installation'
}
$pythonExe = (& py -3 -c 'import sys; print(sys.executable)').Trim()
if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $pythonExe)) {
    throw 'A real Python executable is required'
}
$configPath = Join-Path $repo 'profiles\local.inovance-reuse.json'
if (Test-Path -LiteralPath $configPath) { throw 'Keep the existing local config; choose a new local*.json filename' }
$config = [ordered]@{
    workspaceRoot = Join-Path $runRoot 'workspace'
    stateRoot = Join-Path $runRoot 'state'
    pythonExecutablePath = $pythonExe
    autoShopWorkerPath = Join-Path $repo 'tools\InovanceAutoShop\autoshop_worker.py'
    autoShopProfilePath = Join-Path $repo 'tools\InovanceAutoShop\upstream\src\autoshop_mcp\native\profile.json'
    autoShopInstallDirectory = $installDir
    enableOfflineBuild = $false
    timeoutSeconds = 120
    maxOutputBytes = 4194304
}
[IO.File]::WriteAllText($configPath, ($config | ConvertTo-Json -Depth 5), [Text.UTF8Encoding]::new($false))
Get-FileHash -LiteralPath $config.autoShopProfilePath -Algorithm SHA256
```

固定 profile 预期 SHA-256：

```text
156ccb3094b2fa59f148a8af54b2eaa5a9dab3e32e6893c9c29b10a19318d7f0
```

若新 checkout 的 profile 摘要不同，先排查拿错提交、文件变化和 checkout 换行转换；维持已审查文件的精确字节。不要重算固定 pin、关闭校验，或用 PowerShell 5 的 `git show ... > profile.json` 随意重写编码。

启动 MCP 服务的命令如下；服务是 stdio 进程，启动后等待 MCP 客户端输入是正常行为，不是 HTTP 服务器：

```powershell
$serverDll = Join-Path $repo 'src\PlcMcp.Server\bin\Release\net8.0\PlcMcp.Server.dll'
& dotnet $serverDll --inovance-reuse-config $configPath
```

MCP 客户端启动同一命令并带上所需进程环境，用 `tools/list` 确认出现四个 `plc_inovance_*` 工具。第一个调用应为只读 Doctor：

```json
{"name":"plc_inovance_submit","arguments":{"backend":"autoshop-h3u","operation":"doctor"}}
```

这是 `tools/call` 的参数对象。拿到实际 `jobId` 后，用 `plc_inovance_get_job` 查询 `{ "jobId": "实际返回值" }`，不要重复 submit。检查最终 `result.success/code/message/data/outcomeUnknown/nativeCompiled`，并保存完整结果。作业完成仅表示调用结束，不表示原生编译可用。

Doctor 失败也不自动说明非原生读工程不可用；依据操作白名单和失败码逐项判断。`enableOfflineBuild=false` 保持默认。需要修改/构建时，在明确范围后开启，并始终使用新目标副本；`workspaceRoot` 与 `stateRoot` 必须分离。

InoProShop 应单独设置实际 exe、**文件版本**、真实 profile 名、driver 绝对路径及 SHA-256。其 `doctor` 为静态检查，其他 IDE operation 都需离线构建开关。Python 单测通过不证明 IronPython/ScriptEngine 兼容；驱动目前不以单独诊断 JSON 宣称 `nativeCompiled=true`。

## 7. 第三步：本机真实 AutoShop/H5U 验证

### 7.1 先识别二进制与原生桥

GUI 注入链版本锁定 AutoShop V4.12.0.2 x86，原电脑 exe 文件版本为 `4, 12, 0, 0`。窗口/产品版本和文件版本应分别记录。仅文件名或版本字符串相同不证明内部地址相同；不同 exe 摘要时不要盲目复用硬编码调用地址，应报告兼容性缺口并另行验证。

原电脑身份参考（不是要求所有新版本都具有这些摘要）：

| 对象 | SHA-256 |
|---|---|
| AutoShop.exe | `22efbe0e08e31f376fd83846ceaf66d9808386d75727facdf66da6242392031e` |
| Simulator/h5u_daemon.exe | `abfb982cbb1df44f8df83f8ab83734e68b5df5dc5ff0af97cd1bbf111b41e2bd` |
| Template A1.hcpp | `3f1a26178a85bc7448418f0fd8c75e5bead247929aa433022a9ec5d8ceabf2b6` |
| 本轮观测的 SBR_001.compile（480 字节） | `58113ff2b697950288748c8281ebce0e1d995d6413e0a5a0cc4748fa13146477` |

编译工件摘要只用于复核本轮旧证据，不能硬编码为新工程的预期结果。

原生注入桥说明：[AutoShopInjectBridge](../tools/AutoShopInjectBridge/README.md)。在原生工具链具备后，可单独执行以下构建命令，它不会启动 AutoShop：

```powershell
cmd.exe /d /c tools\AutoShopInjectBridge\build.cmd
if ($LASTEXITCODE -ne 0) { throw 'native bridge build failed' }
```

当前脚本固定查找 `C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Auxiliary\Build\vcvarsall.bat`。其他 VS 版本/BuildTools 安装可能找不到；将其作为工具链路径问题交给智能体做最小兼容修复，不安装软件、不改厂商文件、不改写桥行为。输出路径若含空格，还需检查脚本中未完整加引号的 `cl /Fo /Fe /Fd` 参数；原电脑未验证所有路径组合。

默认产物在 `%LOCALAPPDATA%\AutoShopInjectBridge-run`：`AutoShopInjectBridgeInjector.exe`、`AutoShopInjectBridge.dll`、`BridgeTestHost.exe`。`BridgeTestHost.exe` 与 [AutoShopNativeBridge](../tools/AutoShopNativeBridge/README.md) 的 `TestHost.exe` 不是同一个程序，也不是 H3U 上游 native `host.exe`；三者不能混用。

### 7.2 推荐：显式路径的隔离 smoke harness

本轮真正执行的是引用当前 Server/Engineering 的临时 .NET harness，**不在 Git 仓库中**。异机接手智能体应根据下面契约，在 `$runRoot\harness` 新建小型 console 项目复现，不需要原电脑 scratch 文件，也不需要另建平台。项目引用本 checkout 的 `src/PlcMcp.Server/PlcMcp.Server.csproj`；显式指定编译文件或放入独立目录，避免默认 glob 把其他临时 `.cs`/`obj` 纳入编译。

1. 只读记录 exe 文件版本、PE 位数、exe/模板/安装 daemon 哈希。检查进程及 502/12939 端口；如已有实例/监听，拒绝附加或抢占，不停止用户进程。
2. 用 `AutoShopRuntimeDoctor.InspectAsync(installDir, profilePath)` 保存真实 H3U 静态报告；mismatch 时不走新 native 后端。此门禁与旧 GUI 工件链分开判断。
3. 将**整个**安装 `Simulator` 目录复制到全新 `$runRoot\simulator-copy`。不能只复制 exe，也不能从安装目录的 `app/default` 启动以免写回安装数据。副本 daemon hash 应与安装源一致。
4. 用 `SimulatorLauncherOptions { ExecutablePath = copiedDaemon }` 创建 `SimulatorLauncher`，依次 `EnsureRunningAsync`、`CheckHealthAsync`；用 `SimulatorProbe` 的 FC1/2/3/4 读取及 `InovanceModbusTcpAdapter.ReadAsync` 读取 D100/M0/X0/R100。可选 native TestHost 未提供时明确跳过。记录实际值、Quality、错误、延时；在 `finally` 中只清理自己启动的实例。
5. 创建 `AutoShopInjectTools(stateDir, options)`，显式设置 options 的 `AutoShopExecutablePath`、`InjectorExecutablePath`、`BridgeDllPath`、`OwnedPidJournalPath`。后两者分别使用新电脑桥产物与本轮 scratch 日志；不要借用旧会话 journal。
6. 查找新电脑实际 `Template A1.hcpp`（原电脑在 `Template_Project/English/Library_Template/Template A1`，不保证异机布局相同）。以新目录调用 `GenerateProjectAsync(projectDir, null, null, null, null, templatePath, null)`；必须 `Success` 且 round-trip 通过。
7. `OpenProjectAsync(projectDir)` 成功后调用 `CompileAsync()`。必须有发生变化、稳定且可解密的 `.compile`，相对路径/长度/SHA-256 齐全，`PollTimedOut=false`。提交回执或 `.foid` 单独出现不算通过；不得宣称这已证明编译器零错误。
8. 再次调用 `OpenProjectAsync(projectDir)`，必须同工程重开成功；失败时检查旧自有会话是否先释放 `.hcp` 锁。**不在 harness 里手动补一次 stop 来掩盖此 API 的生命周期问题。**
9. 用 `AutoShopSimulatorServices(stateDir, new AutoShopSimulatorOptions { DaemonPathCandidates = new[] { copiedDaemon } })` 启动自有模拟器副本；如果第 4 步的 launcher 已启动 daemon，先完成其 cleanup。再次核对真实进程路径与端口归属。
10. 调用 `MonitorReadAsync("D100,M0", "modbus")`，断言结果、标签数和每项质量；再调用 `MonitorReadAsync("D100,M0")` 保存 vendor 报告。`Delivered=0` 必须为 Unsupported，不能把 call receipt 写成成功值交付。
11. `finally` 中调用 `tools.StopOwnedAsync()`，若该 simulator service 新启动了 daemon，则调用 `simulator.StopAsync(null)`；即使中途断言失败也必须清理。用 PID、exe 路径和启动时间核对归属，不执行裸 `taskkill /IM AutoShop.exe`。
12. 完成后复算源模板、原始 exe/daemon 哈希；检查进程及端口释放，把每一步结果、异常和 cleanup 写入一个 JSON。读取 0 只证明本轮读请求成功，未覆盖非零读回、生成程序装载或执行；需要这些证据时另行限定任务，不能偷加写操作。

这段是临时 harness 的重建契约，不是声称仓库已经提供一键跨机 smoke 脚本。重建后先编译，再运行；不要在测试期间修改原工程、厂商安装或全局用户配置。

### 7.3 不要全局打开 opt-in 后跑全量测试

`PLCMCP_LOCAL_SIMULATOR=1` 会启用多种不同副作用的测试：

| 测试 | 当前行为 | 本交接范围 |
|---|---|---|
| `AutoShopSimulatorTests.ClosedLoop_RealSimulator_FullChain_RecordsEvidence` | 启动默认路径 daemon 并只读探测 | 默认安装目录可能可写，改用显式 scratch 副本 |
| `AutoShopInjectToolsTests.RealChain_GenerateOpenCompileMonitor_OnLocalAutoShop` | 旧默认安装路径；模拟器 D100 FC6 写入 `0x1234` 后读取 | 不符合本次纯只读 smoke 流程，不直接照搬 |
| `InjectBridgeTests.RealLoop_RunStopControlWords_OnLocalSimulatorDaemon` | 真正向本地 daemon 发送 RUN/STOP 控制字 | 本交接禁止运行 |
| `InjectBridgeTests.RealInjection_AgainstLocalAutoShop_InstanceStartsAndBridgeAnswers` | 某些前置缺失分支会直接 return | 测试显示 Passed 也必须复查有没有真正启动/握手 |

如后续另有授权运行某个原用例，应先检查该提交的源码并用 `--filter` 精确选择，在单独子进程设置 opt-in，结束后清除。本文的推荐流程保持 opt-in 关闭，通过隔离 harness 验证公共 API。

## 8. 常见失败：交给哪个实现修复

| 症状/失败码 | 先收集什么 | 首查实现/处理 |
|---|---|---|
| SDK 不识别 `.slnx`、`NETSDK*`、缺 framework references/runtime | `dotnet --info`、完整 restore/build 日志 | 工具链/targeting pack；不升级业务工程规避 |
| `Configuration rejected`、配置组不完整/路径相交 | 脱敏 local JSON、实际绝对路径 | `InovanceReuseConfigurationFile.cs`；按示例修配置 |
| `plc_inovance_*` 不出现 | MCP 启动 args、tools/list | `Program.cs`、`ServerGovernanceServices.cs`、`McpToolRouter.InovanceReuse.cs`；缺显式开关时不出现是预期 |
| `profile_fingerprint_mismatch` / `native_runtime_unavailable` / `unsupported` | profile hash、四个 DLL expected/actual、版本 | `AutoShopRuntimeDoctor.cs`、`AutoShopReuseBackend.cs`；真实版本不匹配是预期拒绝，不改 pin |
| 找不到 injector/bridge/厂商软件 | 本机 build 输出、实际 exe 路径 | `build.cmd`、`InjectLauncher.cs`、`AutoShopInjectToolsOptions`；构建/运行路径要同时正确 |
| 新 TEMP 下配置初始化失败 | injector stderr、pending 配置父路径 | `AutoShopInjectBridgeInjector.cpp`；保留目录创建失败的真实错误 |
| 工程打开 `PropertyLoadFailed` 等分类失败 | DialogEvidence、窗口标题、工作副本文件及源 hash | `AutoShopInjectTools.cs`、ProjectFormat/Uia；不改模板骗过分类 |
| `.hcp` sharing violation，同工程第二次打开失败 | 第一次 PID、同路径、ownership cleanup | `OpenProjectCoreAsync` 及文件锁回归测试 |
| `build_evidence_failed` / `compile_evidence_unverified` | 原始 worker JSON、逐 pass log、工件 manifest/重新 hash | `ReuseBuildEvidenceVerifier.cs`、`EvidencePassLog.cs`；诊断 JSON/rc=0 不可替代机器输出 |
| `source_changed` / `outcome_unknown` / 取消、输出超限 | 源快照前后、作业记录、stdout/stderr/进程身份 | Workspace、Process、Jobs、两后端；先核对未知结果，不自动重放 |
| Modbus Bad/timeout、502/12939 占用 | 监听进程/路径、返回帧、Quality/Error | SimulatorLauncher/Services、`AutoShopLoopbackMonitor.cs`、`InovanceModbusTcpAdapter.cs`；不连接远端 PLC 替代 |
| vendor `CallReceiptSucceeded=true` 但 `Delivered=0` | vendor 完整 JSON 与 Modbus 来源分开的结果 | 当前已知缺口；不能用 Modbus 成功覆盖 vendor 失败 |
| InoProShop ScriptEngine/API 不兼容 | 精确文件版本、profile、driver hash、IDE 输出 | `InoProShopReuseBackend.cs`、`offline_driver.py`；不虚构 API，不把 mock 当真实支持 |

仓库内入口地图：

- [工程复用契约与公共类型](../src/PlcMcp.Engineering/Inovance/ReuseContracts.cs)
- [配置加载](../src/PlcMcp.Server/Governance/InovanceReuseConfigurationFile.cs)、[MCP 路由](../src/PlcMcp.Server/Mcp/McpToolRouter.InovanceReuse.cs)
- [H3U Doctor](../src/PlcMcp.Engineering/Inovance/Doctor/AutoShopRuntimeDoctor.cs)、[AutoShop 后端](../src/PlcMcp.Engineering/Inovance/AutoShop/AutoShopReuseBackend.cs)
- [InoProShop 后端](../src/PlcMcp.Engineering/Inovance/InoProShop/InoProShopReuseBackend.cs)、[Python 驱动](../tools/InoProShopReuse/offline_driver.py)
- [工作副本](../src/PlcMcp.Engineering/Inovance/Workspace/ReuseWorkspace.cs)、[进程运行器](../src/PlcMcp.Engineering/Inovance/Process/ReuseProcessRunner.cs)、[作业服务](../src/PlcMcp.Engineering/Inovance/Jobs/ReuseJobService.cs)
- [编译证据核验](../src/PlcMcp.Engineering/Inovance/Evidence/ReuseBuildEvidenceVerifier.cs)、[pass 日志核验](../src/PlcMcp.Engineering/Inovance/Evidence/EvidencePassLog.cs)
- [GUI 工程/编译/重开](../src/PlcMcp.Server/Governance/AutoShopInjectTools.cs)、[只读监控](../src/PlcMcp.Server/Governance/AutoShopLoopbackMonitor.cs)
- [AutoShop 包装器](../tools/InovanceAutoShop/autoshop_worker.py)、[上游来源与摘要](../tools/InovanceAutoShop/UPSTREAM.md)、[InoProShop 来源声明](../tools/InoProShopReuse/NOTICE.md)

## 9. 新电脑错误反馈模板

将以下内容交给修复智能体。日志/路径可脱敏，但要保留错误码、调用顺序、位数、版本、SHA-256、时间关系和最小目录结构；不要仅给一张“失败”截图。

```text
代码：仓库/分支/commit，git status，是否含本地改动
机器：Windows 版本/架构、交互式或服务会话
工具链：dotnet --info、Python 版本、VS/v143/SDK 情况
厂商：AutoShop/InoProShop 精确文件版本、产品/窗口版本、位数、exe hash
安装布局：实际安装目录、模板目录、simulator 路径
配置：启动 args、local JSON（脱敏）、driver/profile hash
范围：本次只允许离线工作副本 + 本地模拟器副本；没有实体 PLC 操作授权
阶段：restore/build/offline test/doctor/generate/open/compile/reopen/monitor/cleanup
操作：完整复现命令、MCP tool/arguments 或公共 API 顺序
期望：可观察的成功条件；不把“返回码0”写成编译验收
实际：code/message/outcomeUnknown/nativeCompiled/Quality/Delivered
证据：完整日志/TRX、原始 JSON、DialogEvidence、工件路径/大小/hash
完整性：源文件前后 hash、工作副本目录
清理：启动的 PID/路径/时间、清理返回、剩余监听与进程
最小复现：用非敏感模板/裁剪副本可复现的步骤
```

将结果保存到操作者自己的测试目录。会话 scratch 不永久保留；需要长期使用时由操作者归档脱敏证据。不应把厂商程序、完整私有工程或密钥上传到公开 Issue。

## 10. 可以直接复制给下一位智能体的任务提示

```text
请接手本 checkout 的汇川离线复用/AutoShop 功能，在本电脑复现实测错误并完成最小修复。

先读取 docs/inovance-handoff.md、docs/inovance-reuse-contracts.md、
docs/inovance-reuse-usage.md 和 docs/inovance-verification-baseline.md 的最新补充段，
检查本地 AGENTS.md（若有）、git status/diff 和实际拉取的 commit。
历史测试和旧机器证据仅作参考，必须以本机版本和实际输出重新判断。

任务范围：
- 保留现有 .NET 架构、MCP Router、治理及厂商边界；只改与具体缺陷相关的文件。
- 分清新 plc_inovance_* H3U/InoProShop 后端与旧 plc_autoshop_* GUI/H5U 后端。
- 路径/依赖/工具链先核对；不能猜不存在的 CLI 开关、IDE API 或 PLC 地址。
- 若当前环境有 YCE/检索门禁，按其规则先完成代码检索；没有该工具时使用可用本地搜索，
  如实说明限制，不伪造已检索/已通过。
- 不丢弃/覆盖其他未提交修改，不安装依赖，不修改全局配置，不提交/推送。

实测约束：
- 已授权离线工程与本地软件模拟器工作副本测试；不连接实体 PLC，
  不下载/Force/写寄存器/发送 RUN-STOP，不启用物理动作开关。
- 原工程、模板、安装目录只读；使用全新工作副本与完整 Simulator 副本。
- GUI/daemon 只操作自己启动并记录归属的 PID；失败、取消也必须清理。
- profile/DLL 不匹配必须失败关闭；不改 pin，不用新 hash 冒充已有兼容性。
- vendor Delivered=0 必须保留失败；不拿 Modbus 读值替代 vendor 真值。
- 编译证据不足不算成功，诊断 JSON 单独不算机器码；未知作业不得自动重放。

执行：
1. 根据下面提供的环境和日志定位故障阶段，给出有文件/行号依据的根因。
2. 在独立 scratch/harness 目录复现，避免默认 .cs glob 混入其他原型。
3. 修复具体错误；为非轻微逻辑/边界缺陷补充能复现故障的回归断言。
   不删除测试、放宽安全门禁或仅修改期望值来制造通过。
4. 运行相关构建/测试，之后按影响范围完成回归；真实 IDE 调用用显式路径。
5. 保留原始 JSON、日志、工件 hash、源前后 hash、PID/端口 cleanup 证据。
6. 更新核验文档并报告：根因、变更文件、真实命令/退出码/测试计数、
   本机实测结论、未验证项；不把环境不支持或未完成的结果标记为通过。

以下是本机环境、失败命令和原始证据：
（粘贴第9节反馈模板和日志）
```

## 11. 后续修复的完成标准与优先级

优先解决阻碍复现的工具链/路径问题、再解决有证据的功能错误。高价值实测项是本机原始 Doctor、新目录打开、编译工件、同工程重开、只读监控与 ownership cleanup。兼容新的厂商版本、重建 vendor 真值链、实现原生 LD 或程序执行闭环属于独立任务，不应混入一个路径修复。

一次错误修复完成应满足：能解释旧行为；相关回归通过；在获准的本机范围内完成复测或明确阻塞；未改动安装源/原模板；自有进程和端口已清理；文档记录测试提交号、精确版本与真实结果。不要把 Git 拉取成功、测试发现后直接 return、静态指纹匹配或单一 ACK 当作整条工程链验收。
