# FarmTogether2.FarmhandSpeedMod

FarmTogether2.FarmhandSpeedMod 是《Farm Together 2》的 BepInEx IL2CPP 插件，用于调整农场工人的工作、移动、能量、范围和空闲间隔。当前版本为 1.0.2，支持的 Steam build 为 `24184988`。

## 环境要求

- 《Farm Together 2》Steam build `24184988`
- [BepInEx Unity IL2CPP Windows x64 6.0.0-be.755+3fab71a](https://builds.bepinex.dev/projects/bepinex_be/755/BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.755%2B3fab71a.zip)

BepInEx 的 IL2CPP 安装步骤见[官方文档](https://docs.bepinex.dev/master/articles/user_guide/installation/unity_il2cpp.html)。先将 BepInEx 解压到游戏根目录，再启动一次游戏，让 BepInEx 生成所需目录和配置。

## 安装

将发布包解压到游戏根目录。插件 DLL 的最终路径应为：

```text
BepInEx/plugins/FarmTogether2.FarmhandSpeedMod/FarmTogether2.FarmhandSpeedMod.dll
```

启动游戏后，插件配置位于：

```text
BepInEx/config/com.abmcar.farmtogether2.farmhandspeedmod.cfg
```

卸载时删除插件目录。配置文件可按需保留或一并删除。

## 游戏内按键

| 按键 | 默认作用 |
|---|---|
| `F9` | 开关农场工人加速 |
| `]` | 按 `0.5` 提高倍率 |
| `[` | 按 `0.5` 降低倍率 |

倍率默认是 `4.0`，游戏内调整范围是 `1.0` 至 `10.0`。按键、步长和初始倍率都可在配置文件中修改。

| 设置 | 默认值 |
|---|---|
| `ToggleKey` | `F9` |
| `SpeedUpKey` | `RightBracket` |
| `SpeedDownKey` | `LeftBracket` |
| `MultiplierStep` | `0.5` |

## 配置说明

### 常用设置

| 设置 | 默认值 | 作用 |
|---|---:|---|
| `Enabled` | `true` | 总开关 |
| `ShowTogglePopup` | `true` | 使用热键时显示状态提示 |
| `SpeedMultiplier` | `4.0` | 工作和移动倍率 |
| `RespectAntiCheatCap` | `false` | 启用较保守的工作、移动、能量、范围和 throttle 策略 |
| `BypassWorkThrottle` | `false` | 显式启用进程级 `Player.SkipWorkThrottle`；不限于农场工人 |

`RespectAntiCheatCap=true` 时，插件停用工作 tick 加速、空闲缩短、可选 RVA 修改和工作频率限制绕过。移动倍率仍会计算，但结果不超过 `NpcSpeedMax`；启用 `BoostEnergy` 时不放大补充量，并把能量上限结果限制在 `14400`；启用 `BoostRange` 时，目标边长不超过 `18`。`BoostWorkDuration` 仍可缩短农场工人的工作动画。`BoostWorkDurationGlobal` 若手动开启，也仍会处理所有 `usingVehicle=false` 的 `WorkDuration` 调用，不只限于农场工人或本地玩家。

`BypassWorkThrottle=true` 是全局 opt-in：插件会协调设置进程级静态值 `Player.SkipWorkThrottle`，同一游戏进程中的其他玩家工作也可能受影响。插件不会 patch `Player.CheckWorkThrottle`，因为该方法没有可验证的农场工人调用边界。

### 加速因素

| 设置 | 默认值 | 作用与取舍 |
|---|---:|---|
| `BoostWorkRate` | `true` | 放大每个 `FarmhandBuilding.Tick` 的 `ticksPassed`；工作和能量状态会更快推进，最终吞吐仍受可用工作和 throttle 策略影响 |
| `BoostWorkDuration` | `true` | 缩短单格工作动画，使画面与实际工作进度同步 |
| `BoostWorkDurationGlobal` | `false` | 后备路径；处理所有 `usingVehicle=false` 的共享 `WorkDuration` 调用，因此默认关闭。底层钩子只在启动时按此值注册，修改后须重启游戏 |
| `BoostMovement` | `true` | 加快农场工人在地块之间移动 |
| `BoostEnergy` | `false` | 提高能量上限和补充量；保守模式下不生效 |
| `BoostRange` | `false` | 扩大单个农场工人的工作范围 |
| `MaxWorkRange` | `18` | `BoostRange` 的目标边长；正常模式上限为 `36`，保守模式上限为 `18` |

### 空闲间隔和 RVA

`CutIdleTime` 默认是 `true`。插件通过 `LocalFarmhandView.UpdateIdle` 缩短农场工人在地块之间的等待时间；保守模式下不启用这项修改。

以下 RVA 设置默认留空，因此不会写入 `GameAssembly.dll`：

- `IdleTimeRva`
- `IdleTimeAfterWorkRva`
- `TeleportDistanceRva`

这些设置属于可选的高级功能。RVA 与具体游戏 build 绑定，错误值可能让游戏进程崩溃。Hosted 编译只验证插件能否针对公开引用程序集编译，不会验证 RVA 是否对应本机游戏二进制。

`IdleTimeValue`、`IdleTimeAfterWorkValue` 和 `TeleportDistanceValue` 的默认值分别是 `0.05`、`0.0` 和 `3.0`。只有填写对应 RVA 后，这些替换值才会用于原生补丁。

`DebugLog` 默认是 `false`。排查工作提交或 patch 调用时可临时开启；完成排查后应关闭，避免持续写入诊断日志。

## 运行时安全

插件先解析全部 11 个 Harmony 目标，再一次性安装 patch。随后逐项核对目标、callback 和 prefix/postfix 方向，并确认本插件 GUID 在其他目标上没有残留。任何目标缺失、安装失败或校验不一致时，全部功能保持停用。

`BoostWorkRate` 的小数 tick 余量按 `FarmhandBuilding` 的原生指针和 `BaseBuilding.Id` 分开保存。同一原生对象即使换了 C# wrapper，余量仍会延续；指针改用于其他建筑、建筑移除或当前农场清空时，旧余量会丢弃。读取原生标识失败时，本次 `ticksPassed` 保持原值，并在日志中记录警告。

`BoostWorkDuration` 按 `FarmhandView` 的原生指针和 Unity instance ID 记录上次写入的成对时长。若后续 `StartWorking` 没有写入新基准值，插件会识别出原值仍由自己持有并跳过，避免把已经缩短的工作和动画时长再次相除。

运行中若工作时长的成对写入无法完整回滚，或原生 patch、Harmony patch 归属、工作频率限制的共享持有状态同步失败，插件会立即停用全部运行时 patch，并进入可重试的清理状态。卸载和失败清理都会尝试完成以下操作，即使其中某项报错也会继续执行其余操作：

- 禁用并销毁热键组件；
- 取消配置事件订阅；
- 清空农场工人的 tick 余量和工作时长 ownership 记录；
- 恢复本插件仍持有的原生字节和页面保护，同时保留其他程序后来写入的字节；
- 释放工作频率限制的共享持有状态，并移除本插件的 Harmony patch。

清理未完成时，插件保持停用并保留待清理状态，后续卸载可再次尝试。游戏二进制指纹未知时会记录诊断警告并继续 API 级加载；卸载仍可安全重复调用。

热键 `Update` 回调自身失败时，插件会停用本次会话的热键和弹窗处理，但保留该组件的延迟清理泵。之后任一 Harmony callback 失败并关闭运行时 gate 时，下一帧仍会执行完整失败清理。

## 开发构建

接入锁定的 FarmTogether2 ModKit 后，可使用 Hosted 模式编译：

```powershell
pwsh ./scripts/build.ps1 -GameApiMode Hosted -Configuration Release
```

Hosted 模式不会读取本机游戏文件，也不会部署插件。LocalInterop 模式用于真实游戏引用验证；只有显式提供 `GameDir` 并启用部署时才会写入游戏目录。

## 兼容性

兼容目标为 Steam build `24184988`。插件会核对 `GameAssembly.dll` 和 `global-metadata.dat` 的 SHA-256；指纹不一致时记录警告，但不会停用基于游戏 API 的功能。可选 RVA 配置仍默认为空，只有用户明确提供地址时才会执行，并继续保留地址范围、原值和内存保护检查。

FarmTogether2.FarmhandSpeedMod 与 Milkstone Studios、《Farm Together 2》或 BepInEx 项目没有关联，也未获得这些项目的认可。

## 许可证

本项目使用 [MIT License](LICENSE)。
