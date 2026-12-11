# PROJECTLEGION — Phase 8.11 M3-C3.3 Rotation Equivalence & Pre-Apply Candidate Evidence Report

## 审计

`feature/rts-gameplay`，HEAD `0c9bf6a65995801de42c48662555a08b731b2861`，领先跟踪分支 14。原 C3.2 改动与本轮改动限于 `PROJECTLEGION/Assets/Gameplay/Commands/UnitMovementSystem.cs` 和 `PROJECTLEGION/Assets/Tests/PlayMode/Gameplay/RtsExperimentalOrcaGroupTests.cs`。暂存区为空、diff 检查通过。HEAD 原版 Movement 的复本只写入隔离项目用来构建新基线，未改工作区的旧历史，也未覆盖早期 XML。K1 原始和签名 17+5、B9 Player 签名 4 项 SHA-256 匹配。

## 可比性与旋转

两个组分别使用相同的追踪测试源码、Unity 6000.0.66f2（编译器 193933523）、同一 package lock 与默认 Burst 配置、已排序实际 ECS 系统、轨道真实请求、两名 Legacy 单位、相同开放 NavGrid 和 30 Hz。初始单位 XZ 为位模式 int2(1080033280,1080033280)，旋转为 int4(0,0,0,1065353216)，dt bits 1023969417、速度 bits 1064304640。基线 HEAD 原始生产实现。以实际移动步编号对齐，A* worker 的等待时长未强制设定；逐步命令/目标/slot/cursor 一同复核。

原版重放 4/4，配置 0/3 各重放两次，每次 96 条运动、48 条 FinalApproach 专门记录。同配置两次记录逐位一致。C3.2 历史原版首条 FinalApproach 的 Y bits 为 1060439284；C3.3 用同一个 HEAD 重放则已为 1060439283（W 两者均为 1060439283）。因此旧差异无法归因于候选提取。旧 XML 没有进入该帧之前的原始旋转或角度，最早能定位的旧样本为 FinalApproach 记录 0，不等于实际产生差异的第一 tick。没有观测到新对照的旋转分歧，也没有证据把旧差异归因于 Burst inlining、运行时输入或某一三角函数；历史根因分类 F，未修改 Turn、角度、精度或容差。

## 写前诊断与安全性

在 Editor 的显式配置隔离 World，单个 Entity 增加 `FinalApproachTrace`，其 Entity、UnitId、Spawn Generation 和当前 Movement epoch 标记同一运行窗口。有效路线记录 owner、nav Command、Arrival CommandVersion、target、slot、slot version 和阶段。Commit 之前写入实际被消费的候选 endpoint、从起点算得的位移及实际 TurnDirection。Commit 后读取已写入的 Transform 和到点副作用。测试独立在 Apply 后/Overlap 前读取位置，并随后检查 Overlap 后值。没有用最终 Transform 反推候选。候选无 ECS 写入口，读入值参数、只读网格与约束，诊断自身只写独立组件。所有 gameplay 写入仍在同一个 MoveUnitsJob。

诊断可拒绝身份或明显路线标记失效，Legacy 保持原权威。等待/Hold 没有活动位移候选；几何造成且原分支实际写入的静止候选有独立 Stationary 分类；完成标记 Completed，并核验 MoveTarget 被禁用。被禁用目标或未进入查询的单位没有当前 epoch 记录，旧字节仍可存在，读取者必须拒绝旧 epoch。没有新增 Job、同步、持久 Native 容器或多写者。启用一次产生 ECS 组件存储，World 销毁随 Entity 释放。Editor OFF 仍有诊断类型句柄和空目标分支；Player 条件编译不包含诊断。

路线诊断读取实际 NavState 标记，不声称能从任意时刻独立证明 route pool 所有权；正常用例此项同时由受测状态检查证实。没有在计算和同 Job 紧邻提交间插入人工竞争。没有将候选发布给其他 owner。

## 实测、覆盖范围与决议

| 对照 | 实际结果 |
|---|---|
| 新原版 vs 新提取版，诊断 OFF | 四个运行共 576 条逐步记录一致，包含 384 条实际运动记录及 192 条 FinalApproach 记录（96 样本原矩阵的重复）。位置、Quaternion 全分量、轨道标记、已观察状态均无位差。最大 Apply 端点差为 0 m。 |
| 提取版诊断 ON vs OFF | 配置 0/3 的 96 条运动及 48 条末段记录各自一致。96 个写前候选与独立 Apply 后 XZ 位模式一致，最终完成、目标禁用、姿态和 Post-Overlap 如实分开记录。 |
| 保持位移与 Hold | 生产占用夹具区分距目标较远的三帧 Stationary（候选零位移、存在原 Transform 提交）和进入单步到点距离的三帧 Held（无提交）。初次专项运行未找到 Hold，原因是原测试速度只能达到第一种分支。该失败 XML 保留，最终矩阵保留并分别检查两种行为。 |
| 身份与目标 | 改变受追踪单位 UnitId 后记录 StaleIdentity，不发布候选且没有诊断提交。禁用 MoveTarget 后旧 epoch 不再有效。 |

E1/E2/E8 有真实生产命令和 A* Following，随后多帧 FinalApproach，并通过正式结束检查。E4/E5/E6 有动态占用、真实零位移、Hold、禁用目标的定向证据，以及既有 Retry 等待回归。E3 的现有导航扫掠和生产约束通过，本轮未建立独立的静态墙裁剪写前位模式对照。E10 的另一个 Legacy mover 采样标志匹配，未比较它的完整状态流。E11 包含 OFF 回归及 ON/OFF 对照。E12 包含新建/销毁多个测试 World 和既有生命周期回归，没有注入同 World Entity Index 复用。E9 的非法/非有限输入和人为路由版本失效尚无定向实测，不能把状态枚举或源码路径当成已覆盖；完全无候选时仍由 epoch/实体校验防止消费旧记录。

### 决策

1. 受控的同批重放可比且同配置可复现；历史与新重放之间的旋转差异不可归因。
2. 最早旧差异位于已采样的 FinalApproach 首条，实际产生点和数学原因欠缺证据。
3. 未对 Legacy 旋转做调整；新同批重放已经精确一致。
4. 端点、Quaternion 和已记录 gameplay 副作用在所测输入中逐位一致。
5. 写前候选已实际记录，且只由同一个原 Movement Job 消费。候选计算读值和只读网格，观察写入独立 ECS 组件。
6. 静止、Hold、完成、失效身份、禁用目标有定向证据。非法输入、提交窗竞争及全面路由失效未证。
7. 无新增同步或 Native 容器。Editor 单实体诊断存储有界，随 World 生命周期。
8. 建议本轮只验收受控等价与诊断证据。保留未暂存原型，历史根因和未测有效性分支评审前暂缓最终化提交。
9. 未来非合作邻居仍需明确受限候选版本证书、完整邻域共同验证和唯一提交契约；目前不建议启动集成。

## 回归与档案

- 原生产源码重放 4/4，`Original-Replay.xml`；首轮诊断 82/83，`PreApply-PlayMode.xml`；修正负例夹具后的整套 PlayMode 84/84，`Final-PlayMode.xml`。历史 C3.2 基线及 1 ULP 两次观测原样保留。
- Solver Mathematics 24/24，`Solver.xml`；`PrimitiveBurstJobMatchesReferenceAndActuallyRunsNative` 通过。
- 在整套回归之后，只补测真实换令，最终工作区的两个针对用例 2/2，`Replacement-PlayMode.xml`。Stationary/Held 两条路线真实命令均由 1 换到 2（epoch 39→40、9→10）。旧 FinalApproach 记录在新 epoch 刷新为 NotEligible，无候选或诊断提交。综合已有 C2 换令与本轮用例，E7 的旧记录拒绝已验证；未模拟提交窗内的同 tick 改写。
- 示例，配置 0、epoch 52、UnitId 1 的写前和 Apply 后 XZ 均为 int2(1084293120,1080033280)，post-Overlap 相同；epoch 99 首尾提交 Completed，端点 int2(1087373312,1080033280)。配置 3 相同结果，完整 Entity 不同。早期版本原始 XML 和纯 ORCA S1/S3 限制仍独立保存。
