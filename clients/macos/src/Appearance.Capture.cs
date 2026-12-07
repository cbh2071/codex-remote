#if DEBUG
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Styling;

namespace Suixing;

internal sealed partial class Workspace
{
    // Render sample data with the actual controls; no bridge or saved pairing is opened.
    async Task CaptureExample(string directory)
    {
        Directory.CreateDirectory(directory);
        string[] names = ["梳理项目的目录结构", "更新桌面端的配对流程", "检查发布包的签名", "整理 Markdown 渲染逻辑", "给搜索加上快捷键"];
        entries = names.Select((n, i) => new Entry(Guid.NewGuid().ToString(), n, i < 3 ? "suixing-mac" : "codex-remote")).ToList();
        Populate();
        stored = new Saved(new Host("", "Studio PC", "", "", ""), null);
        ready = true;
        Select(entries[0].Id, false);
        rebuilding = true; threads.SelectedItem = entries[0]; rebuilding = false;
        view = new JsonObject { ["model"] = "gpt-5.4", ["effort"] = "high", ["messages"] = new JsonArray(
            new JsonObject { ["kind"] = "user", ["text"] = "帮我梳理一下这个项目，Mac 客户端从哪里启动？" },
            new JsonObject { ["kind"] = "commandExecution", ["command"] = "ls src", ["output"] = "Program.cs   Workspace.cs   Session.cs" },
            new JsonObject { ["kind"] = "agentMessage", ["text"] = "入口在 **Program.cs**。应用启动后会打开工作窗口，并从钥匙串读取上次配对的电脑。\n\n### 从源码启动\n在仓库根目录执行下面的命令。\n\n```sh\ndotnet run --project src\n```\n\n首次启动时，点击侧栏底部的「配对电脑」，粘贴 Windows 桥接生成的配对码。" }) };
        note.Text = "就绪"; fresh = true; Render(view); Controls();
        foreach (var (theme, file) in new[] { (ThemeVariant.Light, "light"), (ThemeVariant.Dark, "dark") })
        {
            RequestedThemeVariant = theme;
            await Task.Delay(500);
            var size = ClientSize;
            using var bmp = new RenderTargetBitmap(new PixelSize((int)size.Width * 2, (int)size.Height * 2), new Vector(192, 192));
            bmp.Render((Avalonia.Visual)Content!);
            bmp.Save(Path.Combine(directory, file + ".png"));
        }
        Close();
    }
}
#endif
