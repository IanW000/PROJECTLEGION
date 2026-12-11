# PROJECTLEGION — Phase 8.11 M3-C3.6 Rotation Numerical Equivalence Exception Review

## 仓库与验证范围

`feature/rts-gameplay`，HEAD `0c9bf6a65995801de42c48662555a08b731b2861`，相对跟踪分支领先 14、落后 0。任务开始与结束均只有以下未暂存改动，均来自既有原型，暂存区为空，`git diff --check` 通过。

- `PROJECTLEGION/Assets/Gameplay/Commands/UnitMovementSystem.cs`
- `PROJECTLEGION/Assets/Tests/PlayMode/Gameplay/RtsExperimentalOrcaGroupTests.cs`

工作区生产源、测试断言与设置无改动。K1 原始证据 17、K1 Player 签名 5、B9 Player 签名 4，全部 SHA-256 匹配。C3.2–C3.5 证据及纯 ORCA S1/S3 历史失败保留。只在隔离项目追加原版托管重放 4/4，完成后恢复隔离源码。证据 `Original-Managed.xml`、同名 log 和 source.json。未重跑全套或 Player。

## 实验矩阵

Unity 6000.0.66f2 (b20bc5da3050)，编译器日志 193933523，Burst 1.8.29、Unity.Mathematics 1.3.2，Windows Editor、BatchMode、无图形、PlayMode、safety checks 开。每个用例创建独立排序 World，30 Hz，开放 12×10 NavGrid，两名 Legacy 单位，真实命令与 A*。Occupancy 配置 0 和 3，各重放两次。每次 96 个实际移动步和 48 条末段专门记录，后者重复计入对应移动样本。比较单位是 **576 条对齐记录、384 个实际移动步**。入口位置、单位速度、dt、目标、系统及独立的 post-Apply 观察保持一致。托管组使用单次进程参数 `--burst-disable-compilation`，同步组用 `--burst-force-sync-compilation`，两者不改项目配置。

| 对照 | 证据 | P 差异 | RB 输出差异 | RN 最大分量／角差 |
|---|---|---:|---:|---|
| 原版 Burst ↔ 提取 Burst | C3.5 Original-Turn-Sync、Extracted-Turn-Sync 各 4/4 | 0/576 | 0/576 | 0 |
| 原版 Managed ↔ 提取 Managed | 新 Original-Managed 与 C3.5 Extracted-Turn-Managed 各 4/4 | 0/576 | 0/576 | 0 |
| 原版 Burst ↔ 原版 Managed | 同原版插桩和 fixture 字节，改变执行模式 | 0/576 | 568/576，仅 Y | 1 ULP、5.9604644775390625e-8／9.6442333704e-8 rad |
| 提取 Burst ↔ 提取 Managed | 同提取插桩和 fixture 字节，改变执行模式 | 0/576 | 568/576，仅 Y | 同上 |

原版来源为 HEAD `0c9bf6a65995801de42c48662555a08b731b2861`，提取是留在工作区的两文件原型。原版插桩的 Movement/fixture SHA-256 分别为 `53C4E76CC7A1E901700CEA5C17F492AA720AC63A42841EF1676DFB67D69AF584` 和 `B8653741E4C044CE4BD1F8C3AC1BA475CCADEB7B1501C3C879C51CA6F2E2162F`；新重放启动前核对同原版 Burst 清单相等。提取 Movement 的插桩 SHA-256 为 `61BBC2071BFCC5EA945171F0E0416CC1936689A34C5E7E938C475F7BF171F73A`，两个执行模式相同，fixture 同上。未插桩版本和诊断 ON/OFF 另见 C3.5。

## 归因与历史

`MoveUnitsJob.Turn` 的首次记录差异在第 3 次实际移动（Following）。输入 Quaternion bits (0,1053835211,0,1063902749)，forward 的 atan2(x,z) 参数 bits (1061043903,1059802147)，转向向量 bits (1023410176,0)，均相同。原版和提取版得到同一对结果：

| 实际记录 | 同步 Burst | Managed |
|---|---:|---:|
| 当前 yaw | 1062631251 | 1062631250 |
| 目标 yaw | 1070141403 | 1070141403 |
| 差角与最短角 | 1060874339 | 1060874340 |
| 转角上限 | 1054242641 | 1054242641 |
| RotateY 输入 | 1067506046 | 1067506045 |
| Quaternion Y | 1058437402 | 1058437401 |
| Apply XZ | (1080426496,1080033280) | 相同 |

这是实际记录到的第一处差值，处于 `atan2(forward.x, forward.z)` 的输出。不能据此指定底层舍入指令。两版本独立对照可重复；同一模式的新版与原版没有差异。

- **C3.2** 的原版首个 FinalApproach Y=1060439284，另一次提取对照为 1060439283。与当前两套结果相容，历史执行模式和首个因果点资料不足。
- **C3.3** 两版重放一致，首个 FinalApproach Y=1060439283。该批比较的等价性有直接记录，具体历史 Job backend 未由结果反推。
- **C3.4** 第二次出现 Following 第 3 步 1058437401/1058437402，随后首个 FinalApproach 为 1060439284。数值链与对照相容，历史执行条件仍未证明。
- **C3.5/C3.6** 两版分别在模式受控且同版源哈希一致时重现跨模式分歧，直接解释本次结果。没有证据与该解释冲突，也不赋予历史结果未经记录的模式。

## Angular RN 与下游门槛

将实际 float32 分量转为 double，验证有限、非零后，仅在分析中归一化。以 dot 选择同半球的符号 s，角差为 `4*atan2(||u-s*v||,||u+s*v||)`，取最短 SO(3) 角。如此 q 和 -q 的方向差为零，同时原始位模式仍单独比较。没有使用接近 1 的 acos 点积求微小差值。最大角差为 **9.64423337043245e-8 rad**（**5.52573868765008e-6°**），出现在第 3 次移动。输出范数观测区间为 **0.999999982885729–1.000000029648266**，最大单位范数偏差约 2.9648266e-8，没有无效 Quaternion。此量是两个姿态之间的角差，与单分量绝对差不同。

384 条实际 Turn 记录中，实际方向、owner phase 和根据最短角与上限计算的 clamp 分支类别均无差异。第 4 步输入 Quaternion 和 forward 已不同，随后旋转值继续受影响。实际 Apply 端点、移动步、已记录命令和目标路线、MoveTarget、Arrival、候选后位置观察及 Overlap 后位置不变。结论为 **B，传播至后续旋转但未改变本夹具已核验的 Gameplay 决策**。未发现 C 类结果。

源审查中，Movement 的下一步 `math.forward(transform.Rotation)` 反馈给 Turn。位移、目标方向、FinalApproach 阶段建立、空间与到点门槛使用目标/转向及位置，不从这个 Quaternion 计算；Rotation 本身仍写入 Transform、供表现与变换传播。射线选择可读取 WorldRenderBounds，贴边命中、不同渲染形状、其他阈值、其他模式和平台未覆盖。当前输入夹具给定边界并固定选取，不以这个回放证明这些外部影响普遍不存在。

## 提请审批的精确例外合同

**建议技术上通过，仅限本归档验证矩阵。未自动批准。**

1. 只覆盖同一固定 fixture、相同记录时点的 `LocalTransform.Rotation.y`，对比强制同步 Burst 与同 Editor 托管对照。只适用于上述版本、现有 float 和 safety 设置及清单源码。X/Z/W 位模式严格相等。虽然角度指标支持 q/-q 等价，此观测例外不放行符号翻转。
2. 跨模式对齐样本的 Y 距离不大于 1 ULP，绝对差不大于 `2^-24`。角度上限定义为同一公式对归档最坏参考对 `(0,1058437402,0,1062149052)` 与 `(0,1058437401,0,1062149052)` 计算出的值，而非扩大为通用阈值。四分量须有限，范数须非零，并在归档观测范数区间内（比较完整精度参考）。无效、无法对齐、超出任一实测边界、分量差扩散、方向或 clamp/owner/结果变化均失败。
3. 原版与提取版在同一执行模式和生效设置内继续逐分量 RB，不使用该例外。所有模式的 **P 保持严格**。需逐步匹配 Apply 端点与位移、目标、命令、路线、完成和真实 ECS 副作用的已观察字段。跨模式也保持已观察的转向方向、状态、约束/阈值结果和独立的 Overlap 比较。
4. 若另获测试变更批准，只在明确标记的跨模式对照分支，将原 `Rotation.y` 位相等断言替为上述合取检查，同时保留原始位模式与 mismatch 计数；其余检查不变。现在未修改任何断言。Unity、Burst、Mathematics、平台、编译/安全设置、算法或 fixture 改变均重新验证。这不是 ORCA 或生产旋转容差。

## 提交与候选发布决策

**独立 Legacy 提取可进入另行授权的本地提交评审。** 当前普通 FinalApproach 只有一个权威候选计算，由原 MoveUnitsJob 在同一局部迭代消费；Legacy 写入顺序、MoveTarget、Arrival、副作用和 OFF 分支保留。C3.3/C3.4 已分别核验真实写前取值、独立 Apply、无效候选诊断、失效与实际裁剪。两种模式同模式 RB 已补齐。接受范围是回放及已有回归覆盖路径。无效路线印记抑制的是诊断候选，不改变原版 Legacy 移动。尚无静态零步的专项实测，建议跟踪；目前没有发现因此产生的 Legacy 回归。授权前确认数值例外测量合同与同模式测试范围，当前不提交。

候选对其它 Job 仍不具备 Apply 前发布权。NavState 非零 slot/version 不能认证 `UnitNavigationSystem` 私有 Route Pool。未来最小架构评审仍以 **有界单 Job 混合 owner** 为方向，要求权威路线证书和失效规则、完整相关成员、同 tick 汇集候选、位置写前全批可读、保留现有 owner 权力、连续碰撞全批判定、位置和状态原子提交及独立 Post-Overlap 观察。路线认证与外部候选生命周期是发布阻塞项，可独立于本地提取审核。未发布候选，也未实现 FinalApproach 非合作邻居。

**最小下一步**：由评审确认是否只批准上述验证例外与独立本地提取提交。若要将例外覆盖更广输入，先要求固定的贴阈值或不同方向回放，继续严格 P 与同模式 RB。没有自动批准例外、提交、跨 owner Apply、Player 或 K1/K2。
