using System.Text.Json.Nodes;

namespace Suixing;

internal sealed partial class Workspace
{
    readonly Dictionary<string, Entry> historyEntries = new();
    readonly Dictionary<string,string> projectNames = new();
    long readSerial, indexSerial;
    bool Live => view != null && view["live"]?.GetValue<bool>() != false && !Tools;
    bool Tools => view.Flag("desktopTools");
    bool TextOnly => Tools && view.Flag("canSendText");
    string SendKind => creating ? "create" : Live && Active ? "steer" : "send";
    bool Valid => ready && fresh && !busy && !writing && stored?.Pending == null;
    record Target(Bridge Client, string Instance, string Thread, long Selection, string Turn, bool DesktopTools);
    Target Here() => new(api ?? throw new IOException("电脑未连接"), instance, selected, selectionVersion, view.Str("activeTurnId"), Tools);
    void Check(Target target, bool turn = false)
    {
        if (target.Client != api || instance != target.Instance || selectionVersion != target.Selection || target.Thread != selected ||
            turn && (target.Turn != view.Str("activeTurnId") || target.DesktopTools != Tools))
            throw new IOException("会话状态已变化，请重新选择。");
    }
    void VerifyIdentity(JsonNode n, Bridge client, string expected)
    {
        if (client != api || instance != expected || n.Str("instanceId") != expected || n.Str("hostId") != client.Host.HostId)
            throw new IOException("电脑连接已变化，请刷新。");
    }
    async Task Sync()
    {
        var client = api;
        if (client == null || busy) return;
        busy = true; ready = fresh = false; events?.Cancel(); retry.Stop(); coalesce.Stop(); Controls();
        try
        {
            var status = await client.Request("status", ct:lifetime.Token);
            if (status.Str("hostId") != client.Host.HostId || status["protocolVersion"]?.GetValue<int>() != 1 ||
                !Guid.TryParseExact(status.Str("instanceId"), "D", out _)) throw new IOException("桥接身份或协议版本不匹配。");
            if (instance != status.Str("instanceId")) { pendingModel = null; cursor = 0; historyEntries.Clear(); projectNames.Clear(); }
            instance = status.Str("instanceId");
            var list = await client.Request("threads", ct:lifetime.Token);
            VerifyIdentity(list,client,instance); Catalog(list);
            ready = status.Flag("desktopConnected") && status.Flag("compatible");
            note.Text = ready ? "已连接" : status.Str("error") is { Length: > 0 } e ? e : "等待 Windows 桌面就绪…";
            if (selected.Length > 0 && ready) await ReadHistory(); else fresh = ready;
            if (manual.IsChecked != true)
            {
                var watcher = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                events = watcher; _ = Watch(client, instance, watcher);
            }
            if (ready) _ = Do(() => Index(client, instance, list));
        }
        finally { busy = false; if (!ready) ScheduleRetry(); Controls(); }
    }
    async Task Index(Bridge client, string start, JsonNode recent)
    {
        var serial = ++indexSerial;
        var projects = await client.Request("projects", ct:lifetime.Token);
        VerifyIdentity(projects, client, start); if (indexSerial != serial) return;
        projectNames.Clear(); foreach (var p in projects.Rows("projects")) projectNames[p.Str("id")] = p.Str("path") is {Length:>0} path ? path : p.Str("name");
        var index = new Dictionary<string,Entry>(); var seen = new HashSet<string>(); string next = "";
        do
        {
            if (!seen.Add(next)) throw new IOException("桥接返回了重复的历史页。");
            var page = await client.Request("thread-index" + (next == "" ? "" : "?cursor=" + Uri.EscapeDataString(next)), ct:lifetime.Token);
            VerifyIdentity(page, client, start); if (indexSerial != serial) return;
            foreach (var t in page["page"].Rows("threads"))
                if (Guid.TryParseExact(t.Str("id"), "D", out _)) { var e = AsEntry(t); index[e.Id] = e; historyEntries[e.Id] = e; }
            Catalog(lastCatalog ?? recent); next = page["page"].Str("nextCursor");
        } while (next != "");
        historyEntries.Clear(); foreach (var pair in index) historyEntries.Add(pair.Key,pair.Value);
        Catalog(lastCatalog ?? recent); SaveNavigation();
    }
    long cursor;
    void ScheduleRetry()
    {
        if (api != null && !suspended && manual.IsChecked != true && !lifetime.IsCancellationRequested) retry.Start();
    }
    async Task Watch(Bridge client, string start, CancellationTokenSource watcher)
    {
        var ct = watcher.Token;
        try
        {
            await client.Listen(start, cursor, async n =>
            {
                if (ct.IsCancellationRequested || api != client) return;
                if (n.Str("instanceId") != start) throw new IOException("Windows 桥接已重启");
                var type = n.Str("type");
                if (type is "reset" or "catalogInvalidated")
                {
                    var list = await client.Request("threads",ct:ct);
                    ct.ThrowIfCancellationRequested(); VerifyIdentity(list,client,start); Catalog(list);
                    if (type == "reset" && selected.Length > 0) await ReadHistory();
                    if (type == "catalogInvalidated") _ = Do(() => Index(client,start,list));
                }
                else if (type == "catalog" && n["data"] is { } data)
                {
                    bool wasReady = ready; ready = data.Flag("desktopConnected") && data.Flag("compatible"); Catalog(data);
                    if (!ready) fresh = false;
                    if (ready && selected != "" && (!wasReady || data.Flag("desktopTools")) && !coalesce.IsEnabled) coalesce.Start();
                    if (ready && creating) fresh = true;
                    Controls();
                }
                else if (type == "threadUpdated" && n["data"] is {} update)
                {
                    var id=update.Str("threadId");
                    UpdateAttention(id,update.Str("status"),update.Str("turnId"));
                    if (id == selected && !coalesce.IsEnabled) coalesce.Start();
                }
                if (n["sequence"]?.GetValue<long>() is long seq) cursor = type == "reset" ? seq : Math.Max(cursor, seq);
            }, ct);
        }
        catch (Exception) when (ct.IsCancellationRequested) {}
        catch (Exception) when (client == api)
        {
            ready = fresh = false; Controls(); note.Text = "连接已断开，正在重连…"; ScheduleRetry();
        }
        finally { if (events == watcher) events = null; watcher.Dispose(); }
    }
    async Task ReadHistory()
    {
        if (api == null || !Guid.TryParseExact(selected,"D",out _)) return;
        var target = Here(); var serial = ++readSerial;
        try
        {
            var snap = await target.Client.Request("threads/" + selected + "?fresh=true", ct:lifetime.Token);
            if (serial != readSerial || target.Selection != selectionVersion || target.Client != api || target.Instance != instance) return;
            if (snap.Str("threadId") != selected || snap.Str("instanceId") != instance) throw new IOException("会话身份不匹配。");
            view = snap; fresh = ready; Render(snap);
            if(IsActive && unread.Remove(selected)) { Populate(); SaveNavigation(); }
            if (snap is JsonObject obj) WriteCache(selected,obj);
            note.Text = view.Rows("requests").Any() ? "有待处理的请求" : TextOnly ? "桌面文字模式 · 可发送后续消息" :
                !Live ? "历史会话" : Active ? "正在运行 · 可发送引导或中断" : "就绪";
        }
        catch when (target.Selection == selectionVersion && serial == readSerial) { fresh = false; throw; }
        finally { Controls(); }
    }
    void Remember(string? id)
    {
        var next = stored! with { Pending = id }; Persist(next); stored = next; Controls();
    }
    async Task Execute(string kind, JsonObject? fields = null)
    {
        if (!Valid || api == null || stored == null) return;
        var target = Here();
        if (kind is "create" or "steer" or "send" && !send.IsEnabled) return;
        if ((kind is "decision" or "answer" or "edit" or "model" or "interrupt" or "steer") && !Live) return;
        var body = fields ?? new JsonObject(); var id = Guid.NewGuid().ToString();
        body["operationId"] = id; body["type"] = kind; body["hostId"] = api.Host.HostId;
        body["instanceId"] = instance; body["threadId"] = selected; body["turnId"] = target.Turn;
        if (kind is "create" or "send" or "steer") body["text"] = draft.Text?.Trim() ?? "";
        if (kind == "create") { body["location"] = draftProject == "" ? "default" : "project"; body["projectId"] = draftProject; body["title"] = draftTitle; }
        if (kind == "send" && Tools)
        {
            body["latestTurnId"] = view.Str("latestTurnId");
            if (pendingModel != null) foreach (var key in new[]{"model","effort","expectedProvider"}) body[key] = pendingModel.Str(key);
        }
        writing = true; Controls();
        try
        {
            if (kind is "send" or "steer" && ImagesForThread.Count > 0)
                body["imageIds"] = await UploadImages(target);
            Check(target,true);
            if (!ready || !fresh || stored.Pending != null) throw new IOException("会话尚未同步，请刷新。");
            Remember(id);
            var result = await api.Request("operations", body, lifetime.Token);
            var state = result.Str("status");
            if (state is not ("accepted" or "rejected")) throw new IOException("操作结果未确认，请核对。");
            Remember(null);
            if (state == "rejected") throw new IOException(result["result"].Str("error"));
            if (kind == "model" && !result["result"].Flag("applied")) throw new IOException("电脑模型已变化，请刷新后重选。");
            if (kind is "create" or "steer" or "send")
            {
                pendingModel = null; draft.Text = ""; draftImages.Remove(selected); UpdateImages(); SaveDrafts();
            }
            if (kind is "create" or "fork")
            {
                var newId = result["result"].Str("threadId");
                bool canOpen = Guid.TryParseExact(newId,"D",out _) && (kind != "fork" ||
                    result["result"].Str("status") == "created" && result["result"]?["synchronization"].Str("status") == "complete");
                if (kind=="fork" && !canOpen) { forkReceipts[selected]=result["result"]?.DeepClone() ?? new JsonObject(); SaveDrafts(); }
                if (canOpen) Select(newId,false);
                await Sync();
                if (!canOpen) note.Text = "电脑已接收，请在会话列表核对进度。";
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
            try { var r = await api.Request("operations/" + id); message = r.Str("status") switch {
                "accepted" => "桥接已接受这次操作。", "rejected" => "桥接已拒绝。" + r["result"].Str("error"), _ => "桥接仍未确认结果。" }; }
            catch { message = "未查到操作结果，请先检查 Windows 会话。"; }
            if (await Confirm("核对操作", message + "\n操作号 " + id, "我已核对")) Remember(null);
        }
        finally { writing = false; Controls(); }
    }
}
