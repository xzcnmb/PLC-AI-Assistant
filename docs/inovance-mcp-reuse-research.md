# 汇川 MCP 候选复用调研

日期：2026-11-30。范围：对照现有 AutoShop/H5U 工程路线评估社区实现；不连接实体 PLC，不安装/注册第三方 MCP，不运行其二进制或代码。

## 1. 结论与名称对应

**确有现成项目，应按产品线有条件复用，而非把“汇川 MCP”当成同一种后端。** 本轮实际使用 Tavily MCP 检索、提取网页，再用 GitHub MCP 核对仓库、许可证与关键源码。

| 用户提供的名称 | 本轮匹配的仓库 | 范围 | 建议 |
|---|---|---|---|
| LIMIT MCP | [LIMIT-LMT/InoProShop_LIMIT_MCP](https://github.com/LIMIT-LMT/InoProShop_LIMIT_MCP) | InoProShop V1.9.1.6 / SP11；AM400/500/600（作者声明） | 功能参考，不作为当前整包复用首选 |
| AutoShop MCP | [JonathanChan-geek/autoshop-mcp](https://github.com/JonathanChan-geek/autoshop-mcp) | 特定 H3U DLL 组合的离线工程、原厂编译与转换 | AutoShop/H3U 优先参考；不等于当前 H5U 可直接使用 |
| Improved 1.1 | [x2124824695-stack/inoproshop-mcp](https://github.com/x2124824695-stack/inoproshop-mcp) | InoProShop/CODESYS 常驻会话与脚本桥 | 未来 InoProShop 路线优先评估；本机实际 IDE 行为未验证 |

`AutoShop MCP` 另有同名候选 [13318438496-create/autoshop-mcp-server](https://github.com/13318438496-create/autoshop-mcp-server)，也纳入下文对照。未收到用户提供的具体 URL，名称对应依据公开标题；若实际指另一仓库，应按其 URL 重新核验。

本轮未导入第三方源码、未增加依赖、未更换技术栈、未改全局配置、未提交或推送 Git。第三方的“已验证”一律不当作本机复现。

## 2. 固定审阅修订与取证方法

| 仓库 | 审阅修订 |
|---|---|
| JonathanChan-geek/autoshop-mcp | `3b511a9be8b7b814223d96f1a84feb73181977a4` |
| LIMIT-LMT/InoProShop_LIMIT_MCP | `292bd557dbd39d89acbc6913a49967dcecf348ce` |
| x2124824695-stack/inoproshop-mcp | `78a8f0caaabd63c4a73e3820f7c9006bffb61b8b` |
| 13318438496-create/autoshop-mcp-server | `b6a2500a371892adbf5b6079ef2b369e74cfa099` |

前三个初始候选（含同名 AutoShop）通过 `git ls-remote HEAD` 固定修订；Improved 的修订来自其 GitHub 最新提交链接，并通过该 SHA 的 GitHub contents 请求确认文件可读。Improved 的一次本机 Git 网络请求超时，未将其当作成功；后续使用 GitHub MCP 完成定点读取。

实际 Tavily 查询包含 `汇川 AutoShop MCP GitHub`、`JonathanChan-geek autoshop-mcp H3U H5U license`、`AutoShop MCP Improved`、`MCP Improved 1.1 PLC`、`InoProShop Improved MCP`；随后提取对应 GitHub 页面。匿名 GitHub API 曾限流，使用已有 GitHub MCP 和公开源码链接继续，没有读取或调整凭据。

## 3. AutoShop MCP：最接近当前厂商 DLL 优先要求

### 静态确认

已读取 [MIT LICENSE](https://github.com/JonathanChan-geek/autoshop-mcp/blob/3b511a9be8b7b814223d96f1a84feb73181977a4/LICENSE)、`docs/native-backend.md`、`docs/capabilities.md`、`docs/verification-0.4.md`、`docs/testing.md`，并定点阅读 [compiler.py](https://github.com/JonathanChan-geek/autoshop-mcp/blob/3b511a9be8b7b814223d96f1a84feb73181977a4/src/autoshop_mcp/compiler.py) 和 `project.py`：

- Python 工具层管理新工程副本，独立 x86 host 调用本机原厂 DLL，不依赖 AutoShop 主窗口自动化。
- `runtime_status` 校验原厂 DLL SHA-256、匹配 MFC 和已构建 host；`compile_copy` 明确拒绝非 H3U、受保护工程及不支持的块类型。
- 在新工作目录编译，不复用旧编译缓存；解析诊断、检查完成信号与块工件覆盖，要求连续两轮非空机器码哈希一致。
- 检查源工程及非派生配置哈希，失败不发布最终工程包；目标目录拒绝与源重叠、覆盖既有目录以及部分链接/联接点路径。
- MIT 覆盖社区原创代码，不覆盖 AutoShop 原厂 DLL、安装包或客户工程。若以后引用代码，须保留版权和许可证。

### 本机直接测量：版本门禁不满足

读取固定修订的 [profile.json](https://github.com/JonathanChan-geek/autoshop-mcp/blob/3b511a9be8b7b814223d96f1a84feb73181977a4/src/autoshop_mcp/native/profile.json)，以 PowerShell `Get-FileHash -Algorithm SHA256` 比对本机 `D:\Inovance Control\AutoShop` 文件；没有加载 DLL 或运行候选代码。

候选 profile 为 `h3u-4.10.2.4-local-1`；本机为安装显示版 V4.12.0.2，文件版本另记 4.12.0.0。

| 文件 | 候选期望 SHA-256 | 本机 SHA-256 | 结果 |
|---|---|---|---|
| Global.dll | `0d908508360086234969d49d1614c2e285e708e973064bbbfde2b48ed54f0f39` | `e4b6080dd6211bbf4649e47363aff3030d7eae3020e09397ef1db8dab093bdf6` | 不匹配 |
| Converter.dll | `fe71a3d9e9edf396588220dcfcae81ccdef424a8474c59f9f1db4b7b6e34faac` | `d90f838925e570fa80f448537199e81ebe2befa9c3f8fd76d4e327ef27e1260b` | 不匹配 |
| Parser.dll | `5359f974c780d73b825fe1f0ea74e54a53a4c32e4735f81c8f90a6c168003229` | `a37f0559f3d84a42b86674ae4b2e6d984dd7ac75ab980cbfd61914d01612edd2` | 不匹配 |
| device/H3U.dll | `bea73606012e21f3ddb907f6b88b7e1111ff002159fa28109355caf14306ffd0` | `be4bd7a231ed3362470b64a425be109c28be39c367c3e0f03dee55e84d9677fc` | 不匹配 |

**四项均不匹配，当前不能直接接入该原生后端。** 这不是新版绝对不可适配的证明；内部 ABI 仍需重新核验，不能只改哈希或版本字符串跳过门禁。未继续执行 MFC/host 兼容运行测试，未下载旧版厂商 DLL。

### 未独立复现

作者声明 H3U IL↔LD、符号表写回经过回读/编译/机器码对照；公开验证记录亦明确完整 H3U 运行仿真未打通。本轮未获得相同工程、运行库与完整原始日志，未运行其集成测试。不能据此声称 H5U 可编辑 LD、IDE 保存重开或实际程序扫描已经完成。

## 4. LIMIT MCP：可参考，但不优先整包接入

已读取固定修订完整 README 及根目录清单。根目录只见 README 和 `bundle.min.js`（806239 字节），未发现独立许可证文件、未压缩开发源码或测试目录；本轮未反编译或执行 bundle。

README 列出工程/POU/ST、设备和任务配置等 24 个工具，声明适配 InoProShop V1.9.1.6/SP11；同时明确缺少任务 POU 调用增删、I/O 变量映射、EtherCAT PDO 映射，默认新建模板是 PLCWinNT，并非任意硬件控制器工程。

README 的 License 小节只写 `LIMINGTONG`，不是明确的开源授权条款。不能仅因 GitHub 公开可读就直接复制其 bundle。它也不是 AutoShop/H5U 后端。

## 5. Improved 1.1：InoProShop 路线比 LIMIT 更值得评估

### 版本、许可证与来源

公开标题为 **InoProShop MCP Improved 1.1**，当前审阅修订的 `package.json` 为 **1.1.2**；两者分别记录，不把标题当精确发行版本。

已读取 [LICENSE](https://github.com/x2124824695-stack/inoproshop-mcp/blob/78a8f0caaabd63c4a73e3820f7c9006bffb61b8b/LICENSE)、[NOTICE.md](https://github.com/x2124824695-stack/inoproshop-mcp/blob/78a8f0caaabd63c4a73e3820f7c9006bffb61b8b/NOTICE.md)、`package.json` 和 `VALIDATION.md`。有 MIT 授权；NOTICE 声明衍生自带 MIT 的常驻版来源并参考 LIMIT 行为，无厂商背书。后续采用时须保留许可证与来源说明，不能冒称本项目原创。

### 定点源码确认（不是完整审计）

- [policy.ts](https://github.com/x2124824695-stack/inoproshop-mcp/blob/78a8f0caaabd63c4a73e3820f7c9006bffb61b8b/src/policy.ts)：在线与任意脚本工具有单独策略；只读工具集合、统一串行队列、工作区真实路径检查、磁盘备份与不记录参数/代码的审计逻辑确实存在。
- [ipc.ts](https://github.com/x2124824695-stack/inoproshop-mcp/blob/78a8f0caaabd63c4a73e3820f7c9006bffb61b8b/src/ipc.ts)：原子文件交接、会话就绪版本/标识检查、请求编号匹配；常驻模式超时写入未知结果状态，重连查找遗留请求，未完成结果不能直接确认解锁，不自动重放。
- [set_pou_code.py](https://github.com/x2124824695-stack/inoproshop-mcp/blob/78a8f0caaabd63c4a73e3820f7c9006bffb61b8b/src/scripts/set_pou_code.py)：旧内容哈希可选校验、精确对象路径、修改后回读、保存、编辑/保存失败时回滚。哈希参数可选，不等于每次编辑必然启用乐观锁。
- [compile_project.py](https://github.com/x2124824695-stack/inoproshop-mcp/blob/78a8f0caaabd63c4a73e3820f7c9006bffb61b8b/src/scripts/compile_project.py)：编译目标选择、消息类别采集、严重级别识别、结构化诊断输出；诊断读取不全或严重级别未知时失败。这是源码路径存在性核验，未完成全链路运行或全部分支审计。

### 不能忽略的边界

- README/VALIDATION 明确模拟 ScriptEngine、Python/stdio 测试不是实际 IDE 主线程/API 或物理 PLC 验收。
- README 仍列出文本重命名可能影响字符串、大小写引用覆盖不足、设备参数/I/O 映射回读处理需加强、headless 超时状态未跨重启持久化等已知项；本轮没有修复或独立复现它们。
- 图形源码读取或导出不等于任意原生梯形图可编辑生成；新建工程依赖正确型号模板，不能混用 PLCWinNT 与硬件控制器。
- 本机查询三个卸载注册表位置及 C:/D: 两个常见安装路径，均未找到 InoProShop 安装证据；这不排除其他自定义安装位置，但没有可供本轮验收的已核实环境。

因此可优先研究其**离线工程 Worker、结果对账、失败关闭和回读策略**，不能直接宣布支持所有 AM 型号，更不能用于宣称当前 H5U 闭环已完成。

## 6. 同名 AutoShop 候选补充

读取 [ladder-generator.ts](https://github.com/13318438496-create/autoshop-mcp-server/blob/b6a2500a371892adbf5b6079ef2b369e74cfa099/src/services/ladder-generator.ts)，确认其生成结果是 `ascii`、`equivalentSt` 与 warnings，文件名为 `.ladder.md` / `.ladder.json`，不是 AutoShop 原生 `.LD`。项目主要面向工程解释、检查和人工审阅材料，不能填补原生 LD 生成/编译验收。

本轮根目录未见 LICENSE，`package.json` 亦没有 license 字段，不直接复制其代码；在线能力不在本轮复用范围，未执行。

## 7. 与现有架构的复用决策

| 所需能力 | 判断 |
|---|---|
| 保留现有 .NET、MCP Router、External Worker 和治理 | 保留，不整体替换或另建平行项目 |
| AutoShop/H3U 原厂离线编译、IL↔LD | 首选 JonathanChan-geek 路线作为候选；需合法匹配环境与自有基准工程再实测 |
| InoProShop 工程自动化 | 优先评估 Improved 的独立 Worker 接入；不把 LIMIT bundle 当唯一实现 |
| 本机 AutoShop 4.12/H5U 编译零错误 | 上述候选均未在本机证明可用，仍需独立完成诊断/完成信号/块覆盖验收 |
| 可编辑 MAIN.LD、变量/注释保持、保存关闭重开 | 不以模板复制、ASCII 图或源码读取代替原厂验收 |
| H5U 模拟器程序装载执行、厂商 DLL 真值交付 | 不以传输 ACK、服务读写或普通数据区非零读回代替执行证据 |
| 原厂轴组态 | 仍缺本机厂商样本与消费验证，不因第三方工具名而升级能力 |

本轮决策只确定复用优先级，**没有擅自接入新后端、安装旧版 IDE/运行库或改变目标 CPU**。后续新增后端应在现有 Worker 边界内锁定产品线/CPU/IDE/运行库版本，以工作副本、原厂编译诊断、保存重开和产物哈希验证，默认不开放物理设备操作。

## 8. 本轮实际验证与交付状态

- 已完成：Tavily 检索与提取、GitHub 许可证/关键源码定点核验、本机四 DLL 指纹比对、InoProShop 安装证据检查。
- 未执行：任何候选的安装/构建/测试/运行；实际 InoProShop IDE；当前收紧断言后的本机 AutoShop 真实链路。
- 现有工程：修正后的 AutoShop 离线回归 102 通过、1 跳过；全量离线测试 871 通过、0 失败、6 跳过。跳过项不计为 IDE/模拟器通过。
- 本工程具体变更、构建命令、QA 修正和剩余缺口见 `docs/inovance-verification-baseline.md`。研究结论不代表整体技术架构已经实现。
