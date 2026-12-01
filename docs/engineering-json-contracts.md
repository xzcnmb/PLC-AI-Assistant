# 工程 JSON 契约（Ladder IR 1.0 / Engineering Project 1.0）

本文档说明两个正式 JSON Schema 契约文件、它们与源码的对应关系、已验证行为，以及它们**不做**什么。

| 文件 | `$id` | 对应源码 |
|---|---|---|
| `schemas/ladder-ir.schema.json` | `https://schemas.plcmcp.dev/engineering/ladder-ir.schema.json` | `src/PlcMcp.Engineering/Ladder/LadderIr.cs`（`LadderIrSchema.Version = "1.0"`） |
| `schemas/engineering-project.schema.json` | `https://schemas.plcmcp.dev/engineering/engineering-project.schema.json` | `src/PlcMcp.Engineering/Projects/EngineeringProject.cs`（`EngineeringProjectSchema.Version = "1.0"`） |

- 规范：JSON Schema **draft 2020-12**，使用 `$defs` 复用定义；`ladder-ir` 根节点 `$ref` 到 `#/$defs/ladderProgram`，`engineering-project` 根节点 `$ref` 到 `#/$defs/engineeringProject`，因此可以直接用整份文件校验 `ladder.json` / `project.json`。
- `engineering-project` 通过相对引用 `./ladder-ir.schema.json#/$defs/ladderProgram` 复用 IR 定义（`programs` 数组元素）。
- `$id` 只是稳定标识符，**不是**可下载位置。离线校验时必须把两份文档都注册进本地解析器（Python `referencing.Registry` / .NET 对应实现），否则工具会尝试访问 `https://schemas.plcmcp.dev/...`。校验脚本示例：`py -3 check_schemas_w31.py`（W31 会话 scratch，见“验证记录”）。

## 1. 边界：Schema 只保证形状

| 层次 | 负责者 | 覆盖内容 |
|---|---|---|
| 形状（名称、类型、必填、枚举、判别式、未知字段） | 本文档的两个 Schema | JSON 能否被安全解析成 `LadderProgram` / `EngineeringProject` |
| IR 图语义 | `LadderValidator`（LDR-1xx）、`LadderConditionGraph`（LDR-2xx） | 悬空 In/Out、分支无出口、环路、左右轨、重复线圈、定时器/计数器实例与 `Q`/`ET`/`CV`/`QU`/`QD` |
| 项目语义 | `EngineeringProjectValidator`（`PRJ-001..PRJ-012`）、`RequirementGate`（`REQ-001..REQ-003`） | 变量表唯一性/标识符合法性、设备信号与变量表一致性、状态机拓扑、场景变量可驱动性、需求可追溯性 |
| 厂商类型/地址 | 各 vendor backend（`BD-<VENDOR>-xxx`） | 数据类型是否被目标 CPU 支持、地址范围、指令支持、编译结果 |

**只通过 Schema ≠ 可编译、可下载、可上机。** 应用门（application gate）必须继续调用上述校验器。

## 2. ladder-ir.schema.json：结构与判别式

- `ladderProgram`：必填 `programId`、`networks`；可选 `title`（可空）、`schemaVersion`（`const "1.0"`，缺省即 1.0，对应位置参数默认值）。
- `network`：必填 `id`、`elements`、`connections`、`sourceRequirementIds`；可选 `title`、`comment`（可空）。元素顺序无语义，只有连线有语义。
- `connection`：必填 `from`、`fromPort`、`to`、`toPort`；`fromPort` 固定 `"Out"`、`toPort` 固定 `"In"`（IR 只有两个端口名：`LadderElement.InPort`/`OutPort`；其他组合是 LDR-104 的错误）。
- `elementBase`：所有元素共有 `kind`、`id`（必填）、`variable`、`comment`、`sourceRequirementIds`、`vendorExtensions`（可选）。
- `element`：`oneOf` 22 个 `kind` 分支；每个分支用 `allOf[ elementBase, {kind: const} ]` + `unevaluatedProperties: false`，因此未知字段一律拒绝。`kind` 名称与 `LadderIr.cs` 的 `[JsonDerivedType(typeof(X), nameof(X))]` 和 `LadderIrSchema.ElementTypes` 完全一致。

| 端口 | 种类 | 说明 |
|---|---|---|
| Out only | `PowerRailLeft`（id `RAIL_L`） | 唯一电源源点 |
| 无端口 | `PowerRailRight`（id `RAIL_R`）、`RungComment` | 右轨由渲染器绘制；注释从不连接 |
| In → Out | `NormallyOpenContact`、`NormallyClosedContact`、`PositiveEdgeContact`、`NegativeEdgeContact`、`Compare` | 条件导通 |
| In only（rung 终端） | `OutputCoil`、`SetCoil`、`ResetCoil`、`NegatedCoil`、`TimerOn`/`TimerOff`/`TimerPulse`、`CounterUp`/`CounterDown`/`CounterUpDown`、`Move`、`Arithmetic`、`FunctionBlockCall`、`VendorInstruction` | EN 式执行：In 有电即执行 |

逐类必填字段（与 C# `required` 一致或等价）：

| kind | 必填（除 `kind`/`id`） | 可选 |
|---|---|---|
| 4 个触点、4 个线圈 | `variable` | `comment`、`sourceRequirementIds`、`vendorExtensions` |
| `TimerOn`/`TimerOff`/`TimerPulse` | `preset`、`instance` | 同上 |
| `CounterUp` | `instance`、`preset` | `reset` |
| `CounterDown` | `instance`、`preset` | `load` |
| `CounterUpDown` | `instance`、`preset` | `countDown`、`reset`、`load` |
| `Compare` | `operator`、`operandA`、`operandB` | — |
| `Move` | `source`、`target` | — |
| `Arithmetic` | `operator`、`operandA`、`operandB`、`target` | — |
| `FunctionBlockCall` | `blockType`、`instance` | `arguments`（map<string,string>） |
| `VendorInstruction` | `vendor`、`instructionCode` | `operands`（string[]） |
| `RungComment` | `text` | — |

枚举（逐字来自源码常量，不含推断）：

- `Compare.operator` = `EQ|NE|GT|GE|LT|LE`（`Compare.Operators`）。
- `Arithmetic.operator` = `ADD|SUB|MUL|DIV|MOD`（`Arithmetic.Operators`）。
- `VendorInstruction.vendor` **不枚举**：模型注释只列举 Siemens/Omron/Mitsubishi/CODESYS，实际取值是自由文本（例如 `Mitsubishi`），不做封闭集合。
- `preset` / `operandA` / `operandB` / `variable` 等操作数文本**不做正则约束**：字面量（`T#3s`、`3`、`'text'`）、变量名、`{Instance}.{arm}` 复合名都由校验器/后端解释。地址语法（例如 `%I0.0`、`X10`）同样不校验、不臆造。

## 3. engineering-project.schema.json：结构与枚举

| 定义 | 必填 | 主要可选字段 | 枚举/来源 |
|---|---|---|---|
| `engineeringProject` | `projectId` | `title`、`description`、`schemaVersion`（`const "1.0"`）、`variables`、`requirements`、`devices`、`stateMachines`、`scenarios`、`programs` | `programs[] → ./ladder-ir.schema.json#/$defs/ladderProgram` |
| `variableDefinition` | `name`、`dataType` | `kind`、`initialValue`、`address`、`comment`、`sourceRequirementIds`、`isStandardInstanceType` | `kind` = `Input|Output|Internal|Instance|Constant`（`VariableKind`，缺省 `Internal`） |
| `requirementDefinition` | `id`、`title` | `description`、`category`、`priority`、`acceptanceCriteria`、`sourceRefs` | `category` = `Functional|Safety|Interlock|Sequencing|Timing|Hmi|Io|Documentation|Other`（`RequirementCategory`，缺省 `Functional`）；`priority` 为整数，缺省 100，不设上下界 |
| `deviceDefinition` | `id`、`name` | `kind`、`signals`、`sourceRequirementIds` | `kind` = `Sensor|Actuator|Valve|Motor|Drive|Hmi|Safety|Other`（`DeviceKind`，缺省 `Other`） |
| `deviceSignal` | `name`、`variable` | `direction`、`dataType`、`address`、`comment` | `direction` = `Input|Output|InOut`（`SignalDirection`，缺省 `Input`）；`dataType` 缺省 `"BOOL"` |
| `stateMachineDefinition` | `id`、`name`、`stateVariable`、`initialStateId` | `states`、`transitions`、`sourceRequirementIds` | — |
| `stateDefinition` | `id`、`name` | `description`、`activeOutputs`、`entryActions` | `entryActions` 为 `Target := Source` 文本，语法由生成器解析 |
| `stateTransition` | `id`、`fromStateId`、`toStateId`、`condition` | `priority`、`sourceRequirementIds` | `condition` 为 `ConditionExpression` 文法文本，缺省 priority 100 |
| `verificationScenario` | `id`、`title` | `description`、`initialInputs`、`steps`、`sourceRequirementIds` | — |
| `scenarioStep` | 无 | `comment`、`setInputs`、`settleScans`、`assertions` | `settleScans` 整数 `minimum: 1`（模型文档写 ≥ 1，当前没有 PRJ 规则单独检查，Schema 是唯一自动检查） |
| `scenarioAssertion` | `variable` | `operator`、`expected`、`message`、`sourceRequirementIds` | `operator` = `IsTrue|IsFalse|Equals|NotEquals|GreaterThan|GreaterOrEqual|LessThan|LessOrEqual|Changed|Unchanged`（`AssertionOperator`，缺省 `Equals`） |

`dataType` 故意**不枚举**：合法取值来自 IEC 61131-3 基础类型加 FB 实例类型（`VariableDefinition.StandardInstanceTypes`：TON/TOF/TP/CTU/CTD/CTUD/RS/SR/R_TRIG/F_TRIG/SEMA/CTR），还允许用户 FB 与厂商类型；kind 与 dataType、initialValue 的一致性由 `PRJ-003` / `PRJ-004` 判定，Schema 不做类型推断，也不宣称“BOOL/FB 类型字符串已校验”。

`isStandardInstanceType` 是 `VariableDefinition` 的只读计算属性，`System.Text.Json` 会把它写进 JSON（实测见第 4 节）。Schema 接受该布尔字段以便序列化结果能原样通过校验；反序列化时该字段被忽略，不是输入契约的一部分。

## 4. 序列化事实（实测，.NET 8 / `System.Text.Json`）

用真实模型（引用 `PlcMcp.Engineering.csproj` 的临时控制台程序）验证：

1. 属性名为 camelCase：`LadderIr.cs` 用显式 `[JsonPropertyName]`，工程模型用 `JsonNamingPolicy.CamelCase`（`EngineeringProjectSchema.JsonOptions`）。
2. `DefaultIgnoreCondition = WhenWritingNull`：`title`/`comment` 等可空字段为 null 时**不写出**；例如只有一个网络的程序序列化为 `{"programId":"P","title":"T","networks":[{"id":"N","elements":[],"connections":[],"sourceRequirementIds":[]}],"schemaVersion":"1.0"}`。因此 Schema 把它们标为可选（可空），而不是必填。
3. 反序列化时**可空构造参数允许缺失**：`LadderNetwork` 缺 `comment`、`LadderProgram` 缺 `title` 都能成功读回；`schemaVersion` 使用默认值 `1.0`。
4. 枚举以可读字符串往返（`JsonStringEnumConverter`）。
5. 未知 JSON 成员被 `System.Text.Json` **静默忽略**；Schema 用 `unevaluatedProperties: false` 更严格地拒绝未知字段（打错字段名会在这里暴露，而不是被悄悄丢掉）。未知的厂商数据必须放进 `vendorExtensions`（`IReadOnlyDictionary<string,string>`）。
6. `project.json` / `ladder.json` 实例文件（`engineering-demo-output`）可被完整反序列化并再次通过 Schema 校验。

## 5. 验证记录（W31）

全部在 `feat/w31-handover`（基点 `ea1c949`）上执行，未联网、未安装任何新依赖：

| 命令 | 结果 |
|---|---|
| `dotnet build .\src\PlcMcp.Engineering\PlcMcp.Engineering.csproj -v q --nologo` | 成功：0 错误，18 个警告（均为既有 CA1416 平台告警） |
| `py -3 check_schemas_w31.py`（scratch） | 88/88 通过，退出码 0 |

该脚本覆盖：两份 JSON 可解析；2020-12 元模式校验通过；从 `LadderIr.cs` 抽取 `JsonDerivedType` 得到 22 个 `kind` 并与 `$defs`、`element.oneOf`（含顺序）逐一比对；跨文件 `$ref` 在本地注册表中解析成功；两个真实序列化产物校验通过；22 种 `kind` 的最小实例均通过；27 个变形用例（未知 kind、缺 id、触点缺 variable、未知字段、非法端口、`schemaVersion` 1.1、null 集合、非法枚举、`settleScans` 0、内嵌程序非法等）全部被拒绝。

限制：上述验证只使用 Python `jsonschema` 4.26 + 现有 fixture，**没有**接入 CI，也**没有**在 .NET 侧实现 Schema 校验；Schema 未与 `LadderValidator` / `EngineeringProjectValidator` 的规则做交叉一致性测试。

## 6. 变更规则

1. 两个 Schema 的 `$id`/文件名带版本语义：`schemaVersion` 为 `const "1.0"`，破坏性变更必须提版本（新文件或新常量值）并同步 `LadderIrSchema.Version` / `EngineeringProjectSchema.Version`。
2. 新增 `kind` 时必须同步：C# `JsonDerivedType` + `LadderIrSchema.ElementTypes`、`$defs` 定义、`element.oneOf`、§2 端口表、§2 必填字段表、测试 `LadderIrContractTests.ElementTypes_ContainAllKinds` 中的数量 22。
3. 新增工程字段时必须同步 `$defs` 对应定义与 §3 表格；若字段是只读计算属性，必须注明“仅用于序列化输出”。
4. 不得在 Schema 里写入未经源码确认的地址格式、品牌常量或 FB 参数表。
