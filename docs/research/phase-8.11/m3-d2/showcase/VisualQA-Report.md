# PROJECTLEGION — M3-D2 Showcase Visual QA Report

## 隔离与证据

正式分支为 `feature/rts-gameplay`，HEAD 为 `0c9bf6a65995801de42c48662555a08b731b2861`。状态仍只有三项未暂存修改：`PHASE-8.9-HANDOFF.md`、`UnitMovementSystem.cs`、`RtsExperimentalOrcaGroupTests.cs`。三项哈希与既有清单一致，清单中的十二份原 D2 证据也全部匹配。可见 Editor 使用 `.utmp/M3D2-Closure/PROJECTLEGION`，Unity 版本 6000.0.66f2。本次启动的隔离 Editor 保留在回放终点。没有进入 Play Mode 或运行新的 Gameplay 测试。

既有 Closure XML 报告 4/4。历史首轮 44 通过、3 失败、0 跳过，Legacy 的连续安全失败与 Pure ORCA 的通行失败均为原断言负对照。C12 首轮在 Burst 启动链接器时中断，同一源码独立复跑 1/1，底层原因未确认。这些存档保持原样。

## 回放实现核对

实际打开 Tools → Research → M3-D2 S1 Evidence Replay，窗口加载三份存档 CSV 并渲染全部三个场景。三个面板同用一个 30 Hz 源步数、固定顶视原点和比例。圆心使用实际 post-Overlap 端点，tick 0 使用起点，每个圆为原场景的 0.35 m 逻辑半径。状态取当前步 Movement、Overlap 两段连续最小距离中的较小值，阈值为 0.69998 m。首次违规记录随后保持可见。原始首选速度、协调后首选速度和 ORCA 输出各用已存档的字段，只在适用组绘制。箭头锚定 pre-Apply 位置。窗口标注 Replayed ECS test evidence。

既有批处理日志与 Closure.xml 记录编译后的存档读取检查，本轮可见 Editor 实际完成窗口加载。实际点击 Play ¼× 后观察到 11、92、157、180；终点按钮回到 Play ¼×。24 秒为按 180 步 / 7.5 步每秒计算的播放长度，本轮未做录制计时测量。

## 实际 Unity 截图

| 步 | 截图 | 核对 |
|---|---|---|
| 0 | [起点](VisualQA-tick-000.png) | 三组位置和半径一致，两单位均完整可见。门槛行可见。 |
| 36 | [Legacy 违规](VisualQA-tick-036.png) | 红圈和 UNSAFE NOW 可见，当步连续最小距 0.654 m；另外两组仍安全，协调处于激活状态。 |
| 62 | [协调释放](VisualQA-tick-062.png) | Passing released，双方进展显示 1.95 m；Legacy 继续显示 Unsafe at 36。 |
| 79 | [通行达标](VisualQA-tick-079.png) | 协调组 Passage reached，双方 2.52 m；Pure 约 0.85 m，Legacy 当步约 2.43 m。 |
| 180 | [终点](VisualQA-tick-180.png) | Legacy 5.80 m 且违规记录保留，Pure 1.09 m，协调组双方 5.88 m 且通行成功。 |

五张截图均来自实际浮动窗口，原尺寸 762×698。该尺寸下六个单位圆始终完整可见，HUD 各行无碰叠，三组与空间比例易于对照。红色状态字、灰色方向箭头和细状态字在缩小预览时比圆轮廓更弱。速度同向时箭头会自然叠在一起，录制时可用 Velocity arrows 开关做简洁版。Tick min 指当步分段最小值，Legacy 的 Unsafe at 36 才是保留的累计违规信息。尚未验证原生 1920×1080 录制布局，也未制作视频。最终版式等待用户 Review。

## 建议录制顺序

- 0–4 秒，Reset 后停在 tick 0。保留回放标题，展示相同起点、0.70 m 合计半径与双方 2.50 m 通行门槛。
- 4–28 秒，点 Play ¼×。约 8.8 秒显示 tick 36 的 Legacy 违规，12.3 秒显示 tick 62 的协调释放，14.5 秒显示 tick 79 的安全通行。
- 28–32 秒，保持 tick 180，呈现三行结论：Legacy — Progress, unsafe；Pure ORCA — Safe, stalled；Passing Intent + ORCA — Safe passage。录制框应包含整个回放面板并确认 1080p 输出中的状态字和箭头图例。

## 文件清单

新增于 `.utmp/M3D2-Closure`：`VisualQA-Report.md`、`VisualQA-Editor.log`、`VisualQA-tick-000.png`、`VisualQA-tick-036.png`、`VisualQA-tick-062.png`、`VisualQA-tick-079.png`、`VisualQA-tick-180.png`。Unity 启动产生的本地缓存与窗口布局在隔离项目内。回放工具源码保持原样，SHA-256 为 `80EB80B7D03A8FC1E193F9FDE2867E1A731A275203A52EA630E2ADF874F6EA11`。没有生产改动、提交、推送、Player 构建或 K1/K2。
