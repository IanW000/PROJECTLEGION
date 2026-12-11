# PROJECTLEGION — Phase 8.11 M3-D2 Coordinated S1 ECS Passage Report

## 结论

**建议接受 M3-D2 的隔离 S1 可行性验证。** 对称、零实际初速度的两单位在启用 PassingIntent 后，均于第 79 步达到原方向 2.5 m，180 步全部由实际 ECS 双人 Apply 接受，连续间距合格，无 Legacy 回退或 Overlap 修正。此结论限于受控的 Direct 双单位场景。

## 基线与改动

- 正式分支为 feature/rts-gameplay，HEAD 为 0c9bf6a65995801de42c48662555a08b731b2861。正式工作区的 PHASE-8.9-HANDOFF.md、UnitMovementSystem.cs 和 RtsExperimentalOrcaGroupTests.cs 的未暂存内容保留。K1/B9 产物和 M3-C3 工作未触碰。
- [源码清单](source.json)记录干净源归档和两个实验文件的 SHA-256。实验只修改隔离副本的 [UnitMovementSystem.ExperimentalPair.cs](PROJECTLEGION/Assets/Gameplay/Commands/UnitMovementSystem.ExperimentalPair.cs) 和 [RtsExperimentalOrcaPairTests.cs](PROJECTLEGION/Assets/Tests/PlayMode/Gameplay/RtsExperimentalOrcaPairTests.cs)。原独立 Solver 和测试研究源码哈希相同。
- 新增的 coordinatePassing 默认关闭。启用时限定隔离 World、要求观察 Overlap 并禁止 Legacy 回退。Coordinator 位于既有 serial 双人 Job 中，在双方正常 TryIntent 和实际速度历史检查之后、Solver 之前计算。它直接消费同一批次的两个原始意图，无外部值或跨帧缓存的速度提议。
- 沿用既有完整 Entity 配对、成员数量、Spawn Generation、Owner/活动目标及命令检查。Direct 没有活动导航 TargetVersion，观察值为 0，额外锁定双方稳定 UnitId、当前命令版本和实际目标坐标。配对变化、目标取消、过期 epoch 或无效输入会停止协调并拒绝写入。自然释放后才允许按原目标意图继续求解。现有候选约束、双人连续间距和整批 Apply 仍为最终权威，新代码未新增 Transform 写入入口。

## PassingIntent 与 M3-B 的一致性

按稳定 UnitId 排序，并要求两人相向方向的点积均大于 0.999。低 ID 端取轴的左侧垂直向量 (-axis.y, axis.x)，另一端取反。以首选速度大小的 35% 添加侧向分量，再归一化回该大小。轴与选侧保持，沿初始轴穿过并反向分离超过 0.8 m 时释放。方向点积小于 0.999 时释放，保持满 150 步时释放。绑定身份、命令和目标变化时终止实验意图，当前两人不会自动重启协调。现有笛卡尔位置到 Direct 目标每步重算首选方向，独立 M3-B 使用固定首选方向。这是两者已知输入差异。

## 三组连续安全与通行

两单位初始位置为 (4, 6.5) 与 (7, 6.5)，目标为 (20.5, 6.5) 与 (-9.5, 6.5)，最大速度 1 m/s。实验两组首帧实际种子均为零。使用 180 步、1/30 s、0.70 m 合计半径、2e-5 m 容差和双方各至少 2.5 m 原方向投影。每步分别对实际 Movement 段及后续 Overlap 段作独立 double 连续扫掠。

| 组 | Movement / Overlap 连续最小距离（m） | 首次达标步 A / B | 180 步进展 A / B（m） | 接受 / 拒绝 / 回退 | Overlap 修正步 | 判定 |
|---|---:|---:|---:|---|---:|---|
| Legacy | 0.640599249 / 0.640599249 | 81 / 81 | 5.800336 / 5.800334 | ORCA Off 180 步 | 16 | 有进展，安全失败 |
| Pure ORCA | 0.811652184 / 0.811652184 | — / — | 1.094174 / 1.094174 | 180 / 0 / 0 | 0 | 安全，通行失败 |
| Coordinated ORCA | 0.962129205 / 0.962236085 | **79 / 79** | **5.881889 / 5.881899** | **180 / 0 / 0** | **0** | **安全且通行** |

Legacy 第 36 步首次违规，共 17 步中至少一段不安全。两个 ORCA 组均无 Solver 失败或不安全步。协调在第 1 步激活，在第 62 步以 Crossed 释放，无选侧反转。第 62–180 步共 119 步均恢复原始首选速度。

[Legacy 轨迹](legacy-steps.csv) · [Legacy 由相邻 tick 实际位置推导的观察速度](legacy-observed-velocity.csv) · [Pure ORCA 轨迹](pure-steps.csv) · [协调轨迹](coordinated-steps.csv)

## 求解与 Apply 归因

首帧 A 的原始首选速度为 (1, 0)，实际速度种子为 (0, 0)，调整后首选速度为 (0.9438583, 0.3303504)，求解结果为 (0.574999154, 0.3303504)。候选位移为 (0.01916664, 0.011011681) m，实际 Apply 为 (0.01916647, 0.011011601) m。对协调组 180 步回放 float 端点加法与相减，逐步重现全部候选和实写差异，最大约 4.27e-7 m。约束前后提议相同，符合 Direct 空地夹具。Overlap 无写入。与 Pure 组的唯一实验差异是首选速度协调，因此可将这组输入的安全通行归因于协调条件下的受控 ORCA ECS 分支。

## 确定性与失效边界

- L1/L2/L3：反向创建、交换稳定 ID、重复运行的 180 步数值轨迹均与协调主组一致。比较忽略 Entity 索引和 ID 本身，保留两端位置、速度、位移、安全与结果。
- L4/L5/L6/L7/L9：真实命令替换、禁用目标、加入第三成员、销毁并替换实体、注入过期 epoch 各通过。每个用例检查两个随后 tick 中的批次拒绝与仍存在的成员位置。命令替换由真实命令系统将 CommandVersion 从 1 提升到 2。epoch 失效记录 Stale，目标取消为 AbortedOwner，配对变化为 AbortedIncomplete。没有局部 Apply 或 Legacy 回退。
- L8：实际越过后释放，余下步数使用正常意图且继续安全移动。
- L10：关闭协调的 Pure ORCA 与上一轮已保存的 S1 轨迹逐步相同。非参与实验的默认关闭回归也运行。

[反向创建](reverse-create-steps.csv) · [交换 ID](reverse-id-steps.csv) · [重复运行](repeat-steps.csv) · [轨迹对照](comparison.json)

## 回归与资源

- [PlayMode XML](PlayMode.xml) 与 [Unity 日志](PlayMode.log) 记录 44 通过、3 失败、0 跳过。新增 D2 为 9 通过与 2 个预期负对照失败。原双人及默认 OFF 定向回归中，一项 C12 正交路线用例首次被 Burst 原生链接器日志中断。独立 [重跑 XML](PairRetry.xml) 与 [重跑日志](PairRetry.log) 记录该项 1/1 通过。三项默认 OFF / Legacy 回归均通过。
- [EditMode XML](EditMode.xml) 与 [Unity 日志](EditMode.log) 记录 83 通过、2 失败、0 跳过。数学 24/24，配对安全执行 10/10，协调与生命周期 32/32，已知限制夹具 17/17。PassingIntent 原有三项通行和一项取消测试、原生 Burst smoke 均通过。两个历史纯 ORCA S1/S3 通行断言仍按原结果失败。
- 批处理在写出有效 XML 后出现退出挂起的实例。结果以 XML 为准，仅对已经完成的自有隔离进程做清理。

实验状态内嵌在既有配对 NativeReference 中，固定容量为一对。沿用原邻居与约束数组、已有销毁依赖及 Release 路径。无新增 Native 容器、Job、依赖或逐帧主线程 Complete，无新增程序集引用。尚未测量 Native payload 的实际布局增量或性能开销。两处隔离 diff 均通过 whitespace 检查。

## 限制与演示

仅验收双 Cooperative、静止对称 S1 的 Direct 空地。S3、动态几何、一般 A* Following、拥堵与规模化仍未验证。150 步上限及方向变化分支按 M3-B 保留，本轮 ECS 生命周期组直接覆盖命令、目标、配对和 epoch 失效，以及实际跨越释放。

三条已保存轨迹足以制作 **20–30 秒的离线受控对照演示**。建议同步呈现三条 6 秒原轨迹并保留判定画面。最少叠加 raw/adjusted/resolved 三色箭头、碰撞圆和连续安全状态、Passing 状态，以及双方方向进展。Legacy 的危险帧需明确标出。没有搭建或实测实时演示系统。

未修改正式工作区、默认 Gameplay 配置、F2、FinalApproach、路线、阵型、场景或 Prefab。未运行 Player、K1/K2，未提交或推送。
