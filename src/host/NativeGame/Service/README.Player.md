# 角色属性、异常与装备

[NativePlayerService.cs](NativePlayerService.cs) 读取常驻角色记录。只在合并中文版的模拟线程使用。位置从 0 开始，角色 ID 和队伍位置分开。下列例子从 C# 通用事件或调试入口提交，不会自动执行。一次只能排一个回调。

~~~csharp
using MetalMax3.NativeGame.Service;
using Player = MetalMax3.NativeGame.Service.NativePlayerService;

bool queued = NativeFieldService.TrySchedule(ctx =>
{
    var p = Player.Read(0);
    if (p == null) return;
    GameLogger.Info("PLAYER", $"战斗 {p.BattleLevel} 驾驶 {p.DrivingLevel} 火抗 {p.Resistance(Player.Element.Fire)} 状态 {p.Status:X2}");
    bool ok = Player.Set(ctx, 0, Player.Stat.BattleLevel, 112);
    if (!ok) return;
    var updated = Player.Read(0);
    GameLogger.Info("PLAYER", $"战斗等级改为 {updated?.BattleLevel}");
});
~~~

## 字段与修改入口

下表偏移相对 021A0BCC + 角色 ID × 0x70。Read 对缺席、未支持或越界位置返回 null。Set 写基础值，数值范围为当前服务的保护范围，超出返回 false。普通等级、经验和职业暂时只读。属性直接写常驻 RAM，重算用原版函数，不自动保存。

| Read 字段 | 偏移 | 操作 |
|---|---|---|
| Job / Status / Dead | 0C / 0E | Status 为原始字节，Dead 取 bit0。ClearAilments(position) 按原版住宿掩码保留死亡位。其余异常位未逐个命名，未处理战斗临时状态 |
| Level / Experience | 10 / 14 | 只读，后续需验证升级和技能学习 |
| Hp / MaxHp | 18 / 1A | NativeGameActions.Heal(position, amount) 恢复到上限 |
| BaseAttack / BaseDefense / BaseSpeed | 1C / 1E / 20 | Stat 同名，0 到 9999，对应腕力、体力、速度的基础值 |
| BattleLevel / DrivingLevel | 22 / 24 | Stat 同名，1 到 999，职业成长可能再次修改 |
| Scars | 26 | Stat.Scars，0 到 999 |
| BaseManliness / Manliness | 28 / 60 | Stat.BaseManliness，-999 到 999。最终值含装备修正，特殊职业可忽略修正 |
| Equipment / Attack / Defense / Speed | 2A / 54 / 5C / 5E | 八槽 ID、三武器攻击、装备后防御与速度。用 NativeEquipmentService.Equip(ctx,0,3,387) 或 Unequip(ctx,0,3)，检查结果 Error |
| ElementRates / Resistance | 64 至 6E | 六个有符号倍率。显示值为 clamp(100 - 倍率, 0, 100)。负数可能表示吸收，手工写显示值会丢失该信息 |

## 修改多项属性

~~~csharp
NativeFieldService.TrySchedule(ctx =>
{
    if (!Player.Set(ctx, 0, Player.Stat.DrivingLevel, 124)) return;
    if (!Player.Set(ctx, 0, Player.Stat.Scars, 16)) return;
    if (!Player.Set(ctx, 0, Player.Stat.BaseManliness, 30)) return;
    if (!Player.SetResistance(0, Player.Element.Fire, 10)) return;
    Player.ClearAilments(0);
});
~~~

各调用独立生效，中途失败不会撤销前面的操作。先换装、改基础能力，最后设置临时抗性。Element 枚举依次为 Fire 火、Ice 冰、Electric 电、Sonic 音波、Gas 毒气、Laser 激光。SetResistance 接受 0 到 100。02077170 换装重算会以 100 为起点按防具重新计算倍率，故临时覆盖无法作为永久成长。0207B69C 决定强度页面的显示值。

复测时加载存档 3，在原版菜单选择「强度」和队长。原值战斗 137、驾驶 147、伤痕 4、基础男子气概 45、装备后 120。副本改为 112、124、16、30 后显示 112、124、16、105。六项抗性依次设为 10 至 60 后已核对图标。尚需测试异常实际发作、死亡、特殊职业和重新读档。

特技逐格编辑、后备栏与自定义上限见[开发者工具](../../Experimental/DeveloperTools/README.md)。角色基址 +0x3A 开始的九对字节由 BattleSkillSlots 管理，最大次数通过 02076AA4 计算。
