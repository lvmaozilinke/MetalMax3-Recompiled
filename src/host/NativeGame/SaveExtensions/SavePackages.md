# MM3 完整存档与功能模块接入指南

## 玩家换版本

同一合并中文版 ROM 下，应用构建号、发布日期、安装路径不参与校验。更新前在记忆中心保存，再从菜单「导出存档」选择 .mm3save。新版选择「导入存档」，开启相应功能并重启，从标题继续原槽位。保留旧包副本，确认进度正确再清理。也可以在游戏关闭时把 mm3.mm3save 复制到新版 data/saves，注意检查有无上次异常退出的 .pending 文件。

- 主动导入 .sav 会新建空扩展档案。手工覆盖 mm3.sav 时，有效包优先，会还原包内的 EEPROM。
- 本版支持合并中文版和外层格式 v1。基础版、改版 ROM、将来的格式升级都需要单独验证。旧程序读新包可能丢弃它不认识的字段，降级请用更新前的备份。
- 记忆中心三槽与 F5/F6 即时槽独立。完整包不携带执行现场。新版即时槽只需迁移 .mm3state，旧版仍需对应 .extensions.json，跨构建恢复现场另行测试。

## 文件与调用路径

| 文件 | 职责 |
|---|---|
| [Program.cs](../../Program.cs) | 启动时 Begin、模块注册、PreparePackage、Game.Start。菜单导入导出。 |
| [Package.cs](../../Experimental/SoldierTrial/Package.cs) | v1 ZIP 编解码、校验、导入导出、旧版分槽 JSON 迁移。 |
| [NativeRecords.cs](../../Experimental/SoldierTrial/NativeRecords.cs) | 合并版 ARM9 保存、继续游戏、原版记录摘要配对。 |
| [RecordExtensions.cs](RecordExtensions.cs) | 每槽模块注册、采集、重置、迁移、未知模块保留。 |
| [SaveExtensions.cs](SaveExtensions.cs) | 独立即时槽注册及快照摘要。 |
| [Snapshot.cs](../../Experimental/SoldierTrial/Snapshot.cs) | 副职历史数据模型。角色和职业按固定顺序，不能直接重排。 |

合并版 020D8C5C 的返回地址 020D9A81 表示最终写入路径。状态成功后按槽号 0–2 计算 0x2800 字节原记录的 SHA-256，刷新 EEPROM，采集当前槽，校验新包后替换并保留 .bak。另两槽透传。020D8B2C 只在返回地址 02053245 和 020D9779 恢复。预览不改变运行进度。游戏内复制、删除尚未接入。配对按槽及内容，无法识别同槽被另一周目覆盖的身份变化。

## 格式约定

ZIP 恰好五项。manifest.json 含 Version、Rom 和 Hashes。Hashes 按 original.sav、subjobs-1.json、subjobs-2.json、subjobs-3.json 的顺序对未压缩字节计算 SHA-256。原版为 65536 字节。单份 JSON 不超过 65536 字节，整包读取上限 524288 字节。摘要用于发现损坏，不验证来源。

历史槽名保持不变。空槽为 null。非空槽有 Version、Slot、Fingerprint、Data 和可选 Modules。Data 留给现有副职业，后续功能统一使用 Modules，不增加 ZIP 文件。槽内模块示例如下。

~~~json
{"Modules":{"example.reputation":{"Version":2,"Data":{"Points":17}}}}
~~~

## 新功能接入

1. 在功能包中定义稳定的模块 ID 和独立版本号。避免保存指针、贴图、界面状态和运行时列表索引。角色和物品使用稳定编号。
2. 在 Program.cs 的 RecordExtensions.Begin() 之后、PreparePackage() 之前，合并版且功能开启时调用一次模块的 Register 方法。Begin 会清掉上次注册。无需自行安装原版函数钩子。示例模块不会自动启用。

~~~csharp
using System.Text.Json;
namespace MetalMax3;

internal static class Reputation
{
    private static int points;
    private sealed record State(int Points);
    private static JsonElement Capture() => JsonSerializer.SerializeToElement(new State(points));
    private static void Reset() => points = 0;
    private static void Restore(int version, JsonElement data)
    {
        int next = version switch
        {
            1 => data.GetInt32(),
            2 when data.TryGetProperty("Points", out var value) => value.GetInt32(),
            _ => throw new InvalidDataException("不支持的声望存档")
        };
        if (next is < 0 or > 999999) throw new InvalidDataException("声望越界");
        points = next;
    }
    internal static void Register()
    {
        RecordExtensions.Register("example.reputation", 2, Capture, Reset, Restore);
        // 需要即时槽时同时注册，确保 SaveExtensions.Begin 已执行。
        SaveExtensions.Register("example.reputation", 2, Capture, Reset, Restore);
    }
}
~~~

3. Reset 应可重复执行，不能抛错。Capture 在模拟线程同步运行，只读取稳定状态。Restore 先完整校验再提交。依赖地图对象的模块先暂存，在游戏恢复完成后应用。新周目清零需功能包接入相应事件。
4. 功能关闭时跳过注册，目标槽原有模块会透传。模块版本过高或读入异常时重置运行值并阻止本次读档后写回该模块，检查日志 [RECORD]。不认识的外层版本拒绝导入。启动遇到无法解析的包时保护该包并回退原版。旧程序未实现 Modules 透传，不能承诺反向兼容。
5. 改数据含义时增加模块版本并保留旧版转换分支。改 ZIP 布局、哈希顺序或 ROM 兼容规则时保留独立 v1 解码器，用旧包回归后再升级外层版本。应用构建号不作为数据版本。

## 验收

运行 dotnet run --project tools/Experimental.Tests -c Release。TestSubjobs 在临时目录检查旧分槽、模块 v1 到 v2、关闭后保存、三槽隔离、原版导入和坏包拒绝。发布前用上一版真实包在新目录导入，三槽各读一次，关闭功能重存后再次开启。另测切换角色、缺模块、超限、异常中断、同槽覆盖与即时槽切换。若发现 .pending，先复制整个 saves 目录再排查。

## 多周目难度模块

[NgDifficulty](../../Experimental/NgDifficulty/README.md) 启用后通过 RecordExtensions 随记忆中心目标槽保存 mm3.difficulty v1 的 Id，通过 SaveExtensions 随即时档单独保存。星数仍使用原版记录。跨机器使用自定义难度时需同步 data/difficulty.json。
