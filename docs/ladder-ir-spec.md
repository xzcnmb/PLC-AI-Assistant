# Ladder IR 规范（Phase 1）

本规范定义工程模型与梯形图中间表示（IR）的第一版稳定边界。IR 是可校验、可序列化和可布局的结构化模型；SVG 仅用于预览，不能当作厂商原生 LD 工程。

## 工程模型

`EngineeringProject` 使用 `schemaVersion`（当前为 `1.0`）标识版本，包含项目标识、厂商/产品线/CPU 信息、变量、设备、需求、状态机、互锁和报警。未确认的物理地址、CPU 型号和 IDE 版本保持 `null`，模型不自动分配或编造这些值。

需求通过 `EngineeringRequirement.Id` 和 `SourceRequirementIds` 追踪到变量、节点或报警。`unresolvedQuestions` 用于保留缺失信息，供后续需求分析层澄清。

## LadderProgram

`LadderProgram` 包含有序的 `LadderNetwork`。网络包含节点和显式连接图，节点数组顺序不代表电气连接语义。每个 `LadderNode` 具有稳定 `id`、`kind`、可选变量引用、参数、端口、注释和需求追踪 ID。第一版节点种类覆盖电源轨、分支、常开/常闭/边沿触点、线圈、定时器、计数器、比较、移动、算术、功能块调用和厂商指令。

`LadderConnection` 通过源节点/端口和目标节点/端口表达连接。校验器会拒绝重复 ID、未知节点、自连接、缺失触点/线圈变量和未声明变量；非法模型返回结构化诊断，不执行厂商编译。

## 序列化与校验

`EngineeringJson.Options` 使用 camelCase 属性名、字符串枚举、稳定的写入选项和显式 `schemaVersion`。`EngineeringJson.Serialize/Deserialize` 用于持久化和测试。`EngineeringModelValidator` 与 `LadderValidator` 是确定性的纯函数，适合在 MCP、渲染器和厂商 Worker 之前复用。

校验通过只表示结构和引用满足本项目规则，不表示厂商 IDE 编译通过、仿真通过或真实 PLC 可运行。厂商能力和在线操作必须由独立 Worker、安全策略和人工审批负责。

## 与后续模块的边界

- `PlcMcp.Engineering.Ladder.Rendering` 只消费本 IR 生成预览，不修改工程语义。
- Requirement Analyzer 负责生成/更新需求模型，不直接拼接厂商工程文件。
- MCP 工具只传递结构化模型和 jobId，不复制校验或厂商逻辑。
- Vendor Worker 负责在隔离工作副本中转换和验证厂商工程，不能把 IR 或 SVG 自称为原生工程。
