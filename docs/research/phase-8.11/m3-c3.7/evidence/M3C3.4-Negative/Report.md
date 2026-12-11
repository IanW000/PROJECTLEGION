# PROJECTLEGION — Phase 8.11 M3-C3.4 FinalApproach Negative-path Contract Closure Report

## 仓库与历史数值

`feature/rts-gameplay`，HEAD `0c9bf6a65995801de42c48662555a08b731b2861`，领先远端跟踪分支 14、落后 0。任务开始和结束暂存区为空。仅 `PROJECTLEGION/Assets/Gameplay/Commands/UnitMovementSystem.cs` 与 `PROJECTLEGION/Assets/Tests/PlayMode/Gameplay/RtsExperimentalOrcaGroupTests.cs` 改动（包含 C3.2/C3.3 仍未提交的原型），无 `.meta`、配置或其他生产系统改动。K1 原始/Player 17+5 项及 B9 Player 4 项 SHA-256 全部匹配。保留原 XML、S1/S3 限制和历史诊断。

**进入本轮时的历史分类为 Historical Numerical Divergence — Not Reproduced; Root Cause Undetermined。** C3.2 原版首条 FinalApproach Quaternion Y bits 为 1060439284，C3.3 原版重放和提取版均为 1060439283。C3.3 原版在同配置重复可复现。旧 XML 没有首次进入 FinalApproach 前的原始旋转及转向中间量，不能把历史 1 ULP 归因于算法提取。本轮不调旋转、约束或比较容差。

## 分支与诊断清单

| 分支 | 生产入口与实际效果 | 候选/失效 |
|---|---|---|
| 无/禁用 MoveTarget、销毁实体 | 不进入启用 target 查询或当前 chunk，不写 Transform、Arrival 或路线。 | 被查询排除的单位不生成新记录；OnStopRunning 推进诊断历元，旧字节不能再作当前候选。 |
| TrySteer 失败 | Nav 不可移动、目标不匹配或 Recovery Hold 等直接 continue。 | 当前历元的已跟踪实体记录 NotEligible；不沿用旧值。 |
| 当前等待、Hold | 当前等待可在 Avoidance 前 continue；Hold 只有目标净空和 TryNavigationStep 成功才进入 Steer。 | 真正停止无提交端点，记录 Waiting/Held。已判定非有限输入时保留 Invalid，避免归类合法零步。 |
| 非有限位置/Steering | 先有真实 A* 路线与 FinalApproach，再由受控注入改变位姿或 Steering，只运行现有 Movement。上游 CalculateAvoidance 出 Hold，实际未写位姿；无穷位置原样保留，试验清理后恢复。 | 负例基线的诊断称 Held；本轮 Invalid 且无 EndpointAvailable，不将未移动当安全。未生成通过有效路径的非有限位移，未宣称覆盖该分支。 |
| 受限 Steer/直达 | 先目标距夹紧，再 LimitUnitDisplacement、约束线段裁剪或条件替代步。 | 记录裁剪前请求步和裁剪后 float 端点，在权威写入前进行；可见静态是否合法与替代步标志。 |
| 合法零步 | 直达路径可写原位置，Steer 零步可能直接返回 Held。 | Stationary 只代表该分支实际提交的有限静止端点；与 Held 区分。 |
| 完成 | 在直达分支按原顺序写位置、更新 Arrival、清空 Avoidance、禁用 MoveTarget。路线由 Navigation 后续释放。 | Completed 是该步终止结果；无后续继续移动候选。 |
| 真实换令 | 原命令状态提前更新，普通 FinalApproach 不再可用时不发布候选。 | C3.3 末段真实换令用例维护当前 epoch；后续版本在已有生产路由用例核验。 |
| 明显错误路线证据 | 受控将 target/slot version 置 0 或 owner 清空，跳过上游修复，Legacy 按已有约束仍写位移。 | StaleRoute 且无诊断候选；诊断不阻止 Legacy。 |
| 非零错误路线版本 | 真实挂接之后受控将 SlotVersion 加 1，通过独立 OwnsRoute 证实不匹配。 | 局部 NavState 非零/owner 检查仍可通过；诊断可见端点仅是 Legacy 计算的值，不能认证 route pool。未复制池或增加同步。 |
| 身份变化 | 真实用例和既有回归覆盖当前 UnitId 不匹配与替换实体。 | 跟踪印记不匹配阻断，不能重用此前候选。 |

`Verified-Baseline.xml` 是本轮改动诊断之前运行的 8/8 负例。更早 `Negative-Baseline.xml` 中 NaN 结构体用 C# 默认相等比较失败（6/7），改用 Steering 原始位模式与其余字段逐项比对；没有改变对 Transform 最终输出的位比较。

## 写前证据与调度

FinalApproach 的候选计算保留现有请求、动态裁剪、静态裁剪和可选替代步顺序。`MoveUnitsJob` 在这一阶段之后、Transform 和完成状态写入之前记录请求位移、候选端点、静态线段判定及替代步证据。同一 Job 提交后另记实际端点；完整组的测试独立在 Apply 后／Overlap 前采样。受控直接调用 Movement 的负例在依赖完成后直接读取 ECS，并明确标记 Overlap 未运行。场景内其他测试继续独立观察 Overlap。

能证明的是 **同一个 Legacy Job 内可见** 和 **测试事后可读写前诊断**。没有别的 Job 在 Apply 前消费，未发布跨 owner 候选。唯一 Transform 写者、既有 Job/快照依赖无改动，没有每 tick 主线程同步、新 Job 或 Native 容器。Editor 诊断仍只在隔离 World 单一实体显式启用，附带 ECS 组件存储；运行端正式配置不包含相关诊断字段。未做 Player 性能推断。

## 状态与路线边界

- 原版 8 条受控负例与诊断修改后 8 条同条件 Apply XZ 逐位相同。无命令、Arrival 或路线写入差异。基线和修改后不同进程的负例进入 Movement 时已有旋转位模式差异（两个无写入负例也保留各自不同的输入旋转），所以这些未对齐四元数的墙裁剪输出不能用来证明新旋转差异来自诊断。第一轮完整对照 576 条逐位一致；第二轮非旋转字段仍一致，但旋转差异再次出现，见下节。两轮诊断 ON/OFF 各自一致。
- 无目标时诊断样本原曾停留在 epoch 18 且当前也为 18；现在样本仍为 18，但当前诊断 epoch 19，不能再被消费。明显错误版本保持 StaleRoute，真实换令与完成失效由生产流程与回归覆盖。一帧内未插入人工 owner 竞争。
- 合法动态零步请求约 +0.1666667 m，静态合法，实际限制到 0。旧 Hold 分支无端点。墙裁剪前请求 (0,1) m 穿入禁止行，生产限步后 (0,0.4960938) m，合法，Apply Z bits 1082114048 与候选完全一致。该受控墙场景拥有真实挂接路线，只在 Navigation 已切换后改变 Steering 来驱动现有墙裁剪；它不是自然命令生命周期里的路径规划输出。
- 路线池版本非零错误的负例证明不能将局部诊断作当前 route authority。未实测有效状态生产出非有限位移、运行时网格不可用、主动换代 Spawn 或发布后跨 Job 验证；现有旧记录不因此扩大认可范围。

## 最终测试与新旋转发现

- `Final-PlayMode.xml` 为 92/93。贴墙一格内最靠近 4 的浮点起点原计划验证静态零步，生产选择了替代步，原 Stationary 断言保留在失败 XML。
- `Boundary-PlayMode.xml` 为 93/93，复验实际静态替代分支。请求 (0,1) m 被替为 (1,0) m，UsedAlternativeStep=true，候选与独立 Apply bits 同为 int2(1084577110,1082130431)，后者的 Z 实际小于 4（文本显示时四舍五入）。未得到该墙边摆位的合法静态零步；合法动态零步有单独证据。未运行这些受控负例的 Overlap。
- `Solver.xml` 24/24，含 PrimitiveBurstJobMatchesReferenceAndActuallyRunsNative。PlayMode 含原版对照、C1/C2 系列、导航/Arrival/Legacy 和本轮负例。其余归档未覆盖。所有生成证据写入隔离目录。

**最终化阻断。** 第一轮 `Final-PlayMode.xml` 的运行与 C3.3 原版 576 条记录逐位一致。第二轮 `Boundary-PlayMode.xml` 只改测试摆位断言和用例名称，生产源码相同；四次原版配对各 144 条中均有 142 条旋转相关字段差异，去除输入/输出 Quaternion 后各 144 条完全相同。首个可见差异在第 3 个实际移动步，仍为 Following。输入姿态 bits (0,1053835211,0,1063902749)、Apply XZ bits (1080426496,1080033280)、目标相对向量和实际位移均一致，输出 Quaternion Y 原版 1058437401、此次 1058437402。后续首条 FinalApproach Y 再次为 1060439284，重现历史数值而非证明复现历史原因。此次同一运行的诊断启用／关闭轨迹仍完全一致，写前/Apply 的 96 个端点仍逐位相同。同一生产源码不同运行给出两种序列，不能归因到候选提取、诊断开关或 Burst 优化，也不能全面宣称 bitwise 行为等价。未修改旋转数学或放宽阈值。

## 十项决定

1. 非有限位姿/Steering、旧记录、明显路线标记、实际墙裁剪和替代步已覆盖。非有限有效求解输出、静态零步和网格不可用仍未关闭。
2. 本轮两个非有限输入诊断为 Invalid，无可用端点，无 Legacy 写入；无限位姿仍需要外部修复。
3. 换令、epoch、零版本或显然错误 owner 可拒绝诊断。非零但实际无效版本仍不能独立认证。
4. 实际生产静态与动态约束在候选读取之前应用。
5. 所测可用候选与 Apply XZ 逐位相同。
6. 已测 Arrival、MoveTarget 和其他非旋转轨迹相同；旋转的跨运行结果有差异。
7. 历史末段数值再次出现，首个可见分歧提前到 Following 第 3 步；触发原因仍未确定。
8. 暂不建议最终化提交。保留两个未暂存文件及全部失败资料。
9. 跨 owner 仍缺权威路线池证书、同历元生命周期以及写入前 Job 间可见性与完整批次校验。
10. 只建议独立只读 Candidate Publication 设计，优先界定证书及调度；不要批准实现或 FinalApproach 参与，直到旋转复现条件与候选 provenance 完成审查。

最终 `git diff --check` 通过。无提交、推送、Player 构建或千单位运行。
