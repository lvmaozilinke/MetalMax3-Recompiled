# StampShopSell — 商店出售物品窗口功能包

接管以下商店的「卖东西」流程（按原版 caller LR 识别，配置在 `StampShopSellController.s_shops`）：
集换印章店（计积分/发奖）、人类用品店、酒吧酒保、战车用品店（不计积分）。

## 文件角色

| 文件 | 作用 |
|---|---|
| `StampShopSellModule.cs` | `[UiModule]` 入口，启动时自动安装 |
| `StampShopSellController.cs` | 总控：挂原版 `FUN_02041340`(类别菜单预览)、`FUN_0203FC2C`(选物)、`FUN_0203C0D8`(结束消息)；类别预览；结算/中文汇总/发奖；商店档案表 |
| `StampShopSellOverlay.cs` | 列表交互状态机（实现 `IOverlayController`）：OK 标记、按车保存 OK、数量选择（含长按连发）、卖出二次确认、L/R 切车、循环翻页 |
| `StampShopSellPage.cs` | 页面数据组装（纯函数）：`BuildRows`、`ItemIconKey`、`BuildFrame`（`SellPreviewFrame/Row` 记录也在这里） |
| `StampShopSellOverlayView.cs` | 位图调度与缓存：列表 / 顶部数量条 / 确认面板 / 手指光标动画，提交给 `Ui.BitmapOverlay` |
| `StampShopSellRenderer.cs` | GDI+ 绘制：768×576 列表、768×216 顶部条、确认面板、光标 RGBA |
| `StampShopSellIcons.cs` | 顶部类别图标 `HeaderIcons` 与行图标 `RowIcons` 的 SVG 素材 |
| `StampShopSellTheme.cs` | 读取 `theme.css` 配色，缺失回退内置默认值 |
| `theme.css` | 可调配色（输出到 `theme.css`，运行时读取） |

通用框架见 `src/host/Ui/README.md`；整体架构/数据地址表见 `docs/SELL_UI_ARCHITECTURE.md`。

## 流程
1. 类别菜单 `FUN_02041340` 阶段：框住原版流程，读光标 `0x021A4820`，按
   `CategoryLayout`（印章店=偶数背包/奇数战车交错；普通店=纯背包 0..3）解析类别，
   `BuildFrame(showCursor:false)` → `StampShopSellOverlayView.ShowPreview` 实时贴下屏。
2. 选物 `FUN_0203FC2C`：`r0=0` 车辆列表 / `r0=1` 背包四类，`r1` 车辆 ID 或类别编码。
   生成 `StampShopSellOverlay` 后调 `NativeDialogPresentation.RunOverlay(...)`。
3. 会话中：按键（SDL 线程）→ `Overlay.HandleButtons` 设 `session.Result(code,payload)`；模拟线程
   `RunOverlay` 消费 → `Overlay.ApplyResult` 改状态/翻页/切车；状态脏 → `UpdateUi` 调 `Overlay.Paint`
   重绘并提交到位图槽。
4. 结束码 `SellOverlayCode.ConfirmSale`：`Overlay.BuildPicked()` 汇总 → `NativeShopService.SettleBatchSale`
   （加钱/扣库存/清车辆槽/累计印章）→ 中文汇总分页对话框 → 印章店逐档 `FUN_0204B01C` 发奖 →
   回传 `ctx.R0 = -99` 走原版结算分支，结束消息钩子吞掉原版提示（汇总失败时兜底补弹）。
   取消/中止 → `ctx.R0 = 0xFFFFFFFF`。

## 开启与调试
- **设置界面**（推荐）：`设置 → 优化售出界面` 子页里：
  - `优化售出界面`（`HostSettings.StampShopSellUi` / `stamp_shop_sell_ui`）：开启整套 1:1 自绘出售界面；
  - `Debug 日志模式`（`HostSettings.StampShopSellUiDebug` / `stamp_shop_sell_ui_debug`）：输出 `[STAMP-SELL]` 日志。
  - 两项都**重启后生效**（启动时由 `UiModuleContext.Settings` 读取，存 `settings.ini` 的 `gameplay.stamp_shop_sell_ui*`）。
- **环境变量**（开发/覆盖用，仍保留）：`MM3_STAMP_SHOP_SELL_UI=1`、`MM3_STAMP_SHOP_SELL_TRACE=1`（`Play-Stamp-Shop-UI.bat` 仍带）。
- 诊断：未登记 caller 会打印 `未登记类别菜单/选物 caller=0x...`，据此扩展 `s_shops`。

## 常见修改
| 想改什么 | 改哪里 |
|---|---|
| 增/改商店 | `StampShopSellController.s_shops`（类别预览 caller、选物 caller、结束消息 caller+ID、是否计积分） |
| 物品细分图标 | `StampShopSellPage.ItemIconKey`（`NativeItemCatalog.Category`→图标键）+ `StampShopSellIcons.cs`（图形）；特殊 ID：666-671→`film`（迷彩/防护膜），672-677→`auxx`（接地链等战车辅助），699-702→`stain`（铅化蘑菇/鸟粪/信件印章等粘在物品栏上、只能洗车清除的污物） |
| 顶部类别图标 | `StampShopSellPage.BagCategoryIcons`（须是 `StampShopSellIcons.HeaderIcons` 的键） |
| 列表文字/行内容 | `StampShopSellPage.BuildFrame`（右列：背包=数量，战车=重量 `FormatItemWeight` 0.00T）、`StampShopSellRenderer.DrawPanel`（背包右列为「: 数量」；战车右列为无冒号重量，数字 34px、单位 `t` 保持 28px） |
| 按键语义 | `StampShopSellOverlay.HandleButtons` |
| 翻页/切车/数量/确认 | `StampShopSellOverlay.ApplyResult` 及 `ChangePage/SwitchVehicle/MarkOk/ConfirmQty` |
| 可售规则/价格/印章 | `src/host/NativeGame/Service/NativeShopService.cs`（唯一业务判定入口；`AllowAllSales=true` 开放全部物品可售） |
| 结算汇总文字/分页 | `StampShopSellController.TrySelectSaleItem` / `PaginateDialogText` |
| Y 卖出二次确认面板 | `StampShopSellOverlay.Paint` 把 `_shop.CountsStamps` 传给 `StampShopSellOverlayView.ShowConfirm` → `StampShopSellRenderer.RenderConfirm`；仅印章店（`CountsStamps=true`）在「共 N 件 合计 X G」后追加「印章 +总额/100」，普通店只显示件数与总价 |
| 顶部累计印章面板 | 集换印章店（`shop.CountsStamps`）**类别选择阶段**（`UpdateCategoryPreview`）调 `StampShopSellOverlayView.ShowStampProgress` → `StampShopSellRenderer.RenderStampProgress`（208×44 小横条，上屏顶部偏左约 4 个文字宽度，仅显示「当前积分 xxxx」）；进入出售列表后隐藏，退回类别菜单再显示；普通店不显示 |
| 配色 | `theme.css`（运行时读取）或 `StampShopSellTheme.cs` 默认值 |
| 不吃字/兼容布局 | `StampShopSellRenderer.cs` 的绘制坐标与 `Summary` 分页（`maxUnitsPerLine`/`maxLinesPerPage`） |

## 图标替换（PNG 覆盖，无需重新编译）
- **源码位置（推荐）**：把 PNG 放到 `src/host/Features/StampShopSell/icons/<图标键>.png`，编译/发布时 csproj 会把整个 `icons/` 目录复制到 `dist/icons/`，重启游戏生效。
- 也可以直接放运行时目录 `dist/icons/<图标键>.png`（与 `mm3.exe` 同级）。
- 任意尺寸都支持：`StampShopSellIconLoader` 自动等比缩放（contain）到 48×48 透明画布并居中；
  找不到 PNG 就回退到 `StampShopSellIcons.cs` 的内置 SVG 片段。
- 图标键：行图标见 `StampShopSellPage.ItemIconKey`（`weapon/helmet/clothes/shoes/gloves/accessory/bag/med/grenade/ammo/chassis/engine/cunit/mainGun/subGun/se/cargo/scrap` 等）；顶部见 `BagCategoryIcons`（`items/recovery/battle/equip`）；`ok/cross/locked` 也可覆盖。详见 `icons/README.txt`。
- 图标大小常量（`StampShopSellRenderer.cs` 顶部）：`HeaderIconSize` 顶部大图标、`RowIconSize` 背包行图标、`VehicleCargoIconSize` 战车货舱道具图标、`VehicleEquipIconSize` 战车装备图标；位置常量：`RowIconX/YOffset`、`VehicleCargoIconX/YOffset`、`VehicleEquipIconX/YOffset`；叉号专属偏移 `CrossBagOffsetX/YOffset`、`CrossVehicleCargoOffsetX/YOffset`、`CrossVehicleEquipOffsetX/YOffset`（只影响不可出售的 cross，不影响正常图标；默认让三页叉号位置一致）；均只对 PNG 覆盖图标生效（内置 SVG 固定尺寸，但会叠加 Y 偏移）。
- 战车装备页（第 3 页，行号 18..26）固定按槽位显示专属图标：`StampShopSellPage.EquipmentSlotIcons` = `equip_chassis`(底盘) / `equip_cunit`(C装置) / `equip_engine1` / `equip_engine2` / `equip_1`~`equip_5`（装备1~5）；空槽也显示对应图标（`Placeholder`，不可卖）。
- 战车货舱超出 `Capacity`（+0x20 字节）的未开启格子：`NativeShopService.BuildVehicleSaleRows` 标记 `BlockReason="未开启"`；页面显示为空名 + `locked` 链条图标（行中央）+ 右侧绿色 `0.00t`。
- 缓存：每种图标首次使用时加载并缓存（48×48）；替换/新增 PNG 后重启游戏生效。
- 战车头部背景图（可选）：`icons/vehicle_bg_<车辆ID>.png`（0~11 精确覆盖）→ `icons/vehicle_bg_moto.png`（0/2/8 摩托）或 `icons/vehicle_bg_tank.png`（其余）→ 内置黑色剪影；目标区域 94×42，位置 `VehicleBgX/Y`（`StampShopSellRenderer.cs`），TankNo 文字仍叠在图上。
- 顶部按钮图片（可选）：`icons/btn_L.png`、`btn_R.png`（42×42），`btn_page_prev.png`、`btn_page_next.png`（21×30）。按住 L/R/←/→ 时默认由代码将图片压暗成黑色；如需专门按下图可再提供 `btn_L_pressed.png` 等。按住状态由 `SellHeaderButtons`（`StampShopSellPage`）传入 `SellPreviewFrame.PressedButtons`，`StampShopSellOverlay.UpdatePressedButtons` 每帧检测并触发重绘。

## 重要约束（踩过的坑）
- 可见战车表 `0x0219F804` **只有 4 个槽**（`sbyte`，-1 空）。多读会把相邻字节 0 当成战车 ID 0。
- `NativeVehicleService.GetVehicleList()` 读的是菜单行表 `0x021A47F0`，商店对话状态下为空，不能在此时使用。
- `FUN_0204B01C` 发奖返回值 **0=成功、1=失败**（不要写反）。
- 结算回传必须是 **`-99`**（全卖哨兵，走原版结算分支）；`0xFFFFFFFF` 是取消（原版会显示“要放弃了吗”）。
- `SellPreviewFrame` 列表位图签名不包含光标/数量选择状态：打开/关闭数量框只重绘槽 1，
  光标走槽 2 偏移，因此不会掉帧。库存变化时记得调 `StampShopSellOverlayView.InvalidatePreviewCache()`。
- `RunOverlay` 结束返回的 `GameDialogs.Result.Code` 是功能自定义码（100..106 见 `SellOverlayCode`）；
  `DialogCode.Cancelled/Aborted` 是通用对话框码。
- 取消（B 键）或未标记物品退出时必须在 `TrySelectSaleItem` 里显式 `overlay.Close()` 隐藏位图槽；模拟线程随后可能立刻打开下一个对话框，早于 UI 线程处理 `session.Closed`，仅依赖 UI 线程收尾会让下屏残留出售列表。`GameDialogs.Open/OpenOverlay` 也会在替换已关闭 overlay 会话前补调旧控制器 `Close()`。
## 上屏原版物品说明
- 列表选物时默认在上屏显示当前选中物品的原版详情；**按 X 键可随时打开/关闭**（`StampShopSellOverlay._showDescription`，默认 `true`；关闭时调用 `FUN_020739E0(0,0,0)` 收起）。

原版战车道具列表使用 `FUN_02080DE0` 的 `0xF2` 菜单状态。光标更新路径在
`0x02081C34` 调用 `FUN_02079578(战车物品记录指针, 战车ID)`，说明开启时再调用
`FUN_020744D0(0, 战车物品记录指针, 战车ID)`。普通背包分支在 `0x02081C06`
调用 `FUN_02079550(物品ID)`，再调用 `FUN_020739E0(0, 物品ID, 0)`。

自绘出售页直接复用两个详情函数，由 `RunOverlay` 在 ARM9 线程、原版帧更新前传入
选中的物品。战车行使用真实的货仓或装备记录，保留重量等实例数据。空行、数量框、
出售确认与退出时通过 `FUN_020739E0(0, 0, 0)` 收起详情。

## 文字位置/大小常量（`StampShopSellRenderer.cs` 顶部）
- 行内物品名（战车/背包通用）：`RowNameX`、`RowNameYOffset`（相对 yTop）、`RowNameFontSize`（描边自动 +2）。
- 战车顶部编号：`TankNoX`、`TankNoY`、`TankNoFontSize`。
- 战车顶部车名：`TankNameX`、`TankNameY`、`TankNameFontSize`（描边 +2）。

战车出售与寄存复用 FormatItemWeight，优先显示 SaleRow.WeightHundredths 的实例快照，缺失时才查物品目录。重量为零也按实际值显示。售价和印章计算不变。
