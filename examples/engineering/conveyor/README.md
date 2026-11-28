# 单电机输送机实测示例

这组文件来自 2026-11-28 的实际 Release 测试，使用确定性 Mock 结构化需求提供方，执行需求分析→模板→受限定时 Lowering→校验→SVG→Level 1 仿真→报告。

八场景全部通过，共 64 条场景断言。结果与需求映射见 [manifest.json](manifest.json) 和 [requirements-to-tests.json](requirements-to-tests.json)；报告在 [reports](reports/) 中。`manifest.sha256` 校验清单，清单中的每项 SHA-256 校验原始文件字节。此 README 是额外阅读入口，未加入原始实测清单。

输入未提供的物理地址保持为空。启动计时在运行命令发出的同一扫描开始，10ms 发出命令、2010ms 到达 2000ms 超时。

SVG 实测尺寸为 6088×17570，绘制全部 65 个网络和 714 个节点，没有节点省略。文本缩短等预览诊断使 `data-truncated=true`，完整文本保留在节点标题；这张图仍是预览。

这是部分范围的离线模拟证据。设备/联锁/报警描述对象仍列在 [scope.json](scope.json) 的未编译清单中，所测控制行为来自模板的状态机条件与动作。未执行厂商 IDE 编译或真机操作；审签待审核。完整输送机 JSON 超出现有 MCP 内联输入限制，尚无完整 MCP 编排流程。

重现步骤见 [使用说明](../../../docs/conveyor-offline-workflow.md)。
