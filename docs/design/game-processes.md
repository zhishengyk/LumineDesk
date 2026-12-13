# 内置游戏进程名

[BuiltInGameProcesses](../../src/LumineDesk.Core/Configuration/BuiltInGameProcesses.cs) 收录 Lumine2 论文评测范围内的 35 款游戏、37 个进程名。按完整文件名匹配，忽略大小写。清单随程序更新，对已有设置同样生效。

- 只匹配承载游戏窗口的进程，排除启动器、崩溃报告程序和共享宿主。通过 tModLoader 运行的泰拉瑞亚模组使用 `dotnet.exe`，需从“其他窗口”手动选择。
- 清单只影响窗口分组和自动选择。内置提示词覆盖原神、赛博朋克 2077、漫威蜘蛛侠 2 和魔兽世界，其他游戏需另选或创建配置。
- 魔兽世界的中英文配置共用同一组进程名。无限服与正式服使用 `Wow.exe`，怀旧服也可通过 `WowClassic.exe` 匹配。战网启动器不参与匹配。自定义键位可在「提示词」里修改对应语言的游戏正文。

| 游戏 | 进程名 | 核对来源 |
|---|---|---|
| 赛博朋克 2077（含往日之影） | `Cyberpunk2077.exe` | 原版 `Lumine2/client/config.json` |
| 漫威蜘蛛侠 2 | `Spider-Man2.exe` | 原版 `Lumine2/client/config.json` |
| 原神 | `YuanShen.exe`、`GenshinImpact.exe` | 原版 `Lumine2/client/config.json` |
| 魔兽世界（含怀旧服） | `Wow.exe`、`WowClassic.exe` | [bnetlauncher 游戏数据库](https://github.com/dafzor/bnetlauncher/blob/master/bnetlauncher/Resources/gamesdb.ini) |
| 刺客信条：奥德赛 | `ACOdyssey.exe` | [Steam 启动配置](https://api.steamcmd.net/v1/info/812140) |
| 战神（2018） | `GoW.exe` | [Steam 启动配置](https://api.steamcmd.net/v1/info/1593500) |
| 巫师 3 | `witcher3.exe` | [Steam 启动配置](https://steamdb.info/app/499450/config/) |
| 最终幻想 VII 重制版 | `ff7remake_.exe` | [Steam 内容清单](https://steamdb.info/depot/1462041/) |
| 霍格沃茨之遗 | `HogwartsLegacy.exe` | [Steam 启动配置](https://api.steamcmd.net/v1/info/990080) |
| 女神异闻录 5 皇家版 | `P5R.exe` | [Steam 启动配置](https://api.steamcmd.net/v1/info/1687950) |
| 黑神话：悟空 | `b1-Win64-Shipping.exe` | [Steam 内容清单](https://steamdb.info/depot/2358721/) |
| 怪物猎人：世界（含冰原） | `MonsterHunterWorld.exe` | [Steam 启动配置](https://api.steamcmd.net/v1/info/582010) |
| 暗黑破坏神 IV | `Diablo IV.exe` | [Steam 启动配置](https://api.steamcmd.net/v1/info/2344520) |
| 泰拉瑞亚 | `Terraria.exe` | [Steam 启动配置](https://api.steamcmd.net/v1/info/105600) |
| 吸血鬼幸存者 | `VampireSurvivors.exe` | [Steam 启动配置](https://api.steamcmd.net/v1/info/1794680) |
| 无人深空 | `NMS.exe` | [Steam 启动配置](https://api.steamcmd.net/v1/info/275850) |
| 死亡搁浅 2 | `DS2.exe` | [Steam 启动配置](https://api.steamcmd.net/v1/info/3280350) |
| 极限竞速：地平线 5 | `ForzaHorizon5.exe` | [Steam 启动配置](https://api.steamcmd.net/v1/info/1551360) |
| 糖豆人 | `FallGuys_client_game.exe` | [Steam 内容清单](https://steamdb.info/depot/1097151/) |
| 火山的女儿 | `VolcanoPrincess.exe` | [Steam 内容清单](https://steamdb.info/depot/1669981/) |
| 看门狗 2 | `WatchDogs2.exe` | [Steam 启动配置](https://api.steamcmd.net/v1/info/447040) |
| Counter-Strike 2 | `cs2.exe` | [Steam 启动配置](https://api.steamcmd.net/v1/info/730) |
| 崩坏：星穹铁道 | `StarRail.exe` | [mihoyo-starter 安装路径说明](https://github.com/babalae/mihoyo-starter) |
| 鸣潮 | `Client-Win64-Shipping.exe` | [启动器路径校验工具说明](https://github.com/B1ngFeng/wuwa-launcher-path) |
| 明日方舟：终末地 | `Endfield.exe` | [Steam 启动配置](https://api.steamcmd.net/v1/info/4732690) |
| 绝区零 | `ZenlessZoneZero.exe` | [mihoyo-starter 安装路径说明](https://github.com/babalae/mihoyo-starter) |
| 王者荣耀世界 | `NGR-Win64-Shipping.exe` | [游戏进程定位说明](https://www.youxiabc.com/p/22167.html) |
| 无限暖暖 | `X6Game-Win64-Shipping.exe` | [Steam 内容更新清单](https://steamdb.info/patchnotes/19662426/) |
| 洛克王国：世界 | `NRC-Win64-Shipping.exe` | [应用程序信息](https://www.getquicker.net/Exe/17427/Info) |
| 龙之剑：觉醒 | `DSClient.exe` | [Steam 启动配置](https://api.steamcmd.net/v1/info/4570720) |
| 最终幻想 XVI | `ffxvi.exe` | [Steam 启动配置](https://api.steamcmd.net/v1/info/2515020) |
| 无主之地 3 | `Borderlands3.exe` | [Steam 启动配置](https://api.steamcmd.net/v1/info/397540) |
| 机械战警：暴戾都市 | `RoboCop-Win64-Shipping.exe` | [Steam 内容清单](https://steamdb.info/depot/1681431/) |
| 影之刃零 | `PBZ.exe` | [Steam 启动配置](https://api.steamcmd.net/v1/info/4115450) |
| 死亡搁浅（含导演剪辑版） | `ds.exe` | [Steam 启动配置](https://api.steamcmd.net/v1/info/1850570) |
