# PROJECTLEGION — M3-D2 Showcase B2 Visual Refinement Report

**状态：可提交最终视觉审批。** B2 使用现有三栏版式，新增默认开启的轨迹和第 180 步结论。尚未录制视频。

## 实现与数据

Trails 为 Canvas 外独立开关。每条 2 px 半透明折线从 tick 0 的原始起点开始，依次连到当前步为止的逐步 post-Overlap 圆心。蓝色为 A，橙色为 B。折线画在单位圆下方，没有未来点、平滑、额外轨迹点或中间子步重建。圆心、轨迹共用原世界到像素变换。X 范围 [1.118101, 9.881889] m，Z 范围 [5.86436844, 7.13563156] m，共享比例 51.71854 px/m，每单位半径 0.35 m。三组显示原 180 步、30 Hz 证据，继续采用 0.70 m 合计半径、2e-5 m 安全容差和双方各 2.50 m 的方向进展门槛。

终点增加独立结果摘要。Legacy 显示 UNSAFE 与 Progress achieved; continuous safety violated，Pure ORCA 显示 PASSAGE NOT REACHED 与 Separation safe; insufficient progress，协调组显示 SAFE PASSAGE 与 Both agents passed at tick 79。终点摘要只在第 180 步出现。中间继续按当前安全、历史违规、双方通行门槛显示状态，并保留首次违规与协调释放信息。原有控件保留，速度箭头仍默认关闭。

## 实际 Edge Canvas QA

从本地 HTML 生成六张 PNG，文件头均为精确 1920×1080。已检查全部六张。运行中切换 Trails 可改变同一 tick 的 Canvas 输出。生成器通过 Node 语法检查。

| 步 | 截图 | 观察 |
|---|---|---|
| 0 | [B2-tick-000.png](B2-tick-000.png) | 同一起点，无未来轨迹和结论。 |
| 36 | [B2-tick-036.png](B2-tick-036.png) | Legacy 红圈和 UNSAFE NOW，连续最小距显示 0.654 m。 |
| 61 | [B2-tick-061.png](B2-tick-061.png) | 协调仍激活，达到激活期间存档中的最大横向偏移，双方各约 0.636 m。 |
| 62 | [B2-tick-062.png](B2-tick-062.png) | Passing intent released，Legacy 显示历史违规。 |
| 79 | [B2-tick-079.png](B2-tick-079.png) | 协调组双方各 2.52 m，首次显示 SAFE PASSAGE。 |
| 180 | [B2-tick-180.png](B2-tick-180.png) | 终点结果可读，轨迹区分了 Legacy 违规后通过、Pure ORCA 直线趋近、协调组分侧通过。 |

未见意外裁切或文本重叠。Pure ORCA 的轨迹与原中心轴重合，视觉对比比协调组弱，符合存档中无侧向偏移的行为。轨迹仅为逐步圆心的连线，连续安全状态仍来自两个 Apply 阶段的离线验证值。B2 没有重测视频编码或录制时长。

## 文件与保全

修改 `render-s1-showcase.cjs`，重新生成 `S1-showcase.html`。新增 `B2-Visual-Refinement-Report.md` 和上列六张 PNG。所有文件均在 `.utmp/M3D2-Closure`，B1 图片及原报告保留。浏览器临时配置目录已清理。

正式分支仍为 feature/rts-gameplay，HEAD 为 0c9bf6a65995801de42c48662555a08b731b2861。三份正式未暂存文件与十二项归档证据的哈希均匹配原清单。Unity 查看器源码哈希仍为 80EB80B7D03A8FC1E193F9FDE2867E1A731A275203A52EA630E2ADF874F6EA11。没有运行 Unity 测试、构建 Player、录制视频、提交或推送。
