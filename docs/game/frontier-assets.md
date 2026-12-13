# Frontier Outpost 资源清单

2026-12-12，Unity 6000.0.66f2，URP 17.0.4。路径相对 PROJECTLEGION/Assets。数字为本地文件数，FBX 内嵌资源另计。

| 包与实际目录 | FBX / Prefab | 纹理 / 独立材质 / Shader | 场景与说明 | 接入情况 |
|---|---:|---|---|---|
| Free Low Poly Desert Pack/ | 18 / 18 | 2 PNG / 5 / 3 | Desert，Documentation - free sample.pdf | Flat 和 Mixed 两组地面、岩石与植物。部分使用自定义顶点色，岩石另配 URP Lit |
| Sci-Fi RTS pack/ | 18 / 18 | 6 PNG / 0 / 0 | Demo | 模型导入材质为 URP Lit。使用刚性无人机和基地建筑 |
| FreeLowpolyScifiObjects/ | 106 / 101 | 1 PSD / 5 / 0 | DemoScene | 独立材质包含内置管线引用。选用箱、管网格并替换材质 |
| ithappy/Military_Free/ | 51 / 51 | 37 PNG / 4 / 0 | 3 个 Demonstration，Render_Pipeline_Instructions_Unity_6.txt | ithappy。车辆、塔、帐篷及独立部件。含 URP 和内置引用，未执行三个管线转换包 |
| Same Gev Dudios/Sci-Fi Robots Bundle/ | 4 / 4 | 12 PNG / 12 / 0 | Demo，ReadMe.txt，1.3.0 | Catherine、Engie、Paperman、Robert 均为带骨骼的 SkinnedMeshRenderer，包含 URP 与内置材质，暂缓 |

前三包未从目录确认发行商。五包未见独立动画、控制器、音频、VFX Graph、运行时或编辑器 C# 文件，场景和预制体未检出 ParticleSystem 或 AudioSource。不能据此排除 FBX 内嵌片段。未发现单独许可文件。未逐一运行供应商演示场景，兼容性结论限于已检查的引用和实测组合。项目已有 Post Processing 3.5.4 和相应宏，新场景使用 URP Volume。

## 实际引用

- Sci-Fi RTS pack/Models/Beacon_Drone.fbx → Game/Units/Prefabs/BeaconDrone.prefab。两个材质槽使用 Squad、Signals。根实体额外烘焙选择边界。
- 同目录 Eco_hub.fbx、Barracks.fbx、Power_plant.fbx、SatelliteDish.fbx → 总部、兵营、供电站和天线。Gradient Pallete.png → Alloy。Landscape_rock_001.fbx 与 Landscape_rock_003.fbx → 岩柱与远景。
- Free Low Poly Desert Pack/FBX Files/Flat Colors/Flat_Rock_01.fbx → 岩群和碎石。
- FreeLowpolyScifiObjects/Art/Models/box_001.fbx、pipe.fbx → 货物和管线。
- 道路、地表和标线使用 Unity Plane。Game/Art/Materials、Game/Settings 和 Game/Scenes 为项目自有内容。进入场景不依赖供应商示例脚本。

## 公开仓库恢复

GitHub 仓库公开。保留五包目录、原始 meta 和 GUID，避免影响模型、纹理与演示场景的引用。未确认原始文件再分发许可，禁止将供应商目录、根 meta 或转换包放入公开源代码提交。提交前逐项检查暂存清单，避免批量添加。

具备授权的协作者通过 Unity Package Manager 的 My Assets 在本地恢复相同版本，保留默认路径。前三包为本场景直接依赖，其余两包可稍后恢复。核对 Game 场景、材质、单位 Prefab 的 GUID 引用，重新烘焙 BattlefieldUnits，确认 12 个单位可见、可点选、可绕行。若版本改变导致 GUID 不匹配，只在自有包装层重绑。发布前单独核对各包授权及第三方条款。

## 本地恢复版本

以下信息来自已导入资源的 AssetOrigin 元数据和目录。发行商未明确的条目请用产品 ID 核对。

| Asset Store 名称 | 产品 ID | 版本 | 发行商目录 | Assets 下路径 |
|---|---|---|---|---|
| Free Low Poly Desert Pack | 106709 | 1.0 | 未注明 | Free Low Poly Desert Pack |
| Low Poly Sci-Fi RTS pack | 359910 | 1.0 | 未注明 | Sci-Fi RTS pack |
| Free Lowpoly Scifi Objects | 339074 | 1.0 | 未注明 | FreeLowpolyScifiObjects |
| Military FREE - Low Poly 3D Models Pack | 260358 | 2.2 | ithappy | ithappy/Military_Free |
| 3D Character Sci-Fi Robots Bundle | 227142 | 1.3.0 | Same Gev Dudios | Same Gev Dudios/Sci-Fi Robots Bundle |

全新克隆没有这些文件。使用 Unity 6000.0.66f2 打开 PROJECTLEGION，等待 manifest 依赖解析，再从有授权的账号导入前三项。保留供应商原始 meta，避免导入演示项目设置。未恢复时 FrontierOutpost.unity 会缺少环境与建筑网格，Alloy.mat 会缺少纹理，BeaconDrone.prefab 的 Mesh 引用会失效，BattlefieldUnits.unity 可能无法烘焙。商店不一定仍提供这些确切版本，路径相同也无法保证 GUID 和 FBX 子资源 fileID 一致。恢复后请逐项检查引用并运行场景测试。未做空白克隆恢复验证。

## V0.2 Kestrel Basin

沿用上述模型和贴图。高地使用原场景的 Power_plant、Landscape_rock_001 和 Flat_Rock_01，未引入新包。Command Surface 在 Play Mode 的 Awake 阶段构造游戏自有网格，替换编辑时的平面，渲染和 MeshCollider 共用该网格。Walkable 旧碰撞盒保持停用。材质来自 Game/Art/Materials 下的 Sand、Dust、Ochre 和 Basalt。坡道路标由原场景的 Lane stripe 改放至坡面。
