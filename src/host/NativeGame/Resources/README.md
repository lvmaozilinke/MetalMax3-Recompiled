# 原版数据资源

## NativeNpcRanges.json

由 [export_npc_ranges.py](../../../../tools/export_npc_ranges.py) 从合并中文版生成，宿主作为嵌入资源读取。Map 和 Code 关联地图，Group 指消息包，Count 是 NPCT 的 32 字节记录数，Used 是 COP 中 0x1004 的去重编号，First 是候选起点（0 为未开放），Digest 是每项首四字节置零后的表摘要。请勿手改编号或摘要。

NativeNpcCatalog.json 用于地图 NPC 浏览器，依赖 NativeMapCatalog.json、NativeGlyphMap.json 和本地脚本索引。由 tools/export_npc_catalog.py 生成，宿主按需加载。导出、验证、已知缺口见[接口文档](../Service/README.Npc.md)。

## 出售光标

图片源文件位于项目根目录下的 src/resources/ui/images/cursors/sell_cursor.png。mm3.csproj 将它嵌入为 SellCursor.png，build.ps1 另复制到 data/resources/static/icons/。StampShopSellRenderer.cs 优先读取外置图片。此目录保留原版数据与检查工具。
