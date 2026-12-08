# PROJECTLEGION — Phase 8.9 Closure & Next-Phase Recommendation

Phase 8.9a 诊断与 Phase 8.9b D1、M0、M0.1 可行性研究已结束。当前接受安全的部分完成。Strategy D 未获准进入正式 Runtime，本阶段没有引入协调器。

## 已确认发现（Confirmed Findings）

- **静态路线有效与动态可达性是两个判定。** A* 不把动态单位占用纳入静态路线的可达性判定。FinalApproach 的空闲原槽可以被相邻单位的排斥区隔离。M2 的 C0 以闭环证明不可达，五轮均为 0/1；C1 与 C2 分别用连续折线和直线证明可达，两组均五轮 1/1 精确落位。C2 的证明线段最小中心距为 0.721249 m。
- **已有 Waiting 恢复机制在指定解阻输入下有效。** M3 移除一个动态阻挡实体后，五轮均恢复推进并精确抵达。解阻至首次有效推进 0.40–1.00 s，至观测到 `Arrived` 为 0.65–1.25 s。无重新发令、Grid 换版或路线重提交。
- **完成状态门控会错过封口时刻。** M0 三轮均在第 200 步首次证实闭环。Unit 9 当时仍为 `FinalApproach`；通道后来重新开放，持续封口在第 329／333／325 步出现，由仍处于 `Following` 的 Unit 6 补齐。一旦要阻止封口，需要约束实际位移。
- **单候选物理暂缓未改善这个用例。** M0 的旧触发三轮均命中坐标且处于 `Following`，但 F2 仍持有 Steering。M0.1 在较早的已验证窗口中三轮均于第 198 步暂缓 Unit 6，共 240 步，Movement Apply 和 Overlap 后位置无变化。其他成员仍在第 200 步封口。Unit 5 未抵达，Unit 6 释放后精确抵达，Unit 8 的 F2 绕行及原槽抵达保持，三轮仍为 9/10。

## 输入限定结果（Input-specific Results）

| 输入 | 已观测结果 | 适用边界 |
|---|---|---|
| M1 空地交叉 | 五轮均 16/16，存在短时拥堵 | 未复现持续空地缠绕 |
| M1 长墙拓扑换版 | 五轮均 8/8，旧路线失效，重发原目标命令后推进 | 静态墙移除与历史长墙的动态单位解阻不同 |
| 历史 10 单位夹具 | M3 五轮、M4 三轮均 7/10；未抵达为 Unit 5、6、8 | 手动更新链未启用局部避让和 Overlap，未运行 Waiting、Arrival Management、F2 |
| 同输入完整移动管线 | M4 三轮均 9/10；Unit 8 每轮经一次 F2 搜索恢复，Unit 6、8 精确抵达原槽 | 以测试构造网格与单位，未运行正式场景 Authoring、渲染及实时输入；9/10 是这一用例的结果 |

## 未解决限制（Unresolved Limitations）

- 未证明一个已获安全入口的单位会在完整管线中稳定因 Cursor、Steering 或 F2 算法错误而无法推进。
- Unit 5 的占用闭环可以短暂开启，已验证的单候选暂缓未能维持通道。缺少通用封口预测器、不同动态布局下的可靠干预证据及协调开销数据。封口时间基于离散模拟步采样。
- 未量化不可达目标上的重复 Probe CPU 成本。现有 Native Persistent Allocation 退出告警归属仍未确认。

## 停止或延后（Rejected / Deferred Strategies）

- 停止 Strategy D 单候选实验及正式 Runtime 集成，本阶段结束于 M0.1。
- 延后已抵达单位临时让路、分阶段集结和全组排序。已批准的产品行为保持已抵达成员不自动离槽，允许安全部分完成。
- 当前证据不支持更改 Route Cursor、F2 预算、安全距离或 Arrival 判定。

## 仅历史证据（Historical-only Evidence）

100 单位强制抵达 56/100、空地持续缠绕、历史长墙解除动态阻挡的 16/16 与 13/16 波动，以及重复 `NoReattach` 未按原输入在 8.9 复验。此前 SubScene Rendering 像素计数异常仍未归因。当前 Showcase 场景的墙体对象状态已变化，历史长墙用例需要独立的受控输入。见 [8.8a](PHASE-8.8A-HANDOFF.md) 与 [8.8b](PHASE-8.8B-HANDOFF.md)。

## Repository Change Inventory 与建议提交

审计基线为 `feature/rts-gameplay` 的 `5e39663`。暂存区为空。以下 Unity 文件均位于 `PROJECTLEGION/Assets/Tests/PlayMode/Gameplay/`：

| 建议提交 | 状态及文件 | 理由 |
|---|---|---|
| A · `test(rts): capture formation congestion and arrival diagnostics` | **1 modified**：`RtsUnitNavigationTests.cs`（共享 partial 入口及测试 World 访问）。**8 untracked**：`RtsCongestionReproductionTests.cs`、`RtsFinalApproachReachabilityTests.cs`、`RtsDynamicUnblockingTests.cs`、`RtsRouteProgressionComparisonTests.cs` 及四份对应 `.meta`。共 9 个文件。 | 保留可独立执行的拥堵复现、几何对照、动态解阻与完整管线比较。原 `RtsUnitNavigationTests.cs.meta` 已跟踪且无变化。 |
| B · `test(rts): document settlement coordination feasibility` | **4 untracked**：`RtsSettlementFeasibilityTests.cs`、`RtsSettlementTriggerValidationTests.cs` 及两份对应 `.meta`。 | 建议保留。两组夹具共同复现封口时序、旧触发所有权冲突和真实 Hold 的受控负结果。B 依赖 A 的夹具；这些应作为 Explicit Research Tests 显式运行，无需纳入每次 Quick Regression，测试门控只属于隔离 World。M0 的固定坐标尝试主要用于复盘，不能将未激活的试跑当成负结果或常规回归门槛。 |
| C · `docs(rts): close phase 8.9 formation research` | **1 untracked**：`PHASE-8.9-HANDOFF.md`。 | 交接跨 A、B 和下一阶段，独立文档提交便于检索阶段结论。 |

六个新增脚本均有对应 `.meta`，GUID 在 `Assets` 内各只出现一次。未发现 Gameplay、场景、Package、Project Settings 或已保存 Benchmark 的意外改动。隔离项目、脚本输出和测试日志留在 Git 忽略的 `.utmp` 中。

## 最小定向回归计划

在隔离 Unity 6000.0.66f2 副本中用 PlayMode、D3D11，保留 XML 和 Unity 日志。先运行常规组，再单独运行有限研究组。

| 组 | 精确入口或夹具 | 判定 |
|---|---|---|
| Direct / A* | `RtsMovementTests`、`RtsNavigationPathfindingTests` | 原命令替换、移动与有向图断言维持通过。 |
| Formation / Arrival | `RtsFormationTests`、`RtsArrivalManagementTests` | 原槽、替代槽保留、精确落位及取消行为维持通过。 |
| F2 / 安全 | `RtsUnitNavigationRecoveryTests.SortedSimulationRunsRecoveryBeforeSteeringConsumersAndObservesOverlapLast`、`RtsUnitNavigationTests.SortedSimulationRecoversFromWaitingThroughRetrying`、`NavigationSweepPreservesSpacingAfterBothApplyStages`、`OverlapAndAvoidanceCannotPushThroughTheBlockedBoundary` | 校验顺序、恢复与两次 Apply 的安全约束。 |
| 8.9 研究 | `CongestionReproduction`、`FinalApproachReachability`、`ClosedRingDynamicUnblocking`、`CompareHistoricalAndFullRouteProgression`；若提交 B，另显式运行 `SettlementClosureTimeline`、`DiagnoseSettlementTrigger`、`ControlledPhysicalSettlementHold` | 逐轮保留安全与完整状态。C0 不抵达、历史 7/10、完整 9/10 和暂缓后 9/10 按各自输入解释。对 Hold 检查实际掩蔽步数及两处位移；零激活属于证据缺失。 |

完整历史 10 单位强制抵达用例如需核对，仅单独运行 `FormationArrivesAndRecordsRequestCosts(10)`，保留其原断言及预期失败说明。不运行 100 单位旧强制抵达测试或大型性能矩阵来完成提交验收。当前 Showcase 场景关联的两项墙体失败、SubScene Rendering 不确定性应独立记录。

## 下一阶段建议（Full-Pipeline RTS Gameplay Scalability & Reliability Baseline）

目标是建立包含真实 Command、A*、Spatial Grid、Steering、Movement、Overlap、Arrival、F2 与 Entities Graphics 的可复现基线。以正式默认后端 A* 为主，显式开启 Navigation；同一输入另设 Direct 对照。Flow 与 FinalApproachHandoff 保持关闭。现有 Flow 规划和 Navigation-only 曲线提供组件级参考，完整 Gameplay 的帧时间需要独立采集。

| 候选里程碑 | 目的与停止条件 |
|---|---|
| N0 · 锁定输入与归因 | 经批准使用独立测试场景或可复现实例，固定障碍、Spawn、目标、Formation、发令时机、模拟步长和单位/渲染设置。冻结 Windows Player 构建方式、1080p 质量档、相机、硬件、Worker 数、Burst 和 Profiler 配置。通过一次小规模冒烟确认各系统与渲染确实启用，然后冻结测量口径。 |
| N1 · 完整管线 100 单位基线 | 用明确的开阔移动及障碍 Formation 命令记录每轮实际受令、原槽/备选槽抵达、最长停滞、安全、请求延迟和设备帧时间。先收集可重复基线并定位主要成本，再评审优化；无需将满额抵达设为退出条件。 |
| N2 · 1,000 单位容量风险预检 | 先检查现有容量。A* 只有 128 个 Route Slot，每条最多 512 个节点；同时发令可能出现排队、拒绝或停等。另核对 Spatial Grid 热点、Overlap/Arrival/F2 请求负载、Entities Graphics 提交、可见实例数和 GPU 成本。只在有明确资源与停止条件后批准有限运行；容量触顶即记录实际工作量。 |
| N3 · 基线交接与优化排序 | 保留所有轮次、样本量与输入，给出帧预算及完成行为的瓶颈表。选一个有证据的后续优化目标供 Review，阶段内不顺手扩大容量或修复个别拥堵。 |

**性能分层。** 分开记录 A* Worker 执行、请求到结果可见延迟及主线程派发/消费；记录 Spatial Grid、Steering、Movement Apply、Overlap、Arrival 和 F2 的各阶段耗时与等待；在 Player 中单列 Main Thread、Render Thread、GPU、可见实例与提交。各轮同时记录冷启动与稳态、真实完成量、帧时间中位数/P95/范围、GC 和 Native payload。可用同输入的无渲染仿真帮助归因，完整 Player 结果保留渲染成本。异步 Worker 时间、等待和帧耗时可能重叠，不能直接相加。

**旧输入边界。** 手动更新的历史 10/100 强制抵达夹具用于复现旧失败；8.9 完整移动夹具缺少场景 Authoring、渲染和真实交互；Showcase 场景隐藏了会影响 NavGrid 的障碍；8.8b Algorithm-only 和 Navigation-only 忽略完整 Gameplay 工作量。四者都应按各自层级报告。

**进入前需确认。** 请确认独立提交 A/B/C 的取舍、基准使用的障碍与命令输入、Player 场景和画质配置，以及 100 单位基线的采样预算。1,000 单位仅作为后续容量预检，待 100 单位数据 Review 后再批准。当前轮未运行新的 Unity 回归或 Benchmark。
