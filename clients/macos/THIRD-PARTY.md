本仓库的客户端源码采用 MIT 许可。网络接口按 faithererer/codex-remote 的公开 v1 协议独立实现。Windows 桥接、Android 应用、官方 Codex 安装包及其图标均由各自项目提供。

客户端使用 Avalonia（MIT）和 .NET（MIT 及随运行时分发的第三方声明）。图形和文字渲染涉及 SkiaSharp 和 HarfBuzzSharp。具体包版本固定在 src/packages.lock.json。构建脚本依据实际发布依赖，从 NuGet 包收集版权、许可证和第三方声明到应用包的 Resources/licenses 目录。

Mac 控制端通过用户安装的 Tailscale 命令行读取设备列表和验证首次连接。

