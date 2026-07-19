FarmTogether2.FarmhandSpeedMod 1.0.2 安装说明

支持版本
《Farm Together 2》Steam build 24184988。二进制指纹不匹配时只记录警告，不会停用整个插件。

前置环境
安装 BepInEx Unity IL2CPP Windows x64 6.0.0-be.755+3fab71a：
https://builds.bepinex.dev/projects/bepinex_be/755/BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.755%2B3fab71a.zip

官方 IL2CPP 安装文档：
https://docs.bepinex.dev/master/articles/user_guide/installation/unity_il2cpp.html

安装
1. 将发布包解压到《Farm Together 2》游戏根目录。
2. 确认插件文件位于：
   BepInEx/plugins/FarmTogether2.FarmhandSpeedMod/FarmTogether2.FarmhandSpeedMod.dll
3. 启动游戏。

默认按键
F9：开关农场工人加速。
]：提高倍率。
[：降低倍率。
倍率调整范围为 1.0 至 10.0。

主要设置
Enabled、BoostWorkRate、BoostWorkDuration、BoostMovement 和 CutIdleTime 默认开启。
BoostWorkDurationGlobal、BoostEnergy 和 BoostRange 默认关闭。
BoostWorkRate 提高工作 tick；CutIdleTime 缩短地块之间的空闲等待。
MaxWorkRange 默认是 18；正常模式上限为 36，保守模式上限为 18。
RespectAntiCheatCap 默认关闭。开启后会停用工作 tick 加速、空闲缩短、RVA 修改及工作频率限制绕过；移动、能量和范围按各自上限处理。BoostWorkDuration 仍生效；若手动开启 BoostWorkDurationGlobal，所有 usingVehicle=false 的共享 WorkDuration 调用仍会缩短。
BypassWorkThrottle 默认关闭。手动开启后会设置进程级 Player.SkipWorkThrottle，可能影响同一游戏进程中的其他玩家工作；只在插件启用且 RespectAntiCheatCap 关闭时生效。

RVA 设置
IdleTimeRva、IdleTimeAfterWorkRva 和 TeleportDistanceRva 默认留空。
RVA 与具体游戏 build 绑定，错误值可能导致游戏进程崩溃。
Hosted 编译不会验证 RVA 是否对应本机 GameAssembly.dll。

版本检查
插件会在任何 Harmony 或 RVA 修改前核对 GameAssembly.dll 和 global-metadata.dat 的 SHA-256。
指纹不匹配时日志会显示警告，但基于游戏 API 的功能仍会继续加载。

卸载
删除以下目录：
BepInEx/plugins/FarmTogether2.FarmhandSpeedMod

如需同时删除配置，再删除：
BepInEx/config/com.abmcar.farmtogether2.farmhandspeedmod.cfg

本插件与 Milkstone Studios、《Farm Together 2》或 BepInEx 项目没有关联，也未获得这些项目的认可。
