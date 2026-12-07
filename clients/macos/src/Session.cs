using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using System.Text.Json.Nodes;

namespace Suixing;

internal sealed partial class Workspace
{
    void Attach(Saved s)
    {
        events?.Cancel(); coalesce.Stop(); api?.Dispose();
        api = new(s.Host); stored = s; ready = fresh = false; instance = "";
        Controls();
    }
    async Task ConfigureHost()
    {
        if (!OperatingSystem.IsMacOS()) throw new IOException("请在 macOS 上配对");
        if (busy || writing) return;
        busy = true; Controls();
        try
        {
            if (stored != null)
            {
                if (stored.Pending != null) throw new IOException("请先核对上次操作，再移除电脑。");
                if (!await Confirm("移除配对", $"从这台 Mac 移除 {stored.Host.Name}？可在 Windows 桥接中撤销此设备。", "移除")) return;
                Keychain.Write(null); stored = null; events?.Cancel(); coalesce.Stop(); api?.Dispose(); api = null;
                ready = fresh = false; entries.Clear(); drafts.Clear(); catalogSignature = ""; Populate();
                Select("", false); draft.Text = ""; drafts.Clear(); title.Text = "随行";
                note.Text = "点击「配对电脑」连接 Windows。"; return;
            }
            var field = new TextBox { Watermark = "粘贴 Windows 桥接的完整配对码", PasswordChar = '●' };
            if (!await Dialog("配对电脑", "在 Windows 桥接点击「复制配对码」，粘贴到这里。随后在 Windows 确认这台 Mac。", "配对", field)) return;
            var pair = PairCode.Parse(field.Text ?? ""); field.Text = "";
            note.Text = "请在 Windows 桥接窗口确认配对…";
            var host = await Bridge.Pair(pair);
            var s = new Saved(host, null); Keychain.Write(s); Attach(s);
        }
        finally { busy = false; Controls(); }
        await Sync();
    }
    Task<bool> Confirm(string caption, string text, string action) => Dialog(caption, text, action);
    async Task<bool> Dialog(string caption, string text, string action, Control? field = null)
    {
        var dialog = new Window { Title = caption, Width = 430, SizeToContent = SizeToContent.Height,
            CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var ok = Btn(action); var cancel = Btn("取消");
        var stack = new StackPanel { Margin = new Thickness(22), Spacing = 16 };
        stack.Children.Add(Label(text)); if (field != null) stack.Children.Add(field);
        var row = Row(cancel, ok); row.HorizontalAlignment = HorizontalAlignment.Right;
        stack.Children.Add(row); dialog.Content = stack;
        cancel.Click += (_,_) => dialog.Close(false); ok.Click += (_,_) => dialog.Close(true);
        return await dialog.ShowDialog<bool>(this);
    }
    async Task Sync()
    {
        var client = api;
        if (client == null || busy) return;
        busy = true; ready = fresh = false; events?.Cancel(); coalesce.Stop(); Controls();
        try
        {
            var status = await client.Request("status", ct:lifetime.Token);
            if (status.Str("hostId") != client.Host.HostId || status["protocolVersion"]?.GetValue<int>() != 1 ||
                !Guid.TryParse(status.Str("instanceId"), out _)) throw new IOException("桥接身份或接口版本不匹配");
            instance = status.Str("instanceId");
            var list = await client.Request("threads", ct:lifetime.Token);
            if (list.Str("instanceId") != instance || list.Str("hostId") != client.Host.HostId) throw new IOException("桥接已重启，请刷新。");
            Catalog(list); ready = status.Flag("desktopConnected") && status.Flag("compatible");
            note.Text = ready ? "已连接，选择左侧会话或创建新会话。" : "桌面尚未就绪。请检查 Windows 桥接，然后刷新。";
            if (selected.Length > 0) await ReadHistory(); else fresh = ready;
            if (manual.IsChecked != true)
            {
                var watcher = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                events = watcher; _ = Watch(client, instance, watcher);
            }
        }
        finally { busy = false; Controls(); }
    }
    async Task Watch(Bridge client, string start, CancellationTokenSource watcher)
    {
        var ct = watcher.Token;
        long cursor = 0;
        try
        {
            await client.Listen("", cursor, async n =>
            {
                if (ct.IsCancellationRequested || api != client) return;
                var type = n.Str("type");
                if (n.Str("instanceId") != start) throw new IOException("Windows 桥接已重启");
                if (type == "reset")
                {
                    var list = await client.Request("threads", ct:ct);
                    if (ct.IsCancellationRequested) return;
                    if (list.Str("instanceId") != start || list.Str("hostId") != client.Host.HostId)
                        throw new IOException("桥接身份已改变");
                    Catalog(list);
                    if (selected.Length > 0) await ReadHistory();
                    return;
                }
                if (type == "catalog" && n["data"] is JsonNode catalog)
                {
                    Catalog(catalog); ready = catalog.Flag("desktopConnected") && catalog.Flag("compatible"); Controls();
                }
                else if (type == "threadUpdated" && selected.Length > 0 && n["data"].Str("threadId") == selected && !coalesce.IsEnabled)
                    coalesce.Start();
                else if (type == "catalogInvalidated" && !busy)
                {
                    var list = await client.Request("threads", ct:ct);
                    if (!ct.IsCancellationRequested && list.Str("instanceId") == start && list.Str("hostId") == client.Host.HostId) Catalog(list);
                }
            }, ct);
        }
        catch (Exception) when (ct.IsCancellationRequested) {}
        catch (Exception ex)
        {
            if (client == api && !ct.IsCancellationRequested)
            {
                ready = fresh = false; coalesce.Stop(); Controls();
                note.Text = "实时连接已断开，请点「刷新」重新连接。" + ex.Message;
            }
        }
        finally { if (events == watcher) events = null; watcher.Dispose(); }
    }
    long readSerial;
    async Task ReadHistory()
    {
        var client = api; var id = selected; var target = selectionVersion; var serial = ++readSerial;
        if (client == null || !Guid.TryParse(id, out _)) return;
        try
        {
            var snap = await client.Request("threads/" + id, ct:lifetime.Token);
            if (target != selectionVersion || client != api || serial != readSerial) return;
            if (snap.Str("instanceId") != instance || snap.Str("threadId") != id) throw new IOException("会话身份已变化，请刷新。");
            view = snap; fresh = ready; Render(snap);
            note.Text = !ready ? "连接已中断，请刷新。" : snap["live"]?.GetValue<bool>() == false ? "历史会话 · 在 Windows 打开后可以继续。" :
                snap.Rows("requests").Any() ? "此轮需要审批或补充信息，请在 Windows 处理。" :
                string.Join("  ·  ", new[]{ Active ? "正在运行" : "就绪",
                    snap.Flag("hasOlder") ? "显示部分历史" : "" }.Where(v => v.Length > 0));
        }
        catch when (target == selectionVersion && serial == readSerial) { fresh = false; throw; }
        finally { Controls(); }
    }
    void Remember(string? id)
    {
        var next = stored! with { Pending = id }; Keychain.Write(next); stored = next; Controls();
    }
    async Task Execute(string kind)
    {
        if (api == null || stored == null || stored.Pending != null || !ready || !fresh || writing || busy) return;
        if (kind is "send" or "steer" or "create" && !send.IsEnabled) return;
        var id = Guid.NewGuid().ToString(); var client = api; var text = draft.Text?.Trim();
        var body = new JsonObject { ["hostId"] = client.Host.HostId, ["instanceId"] = instance, ["operationId"] = id,
            ["threadId"] = selected, ["turnId"] = view.Str("activeTurnId"), ["type"] = kind };
        if (kind is "send" or "steer" or "create") body["text"] = text;
        if (kind == "create") body["location"] = "default";
        writing = true; Controls();
        try
        {
            Remember(id);
            var result = await client.Request("operations", body, lifetime.Token);
            var state = result.Str("status");
            if (state is not ("accepted" or "rejected")) throw new IOException("操作结果未确认，请核对。");
            Remember(null);
            if (state == "rejected") throw new IOException(result["result"].Str("error"));
            if (kind is "send" or "steer" or "create") draft.Text = "";
            if (kind == "create")
            {
                var newId = result["result"].Str("threadId");
                if (Guid.TryParse(newId, out _)) Select(newId, false);
                await Sync();
                if (!Guid.TryParse(newId, out _)) note.Text = "已提交创建，请在目录中查看；不会再次发送首条消息。";
            }
            else await ReadHistory();
        }
        finally { writing = false; Controls(); }
    }
    async Task Review()
    {
        if (stored?.Pending is not string id || api == null || writing || busy) return;
        writing = true; Controls();
        try
        {
            string message;
            try
            {
                var result = await api.Request("operations/" + id);
                var state = result.Str("status");
                message = state switch { "accepted" => "桥接已接受这次操作。", "rejected" => "桥接已拒绝。" + result["result"].Str("error"),
                    _ => "桥接仍未确认这次操作。请先检查 Windows 上的会话。" };
            } catch { message = "未能查到操作结果。请先检查 Windows 上的会话。"; }
            if (await Confirm("核对操作", message + "\n确认已核对后可以继续，原指令不会自动重发。", "我已核对")) Remember(null);
        } finally { writing = false; Controls(); }
    }
}

