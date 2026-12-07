using System.Security.Cryptography;
using System.Diagnostics;
using Avalonia.Platform.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;

namespace Suixing;

internal sealed partial class Workspace
{
    Devices devices = new(null, []);
    readonly Tailnet network = new();
    LocalState? cache;
    void Persist(Saved s)
    {
        var next = devices.Select(s); Keychain.Write(next); devices = next;
    }
    void Attach(Saved? s)
    {
        SaveDrafts(); events?.Cancel(); otherMonitors?.Cancel(); retry.Stop(); coalesce.Stop(); api?.Dispose(); api = null;
        ready = fresh = false; instance = ""; readSerial++; selectionVersion++; indexSerial++; cursor = 0; lastCatalog = null; noticed.Clear(); unread.Clear();
        entries.Clear(); historyEntries.Clear(); projectNames.Clear(); collapsed.Clear(); catalogSignature = "";
        drafts.Clear(); draftImages.Clear(); forkReceipts.Clear(); pendingModel = null; draftProject = ""; draftTitle = "";
        selected = ""; creating = false; view = null; stored = null; cache = null; draft.Text = ""; UpdateImages();
        filter.Text = ""; messageSignature = ""; messages.Children.Clear(); Populate();
        if (s == null) { title.Text = "随行"; note.Text = "请选择要连接的电脑。"; Controls(); return; }
        if (s.CacheKey == null) s = s with { CacheKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) };
        Persist(s); stored = s; cache = new(s);
        var savedDrafts = cache.Read("drafts");
        foreach (var d in savedDrafts?["text"] as System.Text.Json.Nodes.JsonObject ?? []) drafts[d.Key] = d.Value?.ToString() ?? "";
        draftProject = savedDrafts.Str("project"); draftTitle = savedDrafts.Str("title");
        RestoreImages(savedDrafts?["images"]);
        if(savedDrafts?["forks"] is System.Text.Json.Nodes.JsonObject receipts)
            foreach(var receipt in receipts) forkReceipts[receipt.Key]=receipt.Value?.DeepClone();
        var nav = cache.Read("navigation");
        if(nav?["unread"] is System.Text.Json.Nodes.JsonObject badges) foreach(var pair in badges) unread[pair.Key]=pair.Value?.ToString() ?? "";
        if (nav != null) { Catalog(nav); var id = nav.Str("selected"); if (Guid.TryParseExact(id, "D", out _)) Select(id, false); }
        api = new(s.Host, s.Host.PeerId == null ? null : network.Start());
        MonitorOtherHosts(); Controls();
    }
    void SaveDrafts()
    {
        saveTimer.Stop();
        if (cache == null) return;
        drafts[creating ? "new" : selected] = draft.Text ?? "";
        var data = new System.Text.Json.Nodes.JsonObject();
        foreach (var (id,text) in drafts.Where(d => d.Value.Length > 0)) data[id] = text;
        WriteCache("drafts", new() { ["text"] = data, ["project"] = draftProject, ["title"] = draftTitle, ["images"] = ImageState(),["forks"]=forkReceipts.DeepClone() });
    }
    void WriteCache(string id, System.Text.Json.Nodes.JsonObject data)
    {
        try { cache?.Write(id, data); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { note.Text = "本地缓存写入失败：" + e.Message; }
    }
    sealed record Choice(string Id, string Text) { public override string ToString() => Text; }
    async Task<Choice?> Choose(string caption, IEnumerable<Choice> values, string text = "", string? selectedId = null)
    {
        var items = values.ToList();
        var list = new ListBox { ItemsSource = items, SelectedIndex = Math.Max(0,items.FindIndex(x => x.Id == selectedId)),
            MinHeight = 75, MaxHeight = 330 };
        return await Dialog(caption, text, "选择", list) ? list.SelectedItem as Choice : null;
    }
    async Task ConfigureHost()
    {
        if (busy || writing) return;
        busy = true; Controls(); bool changed = false;
        try
        {
            var choices = devices.Hosts.Select(h => new Choice(h.Host.HostId, h.Host.Name + (stored?.Host.HostId == h.Host.HostId ? " · 当前" : ""))).ToList();
            choices.Add(new("discover","查找我的 Tailscale 电脑"));
            choices.Add(new("code","粘贴配对码")); choices.Add(new("camera","扫描配对二维码")); choices.Add(new("qr","从图片读取配对码"));
            if (stored != null) { choices.Add(new("rename","重命名当前电脑")); choices.Add(new("address","更改连接地址"));
                choices.Add(new("follow",stored.Followed==false ? "关注当前电脑" : "取消关注当前电脑")); choices.Add(new("remove","移除当前电脑")); }
            var pick = await Choose("连接电脑", choices, selectedId: stored?.Host.HostId ?? "discover");
            if (pick == null) return;
            Saved? next;
            if (pick.Id == "remove")
            {
                if (stored!.Pending != null) throw new IOException("请先核对这台电脑上次的操作。");
                if (!await Confirm("移除电脑", $"移除 {stored.Host.Name} 的配对和本地缓存？", "移除")) return;
                SaveDrafts(); cache?.Forget(); cache = null;
                var rest = devices.Hosts.Where(x => x.Host.HostId != stored.Host.HostId).ToList();
                var replacement = new Devices(rest.LastOrDefault()?.Host.HostId, rest);
                Keychain.Write(replacement); devices = replacement; next = rest.LastOrDefault();
            }
            else if (pick.Id == "rename")
            {
                var field = new TextBox { Text = stored!.Host.Name, MaxLength = 60 };
                if (!await Dialog("重命名电脑", "", "保存", field) || string.IsNullOrWhiteSpace(field.Text)) return;
                next = stored with { Host = stored.Host with { Name = field.Text.Trim() } };
            }
            else if (pick.Id == "follow") next = stored! with { Followed = stored.Followed == false };
            else if (pick.Id == "address")
            {
                var original=stored!.Host; var field=new TextBox {Text=original.Url};
                if(!await Dialog("更改连接地址","输入 Windows 桥接显示的私网 HTTPS 地址。","验证并保存",field)) return;
                var candidate=original with {Url=PairCode.Address(field.Text?.Trim() ?? "")};
                if(candidate.PeerId!=null && !Tailnet.IsTailIp(new Uri(candidate.Url).Host)) candidate=candidate with {PeerId=null};
                using var client=new Bridge(candidate,candidate.PeerId!=null ? network.Start() : null);
                var status=await client.Request("status",ct:lifetime.Token);
                if(status.Str("hostId")!=original.HostId) throw new IOException("目标电脑身份不匹配。");
                next=stored with { Host=candidate };
            }
            else if (pick.Id is "discover" or "code" or "camera" or "qr")
            {
                var known = devices.Hosts.Select(x => x.Host).ToList(); Host host;
                if (pick.Id == "discover")
                {
                    var peer = await Discover(); if (peer == null) return;
                    note.Text = "正在连接 " + peer.Name + "…";
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(35));
                    host = await network.Connect(peer, known, timeout.Token);
                }
                else
                {
                    string? input;
                    if(pick.Id=="code")
                    {
                        var field = new TextBox { Watermark = "粘贴 Windows 桥接的配对码", PasswordChar = '●' };
                        if (!await Dialog("使用配对码","请在 Windows 桥接复制配对码，配对时在电脑确认。","配对",field)) return;
                        input=field.Text; field.Text="";
                    }
                    else input=await ScanCode(pick.Id=="camera");
                    if(input==null) return;
                    var code = PairCode.Parse(input);
                    Tailnet.Trusted(code.Host, known);
                    host = await Bridge.Pair(code);
                }
                next = devices.Hosts.Find(x => x.Host.HostId == host.HostId) is { } old ? old with { Host = host } : new(host,null);
            }
            else next = devices.Hosts.Single(x => x.Host.HostId == pick.Id);
            Attach(next); changed = true;
        }
        finally { busy = false; Controls(); }
        if (changed) await Sync();
    }
    async Task<string?> ScanCode(bool camera)
    {
        var start=new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,"PairingQR")) { UseShellExecute=false, RedirectStandardOutput=true };
        if(!camera)
        {
            var images=await StorageProvider.OpenFilePickerAsync(new(){Title="选择配对二维码",FileTypeFilter=[FilePickerFileTypes.ImageAll]});
            if(images.FirstOrDefault()?.TryGetLocalPath() is not string path) return null; start.ArgumentList.Add(path);
        }
        using var reader=Process.Start(start) ?? throw new IOException("无法启动二维码识别。");
        try
        {
            var result=await reader.StandardOutput.ReadToEndAsync(lifetime.Token); await reader.WaitForExitAsync(lifetime.Token);
            return reader.ExitCode switch { 0=>result.Trim(), 2=>null, 3=>throw new IOException("无法访问摄像头，请检查相机权限，或选择二维码图片。"),
                _=>throw new IOException("未识别到二维码。") };
        } finally { if(!reader.HasExited) reader.Kill(); }
    }
    async Task<Peer?> Discover()
    {
        var ct = lifetime.Token;
        var status = await network.Status(ct);
        if (status.Str("BackendState") != "Running")
        {
            if (status.Str("BackendState") == "NeedsLogin") status = await network.Status(ct, true);
            bool opened = false;
            for (var i = 0; i < 120 && status.Str("BackendState") != "Running"; i++)
            {
                if (!opened && Uri.TryCreate(status.Str("AuthURL"), UriKind.Absolute, out var url) &&
                    url.Scheme == "https" && url.Host == "login.tailscale.com" && url.UserInfo == "")
                {
                    if (!await Confirm("登录 Tailscale","使用 Windows 电脑所属的 Tailscale 账号登录。","打开浏览器")) return null;
                    opened = await Launcher.LaunchUriAsync(url);
                    if (!opened) throw new IOException("无法打开 Tailscale 登录页。");
                }
                note.Text = status.Str("BackendState") == "NeedsMachineAuth" ? "等待 Tailscale 管理员批准这台 Mac…" : "等待内置 Tailscale 连接…";
                await Task.Delay(1000,ct); status = await network.Status(ct);
            }
        }
        var peers = Tailnet.Peers(status);
        if (peers.Count == 0) throw new IOException("同一账号下没有可见的 Windows 电脑。");
        var choice = await Choose("我的 Tailscale 电脑", peers.Select(p => new Choice(p.Id,p.ToString())),
            "首次连接前，在 Windows 随行桥接开启「允许我的 Tailscale 设备免扫码连接」。");
        if (choice == null) return null;
        var peer = peers.Single(p => p.Id == choice.Id);
        return peer.Online ? peer : throw new IOException("这台电脑当前离线。");
    }
    Task<bool> Confirm(string caption, string text, string action) => Dialog(caption, text, action);
    async Task<bool> Dialog(string caption, string text, string action, Control? field = null)
    {
        var dialog = new Window { Title = caption, Width = 490, MaxHeight = 640, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var ok = Btn(action); var cancel = Btn("取消");
        var stack = new StackPanel { Margin = new Thickness(20), Spacing = 12 };
        if (text.Length > 0) stack.Children.Add(Label(text)); if (field != null) stack.Children.Add(field);
        var row = Row(cancel, ok); row.HorizontalAlignment = HorizontalAlignment.Right;
        stack.Children.Add(row); dialog.Content = new ScrollViewer { Content = stack };
        cancel.Click += (_,_) => dialog.Close(false); ok.Click += (_,_) => dialog.Close(true);
        return await dialog.ShowDialog<bool>(this);
    }
}
