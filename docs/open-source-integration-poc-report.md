# 开源 PLC 项目 PoC 实证报告

日期：2026-11-28

范围：SemaPLC、Open Industry Project（OIP）、Beremiz 三个 PoC（任务第三阶段）

性质：隔离临时工作区的实测结果；未修改 `E:\plc mcp` 任何生产源码或厂商 Worker。

上游固定 commit：

| 项目 | 分支 | commit | 日期 |
|---|---|---|---|
| SemaPLC | `main` | `fea1b87a112bf947197f501168ee35771fdc6377` | 2026-10-21 |
| Open Industry Project | `main` | `94142e4095abace349af9231b159b4ae6f0df31b` | 2026-11-27 |
| Beremiz | `master` | `b857b7f7552de165a3755022aac30c6624feb412`（v1.6.2） | 2026-11-10 |

## 测试环境

| 组件 | 版本 |
|---|---|
| OS | Windows（win32） |
| Node.js / npm | v24.13.0 / 11.6.2 |
| Python / pip | 3.11.9 |
| lxml | 6.2.0 |
| git | 2.53.0 |
| .NET SDK | 10.0.300 |
| Docker | **未安装** |

后果：SemaPLC 的 OpenPLC 容器仿真、Beremiz 的 matiec/目标编译链在本机不可运行；这些步骤标记为 **Blocked（环境缺失）**，不是失败，也不推断为通过。

## PoC A — SemaPLC（`sema-plc-tools`）

工作目录：临时克隆的 `sema-plc-tools/`。

| 步骤 | 命令 | 结果 |
|---|---|---|
| 依赖安装 | `npm ci` | 成功，163 包 |
| 构建 | `npm run build`（tsc） | 成功，退出码 0 |
| 单元测试 | `npm test`（vitest） | **554/555 通过**，47 个测试文件；唯一失败为 `tests/tools/skillSkeletons.test.ts`（要求 SKILL.md 至少含 3 个 SVG 骨架块，实际 0，属文档/技能骨架断言，与 PLC 功能无关） |
| MCP stdio 握手 | `node dist/cli.js serve` + MCP `initialize`/`tools/list` | 成功，返回 **16 个工具**：`plc_compile、plc_detectIO、plc_check、plc_upload、plc_buildAndRun、plc_start、plc_stop、plc_status、plc_getLogs、plc_readVariables、plc_trace、plc_record、plc_waitFor、plc_forceVariables、plc_verifyBehavior、plc_buildSimulation` |
| 离线 IO 提取 | `node dist/cli.js detectIO sample.st` | 成功，正确解析 `start_btn AT %IX0.0`（discrete_input, addr 0）与 `red_led AT %QX0.0`（coil, addr 0） |
| 编译 | `node dist/cli.js compile sample.st` | **失败于 `iec2c` 阶段**：`{"success":false,"failedStage":"iec2c","errorSummary":"iec2c failed..."}`。原因：本机无 Docker，缺少 `openplc-plc-dev` 运行时/MatIEC 工具链 |

结论：SemaPLC 的 TypeScript 工具链可在本机构建、离线解析 ST、并通过 stdio MCP 暴露 16 个工具；**自然语言→编译→仿真→行为验证全链路依赖 Docker OpenPLC 运行时，本机未能验证**（与评估文档一致）。其编译产物属于 OpenPLC target，不能作为任何厂商 IDE 编译证据。

## PoC B — Open Industry Project（PLCopen TC6 梯形图往返）

工作目录：临时克隆的 OIP 根工程。依赖以 `npm ci --ignore-scripts` 安装（693 包），避免 `ffmpeg-static`/`gltfpack` 等与 PLC 无关的二进制后置脚本。

| 步骤 | 命令 | 结果 |
|---|---|---|
| 上游梯形图/交换测试 | `npx vitest run src/plc/ladder src/plc/exchange` | **11 文件 / 240 测试通过**（含 1 个自建 PoC 用例，故上游为 239）。包含 `ladderXml.test.ts` 的“每个语料梯形图导出 `<LD>`、再导入、逐扫描行为一致”用例 |
| 自建往返用例 | `src/plc/exchange/poc-oip-roundtrip.test.ts` | 通过：`ST(LADDER) → toPlcopenXml → importPlcopenXml → compile`，5 组输入扫描，`Motor/Alarm` 输出逐扫描完全相等 |

自建用例使用的梯形图（含触点串联、分支/并联、功能块 TON）：

```iecst
VAR_INPUT Start, Stop, Guard : BOOL; END_VAR
VAR_OUTPUT Motor, Alarm : BOOL; END_VAR
VAR T1 : TON; ET : TIME; END_VAR
LADDER
  [|Start|, |Guard|] |/Stop| (Motor);
  |Motor| T1(IN, PT := T#1s, ET => ET) (Alarm);
END_LADDER
```

产物（`artifacts/open-source-poc/oip/`，artifacts 目录被 .gitignore 忽略）：

- `ladder.plcopen.xml` — 7693 字节，根 `<project xmlns="http://www.plcopen.org/xml/tc6_0201">`，含 `<LD>` 图结构（localId / connectionPointIn / connection）。
- `reimported.source.st` — 从 XML 读回的 `LADDER ... END_LADDER` 源码。
- `roundtrip.summary.json` — `hadLD=true、importNotes=[]、equal=true`，5 步输出原始与重导入一致。

结论：OIP 的 `src/plc` 在无 Electron/3D 的情况下即可作为纯逻辑库运行，**能创建梯形图、导出 PLCopen TC6 XML、重新导入并保持扫描级行为一致**。这正是任务 B 要求的能力，且不依赖桌面应用或 Docker。注意：OIP 解释器是其 IEC 子集，属于 `Simulated/Experimental`，不是厂商 IDE 编译。

## PoC C — Beremiz（PLCopen XML ↔ IEC 文本树往返）

工作目录：临时克隆的 Beremiz 根工程。安装 `lxml` 后运行其 `tc6_tree_convert` 自带测试（无需 wxPython/matiec）。

| 测试 | 结果 |
|---|---|
| `test_roundtrip.py` | 5 测试通过；语料 **46 个项目** XML→文本树→XML 规范化比较相等 |
| `test_graph.py` | 7 测试通过；语料中所有 FBD/**LD**/SFC POU 的 XML→文本→XML 规范化相等 |
| `test_parser.py` | 17 测试通过（1 跳过） |
| `test_comments.py` | 4 测试通过 |
| `test_save.py` | 6 测试通过 |

自建往返脚本（`poc_beremiz_roundtrip.py`，结果 `artifacts/open-source-poc/beremiz/roundtrip.summary.json`）：

- 46 个 `plc.xml` 全部执行 `read_xml → xml_to_tree → tree_to_xml`，`canonical diff = null`，`all_equal=true`。
- 示例工程 `iec61131_lang_test` 的 `CounterLD.ld`（LD 网络，含 OUT_VARIABLE/IN_OUT_VARIABLE/BLOCK/LEFT_POWER_RAIL 等 TC6 元素）成功导入为文本树并重建 `rebuilt.plc.xml`（155634 字节）。
- 有 3 个工程（`first_steps`、`iec61131_lang_test`、`legacy_execution_order`）产生 `.ld` 文件并全部保留；其余工程梯形图以 FBD 为主。

结论：Beremiz 的 TC6 转换器在本机可运行，**PLCopen XML 工程与 LD 网络的往返转换保留语义**。**编译未验证**：需要 matiec 与 Beremiz 目标构建工具链（本机无），按任务禁止用通用仿真冒充原厂编译，标记为 Blocked。

## 任务第三阶段逐项覆盖矩阵

任务文件对 A/B/C 三个 PoC 各列出具体要求项。下表逐条给出本轮状态，避免以"整体通过"掩盖未跑通的环节。状态口径：`已实证`＝本机执行并有产物；`部分实证`＝该条中的一部分子情形被执行；`Blocked`＝环境缺失（Docker/matiec/Electron GUI），非失败也不推断为通过；`未验证`＝本轮未执行。

### A. SemaPLC

| 任务要求项 | 状态 | 证据 / 阻断原因 |
|---|---|---|
| 自然语言生成 PLC 程序 | 未验证 | 生成发生在 Agent 侧，SemaPLC 只提供编译/检查/运行工具与 `sema-plc-benchmark`（Agents4PLC、Spec2Control）数据集；本轮未做"自然语言→ST→下游"端到端实验 |
| 编译 | Blocked | `node dist/cli.js compile sample.st` 失败于 `iec2c`（本机无 Docker，缺 `openplc-plc-dev` 与 MatIEC 链） |
| 仿真 | Blocked | OpenPLC 运行时需 `--platform=linux/amd64` Docker 镜像 |
| 输入信号驱动 | Blocked | `plc_forceVariables` / `plc_waitFor` 需运行时在线；`plc_buildSimulation` 在 `PLC_ENGINE=none` 离线工具集中可见，但本轮未执行、也未检验其产物能否承载输入驱动 |
| 输出变量追踪 | Blocked | `plc_trace` / `plc_readVariables` / `plc_record`（`librecorder.so` 每扫描周期录波）需运行时在线 |
| 自动行为验证 | Blocked | `plc_verifyBehavior` 与 CLI `verify <planFile>` 需运行时在线 |
| （附）MCP 可被外部调用 | 已实证 | `node dist/cli.js serve` 经 stdio `initialize`/`tools/list` 返回 16 工具 |
| （附）静态 IO 映射提取 | 已实证 | `detectIO sample.st` 解析出 `%IX0.0` discrete_input / `%QX0.0` coil |

结论：PoC A 的 6 项要求中 **0 项已实证：1 项未验证（自然语言生成，属 Agent 侧能力），5 项 Blocked（全部指向同一个缺失前置条件——本机无 Docker OpenPLC 运行时）**。编译失败原因已定位为环境缺失而非代码缺陷。工具面（构建、单测、MCP stdio、离线 IO 提取）已实证。该 PoC 的实质结论是"SemaPLC 的生成—编译—仿真—验证闭环必须绑定具备 Docker 的主机"，不能表述为 SemaPLC 已完成 PoC A。

### B. Open Industry Project

| 任务要求项 | 状态 | 证据 / 说明 |
|---|---|---|
| 创建梯形图 | 已实证 | `poc-oip-roundtrip.test.ts` 中 `LADDER ... END_LADDER` 源经 OIP 解析编译 |
| 编辑触点、线圈、分支和功能块 | 部分实证 | 往返用例覆盖常开触点串联、常闭触点、`Start` 与 `Guard` 两支路并联分支、`TON` 功能块（`IN`/`PT`/`ET` 引脚）与 `Motor`/`Alarm` 线圈；**图形化 GUI 交互编辑未测**（本轮不启动 Electron/浏览器） |
| 导出 PLCopen XML | 已实证 | `artifacts/open-source-poc/oip/ladder.plcopen.xml`，7693 字节，根 `tc6_0201`，含 `<LD>` |
| 重新导入并验证 | 已实证 | `roundtrip.summary.json`：`hadLD=true`、`importNotes=[]`、`equal=true`（5 扫描 `Motor`/`Alarm` 全等） |
| MCP 能否被现有 Codex 环境调用 | 未验证 | OIP MCP 仅存在于 Electron 桌面壳（`127.0.0.1:5189/mcp`，需用户在设置里手工开启且窗口存活）；本轮未做握手。当前可自动化调用的入口是库层 `vitest` 与 `scripts/*.mjs`（`npm run st-oracle:xml`、`test-project`） |
| （附）上游测试基线 | 已实证 | `npx vitest run src/plc/ladder src/plc/exchange`：11 文件 / 240 测试通过（上游 239 + 自建 1） |

结论：PoC B 的 5 项要求中 **3 项已实证、1 项部分实证、1 项未验证**。"创建 LD → 导出 TC6 XML → 重导入 → 行为一致"闭环成立。

### C. Beremiz

| 任务要求项 | 状态 | 证据 / 说明 |
|---|---|---|
| 创建 PLCopen XML 工程 | 部分实证 | `tree_to_xml` 重建出 `rebuilt.plc.xml`（155634 字节，来自 `iec61131_lang_test`）；**未从零创建空白工程**，本轮以上游 46 个 `plc.xml` 语料为输入 |
| 导入 LD 网络 | 已实证 | `CounterLD.ld`（含 `OUT_VARIABLE`/`IN_OUT_VARIABLE`/`BLOCK`/`LEFT_POWER_RAIL`）成功导入文本树；另有 `LDNestedBranches.ld`、`LDUnequalBranches.ld`；3 个项目含 `.ld` 且全部保留 |
| 编译 | Blocked | 需 `matiec` + 目标 GCC 工具链（本机无）；按任务红线不得以通用仿真结果替代 |
| 往返转换是否保留逻辑 | 已实证（格式层） | 46/46 `canonical_diff=null`、`all_equal=true`；`test_graph.py` 覆盖语料中全部 LD/FBD/SFC POU 的 XML→文本→XML 规范化相等 |
| （附）自带测试 | 已实证 | `test_roundtrip`(5) + `test_graph`(7) + `test_parser`(17，1 跳过) + `test_comments`(4) + `test_save`(6) |

结论：PoC C 的 4 项要求中 **2 项已实证、1 项部分实证、1 项 Blocked**。需注意本轮证明的是**交换格式的规范化等价**（字节重排后语义结构相等），扫描级行为等价由 PoC B 的 OIP 解释器侧证明，Beremiz 侧未执行运行时。

## 汇总：已验证 vs 未验证

| 能力 | SemaPLC | OIP | Beremiz |
|---|---|---|---|
| 源码可构建/可运行 | 是（Node/TS） | 是（TS，仅 `src/plc`） | 是（Python + lxml 转换器） |
| LD 原生创建/编辑 | 未证实（以 ST 为主） | 是（梯形图模型 + `<LD>`） | 是（TC6 LD 文本树） |
| PLCopen XML 导出/导入 | 未证实 | 是（TC6 0201，往返+行为一致） | 是（TC6，46 工程往返一致） |
| ST/行为仿真 | 依赖 Docker OpenPLC（Blocked） | 内嵌解释器（Simulated） | 依赖运行时（未跑） |
| 编译 | 依赖 Docker MatIEC（Blocked） | 非目标（子集解释器） | 需 matiec/目标链（Blocked） |
| MCP 接口 | 是（stdio，16 工具） | 桌面应用声明 MCP（未握手） | 无原生 MCP（CLI/库） |
| 独立部署 | 是（CLI/MCP） | 可（`src/plc` 可独立调用） | 是（用户安装/脚本调用） |

## 对集成决策的影响

1. **OIP 是当前唯一可在无 Docker/无厂商 IDE 环境下完成“LD 创建 → PLCopen XML → 重导入 → 行为一致”闭环的项目**，最适合作为第一批外部验证目标（与决策文档“先以 OIP 做互操作”一致）。
2. **SemaPLC** 的 MCP/CLI 边界已实证可用，但完整仿真必须固定 Docker OpenPLC 运行时；正式集成前需在具备 Docker 的主机锁定镜像摘要并重跑编译/仿真。
3. **Beremiz** 的格式转换层可独立运行，适合作为 PLCopen XML 兼容性对照；编译需 matiec 工具链，需在 Linux/具备工具链的主机补做。
4. 三者结果均为 `Simulated/Experimental`，**不得提升任何厂商能力状态**；也不得把 OpenPLC/OIP/Beremiz 产物当作厂商原生编译结果。

## 复现与后续

- 复现命令与产物见各 PoC 小节；重活（Docker、matiec、Electron）需在对应工具链主机上补做。
- 剩余工作：
  1. 在具备 Docker 的主机锁定 `openplc-runtime-matiec` 镜像摘要，重跑 SemaPLC 的 ST 成功/失败编译与行为用例。
  2. 对 OIP 桌面 MCP 做 `tools/list` 与副作用审计（本轮仅验证 `src/plc` 库层）。
  3. 在 Linux 或已装 matiec 的主机完成 Beremiz 离线 build 并记录产物哈希。
  4. 将 PoC B 的 `<LD>` XML 输入到 Beremiz/OpenPLC 做跨工具往返（本轮仅各自内部往返通过）。
- 环境限制：本机无 Docker、无 matiec、无 .NET 8 运行时；这些不影响已记录的库层/转换层结论，但阻断编译与容器仿真。
- 分发边界：`artifacts/open-source-poc/beremiz/tree/` 下的 157 个 `.st`/`.fbd`/`.ld`/`.sfc`/`.il` 与 `rebuilt.plc.xml` 是 Beremiz 上游 GPLv2+ 示例工程经 `tc6_tree_convert` 转换得到的派生产物，仅作为本机往返验证证据。`artifacts/` 已被 `.gitignore` 第 5 行忽略，这些文件不得提交入库、不得随本产品打包分发，也不得作为本仓库任何源码或资源的来源。上游代码与示例工程本体不在本仓库任何目录中。
