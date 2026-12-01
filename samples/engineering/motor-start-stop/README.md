# 离线电机启停示例

本目录由实际工程 API 生成。`project.json` 的物理地址均未指定，`ladder.json` 是厂商中立 IR，`preview.svg` 是非厂商原生工程的离线预览。

逻辑为 `(Start OR Run) AND NOT Stop`：启动、自保持、停止、停止优先于持续启动。`simulation.json` 保存 20 ms 扫描周期的四步 Level-1 仿真结果；该结果不证明厂商 PLC 行为。

| 文件 | 用途 |
|---|---|
| `project.json` | 变量、需求、程序和可重放场景 |
| `ladder.json` | 含显式节点和连接的 Ladder IR |
| `validation.json` / `requirements.json` | 项目与 IR 校验、需求门禁结果 |
| `preview.svg` / `Main.st` | 网格布局 SVG、辅助 ST 文本 |
| `simulation.json` | 启动、自保持、停止、停止阻止再启动的断言结果 |
| `vendor-evidence.json` | 七后端目标、能力声明、实际生成状态与哈希 |
| `vendors/*/generation.json` | 每个后端的结果；`outputDirectory` 相对本目录解析 |

七后端输出均未在厂商 IDE 中导入、编译或运行。证据最多是 `FormatChecked`，即 PLCmcp 自身的结构/格式检查。

- CODESYS：PLCopen LD XML。
- Sysmac：ST 和未执行的实验性导入脚本文本；不包含原生 `.smc2` 工程。
- CX-Programmer：助记符、符号表、使用说明。
- GX Works3：IL、设备表、符号表、清单；不是已编译的原生工程。
- GX Works2：本例**生成失败**（`BD-GXW2-007`），因为没有提供 Mitsubishi 设备地址。目录中的检查用 CSV 不能当作有效程序；需由操作者提供明确的地址映射后重新生成。
- TIA Portal：PLCopen 归档交换文件、SCL、未执行的 Openness 脚本。TIA 不能直接把这里的 PLCopen XML 当原生梯形图工程导入。
- SMART：AWL、ST 和符号表；本例未调用已安装的 Micro/WIN SMART，也没有编译或下载。

读取结果时应先检查 `status` 和错误诊断，再查看 `evidence`。`FormatChecked` 只说明某项格式检查执行过；它不会把 `Failed` 变成成功。

可将本目录的 `project.json` / `ladder.json` 作为新增工程 MCP 工具的结构化输入。工具需由服务器显式开启 `--engineering-enable`；参数与回放方式见 [工程层交付说明](../../../docs/vendor-engineering-handover.md)。该示例不涉及真实 PLC 写入、下载或运行控制。
