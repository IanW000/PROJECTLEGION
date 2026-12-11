# PROJECTLEGION — M3-D2 Evidence Closure & S1 Showcase Readiness Report

## 决定与隔离

建议关闭本轮指定的隔离证据缺口。核心 S1 行为延续已批准的证据范围，限两个 Cooperative 单位、Direct 移动与受控输入。本轮新增生命周期验证 4/4 通过，并交付 Unity Editor 回放工具和静态对照图。更广泛的 Gameplay 集成和实时展示仍未验证。

正式分支 feature/rts-gameplay，HEAD 0c9bf6a65995801de42c48662555a08b731b2861，相对本地远端跟踪引用领先 14 个提交。正式工作区仅有原来的三个未暂存修改。PHASE-8.9-HANDOFF.md、UnitMovementSystem.cs 和 RtsExperimentalOrcaGroupTests.cs 的 SHA-256 均与前轮一致。新副本从原 D2 隔离项目复制。Experiment Pair 实现哈希仍为 605D0C8EFC099B5F76B63E593A8273777524002ADA8FBE0EE8FDD47C9F20FB5D。原 D2 XML、CSV、日志和源码清单原处保留。K1/B9 原产物未动。详见 [证据哈希](evidence.json)。

## 失败分类

原 [PlayMode XML](../M3D2-0c9bf6a/PlayMode.xml) 为 44 通过、3 失败、0 跳过。

| 原记录 | 分类 |
|---|---|
| ExperimentalOrcaPairD2S1("legacy") | 保留的负对照。Movement continuous separation 首先失败，0.640599249 m 低于 0.69998 m。该安全判定沿用原 S1 口径。 |
| ExperimentalOrcaPairD2S1("pure") | 保留的负对照。A direction progress at 180 首先失败，1.09417391 m 低于 2.5 m。 |
| ExperimentalOrcaPairC12RealCollisionCourse | Unity 将 Burst.Compiler.IL.Aot.AotLinkerException 记为未处理错误日志。启动 burst-lld-19-hostwin 时的异常栈经过 System.Diagnostics.Process.CreatePipe / StartWithCreateProcess。同一实验源码独立重跑 1/1 通过。证据支持工具链中断分类，具体系统原因未确认，也未复现源码或程序集缺陷。 |

常规定向回归首轮 35/36，剩余 1 项独立复跑通过。新增 D2 首轮 9 通过、2 项原标准下的负对照失败。EditMode 83/85，历史纯 ORCA S1/S3 通行失败保留。以上各次运行保持独立统计。 [原 Unity 日志](../M3D2-0c9bf6a/PlayMode.log) · [C12 重跑](../M3D2-0c9bf6a/PairRetry.xml)。

## 生命周期闭环

[定向结果](Closure.xml) 为 4/4，覆盖以下三项行为和一项回放数据解析。

- 150 步上限。隔离双人直线场景加大两个初始单位的沿轴距离并延长目标，仍保持零初速、30 Hz 和 0.70 m 间距基准。第 151 步返回 Expired，说明完成了 150 步有侧向意图的窗口。随后多步使用未调整的目标首选速度，实测连续最小距离 4.631916919 m。
- 方向失配。隔离场景将目标沿同一轴设置得更近，让实际横向推进自然改变到目标的首选方向。未替换目标或注入 Transform。第 17 步返回 AlignmentLost，并恢复正常首选速度，实测连续最小距离 1.797363125 m。
- 取消。启用协调后关闭一个 MoveTarget，再恢复。连续四步观察到 AbortedOwner、CoordinationRejected、StaleObservation、MissingHistory。选侧为零、未调用 Solver 产生新结果，Movement 后和 Overlap 后的双方位置均未变化。
- 原 D2 还覆盖命令替换、加入第三成员、销毁并替换实体及注入过期 epoch，均确认无部分 Apply。正常 Crossed 释放和方向、超时两个释放分支均有运行证据。生命周期专用输入不属于原 S1 的通行验收。

## 原 S1 重核和数据口径

原 S1 为 180 步、30 Hz、0.70 m 合计半径、2e-5 m 容差，双方 2.5 m 原方向投影。各连续最小距离分别来自实际 Movement 和后续 Overlap 段。

| 组 | Movement / Overlap 最小距离 m | 首次达标 A/B | 180 步进展 A/B m | 结论 |
|---|---|---|---|---|
| Legacy | 0.640599249 / 0.640599249 | 81/81 | 5.800336 / 5.800334 | 有进展，安全失败 |
| Pure ORCA | 0.811652184 / 0.811652184 | —/— | 1.094174 / 1.094174 | 安全，通行失败 |
| Coordinated ORCA | 0.962129205 / 0.962236085 | 79/79 | 5.881889 / 5.881899 | 安全且通行 |

协调 180 步全部接受，回退、Overlap 修正、Solver 失败均为零。第 1 步激活，第 62 步释放，选侧无反转。实际输入速度沿用 Apply 历史，首步取零种子。raw 由目标产生，adjusted 包含侧向意图，resolved 来自 Solver。CSV 分别存有候选、实际 Apply、Overlap 修正和最终端点。两次 Apply 的安全独立测量，现有约束、epoch 与整批写入路径沿用。Direct S1 无导航几何裁剪事件，候选和实写差异可由 float 端点写入复现。

## 回放与录制

[静态对照图](S1-contact-sheet.svg) 是从存档真实坐标渲染的第 36、79、180 步画面。Unity 回放为隔离项目的 Tools > Research > M3-D2 S1 Evidence Replay。它读取原三份 CSV，共享顶视坐标、比例、时钟和 0.35 m 每单位圆形半径，支持暂停、跳步和 1/4 速。位置取 post-Overlap 端点，速度箭头锚定同 tick 的 pre-Apply 坐标。安全指示取两段连续最小距离中的较小值。在整个回放中保留已发生过的违规标记。

CSV 提供 raw preferred、ORCA resolved、协调组 adjusted、Passing 状态和进展。Legacy 没有 ORCA resolved，纯 ORCA 没有单独的协调箭头，均省略。没有相机、网格或渲染帧存档，所以画面只重建顶视数据，不推断 Unity 生产渲染。回放数据加载与关键标记通过批处理测试，本轮未在可见 Editor 检查布局或录制视频。

建议录制 32 秒：

1. 0–4 秒，停在 tick 0，显示同一初始输入和两项验收线。
2. 4–28 秒，以 1/4 速同步播放 180 步。约 9 秒出现 Legacy 首次侵入，约 12 秒释放 PassingIntent，约 15 秒协调组双方达到 2.5 m。
3. 28–32 秒，停在 tick 180，让三个简短判定及进展留在屏幕上。开头与结尾注明 Replayed ECS test evidence。

建议最小后续步骤为在隔离项目中做一次可见窗口检查，随后录制上述同步回放。原型无需启动实时 RTS 场景。无需扩大协调范围或开启 Gameplay 配置。

## 文件清单

- 修改隔离副本 PROJECTLEGION/Assets/Tests/PlayMode/Gameplay/RtsExperimentalOrcaPairTests.cs，新增四个定向测试实例。
- 新增隔离 Editor 工具 PROJECTLEGION/Assets/Editor/M3D2S1ReplayWindow.cs 及该目录和脚本的 Unity meta。
- 新增 Closure.xml、Closure.log、evidence.json、Report.md、render-contact-sheet.js 和 S1-contact-sheet.svg。隔离复制项目和 Unity 生成缓存均在本目录。
- 未改生产 Movement、Navigation、F2、Arrival、Solver、场景或 Prefab。没有提交、推送、Player 构建、K1/K2 或 Gameplay 默认启用。
