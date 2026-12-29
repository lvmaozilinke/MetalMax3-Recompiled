# StorageDeposit — 仓库「战车道具批量寄存」功能包

把仓库管理员对话（原版 `FUN_0204C3C8`）里
**存东西 → 战车用道具 → 选车 → 要寄存吗** 之后的「选战车物品」步骤，
改造成和批量出售同一套的 1:1 下屏 9 行绿色列表：
直接看这辆战车货舱 18 格 + 装备 9 格上有什么道具，A 键标记多格、Y 键确认后一次性存进仓库。

## 流程（原版逆向对照）

| 原版地址 | 作用 |
|---|---|
| `0x0204C408` | 仓库主菜单（寄存 `0x5BD818A9` / 卖出 `0xC2D14913` / 取出 / 没事） |
| `0x0204C438` | 二级菜单「想要寄存的东西」：0=战车用道具 `0xC097F74A`，1=特殊炮弹 `0xB790C7DC` |
| `0x0204C45E..0x0204C626` | 战车用道具寄存分支：检查有车 `FUN_0203D358`、仓库有空格 `FUN_0203DB64`、选车 `FUN_02040428(1)` → 三选项框（要寄存吗 `0x585CCCC7` / 全部寄存 `0xC1559D7D` / 装备以外全部 `0xB652ADEB`） |
| `0x0204C50C..0x0204C526` | 选「要寄存吗」后调 `FUN_0203FC2C(r0=0, r1=车ID, r2=&out)` 打开原版战车物品选择器（**本包在此接管**，返回地址 `0x0204C52A`） |
| `0x0204C52A..0x0204C624` | 原版单件寄存：`FUN_0203D2B4` 判可寄存 → 引擎/C装置确认 `0x977A71C1` → `FUN_0203DC00` 把战车槽 0x14 字节记录整条拷到仓库第一个空格 → 战车槽物品ID 清零 → 回到选车循环 |
| `0x0204C626 → 0x0204CCB6` | 回仓库主菜单（显示告别消息 `0xA54C1343` 后回到 `0x0204C408`） |

「全部寄存 / 装备以外全部」仍走原版 `FUN_0204C1F8`（分别含/不含装备 27/18 格），本包不改。

## 文件角色

| 文件 | 作用 |
|---|---|
| `StorageDepositModule.cs` | `[UiModule]` 入口，启动时自动安装；复用 `StampShopSellUi` / `StampShopSellUiDebug` 设置 |
| `StorageDepositController.cs` | 挂钩 `FUN_0203FC2C`：按 caller LR `0x0204C52A` + `r0=0` 接管；跑 overlay、引擎/C装置确认、批量写入、汇总对话、回传 `-1` |
| `StorageDepositOverlay.cs` | 列表交互状态机（实现 `IOverlayController`）：A 标记/取消（受仓库剩余空格限制）、Y 确认寄存面板、←/→ 翻页、L/R 切可见战车、X 开关上屏原版物品说明 |
| `src/host/NativeGame/Service/NativeStorageService.cs` | 仓库数据访问 + 寄存规则 + 批量写入（见下） |

界面复用出售功能包：`StampShopSellPage.BuildFrameFromRows`（页面模型）、`StampShopSellRenderer`（绘制，
新增 `RenderConfirmDeposit` 确认面板）、`StampShopSellOverlayView`（位图槽/缓存，新增 `ShowConfirmDeposit`）、
`StampShopSellController.PaginateDialogText`（汇总分页）。

## 仓库数据结构与规则（`NativeStorageService`）

- 仓库上下文 `0x021324D0`：`+0x20` 仓库数组指针（对话开始时写入 `0x021A0410`），`+0x34` 容量（写入 99）。
- 每格 0x14 字节，布局与背包/战车货舱物品记录相同：`+0` u16 物品ID、`+2` 类别、`+5` 数量、`+0xC` 基础价、`+0xE` 现价、`+0x12` 重量；物品ID 为 0 表示空格。
- 可寄存判定 `IsDepositable` 复刻原版 `FUN_0203D2B4`（用物品目录 `NativeItemCatalog` 的 `Price`/`Category`）：
  - 价格 `Price == 1`（对应原版物品定义 `+4` u32 == 1，鸟粪/粘车污物/特殊道具等）→ 不可寄存；
  - 类别 11（底盘）、类别 17/18/19（固定装备）→ 不可寄存；
  - 其余可寄存。
- 战车列表行 `BuildVehicleDepositRows(ram, 车辆ID)`：27 行 = 18 货舱（`+0xC8 + slot*0x14`，高字节 0x100）+ 9 装备（`+0x14 + slot*0x14`），
  行复用 `NativeShopService.SaleRow`（`Sellable`=可寄存，`BlockReason`=空栏位/未开启/底盘/固定装备/无法寄存）。
- 批量写入 `DepositVehicleSlots(picked)` 复刻 `0x0204C5C0..0x0204C614`：
  每行占用 1 个仓库空格（原版 `FUN_0203DC00` 不合并堆叠），把战车槽 0x14 字节整条记录拷入仓库第一个空格，
  然后把战车槽的物品ID 写 0（`strh 0,[slot]`，其余字节保留）。
- 引擎(12)/C装置(13) 装备槽：原版会二次确认（`0x977A71C1`），本包在确认后弹中文确认框「寄存引擎或C装置后，这辆战车将无法行驶」。

## 开启与调试

- **设置界面**：`设置 → 优化售出界面 → 优化售出界面`（`HostSettings.StampShopSellUi`）与 `Debug 日志模式`（`StampShopSellUiDebug`），**重启后生效**；与批量出售共用开关。
- **环境变量**（开发/覆盖用）：`MM3_STORAGE_DEPOSIT_UI=1`、`MM3_STORAGE_DEPOSIT_TRACE=1`。
- 日志前缀 `[STORAGE-DEPOSIT]`：进入/取消/批量寄存结果（车辆、格数、件数、剩余空格、物品名）；未接管/回退也会打印原因。
- 取消或未选中时返回 `ctx.R0 = 0xFFFFFFFF`（原版 `0x0204C52A` 走 `0x0204C626 → 0x0204CCB6` 回主菜单）；仓库无空格时交回原版弹「仓库装满」提示。

## 常见修改

| 想改什么 | 改哪里 |
|---|---|
| 可寄存规则 | `NativeStorageService.IsDepositable` |
| 列表行（顺序/名称/数量） | `NativeStorageService.BuildVehicleDepositRows` / `AddVehicleRow` |
| 写入仓库逻辑 | `NativeStorageService.DepositVehicleSlots` |
| 按键语义/确认面板 | `StorageDepositOverlay.HandleButtons` / `Paint` |
| 接管入口（caller LR / 模式） | `StorageDepositController.DepositSelectReturn`、`FUN_0203FC2C` 挂钩条件 |
| 汇总文字/确认面板样式 | `StorageDepositController.TryDepositVehicleItems`、`StampShopSellRenderer.RenderConfirmDeposit` |

## 注意 / 待验证

- 只在中文合并版/中文原版 ROM 哈希下安装（`RomVersions.ChineseMerged` / `ChineseBase`），与 `StampShopSell` 相同。
- 与 `StampShopSellController` 同时挂 `FUN_0203FC2C`：两者各自只接管自己的 caller LR，其余调用继续传给下一层挂钩/原版，安装顺序不影响。
- 列表里 `L/R` 在队伍可见战车（`0x0219F804` 4 槽）之间切车，各车 OK 标记独立保存，可一次寄存多辆战车的道具（原版选车循环也允许反复选车）。
- 仓库格中的记录直接整条拷贝自战车槽（含 `+2` 类别、`+0xC/+0xE` 价格、`+0x12` 重量），与从战车单独寄存时一致；货舱格 `+5` 在这些存档里多为 0（非堆叠战车道具），汇总件数按「每格至少 1 件」计。
- 上屏原版物品说明（`FUN_020744D0`）与出售界面相同，按 X 可开关；若与 NPC 消息框叠在一起影响观感，可先在 `StorageDepositOverlay._showDescription` 调整默认值。

战车寄存列表使用 NativeStorageService.AddVehicleRow 读取的槽位 +0x12 实际重量，单位 0.01t。同一编号的分装废铁可显示不同重量。合并中文版取出时的重量保护见 [废铁分装](../../Experimental/ScrapTransfer/README.md)，需要启用该插件。
