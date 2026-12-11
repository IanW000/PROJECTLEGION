# PROJECTLEGION — Phase 8.11 M3-D2 Closure

M3-D2 已获有限验收。零初速度、双 Cooperative 单位的 Direct S1 在启用实验性 Passing Intent 后，通过现有 ECS Movement Apply 安全通行。展示使用存档 ECS 轨迹离线回放，成片完成 B3 技术验收。归档不会启用生产 Gameplay。视频尚未发布。

## S1 证据与判定

整组使用 180 步、`1/30 s` 步长、每单位 1 m/s 速度上限、0.70 m 合计逻辑半径、`2e-5 m` 连续安全容差，双方各需达到 2.50 m 原方向进展。相同 Direct 目标和对称起点用于三个对照。连续距离由实际 Movement Apply 和随后 Overlap 两段独立计算。

| 组别 | 连续最小中心距 Movement / Overlap | 首次通行 A / B | 第 180 步进展 A / B | 判定 |
|---|---|---|---|---|
| Legacy ECS | 0.640599 / 0.640599 m | 81 / 81 | 5.800336 / 5.800334 m | 达到进展门槛，连续安全失败 |
| Pure ORCA ECS | 0.811652 / 0.811652 m | — / — | 1.094174 / 1.094174 m | 安全，未达到通行门槛 |
| Passing Intent + ORCA ECS | 0.962129 / 0.962236 m | 79 / 79 | 5.881889 / 5.881899 m | 安全通行 |

协调组 180/180 批接受，零回退、拒绝、Overlap 修正或 Solver 失败。Passing Intent 在第 1 步激活，第 62 步释放，无选侧反转。双人实验只调整 `PreferredVelocity`，实际速度仍从真实 Apply 历史取得。现有约束、整批校验与 Transform 写入口继续负责位置更新。连续安全与通行属于这组实验输入的运行证据。

反转创建顺序、交换稳定 UnitId 和重复运行的轨迹对照匹配。命令替换、成员变化、实体替换、目标取消、过期 epoch 覆盖了无部分 Apply。后续 Closure 验证了 150 步保持后在第 151 步释放、方向失配时第 17 步释放，以及取消后无陈旧协调或部分 Apply。这两种释放分支使用定向夹具输入，原 S1 通行仍使用原始参数。

| 运行 | 原始结果 | 保留的失败与限制 |
|---|---|---|
| [D2 PlayMode](evidence/d2/PlayMode.xml) | 44 通过，3 失败，0 跳过 | Legacy S1 连续安全失败，Pure S1 通行失败，C12 启动 Burst 链接器时中断。 |
| [C12 独立复跑](evidence/d2/PairRetry.xml) | 1 通过，0 失败，0 跳过 | 同一实验源码未复现中断。底层原因未确认，首轮结果保持原样。 |
| [D2 EditMode](evidence/d2/EditMode.xml) | 83 通过，2 失败，0 跳过 | 历史纯 ORCA `StaticStartAndCommandChange(1)` 和 `(3)` 保留原通行失败。 |
| [定向 Closure](evidence/closure/Closure.xml) | 4 通过，0 失败，0 跳过 | 生命周期及存档读取检查，独立于原 PlayMode 统计。 |

未验收生产接入、通用 Crowd Coordination、S3 锁定邻居通行、3–6 单位协调、F2/Retry、FinalApproach、Player 性能、规模化或发布效果。

## 归档位置与完整性

| 路径 | 内容 |
|---|---|
| `source/` | 实验 Runtime、D2 与 Closure 两版夹具、Editor 查看器的字节快照。C# 以 `.cs.txt` 放在 Unity 项目之外。 |
| `evidence/d2/` | 三份主轨迹、确定性/速度证据、测试 XML、源码清单、原始报告和迁移后的比较脚本。 |
| `evidence/closure/` | 4/4 XML、原始清单及 Closure 报告。 |
| `evidence/prior-m3c/` | 原 Pure ORCA 比较输入、结果和来源。 |
| `showcase/` | 已验收 [B2 HTML](showcase/S1-showcase.html)、生成及验证脚本、旧报告、[静态图](showcase/S1-contact-sheet.svg)和 [B3 元数据](showcase/B3-video-metadata.json)。 |
| `showcase/previews/` | Unity、B1、B2 和从 B3 成片解码的关键帧。 |
| `media/` | [验收成片](media/M3D2-S1-Evidence-Replay.mp4)，4,621,853 字节，SHA-256 `AD11D9430B86E691C72E8CF14665CBD8D33228DE062156F3C5B4668167537748`。 |

[SHA256SUMS](SHA256SUMS) 逐个列出归档文件。历史报告和来源清单保留原字节，里面的旧相对链接、机器路径及源文件名按历史含义解读。可用上表定位迁移后的文件。预览路径统一在 [showcase/previews](showcase/previews/)。

原始 `PlayMode.log`、`EditMode.log`、`PairRetry.log` 留在 `.utmp/M3D2-0c9bf6a/`。原始 `Closure.log`、`VisualQA-Editor.log` 和 `B3-encode.log` 留在 `.utmp/M3D2-Closure/`。日志包含本机身份或绝对路径、授权诊断或大量生成输出，原始日志未进入归档白名单。自动检查未发现所扫描的常见明文密钥形式，这项检查不构成公开审查。历史 XML 和清单也包含本机路径，原字节按本次归档授权保留，仓库具有更宽可见范围时需要复核。尚未验证独立受保护备份，原目录和原日志仍应保留。

## 恢复隔离 Unity 实验

1. 从干净提交 `0c9bf6a65995801de42c48662555a08b731b2861` 建立独立测试副本，使用 Unity `6000.0.66f2` 和该提交的 Packages 锁文件。依赖 Entities `1.4.8`、Burst `1.8.29`、Collections `2.6.8`、Mathematics `1.3.2`、Test Framework `1.6.0`，以及已有的 `ProjectLegion.Gameplay`、`ProjectLegion.OrcaPrototype` 和 Gameplay PlayMode 测试程序集。
2. 在隔离 Unity 项目中，把 `source/UnitMovementSystem.ExperimentalPair.cs.txt` 恢复到 `Assets/Gameplay/Commands/UnitMovementSystem.ExperimentalPair.cs`。按需选 D2 或 Closure 夹具快照恢复到 `Assets/Tests/PlayMode/Gameplay/RtsExperimentalOrcaPairTests.cs`。保留 HEAD 中这两个位置的既有 `.meta`。Runtime 快照在 D2 与 Closure 中相同。原来源清单所记 baseline 哈希使用 CRLF，比较 Git blob 时需区分换行表示。
3. 完整运行 Closure 四项时，另恢复 `source/M3D2S1ReplayWindow.cs.txt`、`source/M3D2S1ReplayWindow.cs.meta` 到隔离项目的 `Assets/Editor`，新建该目录时带上 `source/Editor.meta`。将 `LEGION_D2_ARCHIVE` 指向这里的 `evidence/d2`。D2 S1 需要将 `LEGION_S1_OUTPUT` 指向新建输出目录，避免写入原始轨迹位置。运行定向夹具，单列本次结果，保留历史 XML。Editor 窗口可用 Load CSV folder 选择这里的 `evidence/d2`。

## 重建 HTML 与视频

从仓库根目录运行。示例使用 Node 26、Edge 和 Blender 3.3.1 自带 FFmpeg，Blender 可执行路径按本机调整。使用全新的 Git 忽略输出目录。生成与编码写入复现目录，已验收 HTML、MP4 和对照 JSON 留在归档。

```powershell
$archive = 'docs/research/phase-8.11/m3-d2'
$scratch = '.utmp/M3D2-archive-rebuild'
New-Item -ItemType Directory -Path $scratch
node "$archive/showcase/render-s1-showcase.cjs" "$scratch/S1-showcase.html"
node "$archive/evidence/d2/compare.js" "$scratch/comparison.json"
node "$archive/showcase/render-contact-sheet.js" "$archive/evidence/d2" "$scratch/S1-contact-sheet.svg"
node "$archive/showcase/capture-b3.cjs" "$scratch" "$scratch/S1-showcase.html"
& 'D:/Blender/blender.exe' -b --factory-startup --python-exit-code 1 --python "$archive/showcase/encode-b3.py" -- "$scratch"
node "$archive/showcase/verify-b3.cjs" "$scratch" "$scratch/M3D2-S1-Evidence-Replay.mp4"
```

省略验证脚本的 MP4 参数可校验归档成片，仍需复现目录中的源帧。三栏共用存档边界和物理尺度，轨迹读取原始起点及逐步 Post-Overlap 位置。首 120 帧展示 tick 0，中段 720 帧以每个源步四帧回放，末 120 帧保持 tick 180。成片为 1920×1080、H.264、30 FPS 恒定、960 帧、32.000 秒。不同编码器版本可改变文件字节，原片 SHA-256 仅用于验收成片的身份核对。C2 验证了 HTML、轨迹对照和静态图的重建，没有重新编码或运行 Unity。
