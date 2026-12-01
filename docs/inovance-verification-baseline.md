# AI 工程开发基线：汇川核验

## 范围与证据规则

- 本轮需求来源：用户指定的 `D:/技术架构文档` 当前不存在；找到并读取 `D:\技术架构方案.md`（1281 行，v1.0）。该文件 Phase 4（1003–1032 行）要求核实 AutoShop `.hcpp/.hcp`、`MAIN.LD`、编译桥，以及可编辑原生 LD、编译零错误、保存重开和产物哈希。
- 用户明确要求：**一切以实测为主，不完全相信历史报告**。README / docs 中的历史“已验证”不自动计入本轮结果。
- 只处理本机离线工程和模拟器；不访问实体 PLC、不开放物理写入/下载/Force/RUN-STOP，不修改原厂模板和用户源工程，不提交或推送 Git。
- 以下为基线，不是“架构全部开发完成”的报告。

## 项目与复用边界

| 模块 | 现有实现与可复用点 |
|---|---|
| PlcMcp.Contracts | Target/Tag/Capability、工具描述、运行时/工程接口；保持无厂商 I/O |
| PlcMcp.Core | VendorCatalog、模拟目标目录 |
| PlcMcp.Runtime | 标签校验、计划/状态哈希、模拟写、只读监控 |
| PlcMcp.Adapters | 既有 Modbus TCP 编解码；InovanceSoftAddress / InovanceModbusTcpAdapter 显式映射 |
| PlcMcp.Engineering | 文件工作副本、ST lint、PLCopen、厂商 doctor、External Worker；AutoShop 容器/工程、ITP、模拟器、进程桥 |
| PlcMcp.Server | 现有 MCP stdio/router、治理服务、AutoShopInjectTools / AutoShopSimulatorServices |
| PlcMcp.GxWorks3.Worker | 既有独立 .NET Framework 元数据探针；本轮不改 |
| tests | xUnit：PlcMcp.Tests / PlcMcp.Engineering.Tests；包含 fake TCP/pipe 和显式 opt-in 的本机测试 |
| tools | 已有 AutoShop x86 native shim / inject bridge；不把厂商二进制加入仓库 |

本轮优先扩展以上实现，不另建平台或任务框架，不升级依赖。

## 本轮重新执行的基线

| 检查 | 真实结果 |
|---|---|
| Git status / diff | 开始时干净 |
| `dotnet build PlcMcp.slnx -c Release` | 通过：0 错误、25 警告；含轴 XML 空引用、Windows Registry 平台、测试 analyzer 警告 |
| `dotnet test PlcMcp.slnx -c Release --no-build` | 850 通过、0 失败、6 跳过；跳过项是 opt-in 本机测试，不是 IDE/模拟器通过证据 |
| 运行时 | SDK 10.0.300；未装 .NET 8 runtime，测试显式使用进程级 `DOTNET_ROLL_FORWARD=Major` |
| 厂商进程 | 初始仅 InoVarSharedService PID 5884，13939 回环监听；AutoShop 和 h5u_daemon 未运行 |
| 原生桥源码构建 | VS2022 v143 x86 成功；初次有 C4819 编码警告 |
| 真实工程链第一次运行 | 失败于 `write-config`：全新 TEMP 中缺 `plcmcp-handoff` 父目录，pending 配置文件无法创建；新建进程已回滚。尚未进入编译/监视 |

日志、TRX、REA 原始证据放在当前会话 scratch；不把临时工程/厂商 DLL/密钥放入仓库。

## 当前厂商文件身份（直接读取）

| 文件 | 大小 | SHA-256 |
|---|---:|---|
| AutoShop.exe | 55592960 | 22EFBE0E08E31F376FD83846CEAF66D9808386D75727FACDF66DA6242392031E |
| CommunicateEthernet.dll | 22499328 | FB420A9F6421BFC8DB158A13A7DC1DE65C09766E32CB51D67FAB4914D6D7FA0D |
| Simulator/h5u_daemon.exe | 628652 | ABFB982CBB1DF44F8DF83F8AB83734E68B5DF5DC5FF0AF97CD1BBF111B41E2BD |

AutoShop.exe 和 CommunicateEthernet.dll 的文件版本均为 `4, 12, 0, 0`；注册表产品显示版本 `V4.12.0.2`（调研观察），两者分别记录，不能只按营销/窗口版本锁定内部接口。

REA 6.7.0 `inspect-artifact` 已读取上述通信 DLL；Evidence ID `ev_71a8e1cda0c1cf65a10f54822c6ee4a6c5fadfc1a0b97b30676ce0a5e2f0d61e`，仅证明文件身份/容器清单，不证明功能。当前会话无 REA MCP；已安装 CLI 可用。doctor 未找到已配置的 Ghidra/Hopper/IDA/Kuna，zcode CLI 配置未见 REA 条目；不擅自安装或修改全局设置。

## 实现与验收缺口

| 要求 | 基线代码观察 | 本轮状态 |
|---|---|---|
| 运行时只读 | 复用显式映射 + Modbus TCP | 单元/回环基线通过；需重跑厂商模拟器，不代表真机 |
| `.hcp/.hcpp` 生成 | 容器重打包/模板复制及 XML 往返 | 已有离线测试；无模板默认 `MAIN.LD` 是空占位，不等于生成控制逻辑 |
| IDE 打开 | 自启动实例/桥接、窗口分类 | 初次实测失败，定位父目录创建缺陷 |
| 原厂编译 | 桥接提交 + 文件轮询 | 轮询仅按文件名判新、缺 hash、可能读到半写文件；待修复和重测。产物出现不等于“错误数为零” |
| 原生 LD 编辑与保存重开 | 没有经实测的 Ladder IR → MAIN.LD 转换 | 未完成；不能用模板复制或图像替代 |
| 监视真值 | 现有桥接区分 delivered，但顶层 Success 仍可能仅据 rc=0 | 需收紧结果与测试；实际值待测 |
| 模拟器程序执行 | 现有传输 ACK / RUN 回执不是所生成程序的执行证据 | 未验证，不计作 Level 3 仿真 |
| 轴组态 | 现有类型/XML/打包和单元测试 | 缺本轮厂商创建样本、重开/编译真值，不能声称原厂验收 |
| 完整工程开发层 | 缺统一需求模型、Ladder IR/拓扑校验/布局、设计确认、行为仿真/断言、有限修复及工程包证据闭环 | 架构功能仍有重大缺口；本轮不能宣布全部实现 |

## 本轮修正顺序与文件范围

1. 修复 native bridge 的新 TEMP 配置目录初始化，明确文件写入失败；验证不再依赖历史目录。
2. 编译工件增加相对路径和 SHA-256，识别同名覆盖，等待稳定快照；仍不伪称编译器诊断零错误。
3. 监视结果将请求回执与数据交付分开；真实测试必须断言非零基线匹配，环境缺失不得空通过。
4. 构建、回归、显式本机 smoke test、一次独立复核；更新本轮核验报告，逐项保留真实阻塞。

修改限定在现有汇川桥、治理服务、对应测试和本轮文档。其他厂商业务模块不改；不修改原厂安装内容、用户项目或全局配置。

## 续接核验结果（2026-11-30，以上原始基线保留）

- 已通过 Tavily MCP 与 GitHub 源码核验社区候选，新增 `docs/inovance-mcp-reuse-research.md`。覆盖用户补充的 LIMIT MCP、AutoShop MCP、Improved 1.1 以及同名候选；未安装/运行第三方 MCP，未新增依赖。
- 候选 H3U profile 的 Global/Converter/Parser/device-H3U 四个 DLL 与本机 SHA-256 全部不匹配；不能直接替换当前 H5U 后端。InoProShop 的已查询注册表/常见路径未找到安装证据，未做 IDE 运行验收。
- 修复同名编译工件覆盖识别、相对路径与 SHA-256、稳定观察窗口；空工件或不具备已观察到的 SA 前缀的工件不再作为成功证据。SA 前缀只是保守筛选，不是完整格式/完整性证明。
- 编译报告仍只证明“观察到发生变化且稳定的工件”，**不证明完整程序块覆盖、编译器零错误或原生 LD 语义正确**。原生 LD 编辑、保存关闭重开、生成程序实际执行和原厂轴组态验收仍未完成。
- 监视明确 `source=vendor|modbus`，不静默回退。vendor 请求回执成功与完整值交付分开；modbus 仅回环、只读、复用既有 H5U 映射。协议/连接/超时错误转为无值的 Bad 样本，用户取消仍传播；不把 Modbus 读回当成 DLL 值交付。
- 真实链路测试已收紧源模板哈希、工件哈希、工程重开与非零读回断言；**本次续接未启用该测试**，此前旧断言版本的一次通过不计为新链路验收。
- 一次独立只读 QA 的初始结论为 FAIL：描述契约丢失、空/损坏工件与协议错误路径问题已修正并重测；并补充原生目录初始化失败时不得拼成当前盘根路径的保护。未再开启第二轮广泛复核。完整 QA 报告在会话 scratch；不宣称修正后已获独立 PASS。

| 本次执行的检查 | 真实结果 |
|---|---|
| AutoShop 离线回归（首次续接） | 编译通过；96 通过、4 失败、1 跳过；失败用于定位，不隐去 |
| `dotnet test tests/PlcMcp.Tests/PlcMcp.Tests.csproj -c Release --no-restore --filter FullyQualifiedName~AutoShop`（修正后） | 102 通过、0 失败、1 跳过；新增空工件和错误前缀用例，没有降低失败断言 |
| `dotnet build PlcMcp.slnx -c Release --no-restore --nologo` | 通过，0 错误、2 警告（本次增量构建输出，不替代最初 25 警告的基线） |
| `dotnet test PlcMcp.slnx -c Release --no-build --no-restore --nologo` | 871 通过、0 失败、6 跳过（424+447；本机 opt-in 项未启用） |
| 运行环境 | 进程级 `DOTNET_ROLL_FORWARD=Major`；未安装新 runtime，未设置真实链路 opt-in |
| Git | 未提交、未推送；保留既有改动，临时日志/TRX/候选只读副本均在 scratch |

剩余验收：收紧后的本机真实链路、原厂零错误诊断与完整块覆盖、原生 LD 编辑和完整保存重开、生成程序扫描执行及厂商 DLL 真值交付。QA 关于真实烟测清理的非阻断观察尚未运行验证；工作副本与证据保留在 scratch，不当作项目交付源码。

补充检查：`cmd.exe /d /c tools\AutoShopInjectBridge\build.cmd` 在目录失败路径保护修正后重新构建成功（x86 v143，退出码 0）；没有启动 IDE/注入器验证该故障分支。`git diff --check` 退出码 0；仍有既有 LF/CRLF 提示，未擅自改换行策略。TRX 逐项结果复核为 Passed=871、NotExecuted=6。

## 2026-11-30 集成与本机实测补充

- 修复同一 AutoShop 工程重开时的文件锁顺序：若当前自有 IDE 会话打开的正是目标目录，先停止并释放该会话，再从 `.hcpp` 重建 `.hcp`；其他目录仍先准备新工程再切换。新增独占 `.hcp` 文件句柄回归用例，确认停止旧会话后才可重写。
- 最终 `dotnet test .\PlcMcp.slnx --configuration Release --no-restore --nologo`：PlcMcp.Tests 441 通过/1 跳过，Engineering.Tests 756 通过/5 跳过；合计 1197 通过、0 失败、6 跳过。Release 构建无错误；仍有既有 nullable/xUnit analyzer 警告。`DOTNET_ROLL_FORWARD=Major`，TEMP/TMP 指向会话 scratch。
- Python 离线测试：AutoShop wrapper 35 通过；InoProShop driver 60 通过（Python 3.11.9，`py -3`）。
- 本机只读 AutoShop H3U Doctor：安装版本 `4,12,0,0`（GUI 窗口版本显示 V4.12.0.2），结果 `native_runtime_unavailable`。固定 profile SHA-256 仍为 `156ccb3094b2fa59f148a8af54b2eaa5a9dab3e32e6893c9c29b10a19318d7f0`；Global/Converter/Parser/device-H3U 四项均与固定摘要不符。H3U 社区 native 后端继续失败关闭，本轮未改 profile 或安装 DLL。
- H5U 模拟器实测使用完整 `Simulator` 目录的 scratch 副本（96 个文件，19,528,629 字节；daemon 副本与安装源 SHA-256 相同）。PID 85572 启动成功，127.0.0.1:502 与 :12939 均健康；四个只读 probe 与 D100/M0/X0/R100 adapter 读取全部 `Good`。Native TestHost 因本机缺失而明确跳过；未生成任何 Modbus 写帧。owned stop 成功，两个端口释放。
- AutoShop GUI 实测：使用安装模板 `Template A1.hcpp`（源 SHA-256 前后均为 `3f1a26178a85bc7448418f0fd8c75e5bead247929aa433022a9ec5d8ceabf2b6`），仅在 scratch 新建项目；AutoShop V4.12.0.2 首次打开成功，编译返回 Experimental 并产生稳定解密工件 `Compile/SBR_001.compile`（480 字节，SHA-256 `58113FF2B697950288748C8281EBCE0E1D995D6413E0A5A0CC4748FA13146477`），同工程重开成功。该证据证明观察到 IDE 工件，不证明零编译错误或 LD 语义正确。
- scratch 模拟器上的 AutoShop Modbus 监控读取 D100/M0 均为 `Good`；vendor 监控调用回执成功但 `Delivered=0`，结果明确 `Unsupported`，没有把 call receipt 当作值交付。
- 原始 AutoShop.exe 与安装目录 daemon 的 SHA-256 前后不变；模板哈希不变；测试结束无 AutoShop/h5u_daemon 进程，502/12939 无监听。没有连接实体 PLC、执行下载/Force/RUN/STOP 或写入操作。过程证据保存在会话 scratch：`inovance-local-simulator-evidence.json`、`autoshop-real-gui-evidence-r2.json`。
- 独立只读 QA 对汇川复用模块未发现 P0–P3 缺陷；其少量 P4 防御/一致性建议不影响本轮功能验收，仍可作为后续加固项。

**仍未验收**：固定 profile 对应 H3U 原生编译、编译器零错误诊断、LD 语义/机器码正确性、生成程序执行、真机行为，以及本机 InoProShop IDE。上述本机 GUI 编译属于 AutoShop 4.12.0.2 的离线工程/编译工件实测，不替代这些验收。
