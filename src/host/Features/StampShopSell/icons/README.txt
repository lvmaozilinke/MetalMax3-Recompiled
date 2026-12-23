出售窗口图标替换（PNG 覆盖）
==============================

把 PNG 放在源码目录 src\host\Features\StampShopSell\icons\（本目录），
编译/打包时会整目录复制到输出目录 dist\icons\（与 mm3.exe 同级）；重启游戏后生效。
（也可以直接把 PNG 丢到 dist\icons\ 覆盖，效果一样。）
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

顶部类别大图标键（StampShopSellPage.BagCategoryIcons）：
  items, recovery, battle, equip

状态图标键（也可以覆盖，但通常不需要）：
  ok, cross
