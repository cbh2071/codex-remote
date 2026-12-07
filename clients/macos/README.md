# 随行 Mac 客户端

从 macOS 15 或以上版本连接 Windows「Codex 随行」桥接，继续已有会话。Apple 芯片使用 `Suixing-osx-arm64.zip`，Intel 芯片使用 `Suixing-osx-x64.zip`。从[本项目 Releases](https://github.com/cbh2071/codex-remote/releases) 下载带 `macos-v` 标签的安装包，解压后打开 `Suixing.app`。安装包采用临时签名，未经 Apple 公证。

## 使用

1. 在 Windows 登录个人 Tailscale 账号、启动 Codex 和[随行桥接](../../windows/)，选 Tailscale 网络，开启「允许我的 Tailscale 设备免扫码连接」。这一步可以在出门前完成。
2. 在 Mac 点「连接电脑」→「查找我的 Tailscale 电脑」，首次按提示用同一账号登录，选中在线的 Windows 电脑。内置节点只为随行建立连接，可与系统 VPN 并用。桥接使用 TCP 48761，两端需要有相应的 Tailscale 访问权限。
3. 在局域网可粘贴配对码、用 Mac 摄像头扫描二维码，或从图片读取二维码，再在 Windows 确认。已配对电脑保存在 Mac 钥匙串，在左下角切换、改名、关注或验证新地址。升级旧版会保留配对和待核对操作。
4. 按项目展开历史会话。「全部关注」汇总已关注电脑的会话，支持搜索和运行中/待处理筛选，选中一条可直接切换到对应电脑。⌘K 搜索、⌘B 收起侧栏、⌘N 新建、⌘↩ 发送。新会话可以选择项目和标题。项目侧栏可打开文件、侧边聊天和子智能体，消息中的项目文件链接也可打开。
5. 点击输入框下方模型名选择电脑提供的模型和思考强度。实时会话支持图片、引导、中断、编辑后重新生成、批准或拒绝请求、回答问题，以及在桥接支持时 Fork。桌面文字模式可以更改下一条消息的模型、发送后续文字或把旧消息编辑成新消息。
6. 连接设置可选浅色、深色或系统主题。实时模式会合并刷新并自动重连。也可选择仅手动刷新，或开启窗口后台关注提醒。关闭应用即结束关注。设置里的「检查 Mac 更新」只下载本仓库对应架构的 Mac 版，并校验 GitHub 发布资产的 SHA-256。用解压后的应用替换旧版即可。

每台电脑单独保存草稿、最近的会话内容和选择。缓存由钥匙串中的密钥加密。连接恢复后先核对会话再启用发送。操作结果未确认时，请点「核对上次操作」查看桥接记录。

## 从源码构建

在 Mac 上安装 .NET 10 SDK、Go 1.27.4、Xcode Command Line Tools 和 Python 3.9 或以上，在 `clients/macos` 目录执行以下命令（Intel 使用 `osx-x64`）。

```sh
python3 tools/package.py osx-arm64
open dist/osx-arm64/Suixing.app
```

构建脚本从固定提交编译内置 Tailscale 并执行本机临时签名和签名校验。可运行 `dotnet run --project src -- --self-test` 检查协议约束，用 `dist/osx-arm64/Suixing.app/Contents/MacOS/Suixing --tailnet-check` 检查打包的内置节点。

## 免责声明

这是为个人自用而开发、按现状公开分享的实验性项目。作者不承诺后续更新、问题响应、技术支持，或兼容未来版本的 Windows 桥接、Codex 和 macOS。使用者自行决定是否使用，并负责其授权的远程操作。适用法律允许范围内的担保和责任限制见 [MIT 许可证](LICENSE)。

本项目独立开发，与 OpenAI、Codex 随行上游作者、Apple 和 Tailscale 没有官方隶属或背书关系。界面采用通用的侧栏、消息区和输入框布局。Codex 及其他第三方名称仅用于说明兼容性。感谢 [faithererer/codex-remote](https://github.com/faithererer/codex-remote) 提供桥接与协议。使用到的第三方组件及许可见 [第三方说明](THIRD-PARTY.md) 和安装包的 `Contents/Resources/licenses`。

