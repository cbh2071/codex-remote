# 随行 Mac 客户端

从 Mac 连接已有的 Windows「Codex 随行」桥接，在自己的电脑上继续原有 Codex 会话。默认使用省流模式。只有打开会话、点刷新或执行操作时才读取数据。局域网可直接配对，异地可使用两端已连通的 Tailscale 私网。

## 使用

1. 在被控 Windows 电脑上启动 Codex 和[随行桥接](../../windows/)。在桥接窗口选择局域网或 Tailscale，点「复制配对码」。
2. 在 Mac 控制端解压 `Suixing-osx-arm64.zip`（Apple 芯片）或 `Suixing-osx-x64.zip`（Intel 芯片），打开 `Suixing.app`。包内包含 .NET 运行时。安装包采用临时签名，未经 Apple 公证。若系统不允许启动，可使用下方源码构建方式。
3. 在 Mac 点「配对电脑」，粘贴完整配对码，再到 Windows 确认。配对凭据存入 macOS 钥匙串。
4. 在侧栏选择会话，可以查看历史、发送消息（⌘↩）、追加消息或中断当前轮次。只读历史可点「在 Windows 打开」继续。新会话使用 Windows 桌面的默认工作目录。
5. 点击侧栏底部的连接设置，取消「省流模式 · 仅手动刷新」会开启实时事件。客户端复用一条连接，合并当前会话的更新通知再读取历史。桥接会定期推送目录，较长会话刷新时仍会下载历史快照。断线后点「刷新」重连。

按项目浏览会话。使用 ⌘K 搜索、⌘B 收起侧栏、⌘N 新建会话。消息支持标题、加粗、代码块和折叠的命令输出。

一次配对一台电脑。审批和补充输入请在 Windows 处理。图片、项目文件预览、切换模型和项目目录选择尚未实现。操作结果未确认时，客户端会记住原操作编号，重启后可查询和人工核对。

## 从源码构建

在 Mac 上安装 .NET 10 SDK 和 Python 3.9 或以上，在 `clients/macos` 目录执行以下命令（Intel 使用 `osx-x64`）。

```sh
python3 tools/package.py osx-arm64
open dist/osx-arm64/Suixing.app
```

构建脚本在 macOS 上执行本机临时签名和签名校验。开发者也可以用 `dotnet run --project src` 启动。GitHub Actions 的构建产物供下载测试。

## 免责声明

这是为个人自用而开发、按现状公开分享的实验性项目。作者不承诺后续更新、问题响应、技术支持，或兼容未来版本的 Windows 桥接、Codex 和 macOS。使用者自行决定是否使用，并负责其授权的远程操作。适用法律允许范围内的担保和责任限制见 [MIT 许可证](LICENSE)。

本项目独立开发，与 OpenAI、Codex 随行上游作者、Apple 和 Tailscale 没有官方隶属或背书关系。界面采用通用的侧栏、消息区和输入框布局。Codex 及其他第三方名称仅用于说明兼容性。感谢 [faithererer/codex-remote](https://github.com/faithererer/codex-remote) 提供桥接与协议。使用到的第三方组件及许可见 [第三方说明](THIRD-PARTY.md) 和安装包的 `Contents/Resources/licenses`。

