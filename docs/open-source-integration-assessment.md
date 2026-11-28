# PLC 开源生态集成技术评估报告

- **调研与核查日期：** 2026-11-28
- **目标基线仓库：** `PLC-AI-Assistant`（`PlcMcp.slnx`，.NET 8 MCP 服务）
- **评估对象：** SemaPLC、Open Industry Project、Beremiz、KronEditor、NiRuLogic
- **证据方法：** 已于 2026-11-28 通过 `git ls-remote` 与浅克隆拉取上述 5 个官方上游仓库默认分支快照，直接检查其源码树、依赖清单（`package.json` / `go.mod` / `requirements*.txt` / `Dockerfile`）、入口源码与根目录/子目录许可证原文。
- **执行状态：** 第一阶段静态审查阶段未在本机编译或启动外部项目；其后第三阶段已对 **SemaPLC、Open Industry Project、Beremiz** 在隔离临时工作区完成可复现 PoC（构建、单元测试、MCP stdio 握手、PLCopen XML/LD 往返导入导出），结果见 [`open-source-integration-poc-report.md`](open-source-integration-poc-report.md)。**Docker OpenPLC 容器仿真、matiec 编译、Electron 桌面 MCP 握手、软 PLC 与真机连接仍未在本机验证**；KronEditor、NiRuLogic 仍仅静态审查。文中凡未在本机执行验证的运行/编译/仿真能力一律标注未验证，严禁将源码/README 静态审查等同于“已运行通过”。
- **证据口径区分：**
  - **`[源码实证]`**：直接核对上游仓库代码、配置文件、测试文件或许可证原文得到的事实。
  - **`[仅 README/文档声明]`**：仅见于上游 `README.md`、官网或文档描述，尚未通过本机执行实证或对应源码未在本次静态核查范围内完全跑通的声明。

---

## 一、上游仓库快照与核查基线

| 项目 | 官方仓库 / 官网 URL | 核查分支 / Tag | 固定 Commit SHA（2026-11-28 核查） | 上游最新提交日期 |
|---|---|---|---|---|
| **SemaPLC** | <https://github.com/midea-ai/SemaPLC> | `main` | `fea1b87a112bf947197f501168ee35771fdc6377` | 2026-10-21 |
| **Open Industry Project (OIP)** | <https://github.com/Open-Industry-Project/Open-Industry-Project><br>官网：<https://www.openindustryproject.org/> | `main` | `94142e4095abace349af9231b159b4ae6f0df31b` | 2026-11-27 |
| **Beremiz** | <https://github.com/beremiz/beremiz><br>官网：<https://beremiz.org/> | `master` / tag `v1.6.2`（注：当前远端仅有 `master` 分支，无 `python3` 分支） | `b857b7f7552de165a3755022aac30c6624feb412` | 2026-11-10 |
| **KronEditor** | <https://github.com/Krontek/KronEditor> | `main`（最新 tag `v1.1.2` 为 `128ac3c68d6915784e1f2a6ed423b18690f2e0f1`） | `8518d0ff2c3b3f9c2ee11a50803b5ea891abbda0` | 2026-11-24 |
| **NiRuLogic** | <https://github.com/NiRuLabs/NiRuLogic> | `main` | `4ed28d6f70ef7ed6643953aa7d5c16433c09db39` | 2026-07-28 |

---

## 二、横向能力与风险总览

| 项目 | 运行语言与核心环境 | 源码级许可证与关键冲突 | LD / PLCopen XML / ST 实况 | 仿真与编译机制 | MCP / CLI / 外部调用入口 | 归类初判 |
|---|---|---|---|---|---|---|
| **SemaPLC** | TypeScript / Node.js `>=18` + React 18 + Docker (`linux/amd64` OpenPLC + matiec + rusty) | `[源码实证]` 顶层 `LICENSE`、两子包及 `sema-core-2.0.5.tgz` 均为 **MIT**；但容器镜像编译打包 **matiec (GPL-3.0)**、**rusty (LGPL-3.0)**、**OpenPLC Runtime (GPL-3.0)** | `[源码实证]` 以 **ST** 为核心；`st-to-ladder.ts` 仅将 ST 单向转为 React Flow 只读视图；未见 PLCopen TC6 XML 交换或厂商 LD 导出 | `[源码实证]` `rusty plc --check` 静态检查 + `matiec iec2c` -> `xml2st` -> ZIP -> OpenPLC Docker GCC 编译与扫描执行；含 `forceVariables` / `verifyBehavior` / `record` | `[源码实证]` `sema-plc-tools` 提供 **MCP stdio**（`serve`，16 个工具，含 `--lite` 6 工具与 `PLC_ENGINE=none` 2 工具收面）及独立 **Node CLI**（`compile`/`verify`/`status` 等） | **MCP/CLI 外部容器验证候选（非厂商编译器）** |
| **Open Industry Project** | TypeScript + Vite + React 19 + Three.js + Jolt WASM（Node `>=24`）；桌面壳 Electron `45.2.3` + `koffi` + `libplctag 2.7.2` | `[源码实证]` 根 `LICENSE` 为 **MIT**；但运行包含 **occt-import-js/OCCT 7.6.1 (LGPL-2.1, WASM)**、`ses` (Apache-2.0)；桌面壳含 **libplctag (MPL-2.0)** 与 Electron **FFmpeg (LGPL-2.1+)**；商标保留（MIT 不授权使用 OIP 名称/Logo） | `[源码实证]` 自研 IEC 61131-3 **ST/LD 子集**；`ladderXml.ts`、`export.ts`、`importXml.ts` 实现 **PLCopen TC6 (`tc6_0201`) XML** 双向转换（含 `<LD>` 拓扑）并通过 `xmllint` + `tc6_xml_v201.xsd` oracle 校验 | `[源码实证]` 浏览器/桌面内 3D 物理+PLC 扫描解释器仿真与确定性无头场景测试（`run_test` / `test-project`）；非厂商本地编译器；桌面壳可外连真实 PLC（Modbus/OPC UA/EIP/S7/SLMP/ADS） | `[源码实证]` **仅桌面端**提供 MCP Streamable HTTP（`http://127.0.0.1:5189/mcp`，POST JSON-only，默认需用户授权）；CLI 脚本需通过 Vite SSR 加载 `src/`（`validate-project`/`check-st`/`test-project`） | **首选 PLCopen/LD 互操作与 3D 虚拟调试候选** |
| **Beremiz** | Python 3（文档基线 Python 3.14 / Ubuntu 26.04）+ wxPython `4.2.4` + `lxml` + `click` + `asyncua` + C/MatIEC/GCC | `[源码实证]` 三段式 copyleft：**IDE/CLI 为 GPLv2+**（`COPYING_for_IDE`）、**Python runtime 为 LGPLv2.1+**、**C++ runtime 为 GPLv3+** | `[源码实证]` 原生 **PLCopen TC6 XML (`plc.xml`)** 模型，覆盖 LD/FBD/SFC/ST/IL；`tc6_tree_convert` 支持 `plc.xml` 与文本树（`.st/.ld/.fbd/.sfc/.il`）互转，且遇不支持扩展显式报错 | `[源码实证]` MatIEC (`iec2c`) + GCC 编译为目标二进制（Linux/Win32/OSX/Xenomai/Generic）；具备本地与远程 runtime | `[源码实证]` **无内置 MCP Server**；`Beremiz_cli.py`（基于 `fake_wx` + `click`）提供 `clean`/`build`/`transfer`/`run`/`stop`/`connect`/`flush`；`tc6_tree_convert` 提供转换 CLI | **仅限用户自装外部 CLI 离线互操作（严禁代码移植或随包分发）** |
| **KronEditor** | React 18 + ReactFlow 11 + Monaco + Go `1.25.0`（`host-agent` + `server`）+ Python `setup_toolchain.py` + Clang/LLVM + C runtime | `[源码实证][重大风险]` 根目录 `LICENSE` 原文为 **GPL-3.0**，但 `README.md` 徽章/末行及 `server/LICENSE` 仍写 **MIT**，顶层 `package.json` 为 `private: true` 且无 `license` 字段——**存在明确许可证矛盾** | `[源码实证]` 编辑器支持 LD 与 ST，`CTranspilerService.js` 将逻辑转译为 C；`XmlService.js` 使用**自有 `<PLCProject>` XML**（`<Content>` 内嵌 JSON CDATA），**不支持 PLCopen TC6**（`Standards/plcopen.md` 仅指 Motion Control `MC_*` 功能块） | `[源码实证]` Go `host-agent` 调 Clang/LLVM 交叉编译（x86_64/ARM）及 `.so` 热更新；`[仅 README 声明]` 本地仿真读取 `/proc/<pid>/mem`，仅支持 Linux | `[源码实证]` **无 MCP Server，无独立 PLC 工程 CLI**；`host-agent` 仅提供 `:7171` HTTP/SSE 接口驱动自身浏览器 IDE 与内置 LLM 代理 | **当前不建议使用（许可证矛盾 + 定位/格式不匹配）** |
| **NiRuLogic** | Go `1.25.0`（`go build -tags ce` 单二进制，SQLite `modernc.org/sqlite` + `go-git/v5` + `gorilla/websocket`）+ 浏览器原生 JS/CodeMirror + 可选 `arduino-cli` | `[源码实证]` 根 `LICENSE` 为 **AGPL-3.0**；`CLA.md` 授权 NiRuLabs 双重商业许可；静态库含 CodeMirror/sql.js (MIT) | `[源码实证]` 原生可视化梯形图编辑器，内部文本交换格式为 **NiRuScript**（类 Python 表达式）；**无 PLCopen TC6 XML，无 IEC ST 编译器**（编译目标为 Arduino `.ino` C++） | `[源码实证]` 浏览器内扫描周期仿真；硬件路径通过 `arduino-cli` 编译烧录 Arduino Uno/Nano（JSON `target_defs`） | `[源码实证]` `platform/core_mcp.go` 暴露 `/mcp/sse`、`/mcp/http`、`/mcp/ws`；但它是**浏览器中继**（需开着浏览器网页才能响应工具调用），且 `main_ce.go` 默认监听 `:8081`（全网卡） | **仅作独立隔离学习/教学演示参考（严禁复用 AGPL 代码或接生产）** |

---

## 三、分项目详细源码核实

### 1. SemaPLC（`midea-ai/SemaPLC`）

- **来源与版本：** <https://github.com/midea-ai/SemaPLC>，`main` 分支 commit `fea1b87a112bf947197f501168ee35771fdc6377`（2026-10-21），核查日期 2026-11-28。
- **源码结构与依赖 `[源码实证]`：**
  - `sema-plc-tools/`（包名 `@sema/plc-tools`，TypeScript / Node `>=18`）：依赖 `@modelcontextprotocol/sdk` `^1.12.0`、`commander` `^12.0.0`、`axios` `^1.7.0`、`socket.io-client` `^4.7.0`、`yaml` `^2.9.0`。入口为 `src/cli.ts`、`src/server.ts`、`src/compiler.ts`、`src/config.ts`。
  - `sema-plc-web/`（包名 `plc-vis-web`，`private: true`）：React 18 + Vite 5 前端 + Express `:3001` / WS `:3002` 后端，通过 `file:vendor/sema-core-2.0.5.tgz` 嵌入 `sema-core`（实查压缩包内 `package/package.json`：`license: "MIT"`），并把 `cdilga/ladder-logic-editor`（MIT）源码并入 `src/{lang,models,transformer,ladder-nodes}/`。
  - `sema-plc-tools/runtime/Dockerfile.plc-dev`：强制 `--platform=linux/amd64`，从源码构建 **PLC-lang/rusty `v0.5.0`**（依赖 LLVM 21）、下载 **matiec `v4.0.11`** 与 **xml2st `v4.0.3`**，并基于固定 MatIEC 时代 commit `f1a70e9` 的 **OpenPLC Runtime v4** 自建镜像（编译进 `librecorder.so` 每扫描周期录波插件）。
  - `sema-plc-benchmark/`：包含 Agents4PLC 与 Spec2Control 数据集（Apache-2.0）。
- **LD / PLCopen XML / ST 能力：**
  - `[源码实证]` 编译与检查链（`sema-plc-tools/src/tools/check.ts`、`compile.ts`、`compiler.ts`）完全围绕 **IEC 61131-3 ST**：`plc_check` 调容器内 `rusty`（`plc --check`），`plc_compile` 先跑 `findUnassignedOutputs()` 拒绝未赋值的 `%Q`“死输出”，再经 `docker exec` 调用 `iec2c -f -p -i -l program.st`、`xml2st` 生成调试产物并打包 ZIP。
  - `[源码实证]` `sema-plc-web/src/transformer/st-to-ladder.ts` 实现 `ST -> AST -> LadderIR -> DiagramLayout -> ReactFlow` 单向转换，用于前端梯形图可视化与实时状态高亮；仓库中**未发现** PLCopen TC6 XML 解析/导出器或原生 LD 工程导出器。
- **MCP / CLI / 外部调用边界：**
  - `[源码实证]` `src/server.ts` 实现标准 **MCP stdio server**（`StdioServerTransport`），`TOOLS` 数组包含 **16 个工具**：`plc_compile`、`plc_detectIO`、`plc_check`、`plc_upload`、`plc_buildAndRun`、`plc_start`、`plc_stop`、`plc_status`、`plc_getLogs`、`plc_readVariables`、`plc_trace`、`plc_record`、`plc_waitFor`、`plc_forceVariables`、`plc_verifyBehavior`、`plc_buildSimulation`。
  - `[源码实证]` 具备两级安全/能力收面机制：`--lite` 模式仅暴露 `LITE_TOOLS`（6 个只读/停机/场景工具，物理移除编译、上传与交互式 force）；`PLC_ENGINE=none` 离线模式仅暴露 `OFFLINE_TOOLS`（`plc_detectIO`、`plc_buildSimulation`），防止 Agent 在无 Docker 时把基础设施故障误判为 ST 语法错误。
  - `[源码实证]` `src/cli.ts` 提供独立 CLI 命令：`serve [--lite]`、`verify <planFile> [--only]`、`status`、`compile <file>`、`detectIO <file>`、`genModbusConfig <file>`、`readVariables`、`buildAndRun <file>`、`force`、`trace`、`waitFor`、`genScene <file>`。
  - `[源码实证]` `src/config.ts` 用正则校验 `PLC_CONTAINER` 与 `PLC_DOCKER_BIN` 后通过 `execFile` 调用 Docker（容器内部仍调用 `bash -c`）；默认配置指向 `https://localhost:8443`、容器 `openplc-plc-dev`、开发凭据 `admin`/`admin123`。
- **许可证与供应链边界：**
  - `[源码实证]` 仓库自身 TS/JS 代码为 **MIT**，通过“独立 CLI 进程（`docker exec`）+ REST API”的单纯聚合（mere aggregation）边界与 GPL/LGPL 工具解耦；但按 `THIRD_PARTY_NOTICES.md` 自述，若**分发构建出的 Docker 镜像**，必须履行镜像内 **matiec (GPL-3.0)**、**rusty (LGPL-3.0)**、**OpenPLC Runtime (GPL-3.0)** 二进制的对应源码披露与许可证保留义务。
- **PoC 实测（2026-11-28，`[本机运行]`）：** `npm ci` + `npm run build` 成功；`npm test` 554/555 通过（唯一失败为 `tests/tools/skillSkeletons.test.ts` 的文档骨架断言，与 PLC 功能无关）；`node dist/cli.js serve` 经 MCP stdio `initialize`/`tools/list` 握手返回 16 个工具；`detectIO` 离线正确解析 `%IX/%QX`。`compile` 在 `iec2c` 阶段失败，因本机无 Docker/OpenPLC 运行时。**仍未验证：** Docker 镜像构建（`build-matiec-base.sh` + `Dockerfile.plc-dev`）、容器内 `verify` 行为闭环。详见 PoC 报告。

---

### 2. Open Industry Project（`Open-Industry-Project/Open-Industry-Project`）

- **来源与版本：** <https://github.com/Open-Industry-Project/Open-Industry-Project>、官网 <https://www.openindustryproject.org/>，`main` 分支 commit `94142e4095abace349af9231b159b4ae6f0df31b`（2026-11-27），核查日期 2026-11-28。
- **源码结构与依赖 `[源码实证]`：**
  - 根目录 `package.json`（`oip-web`，`engines.node >= 24`，TypeScript + Vite + React 19 + Three.js `^0.187.0` + `monaco-editor` `^0.57.0` + `@codemirror/*` + `ses` `2.3.0` + `occt-import-js` `^0.0.23` + 本地 fork `jolt-physics` `vendor/jolt-physics-1.1.1-oip.12.tgz`）。
  - `src/plc/`：完整的内置软 PLC 子系统，含 ST/LD 解析、类型检查（`checker.ts`、`checkStmt.ts`、`checkPous.ts` 等）、解释器（`interpreter.ts`）、梯形图模型与 XML 序列化（`ladder/ladder.ts`、`ladder/ladderXml.ts`）、PLCopen/文本交换（`exchange/export.ts`、`exchange/importXml.ts`）、一致性用例库（`conformanceCases.ts`、`ladder/ladderXml.test.ts`）。
  - `apps/desktop/`（`oip-desktop`，Electron `^45.2.3`）：独立依赖树，含 `mcpServer.cjs`、`node-opcua-*` `2.186.17`、`koffi` `3.3.2`、预编译原生库 `libplctag 2.7.2`（`plctag.dll` / `libplctag.so`）及 `adsIo.cjs`（运行时动态加载本机已有 Beckhoff `TcAdsDll.dll`，不自带）。
- **LD / PLCopen XML / ST 能力：**
  - `[源码实证]` `src/plc/ladder/ladderXml.ts` 与 `src/plc/exchange/export.ts` / `importXml.ts` 实现了 **PLCopen TC6 (`http://www.openindustryproject.org/plcopenxml` 扩展命名空间 + 标准 `tc6_0201` schema)** 导入导出，支持 `<LD>` 图形图元（左右母线、`contact`、`coil`、`block`、`connectionPointIn`、`inVariable`）以及标准功能块引脚别名映射（如 `CTU.R -> RESET`、`SR.S1 -> SET1`）。
  - `[源码实证]` `importXml.ts` 采用**严格显式拒绝策略**：无法映射的厂商 `addData`、不支持的 POU 体/类型会记录在 `notes` 中拒绝静默丢失；`scripts/oracle-plcopen.mjs`（`npm run st-oracle:xml`）调用 `xmllint` 对照 Beremiz 仓库固定 SHA 的 `tc6_xml_v201.xsd` 验证导出 XML。
  - `[仅 README/文档声明]` README 与 `THIRD_PARTY_NOTICES.md` 明确声明其 PLC 引擎仅实现 IEC 61131-3 及 PLCopen Motion 的**子集**，未获官方认证，且仍在与其他实现核对一致性，**不可等同于任何商业厂商 IDE 编译**。
- **MCP / CLI / 外部调用边界：**
  - `[源码实证]` MCP 服务**仅存在于 Electron 桌面壳**（`apps/desktop/mcpServer.cjs` 与 `docs/agent-tools.md`明确说明 `"Desktop only... There is no browser door."`）：
    - 协议与传输：手写精简 Streamable HTTP（`POST` 单次 JSON 响应，无 SSE/会话），监听 **`http://127.0.0.1:5189/mcp`**（仅 loopback），强制校验 `Host`（防 DNS rebinding）、`Origin`（拒绝浏览器跨域）、`Content-Type: application/json`，支持 `2026-07-28` 与 `2025-11-25`/`2025-06-18`/`2025-03-26`/`2024-11-05` 协议版本。
    - 权限与门控：已安装包默认关闭，需用户在 `Settings > Agent connections` 弹窗同意开启；支持 `OIP_MCP=0` 禁用与 `OIP_MCP_PORT` 覆盖；每次编辑操作走编辑器 Undo 栈并生成 `Agent: ...` 历史记录（`run`/`stop`/`set_tag` 等运行态操作不写文档）。
    - 工具集（`src/editor/agent/tools.ts`、`programTools.ts`、`partTools.ts`、`viewTools.ts`、`apps/desktop/agentProjects.cjs`）：包含 `list_projects`、`open_project`、`new_project`、`get_program`、`set_program`、`list_pous`、`get_pou`、`set_pou`、`check_program`、`rename_tag`、`assign_io`、`run`/`stop`/`pause`/`step`/`force_tag`/`release_forces`/`run_test` 等。
  - `[源码实证]` CLI 能力通过 `package.json` 脚本提供（`npm run validate-project`、`npm run check-st`、`npm run test-project`、`npm run st-oracle:xml`）；底层是 `scripts/*.mjs` 通过 `vite.ssrLoadModule` 加载 `src/` TypeScript 模块（需完整源码检出 + `Node >= 24`，非独立预编译二进制 CLI）。
  - `[源码实证]` 桌面壳含外部 PLC 通信能力（Modbus TCP、OPC UA、EtherNet/IP、S7 PUT/GET、SLMP、ADS），在我方离线验证场景必须禁用外部连接配置，仅使用内置仿真器。
- **许可证与供应链边界：**
  - `[源码实证]` 核心仓库为 **MIT**，且 `eslint.config.js` 设有 `gplOracleBan` 规则，严格禁止 `src/**` 导入任何 GPL 测试预言机（`openplc-editor`、`strucpp` 等）。
  - `[源码实证]` 但发布产物携带非 MIT 第三方组件：`occt-import-js`（**LGPL-2.1**，独立 lazy WASM worker）、`ses`（Apache-2.0）、桌面端 `libplctag`（**MPL-2.0**）和 Electron `ffmpeg`（**LGPL-2.1+**）；且 `THIRD_PARTY_NOTICES.md` 明确指出 MIT 不授予“Open Industry Project”商标与 Logo 使用权。
- **PoC 实测（2026-11-28，`[本机运行]`）：** 以 `npm ci --ignore-scripts`（跳过与 PLC 无关的 ffmpeg/gltf 后置脚本）安装依赖后，`npx vitest run src/plc/ladder src/plc/exchange` 通过 **11 文件 / 240 测试**（含自建 1 例，上游 239），覆盖“每个语料梯形图导出 `<LD>`、重导入、逐扫描行为一致”。自建用例 `ST(LADDER) → toPlcopenXml → importPlcopenXml → compile` 在 5 组输入下 `Motor/Alarm` 逐扫描相等，产出 7693 字节 `tc6_0201` XML（含 `<LD>`）。**仍未验证：** Electron 桌面端 Streamable HTTP MCP 握手与工具副作用审计；把 `PlcMcp.Engineering` 导出的 PLCopen XML 喂入 OIP 做跨实现往返。详见 PoC 报告。

---

### 3. Beremiz（`beremiz/beremiz`）

- **来源与版本：** <https://github.com/beremiz/beremiz>、官网 <https://beremiz.org/>，默认分支 `master` / tag `v1.6.2`，commit `b857b7f7552de165a3755022aac30c6624feb412`（2026-11-10），核查日期 2026-11-28。（注：当前远端已合并至 `master`，无 `python3` 分支。）
- **源码结构与依赖 `[源码实证]`：**
  - Python 3 应用（`doc/install.rst` 以 Ubuntu 26.04 / Python 3.14 为基线，`requirements.txt` 与 `requirements_pinned.txt` 固定依赖：`wxPython==4.2.4`、`lxml==6.1.1`、`asyncua==2.1.0`、`autobahn==26.7.1`、`click==8.4.1`、`pyopenssl==26.2.0`、`matplotlib==3.10.9`、`erpc`、`Nevow`、`wxglade`、`zeroconf`）。
  - 核心工程模块：`PLCControler.py`、`ProjectController.py`、`PLCGenerator.py`、`plcopen/`、`tc6_tree_convert/`、`targets/`（`Linux`、`Win32`、`OSX`、`Xenomai`、`Generic`、`toolchain_gcc.py`）、`C_runtime/`、`runtime/`、现场总线插件（`modbus/`、`opc_ua/`、`mqtt/`、`bacnet/`、`canfestival/`、`etherlab/`）。
  - 外部构建依赖：`beremiz/matiec`（IEC 61131-3 -> C 编译器）及目标平台 GCC/C 工具链。
- **LD / PLCopen XML / ST 能力：**
  - `[源码实证]` `PLCControler.py` 直接以 **PLCopen TC6 XML (`plc.xml`)** 为工程内部模型，完整涵盖 LD、FBD、SFC、ST、IL。
  - `[源码实证]` `tc6_tree_convert/`（`README.md` + Python 模块）实现了 `plc.xml` 与纯文本目录树（`plc/*.st`、`.ld`、`.fbd`、`.sfc`、`.il`）的双向无损转换与比对（`python -m tc6_tree_convert to-tree | to-xml | check`）。文档明确列出**拒绝静默丢弃**：遇到未支持的厂商专有元素、其他工具的 `addData`、多 body POU、命名/持久变量块等情况直接报错终止，并在盘面文件已修改时拒绝覆盖写回。
- **MCP / CLI / 外部调用边界：**
  - `[源码实证]` 仓库中**无任何 MCP Server 实现**。
  - `[源码实证]` `Beremiz_cli.py` + `CLIController.py` 通过 `fake_wx.py` 屏蔽 GUI 依赖后提供 `click` 链式 CLI：`clean`、`build [--target]`、`transfer`、`run`、`stop`、`connect`、`flush`，并支持 `--project-home`、`--config`、`--sdkpath`、`--buildpath`、`--uri`、`--extend`、`--keep`。其中 `transfer`/`run`/`stop`/`connect` 直接触及目标运行时，存在物理/运行副作用。
- **许可证与供应链边界：**
  - `[源码实证]` 根目录显式拆分为三份 copyleft 许可证原文：`COPYING_for_IDE`（**GPL-2.0 or later**）、`COPYING_for_Python_Runtime`（**LGPL-2.1 or later**）、`COPYING_for_C_Runtime`（**GPL-3.0 or later**）。外加 `matiec`（GPL-3.0）及可选插件（Modbus/CanFestival/EtherLab 等）各自许可。严禁将 Beremiz 源码复制进本仓库或未经完整 GPL 合规流程将其打包进我方二进制发布物。
- **PoC 实测（2026-11-28，`[本机运行]`）：** 安装 `lxml` 后运行 `tc6_tree_convert/tests`：`test_roundtrip`（5）、`test_graph`（7，含语料中所有 LD/FBD/SFC POU 的 XML→文本→XML 规范化相等）、`test_parser`（17，1 跳过）、`test_comments`（4）、`test_save`（6）全部通过。自建脚本对 **46 个 `plc.xml`** 执行 `read_xml → xml_to_tree → tree_to_xml`，规范化比较 `diff = null`；示例 `iec61131_lang_test/CounterLD.ld` 成功导入并重建 PLCopen XML。**仍未验证：** `Beremiz_cli.py build`（需 Python + wxPython + MatIEC + GCC 工具链）与编译产物。详见 PoC 报告。

---

### 4. KronEditor（`Krontek/KronEditor`）

- **来源与版本：** <https://github.com/Krontek/KronEditor>，`main` 分支 commit `8518d0ff2c3b3f9c2ee11a50803b5ea891abbda0`（2026-11-24；最新 tag `v1.1.2` 为 `128ac3c68d6915784e1f2a6ed423b18690f2e0f1`），核查日期 2026-11-28。
- **源码结构与依赖 `[源码实证]`：**
  - 前端：`package.json`（`name: "KronEditor"`，`version: "1.1.2"`，`private: true`，**无 `license` 字段**），React 18 + ReactFlow `11.11.4` + `@monaco-editor/react` `^4.7.0` + Vite 5。
  - 宿主代理与热更新：`host-agent/`（Go `1.25.0`，`go.mod` 依赖 `klauspost/compress`、`pkg/sftp`、`golang.org/x/crypto`、`hotswaplib`）、`hotswaplib/`、`resources/`（C 标准库与 HAL 头文件）、`setup_toolchain.py`（Python 3.8+ 拉取 Clang/LLVM 与目标 sysroot）。
  - 设备端守护：`server/`（Go `1.25.0`，`connectrpc.com/connect` + `protobuf`），面向树莓派、Jetson、BeagleBone、Orange Pi 等 Linux SBC（`CTranspilerService.js` 第 9–28 行定义板级 HAL 宏）。
- **许可证风险（核心阻断项） `[源码实证]`：**
  - 根目录 `LICENSE` 文件全文（219 行）为 **GNU GENERAL PUBLIC LICENSE Version 3 (GPL-3.0)**。
  - 然而 `README.md` 徽章（第 15 行）与末尾声明（第 96 行）仍写 **`MIT — Krontek, 2026`**，且 `server/LICENSE` 全文为 **`MIT License, Copyright (c) 2026 Krontek`**。
  - 根许可证（GPL-3.0）与 README/子包声明（MIT）直接矛盾，在法律上根 `LICENSE` 具有强约束力且存在未澄清的授权歧义。**在上游书面澄清并统一许可证文本前，禁止复制任何代码或将该软件作为构建/运行依赖。**
- **LD / PLCopen XML / ST 能力：**
  - `[源码实证]` 支持可视化 LD 与 ST 编程，`src/services/CTranspilerService.js`（7,876 行）将梯形图与 ST 直接转译为 C 代码，经 `host-agent/compile.go` 调 Clang/LLVM 编译为本地可执行文件或热更新 `logic.so`（含 FNV-1a 64 位结构体布局指纹 `fnv1a64Hex` 防 ABI 不兼容热替换）。
  - `[源码实证]` `src/services/XmlService.js` 读写的工程根元素为自有 **`<PLCProject>`**，各节（`DataTypes`、`Programs`、`TaskConfig`、`WatchTable`、`Fieldbus`、`HmiLayout`）将 ReactFlow/编辑器 JSON 序列化存入 `<Content><![CDATA[...]]></Content>`。它**不是** PLCopen TC6 XML（第 109 行显式拒绝非 `PLCProject` 根元素）。`Standards/plcopen.md` 实为 PLCopen **Motion Control Part 1 v2.0（`MC_*` 运动控制功能块）** 的实现对照规范，与工程交换 XML 无关。
- **MCP / CLI / 仿真边界：**
  - `[源码实证]` 仓库中**无 MCP Server**，也**无独立 PLC 工程 CLI**。`host-agent/main.go` 仅接收 `-addr`（默认 `:7171`）、`-resources-root`、`-toolchains-root`、`-app-data-dir`，提供 Web IDE 所需的 HTTP REST/SSE 接口及内置 LLM 聊天代理（`/api/host/ai/chat`、Anthropic OAuth、Ollama）。
  - `[仅 README/文档声明]` README 第 67 行明确标明本地仿真（通过 `shmmirror` 读取进程 `/proc/<pid>/mem`）**仅限 Linux（Linux-only）**，Windows 端仅能编辑与交叉编译部署。
- **本机未验证项：** 因许可证矛盾及 Linux-only 仿真限制，未在本机构建 Go `host-agent`、未下载 Clang/LLVM toolchain、未运行编译/热更新或测试。

---

### 5. NiRuLogic（`NiRuLabs/NiRuLogic`）

- **来源与版本：** <https://github.com/NiRuLabs/NiRuLogic>，`main` 分支 commit `4ed28d6f70ef7ed6643953aa7d5c16433c09db39`（2026-07-28），核查日期 2026-11-28。
- **源码结构与依赖 `[源码实证]`：**
  - `platform/`：Go `1.25.0` 服务（`go.mod` 依赖 `go-git/v5`、`gorilla/websocket`、`modernc.org/sqlite`、`golang.org/x/crypto`），社区版入口 `main_ce.go` 需 `go build -tags ce` 构建为单二进制，内嵌 `static/` 前端、SQLite 索引与 Git 版本历史管理。
  - `nirulogic/`：纯前端 JS 梯形图编辑器（`editor/`）、扫描执行引擎（`engine/`）、JSON 声明式元件库（`element_defs/`）与硬件目标库（`target_defs/`，Arduino Uno / Nano）。
  - `platform/core_compile.go`：收到编译请求后生成临时 `.ino` 草图并调用外部 **`arduino-cli compile --fqbn ...`** 输出 `.hex`/`.bin`。
- **LD / PLCopen XML / ST 能力：**
  - `[源码实证]` 具备原生图形化梯形图编辑器、扫描周期仿真器与基于 Git 的版本回溯；AI/脚本文本交换格式为自研 **NiRuScript**（类 Python 梯形图表达式）。
  - `[源码实证]` 全库检索 `plcopen` / `tc6` 无任何实现；**不支持 PLCopen TC6 XML 导入导出，也不具备 IEC 61131-3 ST 编译器**。
- **MCP / CLI / 部署与安全边界：**
  - `[源码实证]` `platform/core_routes.go` 与 `platform/core_mcp.go` 提供三种 MCP 端点：`/mcp/sse`（配 `/mcp/messages`）、`/mcp/http`（Streamable HTTP）、`/mcp/ws`（WebSocket）。
  - `[源码实证]` **关键架构耦合限制**：`core_mcp.go` 本质上是 **Go 服务端 <-> 浏览器编辑器页面的 JSON-RPC 中继器**（`mcpBrowserConn`），所有 MCP 工具执行与状态均由浏览器前端页面完成，**必须同时打开并连接浏览器编辑器页才能响应外部 MCP 调用**，无法作为纯无头（headless）CLI/后台编译 Worker 运行。
  - `[源码实证]` **默认网络安全风险**：`main_ce.go` 第 65–67 行默认监听 `fmt.Sprintf(":%d", *port)`（即 **`0.0.0.0:8081` 全网卡监听**而非 `127.0.0.1`），且 `core_app.go` 第 36 行 WebSocket 升级器设置 `CheckOrigin: func(r *http.Request) bool { return true }`，无内建鉴权。若本机测试运行，必须置于隔离宿主防火墙或反向代理后，不得直接暴露局域网/公网。
- **许可证与供应链边界：**
  - `[源码实证]` 根目录 `LICENSE` 为 **GNU Affero General Public License v3.0 (AGPL-3.0)**；`CLA.md` 规定贡献者向 NiRuLabs 授予 AGPL 与商业闭源双重再许可权；`THIRD_PARTY_LICENSES.md` 列出内嵌的 CodeMirror（MIT）与 `sql.js`（MIT）。
  - 若基于 NiRuLogic 修改并对外提供网络服务，将触发 **AGPL-3.0 §13** 向网络交互用户提供完整修改后源码的义务；严禁将其 Go/JS 源码移植进本仓库。
- **本机未验证项：** 尚未在本机使用 Go 1.25 构建 `nirulogic-ce`、未在浏览器连接态下测试 `/mcp/http` 或 `/mcp/sse` 握手、未测试 NiRuScript 往返或 `arduino-cli` 编译。

---

## 四、按决策分类的能力归属汇总

| 分类 | 具体对象与依据 |
|---|---|
| **可直接调用（隔离进程）** | **当前均未在本机完成接入验收，仅存在潜在候选边界：** `SemaPLC` 独立 CLI（`node dist/cli.js`）仅指向本机可丢弃 OpenPLC Docker；`Beremiz` 用户自装 `Beremiz_cli.py`（仅限 `clean`/`build` 离线工作副本）与 `tc6_tree_convert`；`NiRuLogic` 原版未修改二进制仅作独立学习/演示容器或隔离服务。 |
| **MCP / CLI 接入** | • **SemaPLC**：原生 MCP stdio（16 工具，支持 `--lite` 与 `PLC_ENGINE=none`）+ Node CLI，协议最易与现有外部进程桥接。<br>• **OIP**：仅 Electron 桌面版提供 loopback Streamable HTTP MCP（`127.0.0.1:5189/mcp`，需人工打开开关且强耦合打开窗口）；仓库内 `npm run validate-project` / `check-st` / `test-project` 可作 Vite SSR CLI 入口。<br>• **Beremiz**：无 MCP；具备成熟 headless Python CLI（`Beremiz_cli.py` + `tc6_tree_convert`）。<br>• **NiRuLogic**：提供 `/mcp/sse`、`/mcp/http`、`/mcp/ws`，但强依赖浏览器页面在线中继，无工程 CLI。<br>• **KronEditor**：既无 MCP Server 也无 PLC 工程 CLI。 |
| **可移植代码** | **禁止整库或跨语言盲目复制。** 仅在满足 MIT 许可证声明与独立审查前提下，可评估极小范围算法/规则参考移植至 C#：<br>• **OIP（MIT 核心 `src/plc/`）**：`ladderXml.ts` 中的 PLCopen TC6 `<LD>` 拓扑规则与标准功能块引脚别名表（`IMPORT_PIN_ALIASES`）；严禁触及 `occt-import-js`（LGPL-2.1）、`libplctag`（MPL-2.0）或 OIP 商标素材。<br>• **SemaPLC（MIT 核心 `sema-plc-tools/`）**：`findUnassignedOutputs` 死输出检查规则、`detectIO` 地址扫描规则、`iec2cErrorParser` 诊断格式化模式；严禁带入容器内 GPL/LGPL 工具链。 |
| **仅可借鉴（架构与设计模式）** | • **SemaPLC**：`verify` 声明式验证计划、`pulseScans` 扫描周期锚定脉冲、`LITE_TOOLS` / `OFFLINE_TOOLS` 工具收面策略。<br>• **OIP**：`gplOracleBan` ESLint 许可证边界隔离、`oracle-plcopen.mjs` 用 `tc6_xml_v201.xsd` 做外部 schema 校验、`importXml.ts` 对未知数据显式拒收不静默丢弃。<br>• **Beremiz**：`tc6_tree_convert` 文本树与 `plc.xml` 双向精确映射及磁盘并发修改拒绝保护。<br>• **KronEditor**：`fnv1a64Hex` 状态结构体 ABI 指纹门、`Standards/plcopen.md` 对 PLCopen Motion 状态机的逐条规格对照。<br>• **NiRuLogic**：NiRuScript 表达梯形图以降低 LLM 坐标出错率、JSON 声明式元件/目标定义。 |
| **不建议使用** | • **五个项目的共同禁区**：均**不得**替代 Siemens / Keyence / Mitsubishi / Omron / Inovance / CODESYS 原厂 IDE 编译器，均**不得**作为真实产线 PLC 的下载/写入/RUN-STOP/Force 后端。<br>• **KronEditor**：因根 `LICENSE`（GPL-3.0）与 README/`server/LICENSE`（MIT）存在重大冲突、无 MCP/PLC CLI、工程格式为自有 JSON-in-CDATA XML 且本地仿真仅限 Linux，**不建议纳入集成或代码复用**。<br>• **NiRuLogic**：不建议作为通用 IEC 61131-3 ST/PLCopen 后端或暴露在非受控网络中的 MCP 服务。<br>• **Beremiz**：不建议在本仓库发布包中捆绑其 GPL/LGPL IDE 与运行时。 |

---

## 五、本机 IDE / PLC 尚未验证的能力清单

1. **外部项目运行态：** SemaPLC、OIP、Beremiz 已在隔离临时工作区完成构建/单测/MCP stdio 握手/PLCopen-LD 往返 PoC（见 [PoC 报告](open-source-integration-poc-report.md)）；但 **Docker OpenPLC 仿真、matiec 编译、OIP Electron 桌面 MCP、KronEditor（许可证矛盾阻断）与 NiRuLogic 运行态**仍未在本机实证。
2. **PLCopen XML 与本仓库 `PlcMcp.Engineering` 互通性：** 已各自验证 OIP 与 Beremiz 内部的 PLCopen/LD 往返等价，但**尚未**用其产物检验本仓库 `PlcopenXmlParser`（`src/PlcMcp.Engineering/Plcopen/PlcopenXmlParser.cs`）与 `LadderIr`（`src/PlcMcp.Engineering/Ladder/LadderIr.cs`）在跨实现导入、保存、重开后的语义等价性。
3. **本仓库既有商用厂商 IDE / 真机边界（对照 [README.md](../README.md) 与 [docs/plc-vendor-coverage-roadmap.md](plc-vendor-coverage-roadmap.md)）：**
   - 商用品牌真实 PLC 现场读写、下载、RUN/STOP、Force IO 仍未完成台架/真机验证且处于策略禁止状态。
   - 西门子 TIA Openness、三菱 GX Works3 工程编译/导出（当前仅 `plc_gxworks3_doctor` 元数据探测）、欧姆龙 Sysmac Studio 交叉编译与仿真器自动化、基恩士 ACL 二进制会话与完整原生 LD 生成编译保存重开闭环、CODESYS PLCopen/原生 LD 从本平台 IR 生成并编译重开的完整端到端流程，均**不可由上述开源工具替代宣称已验证**。
   - 详见 [docs/open-source-integration-decision.md](open-source-integration-decision.md) 中的架构边界与准入门槛。
