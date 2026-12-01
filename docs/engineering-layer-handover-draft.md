# 历史草稿：ea1c949 工程层快照

> **已由 [工程层交付说明](vendor-engineering-handover.md) 取代。** 以下正文保留为 `ea1c949` 的历史记录，包含当时尚未集成的模块和旧能力描述，不适用于当前功能分支。
> 本文原来的“Phase 1–6”是模块分组，不能作为 `D:\技术架构方案.md` 中 Phase 1–6 的完成声明。
> 当前能力、MCP、验证结果及合并步骤请以正式交付说明和 [当前能力矩阵](engineering-capability-matrix.md) 为准。

---

## 0. 关于 `docs/wave2-contract.md`

`docs/wave2-contract.md` 在 `ea1c949` 工作树与全部本地分支历史中都**不存在**：

- `git log --all --format="" --diff-filter=A --name-only -- "docs/wave2*"` → 无输出；
- 仓库内递归文件名检索 `*wave2*` → 无匹配。

因此本文的阶段划分**不是**引用那份契约，而是按 `ea1c949` 上已合并的 Wave 分支归纳（见 `git log --oneline`）：w11 CODESYS、w12 PLCopen 读器、w13 Sysmac、w14 CX、w15 GX Works3、w16 GX Works2、w17 TIA、w18 SMART，基座为 Wave-0（`d83e0ba`）。若主 Agent 原始契约的阶段编号与此不同，请按第 1 节的映射表回填，而不要改动代码里的任何标识。

另需明确：`w19`–`w29`（导入、往返、后端注册表、MCP 接线、DI、管线测试、仿真/渲染集成、矩阵）以及 `w31` 的 worktree 全部仍停在 `ea1c949`，**其代码不在本基线内**。本文不声称这些阶段已完成。

---

## 1. Phase 1–6 已实现

| 阶段 | 内容 | 关键文件 | 合并提交 |
|---|---|---|---|
| Phase 1 | 工程层基座：梯形图 IR、诊断码、条件图、PLCopen TC6_0201 LD 写器；w12 追加 LD 读器与 XML 解析器 | `src/PlcMcp.Engineering/Ladder/LadderIr.cs`、`Ladder/LadderDiagnostic.cs`、`Ladder/LadderConditionGraph.cs`、`Plcopen/PlcopenLdWriter.cs`、`Plcopen/PlcopenLdReader.cs`、`Plcopen/PlcopenXmlParser.cs` | `d83e0ba`（Wave-0）、`baf3fe9`（w12，经 `4573bba` 合并） |
| Phase 2 | CODESYS V3 后端（PLCopen 导出 + 自有回读校验） | `Backends/Codesys/CodesysEngineeringBackend.cs` | `86904af`（w11，经 `1ebd4af` 合并） |
| Phase 3 | 欧姆龙双产品线：Sysmac Studio（ST 为主）、CX-Programmer（助记符/CX 格式） | `Backends/Omron/Sysmac/*`、`Backends/Omron/Cx/*` | `62ed371`（w13）、`f90f53b`（w14），经 `d5dad6e`、`6dcfed7` 合并 |
| Phase 4 | 三菱双产品线：GX Works3（助记符/器件表/注释表）、GX Works2（CSV） | `Backends/Mitsubishi/GxWorks3/*`、`Backends/Mitsubishi/GxWorks2/*` | `8b73c88`（w15）、`cab3f40`（w16），经 `6283c95`、`3f907e6` 合并 |
| Phase 5 | 西门子双产品线：TIA Portal（PLCopen+SCL+Openness 脚本文本）、S7-200 SMART（符号表+STL/ST） | `Backends/Siemens/Tia/*`、`Backends/Siemens/Smart/*` | `c2b09c8`（w17）、`6e7131d`（w18），经 `a700b84`、`ea1c949` 合并 |
| Phase 6 | 统一后端契约与证据分级收敛：`VendorIdentity` 七项、`VerificationEvidence`、`LadderBackendFeatures`、`LadderBackendDisclaimers`、产物写入与 SHA-256 | `Backends/Abstractions/LadderEngineeringBackend.cs` | 无独立提交；能力/证据/写器在 w11–w18 中收敛，本次在 `ea1c949` 上核对（161 个后端用例全绿） |

Phase 6 不是一次提交，而是 w11–w18 共用同一抽象并按同一规则声明能力的**当前状态**。核对点（`Backends/Abstractions/LadderEngineeringBackend.cs`）：

- `VerificationEvidence`（17–31 行）：`None` / `Generated` / `FormatChecked` / `Imported` / `Compiled` / `VerifiedOnDevice`；
- `LadderBackendFeatures`（40–48 行）：`ladder.generate`、`ladder.import`、`ladder.build`、`symbols.export`、`program.text`、`deviceComments.export`；
- `VendorIdentity`（51–64 行）：7 个静态身份，注册键分别为 `codesys`、`omron-sysmac`、`omron-cx-programmer`、`mitsubishi-gxworks3`、`mitsubishi-gxworks2`、`siemens-tia-portal`、`siemens-smart`；
- `LadderBackendDisclaimers.Default`（90–92 行）：无厂商 IDE/PLC 时强制附带的“未导入、未编译、未实机验证”声明；
- `ILadderEngineeringBackend`（157–176 行）：`GetCapabilities` / `GenerateProjectAsync` / `ImportAsync` / `BuildAsync`；实现体在 `outputDirectory` 之外无副作用，不启动 IDE、不连 PLC、不下载；
- `LadderArtifactWriter`（179–211 行）：UTF-8 无 BOM、行尾统一 LF、拒绝绝对路径与 `..` 逃逸、返回小写十六进制 SHA-256——这是“产物可复算”的唯一依据。

---

## 2. 七品牌能力矩阵

状态取自各后端 `GetCapabilities()` 的真实返回值，不是推断。`Generate`=写出工程文件；`ProgramText`=程序文本；`Symbols`=符号/器件表；`Comments`=注释；`Import`=读回到 IR；`Build`=厂商编译。

| VendorId | 目标产品线 | Generate | ProgramText | Symbols | Comments | Import | Build | 产物（默认） | 证据上限 | 后端用例 |
|---|---|---|---|---|---|---|---|---|---|---|
| `codesys` | CODESYS V3.5 SP15+ | Supported | Unsupported（仅 LD 体） | Experimental（仅 POU 接口变量表） | Experimental（注释框） | Unsupported（`BD-CODESYS-010`） | Unsupported（`BuildStatus.Unavailable`，从不启动 ScriptEngine） | `PlcopenLdWriter.DefaultFileName`（可由 `OutputFileName` 覆盖） | FormatChecked / Generated | 17 |
| `omron-sysmac` | Sysmac Studio 1.x（NJ/NX） | Supported（ST） | Supported | Experimental（仅 ST VAR 块） | Experimental（ST 注释） | Unsupported（永远失败并给诊断） | Unsupported | `SysmacStudio/<program>.st` + `SysmacStudio/import/<program>.sysmac-builder-import.ps1`（Experimental，生成后从不执行） | FormatChecked / Generated | 12 |
| `omron-cx-programmer` | CX-Programmer 9.x（CP/CJ/CS） | Supported | Supported（助记符子集） | Supported（地址→变量/注释 CSV） | Experimental（仅随符号 CSV） | Unsupported | Unsupported | `<base>.cxmn.txt`、`<base>.cxmn.symbols.csv`、`<base>.cxmn.README.md` | FormatChecked / Generated | 47 |
| `mitsubishi-gxworks3` | GX Works3 1.x（iQ-R/FX5） | Supported | Supported（助记符，未映射元素报 `BD-GXW3-010`） | Supported | Experimental（布局为 PLCmcp 自有 CSV/JSON） | Experimental（只读 PLCmcp 自己的 bundle） | Unsupported | `<stem>.il.txt`、`<stem>.devices.csv`、`<stem>.symbols.json` + 清单 | FormatChecked / Generated | 18 |
| `mitsubishi-gxworks2` | GX Works2 1.x（FX/Q/L） | Supported | Supported（MELSEC 指令表 CSV） | Unsupported（变量必须已带三菱软元件地址） | Supported（两列 `Device,Comment` CSV） | Unsupported | Unsupported | `GXW2_DeviceComment.csv`、`GXW2_InstructionList.csv`（名字/分隔符/表头可配） | FormatChecked / Generated | 45 |
| `siemens-tia-portal` | TIA Portal V16–V19（S7-1200/1500） | Supported | Supported（SCL，未经 TIA 编译） | Supported（SCL 接口 + PLCopen POU 接口） | Experimental（写进 SCL 声明） | Experimental（只生成 Openness C# 脚本文本，`Success=false`） | Unsupported | `tia-portal/<pou>.plcopen.xml`、`.scl`、Openness 脚本 | FormatChecked / Generated | 7 |
| `siemens-smart` | STEP 7-Micro/WIN SMART V2.x（S7-200 SMART） | Supported | Supported（STL/AWL + ST 复核文本） | Supported（`Symbol,Address,DataType,Kind,Comment`） | Experimental（并入符号表与复核文本） | Experimental（仅 `symbols.csv`） | Unsupported | `symbols.csv`、`<stem>.awl`、`<stem>.st` | FormatChecked / Generated | 15 |

矩阵读法：

1. 七个后端的 `Build` 全部 `Unsupported`，`VerifiedOn` 全部为空数组——这是代码里写死的诚实边界（`GetCapabilities()` 的 `VerifiedOn: []`），不是本轮临时状态。
2. `Import` 只有三个后端是 `Experimental`（GX Works3、TIA、SMART），且**没有一个是厂商工程文件读器**，详见第 5 节。
3. `Symbols`/`Comments` 的 `Experimental` 指“产物存在但从未被厂商工具接受”，`Supported` 仅指“PLCmcp 自己写出并在本进程内校验通过”。
4. 用例数为本次实测执行数（第 7 节命令），7 个类合计 161，与 `--filter FullyQualifiedName~Backends` 的执行总数一致。

---

## 3. 证据级别

`VerificationEvidence`（`Abstractions/LadderEngineeringBackend.cs:17-31`）语义固定，强的优先，每个结果只带一个级别：

| 级别 | 含义 | 本基线可达 |
|---|---|---|
| `None` | 没有产出 | 可达（失败/拒绝路径） |
| `Generated` | 文件已落盘，没有任何东西解析过它 | 可达 |
| `FormatChecked` | 由 **PLCmcp 自己的**读器/结构检查器解析通过，**不是**厂商工具 | 可达（离线上限） |
| `Imported` | 真实厂商 IDE/引擎接受了导入 | **不可达**：本机无任何被调用的厂商工程 IDE |
| `Compiled` | 厂商编译器 0 错误 | **不可达** |
| `VerifiedOnDevice` | 下载到真实 PLC 并观察行为 | **不可达** |

各后端实际给出的级别判定点：

- CODESYS：`FormatCheck(...).Passed ? FormatChecked : Generated`（`CodesysEngineeringBackend.cs:186-189`）；
- Sysmac：`SysmacStStructureChecker.Check` 通过则 `FormatChecked`（`SysmacStudioEngineeringBackend.cs:152`）；
- CX：自有格式检查通过则 `FormatChecked`（`CxMnemonicBackend.cs:108`）；
- GX Works3：所有格式检查通过才 `FormatChecked`（`GxWorks3EngineeringBackend.cs:294`），导入成功时也只到 `FormatChecked`（`:433`）；
- GX Works2：所有检查通过才 `FormatChecked`，注释写明“只有 PLCmcp 自己的回读撑得住”（`:111-114`）；
- TIA：PLCopen 检查通过则 `FormatChecked`，导入路径恒为 `Success=false`（`:142`、`:178`）；
- SMART：检查通过则 `FormatChecked`（`SmartLadderEngineeringBackend.cs:130-131`），导入符号表也标 `FormatChecked`（`:199`）。

配套约束：`LadderBackendDisclaimers.Default`（`:90-92`）在无 IDE/PLC 的机器上被强制附加到每个报告；`LadderBackendCapabilityReport.HasRealVerification`（`:103`）为假时，任何“已验证”措辞都不成立。

---

## 4. 导入 / 读回边界

### 4.1 逐后端 `ImportAsync` 的真实行为

| 后端 | 返回 | 实际读到什么 | 明确不做什么 |
|---|---|---|---|
| `codesys` | `Success=false`，`VerificationEvidence.Generated`，诊断 `BD-CODESYS-010` | 什么都不读（仅判文件是否存在，不存在给 `BD-CODESYS-011`） | 不猜 CODESYS 工程格式；源码注释写明“W12 CODESYS 读器未合并进本构建”（`CodesysEngineeringBackend.cs:300-323`） |
| `omron-sysmac` | 恒失败 + 诊断 | 无 | 无经验证的 Sysmac 工程/导出格式 |
| `omron-cx-programmer` | 恒失败 + 诊断 | 无 | 不读 `.cxp/.cxt` |
| `mitsubishi-gxworks3` | 成功时 `Success=true` + `FormatChecked` | **PLCmcp 自己的 bundle**：`*.il.txt` 指令表 + 同名 `*.symbols.json` 器件表，重建网络与变量（`GxWorks3EngineeringBackend.cs:378-441`） | 不是 GX Works3 工程/导出读器；目录里 `*.il.txt` 必须恰好一个（`:454-460`） |
| `mitsubishi-gxworks2` | 恒失败 + 诊断 | 无（只有写侧的 CSV 格式校验） | 不读 GX Works2 工程/CSV 导出 |
| `siemens-tia-portal` | `Success=false`，`VerificationEvidence.Generated` | 只判断“是不是 PLCopen TC6_0201 文档”并报告 POU 数，**不映射进 IR**；`.ap1x`/SimaticML 需要 Openness，离线不读（`:152-180`） | 不假装导入成功；Openness C# 脚本永远只是文本，从不执行 |
| `siemens-smart` | `.csv` → `Success=true` + `FormatChecked`（只到变量层） | `symbols.csv` 的 `Name/Address/DataType/Kind/Comment` → `VariableDefinition` 列表，`Programs` 恒为空（`:176-204`） | `.awl`/`.st` 体一律拒绝（`SmartBackendCodes.ImportBodyUnsupported`）；不读 `.smart`/`.smartV3` |

### 4.2 PLCopen LD 读器（Phase 1，唯一的通用回读路径）

`Plcopen/PlcopenLdReader.cs` 是“写器的反向”，只处理 `PlcopenLdWriter` 会写出的形态（`:42-108`）：

- 读：`contentHeader/@name`、`interface` 各组变量（input/output/local/constant，含 `BOOL`、`string length`、`derived name`、初值、`documentation/xhtml:p`）、`leftPowerRail`/`rightPowerRail`（共享轨复制进每个 IR 网络）、`contact`/`coil` 的省略默认约定（无属性=常开/普通线圈、`negated`、`edge`、`storage`）、`block` 按 `typeName`+引脚集分类（TON/TOF/TP、CTU/CTD/CTUD、MOVE、ADD/SUB/MUL/DIV/MOD，其余带 `instanceName` 的记 `FunctionBlockCall`）、注释框（网络标题/注释 + 余下 `RungComment`）、`PLCmcp_Cmp_*` 合成标志回折成单个 `Compare`（`:66-68`）。
- 网络重建：PLCopen 没有“网络”元素，读器沿功率流把扁平图切成弱连通组；**一个含多条独立支路的写器网络会被拆成多个 IR 网络**——电气等价但结构不等价（`:74-82`）。任何“往返完全一致”的说法都必须在结构层面打折。
- 拒绝/降级全部带码 `BD-PLCOPEN-101..122`（`:84-135`），例如 101 非可用文档、102 无 LD 体、106 功率流环、109 引脚不全、119 指定 POU 不存在、120 端点不可表示、121 `inOutVars` 降为 Input。

### 4.3 三条容易误读的边界

1. `FormatChecked` 永远指 PLCmcp 自己的检查器（`PlcopenLdReader`、`SysmacStStructureChecker`、`CxMnemonicFormatChecker`、`GxWorks2InstructionList.CheckFormat`、`SmartStlSyntaxChecker`+符号表往返、`TiaOpennessScriptChecker`），**不是**厂商 IDE 的接受。
2. `BuildStatus.Succeeded` 在本基线中不可能出现：七个后端的 `BuildAsync` 只返回 `Unavailable`。
3. 生成侧 `GenerationStatus.Succeeded` 也不等于工程可用——它只表示“无 error 诊断”；warning 会降为 `SucceededWithWarnings`。

---

## 5. 未验证项（没有真实 IDE/PLC）

### 5.1 代码层面已固定的“未验证”

- 七个 `GetCapabilities()` 的 `VerifiedOn` 均为 `[]`；`Imported`/`Compiled`/`VerifiedOnDevice` 在任何后端都不可达（第 3 节）。
- CODESYS 注释直言“本构建不启动 ScriptEngine”（`CodesysEngineeringBackend.cs:327-342`）；TIA 注释直言 `.ap1x`/SimaticML 离线不可读（`:148-176`）；SMART 注释直言“本机装了 V2.8 也不改变结论，因为后端从不调用它”（`SmartLadderEngineeringBackend.cs:22-26`）。
- GX Works3 只到 `engineeringApiVerified=false` 的 doctor 边界（`docs/vendor-integration-plan.md:69-82`）：工程离线读取、PLCopen 导出、标签提取、编译仍属 Unsupported。

### 5.2 本机实际安装情况（本轮实测，只读检查）

注册表卸载项（`HKLM`/`HKCU` 三处 `Uninstall`）过滤 CODESYS/MELSOFT/GX Works/Sysmac/CX-Programmer/TIA Portal/OMRON/Inovance/SMART，只命中：

```
AutoShop 版本 V4.12.0.2
MicroWIN SMART Communications
STEP 7-Micro/WIN SMART
STEP 7-Micro/WIN SMART V2.8
```

文件系统旁证：`C:\Program Files (x86)\Siemens\STEP 7-MicroWIN SMART` 存在；`C:\Program Files\Siemens\Automation`、`C:\Program Files (x86)\MELSOFT`、`C:\Program Files (x86)\OMRON\CX-Programmer`、`C:\Program Files\CODESYS 3.5.22.30` 均不存在。

由此可判定：

| 结论 | 依据 |
|---|---|
| STEP 7-Micro/WIN SMART V2.8 在本机存在，但 `siemens-smart` 后端从不调用它 → 仍是 FormatChecked | 5.1 + 后端注释 |
| CODESYS、GX Works2、GX Works3、Sysmac Studio、CX-Programmer、TIA Portal 在本机无法用于验证 | 上述注册表/路径实测为空 |
| `docs/vendor-integration-plan.md` 里“本机已安装 CODESYS 3.5.22.30 / GX Works3 1.128 / Sysmac Studio 1.60”的旧证据**在本轮环境无法复核**（路径不存在），只能作为历史记录引用，不能当作本机现状 | 本轮路径实测 |

### 5.3 未接线的部分（不属于 Phase 1–6）

- 七个工程后端**没有被 `PlcMcp.Server` 引用**：在 `src/PlcMcp.Server` 内检索 `GenerateProjectAsync|ILadderEngineeringBackend|PlcMcp.Engineering.Backends` 只命中 AutoShop 的同名方法，与工程后端无关。因此**没有任何 MCP 工具能触达这七个后端**。
- 没有后端注册表/工厂（树内无 `*Registry*`、`*Roundtrip*`、`*Import*` 相关工程代码，`SysmacBuilderImportScript` 只是脚本文本生成器）。
- 无真实 PLC/HIL、无下载、无 RUN/STOP、无 Force：这是设计上的硬边界，不存在“已实现但未开启”的现场写入路径。

---

## 6. 结论性判断（供主 Agent 决策）

1. Phase 1–6 的**离线生成侧**已经完整：七品牌各自有可编译、可测试、可复算 SHA-256 的产物与统一的证据分级。
2. 整个工程层的**闭合点**是同一个：厂商 IDE 的导入/编译，和真实 PLC 的回读。任何“全品牌支持”表述在此之前都不成立。
3. 下一步的价值排序不是再加品牌，而是：把已有七个后端接到 MCP 工具面（w23/w24）、补导入读回（w19–w21）、再把后端往返纳入管线测试（w22/w26）。这些全部在 `ea1c949` 之后，尚未合并。

---

## 7. 运行命令与本次实测结果

环境：Windows PowerShell，`dotnet --version` = `10.0.300`（另有 SDK `7.0.100`）。项目 TFM 为 `net8.0`（`src/PlcMcp.Engineering/PlcMcp.Engineering.csproj:8`、`src/PlcMcp.Server/PlcMcp.Server.csproj:18`），但**本机没有 .NET 8 运行时**（`dotnet --list-runtimes` 只有 3.1/5/6/7/10），因此测试必须开 roll-forward（README 第 109 行同样记载这一点）。

```powershell
cd D:\PLCmcp\.worktrees\w30-engineering-guide

# 构建（实测：0 错误，33 警告，用时 29.43s）
dotnet build PlcMcp.slnx -c Release --nologo

# 测试需要 roll-forward，否则 testhost 因缺 .NET 8 运行时中止
$env:DOTNET_ROLL_FORWARD = "Major"   # 本次实际用 LatestMajor，行为等价且已通过

# 工程层全量（实测：总计 1011，通过 1006，跳过 5，失败 0，46s）
dotnet test tests/PlcMcp.Engineering.Tests/PlcMcp.Engineering.Tests.csproj -c Release --no-build --nologo

# Server/MCP 全量（实测：总计 404，通过 403，跳过 1，失败 0，8s）
dotnet test tests/PlcMcp.Tests/PlcMcp.Tests.csproj -c Release --no-build --nologo

# 后端矩阵（实测：161 通过）
dotnet test tests/PlcMcp.Engineering.Tests/PlcMcp.Engineering.Tests.csproj -c Release --no-build --nologo --filter "FullyQualifiedName~Backends"

# 单后端（实测执行数：Codesys 17 / Sysmac 12 / CX 47 / GxWorks3 18 / GxWorks2 45 / TIA 7 / SMART 15）
dotnet test tests/PlcMcp.Engineering.Tests/PlcMcp.Engineering.Tests.csproj -c Release --no-build --nologo --filter "FullyQualifiedName~CodesysEngineeringBackendTests"
# ... 依次替换为 SysmacEngineeringBackendTests / CxMnemonicBackendTests / GxWorks3EngineeringBackendTests /
#     GxWorks2EngineeringBackendTests / TiaPortalEngineeringBackendTests / SmartLadderEngineeringBackendTests

# PLCopen 读/写/解析（实测执行数：读器 41、写器 23、解析器 3，共 67）
dotnet test tests/PlcMcp.Engineering.Tests/PlcMcp.Engineering.Tests.csproj -c Release --no-build --nologo --filter "FullyQualifiedName~PlcopenLdReaderTests"

# 梯形图层（实测：178 通过）
dotnet test tests/PlcMcp.Engineering.Tests/PlcMcp.Engineering.Tests.csproj -c Release --no-build --nologo --filter "FullyQualifiedName~PlcMcp.Engineering.Tests.Ladder"

# Server 启动（无参数只加载模拟目标与基础工具，不建 PLC 连接）
dotnet src\PlcMcp.Server\bin\Release\net8.0\PlcMcp.Server.dll
```

跳过的 5 个工程层用例都是环境门控的真实设备/注入链用例（`AutoShopSimulatorTests.ClosedLoop_RealSimulator_*` 3 个、`InjectBridgeTests.RealInjection_*`/`RealLoop_*` 2 个），本机无对应仿真器/注入条件，故跳过而非通过。

---

## 8. 用户合并步骤

以下步骤为**建议**，本 Agent 未执行任何 merge/push/commit 之外的写操作，也未改动主 worktree。

1. 确认主 worktree 状态（只读）：

```powershell
git -C D:\PLCmcp rev-parse --abbrev-ref HEAD      # 期望 main
git -C D:\PLCmcp status --short
```

2. **清理提醒：主 worktree 未跟踪的 `PlcopenLdWriter` 副本**。当前 `main`（`78b6be8`）的 `src/PlcMcp.Engineering/Plcopen/` 只有 `PlcopenXmlParser.cs`，`PlcopenLdWriter.cs` 尚未进入 main；如果历史上有人手工把写器复制进主 worktree 而未跟踪，merge 会因 “untracked working tree file would be overwritten” 拒绝或产生脏状态，且手工副本会绕过评审。合并前按下面两条检查，**有则删除手工副本，不要提交**：

```powershell
# (a) 只看未跟踪文件里是否有 Plcopen 相关残留
git -C D:\PLCmcp status --porcelain --untracked-files=all | Select-String -Pattern 'Plcopen'

# (b) 全仓（排除 bin/obj/.git）按名字找残留副本，包括 “- 副本” / Copy 命名
Get-ChildItem D:\PLCmcp -Recurse -File -Include '*PlcopenLdWriter*.cs','*PlcopenLdReader*.cs' -ErrorAction SilentlyContinue |
  Where-Object { $_.FullName -notmatch '\\(bin|obj|\.git|\.worktrees)\\' }
```

本轮实测结果：两条检查都**没有**发现主 worktree 内的 `PlcopenLdWriter` 副本（(b) 也只在 `.worktrees\*` 下命中各分支的受跟踪文件）。只要合并前再跑一次确认即可。

3. 合并（建议 `--no-ff` 保留阶段边界；不要用 `reset --hard`/`clean` 处理冲突）：

```powershell
git -C D:\PLCmcp merge --no-ff feat/w30-engineering-guide
```

4. 冲突重点：本次只新增 `docs/engineering-layer-handover-draft.md`。若与 `docs/contracts.md`、`docs/vendor-integration-plan.md` 的表述冲突，应改文档而不改代码中的能力声明——代码里的 `VerifiedOn: []` 与 `Build Unsupported` 是有意为之。

5. 合并后复跑第 7 节命令；重点看三项：`dotnet build` 0 错误、工程层 1011 用例 0 失败、后端矩阵 161 通过。

6. `w19`–`w29`/`w31` 的 worktree 仍停在 `ea1c949`：合并 w30 不会带入它们的改动。若那些分支有提交，需要各自单独评审后再合并；若只有未提交改动，先在其 worktree 里 `git status` 确认归属。

7. 推送/发布需用户明确授权，本 Agent 未执行。

---

## 9. 已知缺口与风险

| 缺口 | 影响 |
|---|---|
| 七后端未接 MCP（5.3） | 用户目前无法通过工具调用触达工程后端；只能在测试内驱动 |
| 无厂商 IDE 导入/编译证据 | 所有产物停留在 FormatChecked，交付时必须保留“未导入/未编译/未实机”措辞 |
| PLCopen 网络拆分（4.2） | 往返后网络数量可能变多，结构不等价；不能用哈希相等宣称往返一致 |
| `Experimental` 的 Import 只有 3 个后端 | 其余四个后端导入失败属于**能力缺口**，不是文件好坏判定 |
| 本机与旧文档环境不一致（5.2） | 旧文档里的 CODESYS/GX Works3/Sysmac 安装证据不能直接引用为本机现状 |
| 缺少 .NET 8 运行时 | 直接 `dotnet test` 会中止；必须设置 `DOTNET_ROLL_FORWARD`，CI 应在文档中固化 |

---

## 10. 证据索引（文件:行）

- `src/PlcMcp.Engineering/Backends/Abstractions/LadderEngineeringBackend.cs:17-31`（证据枚举）、`:40-48`（特性名）、`:51-64`（七身份）、`:90-92`（免责声明）、`:103`（HasRealVerification）、`:157-176`（接口）、`:179-211`（写器/哈希）
- `Backends/Codesys/CodesysEngineeringBackend.cs:84-101`（能力）、`:186-189`（证据）、`:300-323`（导入拒绝）、`:327-342`（构建拒绝）
- `Backends/Omron/Sysmac/SysmacStudioEngineeringBackend.cs:31-65`（能力）、`:152`（证据）、`:117-129`（Experimental 脚本）
- `Backends/Omron/Cx/CxMnemonicBackend.cs:31-51`（能力）、`:95-97`（产物）、`:108`（证据）
- `Backends/Mitsubishi/GxWorks3/GxWorks3EngineeringBackend.cs:211-229`（能力）、`:294`/`:433`（证据）、`:378-441`（bundle 导入）、`:443-460`（bundle 解析规则）
- `Backends/Mitsubishi/GxWorks2/GxWorks2EngineeringBackend.cs:36-53`（能力）、`:111-114`（证据）
- `Backends/Siemens/Tia/TiaPortalEngineeringBackend.cs:45-68`（能力）、`:142`（证据）、`:152-180`（导入不落地）、`:183-200`（构建不可用）
- `Backends/Siemens/Smart/SmartLadderEngineeringBackend.cs:44-65`（能力）、`:130-131`（证据）、`:140-205`（导入边界）
- `src/PlcMcp.Engineering/Plcopen/PlcopenLdReader.cs:42-108`（可读范围/网络重建）、`:110-135`（`BD-PLCOPEN-101..122`）
- `docs/contracts.md:49-59`（离线工程 worker 的既有契约表述）
- `docs/vendor-integration-plan.md:69-82`（GX Works3 的 `engineeringApiVerified=false` 边界）、`:86-93`（统一验收门槛）
- `README.md:107-117`（构建/测试/启动命令与 `DOTNET_ROLL_FORWARD` 说明）
