# PROJECTLEGION — M3-D2 Showcase B3 Recording & Video QA Report

**状态：MP4 已生成并通过本地技术 QA，可提交用户审阅和发布审批。** [成片](M3D2-S1-Evidence-Replay.mp4)为隔离双人 Direct S1 的存档回放，未发布。

## 导出方式

使用 Node 26.13.1 驱动现有 Edge，通过 DevTools 对已批准的 B2 离线 Canvas 逐步调用原跳转函数，导出 tick 0 至 180 共 181 个 1920×1080 PNG。轨迹开启、速度箭头关闭，录制仅取 Canvas，保留 Replayed ECS test evidence。原 HTML、坐标、尺度、半径、结果和归档数据均沿用。未在 PATH 找到独立 FFmpeg / ffprobe，使用本机 Blender 3.3.1 自带的 FFmpeg 编码，无新软件包。Blender 启动时记录 TBBmalloc 兼容提示，编码继续完成并正常退出。

输出帧编号从 0 开始。0–119 展示 tick 0。120–839 用 floor((frame − 120) / 4) 映射到源区间的起始整数状态 0–179，各四帧。840–959 定格 tick 180。每个源间隔直接复用同一张 PNG，没有插值。总计 120 + 720 + 120 帧。

## 成片验证

直接读取 MP4 AVC 描述和样本表，确认 H.264 High Profile Level 4.0（avc1.640028），1920×1080，30 FPS 恒定，960 帧，32.000 秒，4,621,853 字节。Edge WebCodecs 软件解码输出 I420（8-bit YUV 4:2:0），960 帧均成功解码，逐帧亮度采样未发现黑屏或空帧。Edge HTML video 另成功开始播放，测得约一秒实际进度并报告同一尺寸及总时长。没有音轨。MP4 SHA-256 为 AD11D9430B86E691C72E8CF14665CBD8D33228DE062156F3C5B4668167537748。

| 编码画面 | 零基帧 | 时间 |
|---|---:|---:|
| [tick 0 同步起点](B3-video-frame-000.png) | 0 | 0.000 s |
| [tick 36 Legacy 首次违规](B3-video-frame-264.png) | 264 | 8.800 s |
| [tick 62 Passing Intent 释放](B3-video-frame-368.png) | 368 | 12.267 s |
| [tick 79 协调组双方安全通行](B3-video-frame-436.png) | 436 | 14.533 s |
| [tick 180 终点开始](B3-video-frame-840.png) | 840 | 28.000 s |
| [tick 180 最后一帧](B3-video-frame-959.png) | 959 | 31.967 s |

四个事件边界同时核对了前一视频帧的源步数，分别为 35、61、78、179。六张解码预览都与 B2 已批准的 Canvas PNG 比较，全画面 8-bit RGB 平均绝对误差为 0.914–1.077，属于这次有损编码与颜色转换的可见差异范围。人工看图确认蓝橙单位与状态字可读，未见裁切、拉伸、窗口 chrome、浏览器控件、指针或额外叠加。画面定位和证据归属标签一致。未验证发布平台转码表现。

## 隔离与文件

所有新增文件位于 .utmp/M3D2-Closure：

- capture-b3.cjs、encode-b3.py、verify-b3.cjs。
- B3-source/tick-000.png 至 tick-180.png，共 181 张供复现。
- M3D2-S1-Evidence-Replay.mp4、B3-encode.log、B3-video-metadata.json。
- 表中六张 B3-video-frame PNG 和 B3-Recording-QA-Report.md。

正式 feature/rts-gameplay 仍在 0c9bf6a65995801de42c48662555a08b731b2861，三份未暂存文件及清单内十二项原证据哈希全部匹配。B1/B2 文件、三份 CSV、Unity 查看器及原日志保留。未运行 ECS 测试、构建 Player、提交、推送或发布。
