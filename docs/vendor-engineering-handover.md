# 四品牌离线工程层交付说明

交付分支：`feat/vendor-engineering-layer`。工作树：`D:\PLCmcp\.worktrees\vendor-engineering`。原始基线：`78b6be8`。本次工作在隔离工作树中完成，主工作树 `D:\PLCmcp` 的用户改动继续保留；没有推送或合并 main。

本次交付覆盖西门子、欧姆龙、三菱、CODESYS 的结构化离线工程链：工程领域模型 → 梯形图 IR → 静态校验 → LD/ST/厂商文件生成 → SVG 预览 → Level-1 场景仿真 → MCP 调用与工件导出。汇川、基恩士不在本层范围。新工具默认关闭，全部使用离线实现。

## 实际覆盖范围

| 模块 | 已交付行为 | 主要目录 |
|---|---|---|
| 工程模型 | 变量、需求、设备、状态机、测试场景、程序及需求追踪 | `src/PlcMcp.Engineering/Projects` |
| LD IR | 22 种元素、显式连接、网络/端口/诊断和值模型 | `src/PlcMcp.Engineering/Ladder` |
| 静态校验 | 工程规则、需求门禁、LD 拓扑，以及变量声明/类型/写权限/FB 实例检查 | `Projects/Validation`、`Ladder/Validation` |
| 生成器 | 表达式、状态机、四种设备原型、三种模板；梯形图转 ST | `Generators`、`Ladder/Builder` |
| 可视化 | 共享 grid 布局、确定性 SVG、非厂商预览标记 | `Ladder/Layout`、`Ladder/Rendering` |
| 仿真 | 有界扫描、布尔/比较/MOVE、边沿、定时器/计数器、场景与断言 | `Ladder/Simulation`、`Ladder/Scenarios` |
| 后端 | 四品牌七个离线后端；PLCopen LD 读写和严格导入保护 | `Backends`、`Plcopen` |
| MCP | 14 个默认关闭工具；独立工程根、作业/审计接入、产物 SHA-256、ZIP 导出 | `src/PlcMcp.Server/Governance/EngineeringToolApplication.cs`、`Mcp/McpToolRouter.Engineering.cs` |
| JSON 契约 | 工程/IR JSON Schema 与字段约束文档 | `schemas`、[JSON 契约](engineering-json-contracts.md) |

具体支持的元素/运算以各生成器、仿真器和后端诊断为准；不同后端支持的 IR 子集不同。Schema 检查只约束数据形状，不替代语义校验。

本次集成修复还覆盖启停模板的停止优先级 `(Start OR Run) AND NOT Stop`、PLCopen 网络注释归属、丢失逻辑的 XML 导入拒绝、计数器可选控制默认值、TOF 初始状态、跨网络边沿记忆、输入写入权限及注释布局边界。

状态机的共享活动输出按声明状态做 OR，每个输出只有一个普通线圈；入口动作在首次进入和再次进入时各执行一次，停留期间不重复执行。非法、未声明、只读或不支持的动作返回错误；普通线圈转 ST 时每次扫描赋值，失电也写 FALSE。详细扫描顺序与限制见 [状态机生成器](state-machine-ladder-generator.md)。

### 与架构方案阶段的对应

`D:\技术架构方案.md` 的阶段编号与早期模块草稿不同，不能按“七个厂商模块已完成”认定全部阶段完成。

| 原方案阶段 | 本次交付情况 |
|---|---|
| Phase 0：基线与架构盘点 | 在既有实现上隔离开发、复用通用模型/作业/审计/协议边界，保留主工作区 WIP |
| Phase 1：Engineering Domain + Ladder IR | 领域模型、IR、校验、布局、Schema 和测试已交付 |
| Phase 2：自然语言到结构化控制设计 | 已交付结构化控制模型、表达式、需求门禁；没有新增 LLM 编排、自然语言澄清或 RAG 流程 |
| Phase 3：LD / ST 生成器 | 已交付声明范围内的确定性生成器与转换器 |
| Phase 4：首个厂商原生闭环 | 七个离线后端已交付；没有在厂商 IDE 中验证原生导入/编译的闭环 |
| Phase 5：编译诊断修复 + 仿真 | Level-0 静态检查、Level-1 仿真/场景已交付；没有新增真实厂商编译驱动及自动编译修复闭环 |
| Phase 6：MCP 与演示 | 14 个工具、真实 stdio 冒烟脚本、可回放示例已交付；完整自然语言到厂商原生工程链仍待后续 |

## 七个后端与证据边界

完整能力见 [当前能力矩阵](engineering-capability-matrix.md)。注册键为：

| 品牌 | 后端 ID | 导入范围 |
|---|---|---|
| CODESYS | `codesys` | PLCopen LD XML 回读，Experimental |
| 欧姆龙 | `omron-sysmac` | PLCopen LD XML 回读，Experimental |
| 欧姆龙 | `omron-cx-programmer` | 不支持导入 |
| 三菱 | `mitsubishi-gxworks3` | 仅自有 bundle 回读，Experimental |
| 三菱 | `mitsubishi-gxworks2` | 不支持导入；生成必须提供软元件地址 |
| 西门子 | `siemens-tia-portal` | PLCopen LD XML 回读，Experimental |
| 西门子 | `siemens-smart` | 仅自有符号表回读，不能恢复程序逻辑 |

全部后端最高只能提供 `FormatChecked`，不产生厂商 `Imported`、`Compiled` 或 `VerifiedOnDevice`。后端的“导入”指文件到 IR 的本地解析，不等于厂商 IDE 接受导入。`BuildAsync` 全部返回 `Unavailable`；MCP build 将其呈现为失败，并保留工件和失败作业。

CODESYS/Sysmac/TIA 拒绝原生工程容器和不支持的交换格式。PLCopen 预览 reader 可带诊断恢复部分结构；后端导入会把可能丢失逻辑的情况提升为 `BD-PLCOPEN-123` 错误，不把残缺控制程序作为成功结果返回。所有后端拒绝错误厂商目标，TIA 在写入前拒绝 SMART 产品线。

既有仓库中 CODESYS ScriptEngine、SMART、AutoShop 等独立工具的历史实证不自动传递给新后端。新 `plc_engineering_*` 工具没有启动 IDE/worker/脚本、建立网络连接、下载、在线写入或运行控制的入口。

## 构建与启用

目标框架仍为 `net8.0`，没有升级技术栈或新增 NuGet 依赖。本机使用 SDK 10.0.300，通过 `DOTNET_ROLL_FORWARD=Major` 在已有 .NET 10 运行时验证；正常部署可使用 .NET 8 运行时。

```powershell
Set-Location D:\PLCmcp\.worktrees\vendor-engineering
$env:DOTNET_ROLL_FORWARD='Major' # 仅缺少 .NET 8 运行时的本机需要

dotnet build PlcMcp.slnx -c Release -m:1 -nodeReuse:false
dotnet test PlcMcp.slnx -c Release --no-build --no-restore -m:1

dotnet .\src\PlcMcp.Server\bin\Release\net8.0\PlcMcp.Server.dll --engineering-enable
```

MCP 客户端的 `command` 为 `dotnet`，`args` 为服务器 DLL 的绝对路径与 `--engineering-enable`。不指定开关时注册零个工程工具。没有新增 `--engineering-root` 参数：工程根固定为服务器程序目录下的 `data/engineering`，可从 capabilities 返回值读取。

单个内联 JSON 上限为 4 Mi 字符，导入文件上限为 16 MiB，单程序最多 256 个网络/4096 个元素；扫描周期 1–1000 ms，总扫描上限 10000。扫描预算、输出长度和工件枚举均有上限。绝对路径仅在工程根内部可读，`..` 逃逸、UNC/设备路径及链接/重解析点被拒绝。

生成与导出每次使用新的 run 目录，不接受调用方输出路径、不覆盖已有产物。根目录与内容应由服务器账户控制；当前文件检查不能代替操作系统权限隔离。工件查询重新计算哈希，说明当前字节的一致性，不是厂商签名或不可篡改证明。

## MCP 工具参数

下表所有名字均以 `plc_engineering_` 开头。`project` 和 `program` 是内联 JSON 对象，`variables` 是变量对象数组，不能将本地文件名直接作为这些参数传入。参数使用 camelCase，枚举以字符串传入；完整字段以 `tools/list` 的 inputSchema 为准。

| 工具后缀 | 必需参数 | 可选参数与主要行为 |
|---|---|---|
| `capabilities` | 无 | `vendorId`：筛选后端；返回工具、根目录、能力与证据上限 |
| `validate` | `project` | `program`、`includeRequirementGate`（默认 true）；返回诊断及 `isValid` |
| `generate_ladder` | `project` | `stateMachineId` 或 `deviceRequest` 二选一；`emitStateNumberMapping`；返回合并变量/程序后的 project |
| `templates` | `action`：`list`/`build` | build 需 `templateId`；可提供 `variables` 角色重命名和 `presets` |
| `generate_st` | `program` | `variables`、`pouName`（默认 Main）；返回文本与 SHA-256 |
| `render_ladder` | `program` | `layout`：格距、边距、元素大小、最大列；返回 SVG 与预览标记 |
| `simulate` | `program` | `variables`、`inputs`、`scans`（默认 10）、`scanCycleMs`（默认 10）、`watch` |
| `run_tests` | `project`（含 programs/scenarios） | `scenarioIds`、`settleScansLimit`（默认 50，上限 1000）、`scanCycleMs`、`maxTotalScans`（默认 2000） |
| `generate_project` | `vendorId`、`program`、`target` | `project` 或 `variables`；新建离线产物目录 |
| `import` | `vendorId`、`path` | path 必须在工程根内，返回程序/变量/项目及诊断 |
| `build` | `vendorId`、`program`、`target` | `project` 或 `variables`；本层返回编译不可用及失败作业 |
| `get_artifacts` | `runId` | 重新计算文件长度与 SHA-256 |
| `get_job` | `jobId` | 返回 build 作业状态 |
| `export` | `runId` | 在新的 run 下创建 ZIP 与成员/归档哈希清单 |

`target` 至少包含 `productLine`，可有 `cpuType`、`firmware`、`projectName`、`options`。后端 `vendorId` 由外层选择，不能借 target 切换到其他品牌。

三种模板：`TPL_START_STOP_LATCH`、`TPL_TIMER_DELAY_ON`、`TPL_COUNTER_BATCH`。四种设备原型：`ForwardReverseMotor`、`StarDeltaStarter`、`DualCoilValve`、`HeaterOverTemperature`。`deviceRequest` 必需 `deviceId` 与 `archetype`，可带角色变量映射、预置值及需求 ID。

工具结果包含 `success`、`message`、`data`、MCP `content` 和 `isError`。校验工具正常完成分析时，即使 `data.isValid=false` 也不是工具执行错误；生成失败、导入失败、场景失败或编译不可用时为 `isError=true`。调用方必须同时检查业务状态、诊断和证据等级。

传入变量表/项目后会在执行相关生成、转换和仿真前校验变量绑定、数据类型和写权限。独立 IR 调用若省略变量表，其类型/声明信息只能依赖 IR 推断，不能当作对真实工程声明的验证。供后续步骤使用时，应优先传回生成器返回的完整 project 和 variables。

## 可回放示例

[samples/engineering/motor-start-stop](../samples/engineering/motor-start-stop/README.md) 包含真实生成的 `project.json`、`ladder.json`、ST、SVG、静态校验和需求报告、四步场景报告、七后端产物与 SHA-256 清单。

场景依次断言：启动 → 释放启动保持运行 → 停止撤销运行 → 启动保持时停止仍优先。变量没有物理地址；GX Works2 结果因此明确为 `Failed / BD-GXW2-007`，没有用虚构地址伪造成功。其余六个后端成功或带告警成功，均未经过厂商导入/编译/实机验证。示例用局部 `.gitattributes` 保留工件字节，避免 checkout 换行改变哈希。

最短 MCP 调用顺序：读取两个 JSON 文件为对象 → `validate {project,program}` → `render_ladder {program}` → `generate_st {program,variables:project.variables}` → `run_tests {project}`。如需厂商产物，继续 `generate_project {vendorId:'codesys',project,program,target:{productLine:'CODESYS V3.5 SP19'}}`，再用返回的 runId 查询或导出。

真实进程 stdio 冒烟（Python 3.9+ 标准库，无第三方包）：

```powershell
# 在完成上面的 Release build 后执行；输出根必须位于工作树之外。
py -3 .\scripts\engineering_stdio_smoke.py --output-root $env:TEMP
```

脚本复制服务器到一个全新临时目录，验证默认关闭/开启、工具列表、示例校验/ST/SVG/仿真/场景、绑定错误拒绝、截断报告、CODESYS 文件生成与回读、哈希/ZIP、越界路径拒绝、编译不可用和作业查询。只通过真实 stdin/stdout 调用服务器，日志与产物保留在输出目录。它不运行任何真实 PLC 或 IDE。

## 验证记录

验证日期：2026-12-01。命令在本功能工作树执行，设置 `DOTNET_ROLL_FORWARD=Major`，未设置 `PLCMCP_LOCAL_SIMULATOR=1`。
验证的代码提交为 `e3fe42c`（包含状态机合并 `e438491` 和 MCP 门禁修复 `24fb4b9`）；后续交付文档提交不改变已测试的生产代码。

| 检查 | 实际结果 |
|---|---|
| `dotnet build PlcMcp.slnx -c Release --nologo -m:1 -nodeReuse:false -v minimal` | 退出码 0，0 error（本次增量构建输出 0 warning；此前重编译仍有既有分析器告警） |
| `dotnet test PlcMcp.slnx -c Release --no-build --no-restore --nologo -m:1 -v minimal`：工程测试 | 1233 passed，5 skipped，0 failed |
| 同一命令：服务器测试 | 440 passed，1 skipped，0 failed |
| 全量合计 | **1673 passed，6 skipped，0 failed** |
| 修复聚焦回归 | 工程 124/124；MCP/治理 43/43，均无失败或跳过 |
| 真实进程 stdio 冒烟 | 10 组检查通过；开启 21 次请求、关闭 4 次请求；进程正常 EOF 退出 |
| 主工作区保留核对 | 原有 8 个已跟踪文件的 diff 与保存快照一致；原有未跟踪路径均仍存在；后续 README 编辑保持原样 |

6 个跳过均为原有 AutoShop 本机环境门控用例；修复后的 PIPE-01 没有跳过。目录联接点拒绝已通过实际创建 junction 验证；本机缺少文件符号链接创建权限，因此文件链接拒绝分支**未完成执行验证**，不能因测试总体通过就宣称已覆盖。

构建、全量测试、聚焦测试和 stdio 日志保存在本会话 scratch 的 `engineering-final-build.log`、`engineering-final-tests.log`、`engineering-final-focused.log`、`engineering-final-mcp-focused.log`、`engineering-stdio-final.log`。最终 stdio 摘要位于其输出子目录 `engineering-stdio-tgv6nyo4/summary.json`。这些日志是本机记录，不是部署所需文件。可用上面的命令和已提交脚本重现检查。

## 用户合并步骤

当前 main 存在用户的汇川 WIP，且 README、`ServerGovernanceServices.cs`、`McpToolRouter.cs`、`Program.cs` 等共享文件两边都有改动。请先保存主工作树状态，再合并本分支。下面是供用户执行的流程；本次交付没有执行这些主分支操作。

```powershell
Set-Location D:\PLCmcp
git status --short --untracked-files=all
git diff --stat
git log --oneline main..feat/vendor-engineering-layer

# 先由你选择在自己的分支提交 WIP，或 stash（包含未跟踪文件）。
# 如果选择 stash：
git stash push -u -m 'preserve user main work before engineering merge'

# 工作树保存且干净后，由你合并：
git merge --no-ff feat/vendor-engineering-layer

# 如使用了 stash，确认对应条目后 apply；保留条目直至冲突处理和验证完毕。
git stash list
# git stash apply 'stash@{对应编号}'
```

对共享文件，应同时保留用户的汇川分支接线与本次 engineering 的 partial router、注册开关和应用层接线。不要用整文件覆盖来解决冲突。合并后再次执行 build/test；本功能分支构建通过不能证明未经解决的 main WIP 能构建。

如存在与分支新增路径同名的未跟踪用户文件（包括可能另存的 `PlcopenLdWriter.cs`），先保存、移动或纳入用户的 stash/提交；不要直接删除。主工作区观察到的后续独立编辑保持原样，交付不重置或清理它们。

各模块工作树和分支暂时保留，以便复核。完成合并、确认所需提交/工件都已保存后，可以对某一个干净的模块工作树运行：

仓库还保留名为 `agent fallback import-registry work preserved before parallel completion` 的历史 stash，只用于恢复过程留档；其替代实现已由完成的模块集成，不要把它整体 apply 到当前分支。

```powershell
git -C D:\PLCmcp\.worktrees\w01-ladder-validator status --short
git -C D:\PLCmcp worktree remove D:\PLCmcp\.worktrees\w01-ladder-validator
```

其他工作树同理。不要加 `--force`；如果 Git 拒绝移除，先检查其中改动。部分任务通过 cherry-pick 集成，不能仅凭原分支不是祖先就删除或丢弃它。

## 尚未验证与后续边界

- 厂商原生文件导入、真实 IDE 编译、特定 CPU/固件兼容性及实机运行没有在本次执行；七后端均无这些证据。
- 没有新增自然语言 LLM/RAG 编排或基于真实厂商编译器的自动修复流程。
- Level-1 是声明子集上的确定性解释器，不能替代厂商仿真器、控制周期测量或功能安全验证。
- SVG 为非厂商预览；部分复杂图的标签仍可能重叠，grid 模型尚无终端到右电源轨的短接线表示，也没有在线 overlay API。
- 不支持的指令/格式应按诊断处理；不能通过“生成了文件”推断业务语义、厂商接受度或设备适配已验证。
