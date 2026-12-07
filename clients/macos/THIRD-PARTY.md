本仓库的客户端源码采用 MIT 许可。网络接口按 faithererer/codex-remote 的公开 v1 协议独立实现。Windows 桥接、Android 应用、官方 Codex 安装包及其图标均由各自项目提供。

客户端使用 Avalonia（MIT）和 .NET（MIT 及随运行时分发的第三方声明）。图形和文字渲染涉及 SkiaSharp 和 HarfBuzzSharp。具体包版本固定在 src/packages.lock.json。构建脚本依据实际发布依赖，从 NuGet 包收集版权、许可证和第三方声明到应用包的 Resources/licenses 目录。

内置网络由 [Tailscale libtailscale](https://github.com/tailscale/libtailscale/tree/da5e102031f151a30e3534766ac23a903cc6f79d) 和 tsnet 提供。libtailscale 使用 BSD-3-Clause 许可证。构建脚本依据其 go.mod 和 go.sum 编译对应架构的动态库，随包分发 Go 和所用模块的版权声明。

