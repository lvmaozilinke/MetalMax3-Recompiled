# 高清外观渲染回归测试

项目根目录运行 dotnet run -c Release --project tools/CharacterPacks/RenderTest。需要 .NET 10 与 Vulkan 设备，无需 ROM 或存档。Program.cs 在独立显存里放置 88×80 状态图块和 20×30 的 3D 纹理，比较 2、4、8 倍外观和原版的边界，检查 2 倍输出的相邻纹素。使用 NDSRenderer.Tests 程序集名访问引擎测试接口。修改渲染器的帧布局或高清采样后运行。
