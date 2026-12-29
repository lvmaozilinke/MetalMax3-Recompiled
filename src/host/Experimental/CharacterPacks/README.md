# 角色外观包

Program.cs 在启动合并中文版时传入 Game.Start 的 prepareRom。Appearance.cs 读取数据目录 character_packs/*.mmchar，按文件名忽略大小写升序应用，同项后者优先。无有效包时返回原始 ROM。日志搜索 MMCHAR，遇到异常先移走问题包并重启。即时存档可能含旧显存，测试时请使用游戏内正常读档。

版本 1 为 JSON，version 等于 1，assets 按 PC00、RPC00、RPCF00、PIC00、STATUS_00 等资源名索引。每项 p 为小端 RGB555 调色板，d 为逐帧逐行单字节索引，均为 Base64。旧包不需要转换。可选 scale 为 2、4 或 8，hd 为 Base64 的逐帧 RGBA8，帧顺序与 d 相同。单包限 128 MiB，全局有效高清数据限 120 MiB。超过预算时跳过整个后续包。生成入口见 tools/CharacterPacks/README.md。

Catalog 仅适用 ChineseMerged。FAT 文件号 72 为 Char，77 为 Menu，146 为 SubMenu/Status4。Texture 重建普通行走图、骑乘图和立绘的 TXIM、TXPL，保留原有 TXPI。状态页头像使用 STATUS_02 的通用 NCGR 头和各自的 NCLR。高清 TEX 的首行末尾两字节为不可见填充，写入资源及帧标记以区分低清图相同的帧。将索引数据和高清帧交给 FrameRenderer.Characters，启动日志可查 MMCHAR HD。仅重排内存副本的 PAK 表和 FAT，不回写 ROM 或存档。扩展外观需同时更新构建脚本、模板及 Catalog。

原有 68 项已验证解码与重新封包回读。另有 28 项菜单特写。Menu 索引 26（ICON07，8 位索引）和 143（ICON27，4 位索引）对应 EYE 和 DIM，均按角色号选取 32×17 中从第 2 行起的 28×16 区域。加载时只改索引，原始共用调色板保持不变。已回读主角两种修改并检查其余素材。Char 索引 425–437 和 438–450 对应 13 套人类外观的 RPC 和 RPCF，每套四帧，具体车辆调用待验证。未逐个核对游戏内场景。按共享资源替换，不区分同外观的队员，不覆盖特殊剧情动作、车身或战斗动作。
