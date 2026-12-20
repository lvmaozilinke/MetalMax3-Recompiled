#pragma once

#include <string>

namespace ui {

// 打开商店「批量多选出售」窗口。payload 由模拟线程按当前角色背包生成：
//   M\t<持有金钱>\n
//   I\t<物品ID>\t<单价>\t<数量>\t<名称>\n ...
void show_shop_multi_sell(std::string payload);

} // namespace ui
