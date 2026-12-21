#pragma once

#include <string>

namespace ui {

// 打开商店「批量多选出售」窗口。payload 由模拟线程生成（普通道具店=角色背包，战车道具店=该战车条目）：
//   M\t<持有金钱>\n
//   S\t<店名>\n
//   I\t<key>\t<单价>\t<数量>\t<名称>\n ...
// key：普通道具=物品 ID；战车条目=(group<<24)|槽索引（group 0=随车道具，1=装备）。
void show_shop_multi_sell(std::string payload);

} // namespace ui
