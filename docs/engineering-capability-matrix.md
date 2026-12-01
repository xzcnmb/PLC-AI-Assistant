# 四品牌、七个离线工程后端能力矩阵

本表描述 `feat/vendor-engineering-layer` 中 `LadderBackendRegistry.CreateDefault()` 的七个后端，范围是西门子、欧姆龙、三菱和 CODESYS。汇川、基恩士不在本次工程层范围。最终操作与验证记录见 [工程层交付说明](vendor-engineering-handover.md)；旧 `ea1c949` 草稿不代表当前实现。

## 证据等级

| 等级 | 含义 | 本层可产生 |
|---|---|---|
| `None` | 没有生成或检查证据 | 是 |
| `Generated` | 已产生文件 | 是 |
| `FormatChecked` | PLCmcp 自己的 XML/ST/助记符/CSV 等检查已执行；必须同时检查状态与诊断 | 是，本层上限 |
| `Imported` | 厂商 IDE/引擎接受导入 | 否 |
| `Compiled` | 厂商编译器报告成功 | 否 |
| `VerifiedOnDevice` | 在指定 PLC/固件上验证行为 | 否 |

七个后端的 `VerifiedOn` 都为空，`BuildAsync` 都返回 `BuildStatus.Unavailable`。`Supported` 只描述本地接口能力，不意味着厂商软件接受生成文件。格式检查失败仍可能带有检查等级，调用方必须先看 `Status`、`Success` 和错误诊断。

## 当前能力

| 后端 ID | 目标产品线 | 离线生成 | 导入到 IR | 厂商编译 | 主要产物 |
|---|---|---|---|---|---|
| `codesys` | CODESYS V3.5 | Supported | Experimental：PLCopen LD XML 回读 | Unsupported | PLCopen TC6 LD XML |
| `omron-sysmac` | Sysmac Studio NJ/NX | Supported | Experimental：PLCopen LD XML 回读 | Unsupported | ST、外部导入脚本文本 |
| `omron-cx-programmer` | CX-Programmer CP/CJ/CS | Supported | Unsupported | Unsupported | 助记符、符号 CSV、使用说明 |
| `mitsubishi-gxworks3` | GX Works3 iQ-R/FX5 | Supported | Experimental：仅自有 bundle 回读 | Unsupported | IL、软元件/注释 CSV、符号 JSON、manifest |
| `mitsubishi-gxworks2` | GX Works2 FX/Q/L | Supported | Unsupported | Unsupported | 指令表 CSV、设备注释 CSV |
| `siemens-tia-portal` | TIA Portal S7-1200/1500 | Supported | Experimental：PLCopen LD XML 回读 | Unsupported | PLCopen XML、SCL、Openness C# 脚本文本 |
| `siemens-smart` | STEP 7-Micro/WIN SMART / S7-200 SMART | Supported | Experimental：仅自有符号表，逻辑体不还原 | Unsupported | 符号 CSV、STL、供评审的 ST |

- CODESYS、Sysmac、TIA 的 XML 回读调用真实 `PlcopenLdReader`。这不包含 `.project`、`.smc2`、`.apNN`、`.zapNN` 等原生容器，也不包含原生 SimaticML 或从 ST 反向恢复 LD。
- 预览 reader 可带诊断恢复部分结构；后端导入使用 `PlcopenImportGuard`。丢失节点/连接、重复 ID、环、多 LD POU、未知块或命名空间等不明确控制逻辑被提升为 `BD-PLCOPEN-123` 错误，不返回可用的部分程序。
- GX Works3 的 bundle 和 SMART 的符号表回读是受限自有格式读取器，不能作为厂商工程解析器使用。SMART 与 TIA 的目标和后端相互独立。
- 七个后端都拒绝不匹配的 `VendorId`；TIA 还会在产物写入前拒绝 SMART 产品线。部分其他后端失败时仍可能留下工件，应以失败状态为准。
- GX Works2 必须由调用方提供 MELSEC 软元件地址；不自动虚构地址。示例中没有地址，因此明确返回 `BD-GXW2-007` 失败。其他后端的内部符号/地址分配也不代表真实设备接线。
- 具体 `symbols.export`、`program.text`、`deviceComments.export` 状态及支持的 IR 子集，应查询 `plc_engineering_capabilities`；不同后端并不支持相同的全部指令。

## 注册与 MCP

`LadderBackendRegistry` 提供大小写不敏感的 `TryGet` / `GetRequired`，拒绝无效或重复标识，暴露只读后端集合。只有显式启动 `--engineering-enable` 才注册 14 个 `plc_engineering_*` 工具。新工具不会启动厂商 IDE、worker 或脚本，也不会连接 PLC。

`plc_engineering_build` 会保留离线生成工件并记录失败作业，但因编译不可用返回 MCP `isError=true`。脚本文本仅作为待评审工件产生，不执行。

## 验证与复现

矩阵回归、注册表、目标拒绝、PLCopen 无损导入保护与工件哈希检查都位于 `tests/PlcMcp.Engineering.Tests/Backends` 和 `Integration`。最终全量计数与 stdio 冒烟结果以交付说明为准。

```powershell
# 在本功能分支的工作树根目录运行；有 .NET 8 运行时时无需 roll-forward。
$env:DOTNET_ROLL_FORWARD='Major'
dotnet test tests\PlcMcp.Engineering.Tests\PlcMcp.Engineering.Tests.csproj -c Release -m:1 `
  --filter 'FullyQualifiedName~EngineeringBackendCapabilityMatrixTests|FullyQualifiedName~PlcopenImportIntegrityTests|FullyQualifiedName~LadderBackendRegistryTests'
```

这些测试不能证明任一厂商 IDE 接受、编译、部署所生成文件，也不能证明真实 CPU/固件兼容性或功能安全。厂商原生闭环需要指定环境下的独立证据。
