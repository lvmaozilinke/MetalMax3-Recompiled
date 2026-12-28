# ARM9 金手指分支补丁（`arm9_cheats.patch`）

构建 1.5.4 合并版时，请先将配套符号表放到 `build/mm3_merged.xmap`，再运行 `build.bat -ForceRecomp`。
`build.ps1` 固定应用 `arm9_cheats.patch`，不自动切换基础底包补丁。

## 为什么需要这个补丁

`src/host/Cheats.cs` 里的金手指分两类：

1. **RAM 数据类**：由宿主每帧直接写主存（`Cheats.ApplyFrame` 里完成），不依赖重编译代码。
2. **ARM9 补丁类**：宿主每帧只把位掩码写入 `NTRModern.WanHooks.ActiveCheatFlags`，
   真正的生效点在重编译后的 ARM9 代码里 —— 需要那些函数的分支里出现
   `if ((NTRModern.WanHooks.ActiveCheatFlags & (1UL << N)) != 0UL) ...` 判断。

但 `tools/NDSRecomp` 生成器**不会**自动生成这些金手指分支，`build\arm9.toml` 里也没有对应
hook。历史版本的 `dist` 之所以金手指有效，是因为作者当年把分支直接改在了
`build\recompiled\ARM9\*.cs`（该目录被 `.gitignore` 忽略、不进仓库）。一旦重新跑
NDSRecomp（干净克隆、`-ForceRecomp`、换生成器等），这些手改就会全部丢失：
UI 里勾选金手指后 `cheats.flags` 正常写入，`ActiveCheatFlags` 也正常赋值，但 ARM9 代码
从来不去读它，表现为「金手指不生效」（RAM 类仍然有效）。

本补丁就是把金手指分支固化成可复现的后处理步骤。

## 内容

- 目标：`build\recompiled\ARM9\*.cs`（生成器输出，LF 换行）
- 规模： 22 个文件、118 个 hunk、60 处 `ActiveCheatFlags` 判断（含载具共乘的座位上限提交校验）
- 覆盖的位（与 `Cheats.cs` 的 `CheatFlags` 一致）：
  - 战斗：bit2 常会心、bit3 特技/弹药不减、bit4 特殊炮弹、bit5 战车用人武器、bit7 必掉道具、bit9 闪光敌人必出、bit50 战后敌人全物品掉落
  - 探索：bit11 穿墙、bit13 不遇敌、bit14 必遇敌、bit15 低遇敌 64 步、bit17 再挑战通缉犯
  - 战车：bit19 重量、bit22 超重改造、bit23 守备/弹仓 0~127、bit24 全装备限制、bit25 制造/改造免素材、bit26 改造可到最大
  - 商店/道具：bit28 道具不减、bit30 店内车用品 3 星、bit31 贩卖机必中奖、bit32 可购非卖品、bit33 无款式限制、bit34 商店卖全物品
  - 结算/移动：bit41 按住 B 必遇敌、bit42..44 经验倍率、bit48..49 移动速度倍率（兼容旧 bit10）

## 使用

`build.ps1` 会检查整个补丁是否已经应用，包括载具共乘用的乘车确认和菜单列表改动。
缓存只有部分补丁时，请使用与 ROM 匹配的符号表运行 `build.ps1 -ForceRecomp`。也可以手动应用：

```powershell
# 在仓库根目录执行（等价于 build.ps1 里的做法）
git -c core.autocrlf=false apply -p1 --directory=build/recompiled --whitespace=nowarn tools/CheatPatches/arm9_cheats.patch
```

## 维护

- 补丁的上下文基于合并版 ROM 的 NDSRecomp 生成结果。
  如果以后再次修改 `tools/NDSRecomp/CSharpGenerator.cs` 导致生成代码结构变化，
  `git apply --check` 会直接失败，此时需要重新核对上下文后再更新补丁（不要静默跳过）。
- 不要删除 `build.ps1` 里的补丁应用步骤；否则重新编译后的版本又会丢失 ARM9 金手指。

合并版 funcs_76.cs 的 02084D42 至 02084EC6 四个回调配合 NTRModern.SoldierTrialHooks 和[士兵测试模块](../../src/host/Experimental/SoldierTrial/README.md)使用。默认走原版九格，调试时设置 MM3_SOLDIER_TRIAL=1。

合并中文版单机副职业由宿主 SoldierTrial.Install 注册 SoldierTrialHooks.HasPassive。arm9_cheats.patch 在 funcs_74 的 02079E80 和 funcs_76 的 0207E6C8 将角色地址及技能 ID 9 或 29 交给回调，复用原成功分支。未启用时委托为空。已有旧补丁的生成目录需重新生成 ARM9 后应用完整补丁，检查上述两处 HasPassive，再编译并运行 tools/Experimental.Tests。模拟检查不覆盖实际药品效果。


### 摩托特技（实验性）

arm9_cheats.patch 在中文版 FUN_02080DE0 的 02084F76（13、15）、02085018（14、17）、020851D2（18）、02084F94（20） 读出乘车状态后调用 BattleBikeSkills.CheckRide。重新生成后检查 funcs_76.cs 是否包含四个调用。在单机战斗优化中开启后，用摩托测试挑衅稻草人、速攻、大吼、双重攻击、疯狂投掷和全力打击，并对照步行、普通战车和次数耗尽的情况。完整回合效果仍待实机验证。
