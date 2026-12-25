# 底盘穴还原

在战车改造店的原版改造菜单中增加“穴进行还原”，允许将已改造的底盘武器穴恢复到原始路线，包含费用试算、货舱校验、确认、提交和结果展示。

## 文件职责

| 文件 | 作用 |
| --- | --- |
| [ChassisRestorationModule.cs](ChassisRestorationModule.cs) | 功能注册、菜单拦截、交互确认、结果展示与告别衔接。 |
| [NativeChassisRestoration.cs](../../NativeGame/Service/NativeChassisRestoration.cs) | 查找原始底盘、调用原版运算、生成还原方案、校验车辆和余额并提交变更。 |
| [VehicleEquipmentCatalog.cs](../../NativeGame/Entity/Vehicle/VehicleEquipmentCatalog.cs) | 提供 ROM 底盘记录、改造路线及装备基础数据。 |
| [chassis-shop.json](../../DialogContent/底盘改造店/chassis-shop.json) | 底盘改造店的现有开场与告别对白配置。 |
| [NativeDialogPresentation.cs](../../Ui/NativeDialogPresentation.cs) | 公共对话框和选项呈现。 |
| [NativeNpcChoices.cs](../../Features/NpcDialog/NativeNpcChoices.cs) | 首次打开改造菜单时关联原版提问与扩展选项，保留已有文案回退。 |

## 入口与交互

- 模块通过 `[UiModule]` 自动注册，支持 ChineseMerged 和 ChineseBase ROM。RMI 对话框或其 Debug 设置开启时安装。
- 拦截 `FUN_02045898`，匹配 LR `0x02048369`。R6 保存当前战车记录地址。原版选项返回值 0 为固定穴改造、1 为穴以外，扩展选项 2 在模块内处理。
- 还原时先确认意愿，执行试算并检查货舱、费用和余额，再次确认后调用方案的 `TryApply()`。提交时复查车辆记录和金钱，完成后展示变化重量、五个穴及后续确认。
- 用户取消、空间不足或状态发生变化时按对应分支退出或继续菜单。还原流程已展示告别时，通过 `FUN_0203C0D8` 的消息 ID `0x4D57C0DC` 和 LR `0x02048939` 跳过重复告别。

## 数据与业务规则

还原服务根据底盘记录的后继 ID 沿改造路线追溯唯一原始底盘，在临时车辆副本中调用原版卸装、转换和重量计算函数。确认时应用试算后的车辆记录并扣费，保留现有货架等级与货舱容量。当前费用公式为当前底盘价格乘 10，加上每个变化穴 1000 G。

## 调试与常见修改

- 开启 RMI Debug 查看 `CHASSIS` 日志，记录试算结果、费用及重量变化。
- 调整改造菜单、确认文案或退出流程，修改 ChassisRestorationModule.cs。
- 调整费用、还原规则、货舱校验和数据写入，修改 NativeChassisRestoration.cs。
- 对话框样式统一见 [game-dialog](../../../ui/res/components/game-dialog/README.md)。普通对白接管见 [NPC 通用对话](../../Features/NpcDialog/README.md)。

修改后应通过真实改造店入口验证取消、余额不足、货舱不足、成功还原以及原版两个改造选项。本文依据当前代码整理，尚未在本次文档更新中重新运行游戏验证。

2026-12-24 使用存档 1 副本进行无窗口回归，公共提问关联成功，确认返回 0 后进入原版改造流程，取消返回 -1 后正常告别并可重新对话。真实 RmlUi 视觉及还原交易仍待验证。详细日志见 [NPC 通用对话](../../Features/NpcDialog/README.md)。
