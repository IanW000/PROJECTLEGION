# Phase 8.8b — Shared Flow Field 交接

## 目标与当前状态

**Implementation Complete — Gameplay Manually Accepted — Flow Validated by Automated Tests — Known Limitations Documented**

本阶段验证共享导航场在少量实际目标格下的正确性、资源边界与规模效益。A* 仍是默认的导航后端，Shared Flow Field 与 FinalApproachHandoff 均默认关闭。Flow 作为显式启用的可选后端交接。

手动验收覆盖默认 A* Navigation、Phase 7 Direct Movement 和 Command Replacement。Flow World 未进行单独的人工可视化验收，依据 M2 和 M5 的自动化正确性、安全与生命周期测试接受。Navigation Toggle 和 Reset 也依据自动化回归接受。

基线是 Phase 8.8a 提交 `af69adc697e8c5b6e016ca8cac6ee85bc6f609a8`。其历史验收例外见 [Phase 8.8a 交接](PHASE-8.8A-HANDOFF.md)。

## 架构和接口

| Unity 项目内路径 | 职责 |
|---|---|
| `Assets/Gameplay/Navigation/NavigationFlowFieldBuilder.cs`、`NavigationFlowField.cs` | 沿合法有向边反向传播加权成本，生成 Integration 与 Direction Field，并管理只读视图及 Reader fences。合法方向严格降低 Integration Cost。 |
| `Assets/Gameplay/Navigation/NavigationFlowFieldCache.cs` | 按 Grid Generation 与 Actual Destination Cell 合并请求。通过 `Acquire`、`TryGetReady`、`Release` 管理消费者与版本化句柄，缓存拥有 Native 内存。 |
| `Assets/Gameplay/Navigation/UnitNavigationSystem.cs`、`UnitNavigationState.cs`、`UnitFlowNavigationState.cs` | `ConfigureFlowBackend(bool)` 切换指定 World。Flow 从实际位置采样并验证局部段，经共用 Steering 接口交给 Movement。目标格附近交回正常 Arrival，保留精确原槽。 |
| `Assets/Tests/PlayMode/Gameplay/RtsNavigationFlowFieldTests.cs`、`RtsSharedFlowNavigationTests.cs` | 验证有向加权图、连续几何、缓存及 ECS 生命周期。 |
| `Assets/Tests/PlayMode/Gameplay/RtsSharedFlowBenchmarkTests.cs` | M3/M4 规划、采样、容量和 Gameplay 测量入口。 |

A* 持有每单位完整路线、Route Slot 和 Cursor，支持既有 F2 Following Recovery。Flow 持有 Field Slot、版本与局部段，不占 A* Route Slot，也不进入依赖路线归属的 F2。两个后端共用已有几何限制、Movement、Overlap、0.70 m Occupancy Safety 和 Arrival。目标不可达或容量不足时保留安全等待，不自动回退 A*。网格换版后旧命令停止产生 Steering，使用新命令绑定新版图。

缓存上限为 8 个驻留 Field、32 个待建 Key、1 个构建工作区、16 MiB 增量 Native payload。预算包含 Building、Ready、Retiring 和工作区。退役 Reader 完成前旧数据仍计费。命令替换、目标换版、Toggle、Reset 使旧绑定失效。复用槽位时版本变化，World Dispose 回收缓存自有资源。

## 基准复现

使用 Unity **6000.0.66f2**，Entities **1.4.8**、Burst **1.8.29**，Windows Editor PlayMode 批处理。已记录环境为 i7-12700K、RTX 3060、D3D11、19 个 Unity Job Workers，使用项目 Burst 配置及 Editor Collections Safety Checks。规划固定种子 `8831`，配对交替后端，模拟步长 **0.05 s**。

在隔离副本以 Unity Test Runner 选择 `ProjectLegion.Gameplay.Tests.RtsSharedFlowBenchmarkTests` 下的具体方法，也可使用 `-batchmode -force-d3d11 -projectPath <Unity项目目录> -runTests -testPlatform PlayMode -testFilter <完整方法名> -testResults <XML路径> -logFile <日志路径>`。规划先预热 Burst，Runtime 稳态样本在全量就绪和预热后采集。执行时保留每轮样本和实际完成量。

| 层 | 实际执行范围和入口 |
|---|---|
| L1 Algorithm-only | A* Scheduler 生成并复制完整路线，Flow 构建、发布并为每个起点读取合法首边和代价。使用 `PlanningMatrix`、`LargePlanningMatrix`、`LargePlanningComponentCheck`。 |
| L2 Navigation-only | 实际 ECS 导航采样与 Steering，无 Spatial、Movement、Occupancy、Overlap、Arrival 或 Recovery。使用 `RuntimeFollowingMatrix`、`LargeRuntimeFollowingMatrix`、`CapacityMatchedSamplingCohorts`。 |
| L3 Movement & Safety | 已有 Navigation、Spatial、Movement、Overlap、等待及 Arrival。A* Recovery 开启另列。使用 `MovementAndFullGameplayMatrix` 的 L3 样本。 |
| L4 Full Gameplay ECS | 正常命令、Formation、Navigation、Movement、Arrival、命令替换及换版。A* 使用既有 Recovery。使用同一入口的 L4 样本，规模 100。 |

L1 的整批就绪、主线程 Pump、Worker Marker CPU 和派发至可见时间分别计量。A* 正式 Route Pool 只有 128 槽，Flow 正式缓存只有 8 场。大批规划以有界缓冲处理全部输入，容量匹配采样按最多 128 单位分批。容量不等的样本只用于诊断。Navigation-only 的耗时不应用于推断 Full Gameplay FPS。

### 主要结果

固定 64×64 有向加权图、D=1 的整批 Cold 中位数，单位 ms。

| 单位 | A* | Flow |
|---:|---:|---:|
| 100 | 38.46 | 1.78 |
| 1,000 | 405.71 | 3.46 |
| 5,000 | 2,016.07 | 10.62 |
| 10,000 | 4,514.14 | 19.49 |

共享条件达到 20% Performance Value Criterion。D=4/8 仍有规划优势。128×128 图的 D=N 各只做一对，5,000 单位 Cold 为 A* **6.35 s**、Flow **32.20 s**，10,000 单位为 **11.54 s / 63.89 s**。图尺寸和源目标分布也发生了变化，未确定固定图的精确交叉点。实际 100 单位 Formation 产生 80 个目标格，M3 的 Flow 与 A* 分别精确抵达原槽 9 和 40–43 个，运行时工作量不同。

正式 Flow Sampling 仍在主线程。10,000 单位全量就绪时 P95 **9.33–9.46 ms**，应计入后续帧预算。5,000/10,000 共享场稳态样本主线程 GC **0 B**。64×64 下 D=1/4/8 的缓存峰值分别为 **151,576 / 262,168 / 409,624 B**。512×512 的定向预算峰值 **14,417,944 B**，在途 Reader 与新版构建重叠峰值 **12,058,648 B**。这些数值是 Native payload，分配器开销单独考虑。

原始数据位于本机 Git 忽略目录 `.utmp/Phase88bM1/Output/`。以下链接供同一工作区复核，版本库克隆后可通过上述入口再生成。

- M3 [规划 CSV](.utmp/Phase88bM1/Output/M3-plan.csv)、[Runtime CSV](.utmp/Phase88bM1/Output/M3-runtime.csv)、[Movement CSV](.utmp/Phase88bM1/Output/M3-movement.csv)。回归与更正后的原始输出分别为 `M3Verified.xml`、`M3Runtime.xml`。
- M4 [输入 CSV](.utmp/Phase88bM1/Output/M4-input.csv)、[规划 CSV](.utmp/Phase88bM1/Output/M4-plan.csv)、[Runtime CSV](.utmp/Phase88bM1/Output/M4-runtime.csv)、[分批 CSV](.utmp/Phase88bM1/Output/M4-cohort.csv)。`M4Scaling.xml` 保存主矩阵和首轮接纳过程，`M4Cohorts.xml` 保存全量就绪稳态复测，`M4Matched.xml` 保存等工作量分批复测。CSV 的 `run` 字段区分口径。

## 回归和已知限制

M5 隔离副本的完整 Gameplay 功能回归为 **259/263 通过、4 项失败、无跳过**。选取 `ProjectLegion.Gameplay.Tests` 下全部功能用例，排除独立性能基准夹具，复用 M3/M4 已验收数据。8.8a 最终记录为 **298/300**，两次包含的夹具不同，按全名匹配有 **239 项共同用例**，其中两项由通过变为失败。M5 原始证据为 [结果 XML](.utmp/Phase88bM1/Output/M5Gameplay.xml) 和 [Unity 日志](.utmp/Phase88bM1/Output/M5Gameplay.log)。

- 相关回归通过。Flow 算法 **15/15**、Shared Flow ECS 与缓存 **16/16**、既有 F2 **13/13**、FinalApproach Recovery **5/5**（包含新 World 默认关闭）、Phase 7 Direct Movement **4/4**。精确原槽和两阶段安全距离检查通过。M5 复测共享 Field 预算及 Reader 峰值与之前一致，100 步稳态主线程 GC 为 **0 B**，World Dispose 后缓存自有 payload 归零。
- **B 类，历史强制抵达。** 原断言保留。10/100 单位仍为 **7/10 和 56/100**，与 8.8a 最终记录一致。
- **C 类，真实长墙解除阻挡。** 默认变体 **16/16**，解除阻挡变体 **13/16**，两阶段最小间距 **0.7000 m**。8.8a 最终两变体均为 16/16。M2 同环境的 8.8a 基线复测也为 13/16，当时的 M2 为 14/16 和 15/16。结果仍有波动，当前证据不足以归因。
- **C 类，SubScene Rendering。** 实际值 **0**，断言要求大于 **100**。8.8a 最终通过，更早的 8.8a R4 已出现同一失败。归属仍未确认。本轮未观测到 A 类确定性安全、生命周期或默认导航回归。
- Formation 实际目标格共享度低，空地单位缠绕、占用闭环、Following 重复 NoReattach 和历史 Arrival 完成率仍是已知限制。
- M5 退出日志报告 **8 笔 Native Persistent Allocation**，8.8a R4／最终批次分别报告 **8／15 笔**，无分配栈支持归属。缓存自有 payload 归零的测试只覆盖自身资源。

历史证据见 [8.8a 最终回归](.utmp/Phase88F2Audit/Output/R6D/results.xml)、[8.8a R4 回归](.utmp/Phase88F2Runtime/r4-gameplay-results.xml) 和 [M2 同环境 8.8a 长墙基线](.utmp/Phase88bM1/Output/M2WallBaseline.xml)。

## 后续工作

1. **Technical Showcase。** 将现有 DOTS Benchmark 与导航研究转成可录制演示，复用已有场景、渲染及控制，并标注 Gameplay、Navigation-only 和 Simulation-only。
2. **导航优化。** 独立评估主线程采样归因、Burst/Jobs 并行采样、缓存查找和 ECS 访问、多目标或 Shared Anchor。
3. **既有限制。** 单独研究 Formation、空地缠绕、Occupancy Ring、重复 NoReattach、Arrival 完成率和长墙波动。
4. **技术债。** 独立调查 Unity 退出告警。以上工作需另行批准。

## 手动验收

- [ ] 打开现有 `Assets/Gameplay/Scenes/RtsPrototype.unity` 并进入 PlayMode。用现有 **Navigation (A*)** 开关启用导航，发出跨墙命令并检查绕行。关闭 Navigation 后发新命令，在空地确认 Direct Movement。
- [ ] Flow 当前通过测试夹具启用，场景 HUD 只有 Navigation 开关。运行 `RtsSharedFlowNavigationTests` 中的 `CommandUnitsCompleteTheirPreciseOriginalSlots`、`OffCenterUnitFollowsWallOpeningThroughRealMovement` 和 `InvalidatedConsumersCannotPublishOldSteering`。在测试调试器内进入 `FlowWorld` 构造器，核对 `Navigation.ConfigureFlowBackend(true)` 的接收者属于该夹具 World。继续至命令用例的 `rig.Command(...)` 发出新命令。
- [ ] 在同格不同槽位用例检查同一 Field 句柄、两个原槽和精确抵达。检查单位未穿墙，Movement Apply 及 Overlap 后的间距满足 0.70 m 和已有容差。
- [ ] 在替换命令、Navigation Toggle 和 Reset 用例中检查旧句柄或旧目标失效。在 `backend` 参数用例执行 `ConfigureFlowBackend(false)`，确认旧 Steering 停止，随后通过新命令验证默认 A*。新建 World 中 Flow 和 FinalApproachHandoff 均应关闭。
