# PLC-AI-Assistant

[![CI](https://github.com/xzcnmb/PLC-AI-Assistant/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/xzcnmb/PLC-AI-Assistant/actions/workflows/ci.yml?query=branch%3Amain)

**让 AI 通过 MCP 帮助电气工程师查 PLC 点位、读数据、检查工程，减少重复操作。**

MCP 是 AI 客户端调用本地工具的标准接口。

目前主要提供只读、离线检查和本机模拟器功能。真实 PLC 的读数能力仍在试验阶段；真实设备写入、下载、RUN/STOP 和强制 IO 不可用。汇川相关写入和启停仅用于本机软件模拟器。

[详细使用说明](docs/usage.md) · [各品牌功能与计划](docs/plc-vendor-coverage-roadmap.md) · [提交问题](https://github.com/xzcnmb/PLC-AI-Assistant/issues) · QQ 群：**462720530**

全局接手与实机验证请先读 [全局交接文档](docs/global-handoff.md)。汇川环境、路径与复测细节见 [汇川交接文档](docs/inovance-handoff.md)。

## 支持的品牌与功能

| 品牌 / 类型 | 目前可以做什么 | 使用范围 |
|---|---|---|
| 西门子 S7-200 SMART / 200 / 300 / 400 / 1200 / 1500 | S7 通信读取数据；检查和验证 S7-200 SMART V2 工程副本 | 读取为试验功能；工程检查需要本机安装 Micro/WIN SMART |
| 欧姆龙 CP / CJ / CS | FINS 读取；查看、比较 PLCopen XML 或 AutomationML 工程文件 | 读取为试验功能；文件检查不等于 Sysmac 编译 |
| 三菱 iQ-F / iQ-R | SLMP 读取；检查 GX Works3 软件信息 | 读取为试验功能；不打开或编译 GX Works3 工程 |
| 基恩士 KV | HostLink 读取；生成 ST 模块；在本机 KV STUDIO 中导入、编译并保存工程副本 | 读取及工程流程为试验功能；不会下载到 PLC；ACL 通信尚未完成验证 |
| 汇川 | H5U/H3U Modbus 读取；生成、打开和编译 AutoShop 工程副本 | 读取及工程操作为试验功能；写入、下载和 RUN/STOP 仅限本机软件模拟器 |
| CODESYS | 查看、导出和编译本地工程副本 | 试验功能；不登录或操作 PLC |
| 通用 Modbus TCP | 读取线圈和寄存器 | 试验功能 |
| 通用 OPC UA | 浏览变量目录并按 NodeId 读取变量 | 试验功能；服务器证书需预先信任 |
| 跨品牌离线工具 | ST/SCL 语法预检、工程文件比较、HMI 变量绑定检查和配置生成 | 只处理本地文件；不会下载到 PLC 或触摸屏 |

**注意：**真实 PLC 的读数尚未完成各型号和固件的现场验证。连设备前请先核对型号、地址和配置。示例配置使用占位地址，不能直接用于现场。其他品牌专用协议仍在规划中。

不带设备配置启动时，服务只加载内存模拟目标，不会连接网络。可用它熟悉列目标、查点位、读取数据和模拟写入计划。

各品牌也有本机软件检查工具；它们只报告软件安装和版本，不会启动软件、打开工程或连接 PLC。

离线工程开发支持结构化需求、I/O 规划、受限状态机与 TON 生成、梯形图 SVG 和 Level 0/1 测试。[完整输送机 MCP 示例](docs/conveyor-artifact-mcp-workflow.md)通过工件 ID 验证完整程序、执行八场景测试、分页预览，并导出 PLCopen LD XML 和带 SHA-256 的[离线审查 ZIP](docs/engineering-offline-review-bundles.md)。修复工作流还提供[独立 diff 存证](docs/engineering-repair-diff-artifacts.md)与[外部人工审批哈希绑定](docs/engineering-repair-approval-binding.md)。

这些能力仍为 Experimental/Simulated；PLCopen XML、SVG 和仿真通过不代表厂商原生可编辑 LD 或原厂编译验收。技术架构尚未全部完成，剩余项见[实施状态](docs/architecture-implementation-status.md)。2026-12-01 集成候选 Release 构建成功；完整 .NET 回归2445通过、0失败、7跳过，Python单测96通过，原生桥构建及新旧stdio冒烟通过；环境、跳过项、架构对照和异机验收步骤见[全局交接](docs/global-handoff.md)。此前[独立架构审查](docs/antigravity-final-review-2026-11-29.md)及[2026-11-29验收记录](docs/engineering-increment-verification-2026-11-29.md)保留为历史证据，其审查范围不自动覆盖本轮汇川集成；主干 CI 实际状态见上方徽标。

## 安装与启动

需要 Windows 10/11、.NET 9.0.200 或更新版本的 SDK，以及 .NET 8 运行时。

```cmd
git clone https://github.com/xzcnmb/PLC-AI-Assistant.git
cd PLC-AI-Assistant
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\Initialize-PlcopenTc6Schema.ps1
dotnet build PlcMcp.slnx -c Release
```

初始化步骤从 PLCopen 官网下载并校验固定版本的 TC6 XSD，供本机构建嵌入；仓库不附带该第三方文件。离线准备、哈希核对及缺失时的错误说明见 [PLCopen Schema 设置](docs/plcopen-schema-setup.md)。

在 MCP 客户端配置文件中添加服务（把路径换成你电脑上的仓库路径），保存后重启客户端：

```json
{
  "mcpServers": {
    "plc-mcp": {
      "command": "dotnet",
      "args": ["D:\\Tools\\PLC-AI-Assistant\\src\\PlcMcp.Server\\bin\\Release\\net8.0\\PlcMcp.Server.dll"]
    }
  }
}
```

首次体验可不加设备配置，使用内置模拟目标。要连接真实设备时，先复制并修改 `profiles/` 中对应的示例配置，再在 `args` 中追加 `"--config"` 和该配置文件的完整路径。请先阅读[使用说明](docs/usage.md)中的配置步骤。

## 可以这样使用

- “列出当前配置的 PLC 目标和点位。”
- “读取 `line1-siemens-smart` 的 `ProcessRunning` 和 `PressureActual`。”（先配置对应设备）
- “浏览已配置的 OPC UA 设备，从 `i=85` 开始列出变量和数据类型。”（先配置真实服务器并信任其证书）
- “启动本机汇川 H5U 软件模拟器，读取 `sim-inovance-h5u-daemon` 的 Counter、RunState、InputX0 和 FileRegister。”（需加载 `profiles/inovance.simulator.example.json`、安装模拟器并启用 `--autoshop-bridge`；仅本机模拟器）
- “在 `sim-siemens` 上生成 `PressureActual` 的模拟写入计划，先告诉我具体变化，再等我确认。”

## 遇到问题如何反馈

请到 [GitHub Issues](https://github.com/xzcnmb/PLC-AI-Assistant/issues) 提交问题，也可加入 QQ 群 **462720530** 交流。反馈时请附上操作系统、PLC 品牌和型号、软件版本、使用的功能、错误信息及复现步骤；配置示例请先脱敏。

请勿公开真实设备 IP、账号密码、证书私钥、产线信息或未脱敏的 PLC 工程文件。
