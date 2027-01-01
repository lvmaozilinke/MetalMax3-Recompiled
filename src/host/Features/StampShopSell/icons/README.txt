出售窗口图标替换（PNG 覆盖）
==============================

把 PNG 放在源码目录 src\host\Features\StampShopSell\icons\（本目录），
编译/打包时会整目录复制到输出目录 dist\icons\（与 mm3.exe 同级）；重启游戏后生效。
（也可以直接把 PNG 丢到 dist\icons\ 覆盖，效果一样。）
注意：本目录的 *.png 已被 .gitignore 忽略，禁止提交到 GitHub（仓库无图片时程序会回退内置绘制）。
  - 文件名 = 图标键 + .png，例如 weapon.png、med.png、chassis.png、items.png
  - 任意尺寸都可以：程序会自动等比缩放（contain）到 48×48 透明画布并居中，不变形、不裁切
  - 想要和内置图标一样大的视觉尺寸，建议四周留一点透明边（约 2~4px）
  - 像素画建议直接做 48×48 或 96×96；插画/高分辨率图也可以直接放
  - 找不到同名 PNG 时回退到程序内置的手绘 SVG 图标

行图标键（StampShopSellPage.ItemIconKey 会输出这些键）：
  weapon, helmet, clothes, shoes, gloves, accessory
  bag, med, grenade, ammo
  chassis, engine, cunit, mainGun, subGun, se, cargo, scrap
  tankBox, tankChain, tankScrap, tankShield（未知类型的回退图标）
  film（666 伪装迷彩 + 667-671 碱性/镜面/隐形/防火/耐寒防护膜）
  auxx（672-677 接地链/黑钢锁/毛绒兔兔/安全护符/邻居君/增值君，战车辅助/接地类）
  stain（699-702 铅化蘑菇/巨大铅化蘑菇/鸟粪/信件印章；粘在战车物品栏上、只能洗车清除的污物）
  战车装备页 9 个槽位专属图标（每行固定按槽位显示）：
  equip_chassis, equip_cunit, equip_engine1, equip_engine2, equip_1, equip_2, equip_3, equip_4, equip_5

顶部类别大图标键（StampShopSellPage.BagCategoryIcons）：
  items, recovery, battle, equip

状态图标键（也可以覆盖，但通常不需要）：
  ok, cross, locked（未开启容量格的链条图标，建议 96×30 或 48×48）


顶部按钮图片（可选，任意尺寸，程序会自动等比缩放居中到按钮框）
================================================================
  btn_L.png             顶部左侧「L」按钮（上一辆车），目标 42×42
  btn_R.png             顶部右侧「R」按钮（下一辆车），目标 42×42
  btn_page_prev.png     红色左翻页三角，目标 21×30
  btn_page_next.png     红色右翻页三角，目标 21×30

按下效果：
  - 只提供普通图即可：按住对应按键（L/R/←/→）时代码会自动把图片压暗成黑色
  - 想要专门的按下画面：再放同名 _pressed 图（如 btn_L_pressed.png），按住时优先用它


战车头部背景图（顶部 L/R 按钮与车名之间、TankNo 数字后面的剪影区域，94×42）
================================================================
  vehicle_bg_<车辆ID>.png   按车辆内部 ID 精确覆盖（0~11，例如 vehicle_bg_5.png）
  vehicle_bg_moto.png       摩托车类型（0/2/8 号，即 01/03/09 号车）默认背景
  vehicle_bg_tank.png       其余车辆默认战车背景
  都没有时回退程序内置的黑色战车剪影；图片会绘制在 TankNo 文字下方。
