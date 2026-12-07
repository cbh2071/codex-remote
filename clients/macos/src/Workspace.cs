using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using System.Text.Json.Nodes;
using Avalonia.Threading;

namespace Suixing;

internal sealed partial class Workspace : Window
{
    TextBlock title => ChatTitle;
    TextBlock note => StatusNote;
    TextBox draft => DraftField;
    TextBox filter => FilterField;
    ListBox threads => ThreadList;
    CheckBox manual => ManualMode;
    StackPanel messages => Transcript;
    ScrollViewer scroll => TranscriptScroll;
    Button create => CreateAction;
    Button connect => ConnectAction;
    Button refresh => RefreshAction;
    Button send => SendAction;
    Button stop => StopAction;
    Button activate => ActivateAction;
    Button reconcile => ReviewAction;
    readonly Dictionary<string,string> drafts = new();
    Bridge? api;
    Saved? stored;
    string instance = "", selected = "", catalogSignature = "", messageSignature = "";
    bool ready, fresh, busy, writing, rebuilding, creating;
    long selectionVersion;
    JsonNode? view;
    List<Entry> entries = [];
    readonly CancellationTokenSource lifetime = new();
    CancellationTokenSource? events;
    readonly DispatcherTimer coalesce = new() { Interval = TimeSpan.FromSeconds(4) };
    readonly DispatcherTimer retry = new() { Interval = TimeSpan.FromSeconds(4) };
    readonly DispatcherTimer saveTimer = new() { Interval = TimeSpan.FromMilliseconds(450) };
    readonly DispatcherTimer idle = new() { Interval = TimeSpan.FromSeconds(30) };
    bool loaded, suspended;
    record Entry(string Id, string Name, string Project,string Status="",string LastTurn="") { public override string ToString() => Name; }
    record ProjectRow(string Key, string Title, bool Closed);
    readonly HashSet<string> collapsed = new(StringComparer.OrdinalIgnoreCase);
    static TextBlock Label(string s, double size = 14) => new() { Text = s, FontSize = size, TextWrapping = TextWrapping.Wrap };
    static Button Btn(string s) => new() { Content = s, CornerRadius = new CornerRadius(8) };
    static StackPanel Row(params Control[] controls)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var c in controls) p.Children.Add(c);
        return p;
    }
    public Workspace()
    {
        InitializeComponent();
        ConfigureAppearance();
        ConfigureFeatures();
        KeyDown += (_, e) =>
        {
            if (e.Handled || e.KeyModifiers != KeyModifiers.Meta) return;
            if (e.Key == Key.K) { RailPanel.IsVisible = true; filter.Focus(); filter.SelectAll(); }
            else if (e.Key == Key.B) RailPanel.IsVisible = !RailPanel.IsVisible;
            else if (e.Key == Key.N && create.IsEnabled) StartDraft();
            else return;
            e.Handled = true;
        };
        connect.Click += async (_,_) => await Do(ConfigureHost);
        refresh.Click += async (_,_) => await Do(Sync);
        manual.IsCheckedChanged += async (_,_) => {
            if (!loaded) return;
            SavePreferences(); MonitorOtherHosts();
            if (manual.IsChecked == true) { events?.Cancel(); coalesce.Stop(); retry.Stop(); }
            else if (api != null) await Do(Sync);
        };
        create.Click += (_,_) => StartDraft();
        send.Click += async (_,_) => await Do(() => Execute(SendKind));
        stop.Click += async (_,_) => await Do(async () => {
            var turn = view.Str("activeTurnId"); var thread = selected;
            if (await Confirm("中断任务", "中断 Windows 上这个会话的当前轮次？", "中断") && selected == thread && view.Str("activeTurnId") == turn)
                await Execute("interrupt");
        });
        activate.Click += async (_,_) => await Do(() => Execute("activate"));
        reconcile.Click += async (_,_) => await Do(Review);
        filter.TextChanged += (_,_) => Populate();
        threads.SelectionChanged += async (_,_) => {
            if (rebuilding) return;
            if (threads.SelectedItem is ProjectRow group)
            {
                if (!collapsed.Remove(group.Key)) collapsed.Add(group.Key);
                Populate();
                return;
            }
            if (threads.SelectedItem is not Entry e) return;
            Select(e.Id, false); await Do(ReadHistory);
        };
        draft.TextChanged += (_,_) => { if (cache != null) { saveTimer.Stop(); saveTimer.Start(); } Controls(); };
        draft.KeyDown += async (_,e) => { if (e.Key == Key.Enter && e.KeyModifiers.HasFlag(KeyModifiers.Meta) && send.IsEnabled)
            { e.Handled = true; await Do(() => Execute(SendKind)); } };
        coalesce.Tick += async (_,_) => { coalesce.Stop(); await Do(ReadHistory); };
        saveTimer.Tick += (_,_) => SaveDrafts();
        retry.Tick += async (_,_) => { retry.Stop(); if (!busy && !writing && !suspended) await Do(Sync); else if (!suspended) ScheduleRetry(); };
        Deactivated += (_,_) => { if (loaded && MonitorMode.IsChecked != true) idle.Start(); };
        idle.Tick += (_,_) => { if (IsActive || MonitorMode.IsChecked == true) { idle.Stop(); return; }
            if (busy || writing || OwnedWindows.Count != 0) return;
            idle.Stop(); suspended = true; events?.Cancel(); retry.Stop(); coalesce.Stop(); fresh = false; Controls(); };
        Activated += async (_,_) => { idle.Stop(); if (suspended) { suspended = false; if (!busy && !writing) await Do(Sync); } };
        Closed += (_,_) => { SaveDrafts(); idle.Stop(); retry.Stop(); coalesce.Stop(); lifetime.Cancel(); otherMonitors?.Cancel(); events?.Cancel(); api?.Dispose(); network.Dispose(); };
        Opened += async (_,_) => await Do(async () => {
#if DEBUG
            if (Environment.GetEnvironmentVariable("SUIXING_RENDER_DIR") is { Length: > 0 } directory)
            {
                await CaptureExample(directory);
                return;
            }
#endif
            if (!OperatingSystem.IsMacOS()) { note.Text = "请在 macOS 上配对电脑。"; return; }
            LoadPreferences(); loaded = true; devices = Keychain.Load();
            Attach(devices.Hosts.Find(x => x.Host.HostId == devices.Active) ?? devices.Hosts.FirstOrDefault());
            if (stored != null) await Sync();
        });
        Controls();
    }
    bool Active => view.Str("activeTurnId").Length > 0;
    async Task Do(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) when (!lifetime.IsCancellationRequested) { note.Text = ex.Message; }
        catch (OperationCanceledException) { }
        finally { Controls(); }
    }
    void Controls()
    {
        UpdateAppearance();
        var images = ImagesForThread.Count;
        send.IsEnabled = Valid && (creating || Live || TextOnly && images == 0) &&
            (!string.IsNullOrWhiteSpace(draft.Text) || Live && images > 0);
        draft.IsEnabled = !writing && (creating || selected != "");
        stop.IsVisible = Live && Active; stop.IsEnabled = Valid;
        activate.IsVisible = view != null && !Live && !Tools; activate.IsEnabled = Valid;
        FilesAction.IsVisible = ForkAction.IsVisible = selected.Length > 0;
        FilesAction.IsEnabled = ready && fresh && !busy && !writing; ForkAction.IsEnabled = Valid && !Active;
        ModelAction.IsVisible = view != null; ModelAction.IsEnabled = Valid && (Tools || Live);
        ImageAction.IsVisible = selected.Length > 0 && !Tools; ImageAction.IsEnabled = Valid && Live && images < 5;
        ProjectAction.IsVisible = creating; ProjectAction.IsEnabled = Valid;
        reconcile.IsVisible = stored?.Pending != null; reconcile.IsEnabled = !writing && !busy;
        threads.IsEnabled = !writing; create.IsEnabled = ready && !busy && !writing;
        manual.IsEnabled = !busy && !writing;
        connect.IsEnabled = !busy && !writing; refresh.IsEnabled = api != null && !busy && !writing;
    }
    void StartDraft()
    {
        rebuilding = true;
        threads.SelectedIndex = -1;
        rebuilding = false;
        Select("", true);
        draft.Focus();
    }
    void Select(string id, bool newChat)
    {
        drafts[creating ? "new" : selected] = draft.Text ?? "";
        selectionVersion++; selected = id; creating = newChat; view = null; fresh = newChat && ready;
        messageSignature = ""; messages.Children.Clear();
        title.Text = newChat ? "新会话" : entries.FirstOrDefault(e => e.Id == id)?.Name ?? "随行";
        pendingModel = null;
        note.Text = newChat ? "创建位置：" + ProjectLabel : "正在读取会话…";
        if (!newChat && Guid.TryParseExact(id,"D",out _) && cache?.Read(id) is { } cached && cached.Str("threadId") == id)
        { view = cached; Render(cached); note.Text = "上次同步的聊天 · 等待更新"; }
        UpdateImages(); SaveNavigation();
        draft.Text = drafts.GetValueOrDefault(newChat ? "new" : id, ""); Controls();
    }
    void Populate()
    {
        rebuilding = true;
        try {
            var list = entries.Where(e => (AttentionOnly.IsChecked!=true || e.Status is "active" or "needsInput") &&
                (e.Name + " " + e.Project).Contains(filter.Text ?? "", StringComparison.OrdinalIgnoreCase)).ToList();
            var items = new List<object>();
            foreach (var group in list.GroupBy(e => e.Project.TrimEnd('\\', '/'), StringComparer.OrdinalIgnoreCase))
            {
                var project = group.Key.Split('\\', '/').LastOrDefault();
                bool closed = collapsed.Contains(group.Key) && string.IsNullOrWhiteSpace(filter.Text);
                items.Add(new ProjectRow(group.Key, string.IsNullOrWhiteSpace(project) ? "其他会话" : project, closed));
                if (!closed) items.AddRange(group);
            }
            threads.ItemsSource = items;
            threads.SelectedItem = list.FirstOrDefault(e => e.Id == selected);
        } finally { rebuilding = false; }
    }
    JsonNode? lastCatalog;
    Entry AsEntry(JsonNode t) => new(t.Str("id"),t.Str("title") is { Length:>0 } name ? name : "未命名会话",
        projectNames.GetValueOrDefault(t.Str("projectId")) ?? t.Str("cwd"),StatusOf(t),t.Str("latestTurnId"));
    void SaveNavigation()
    {
        if (cache == null) return;
        WriteCache("navigation",new() { ["selected"] = selected, ["threads"] = new JsonArray(entries.Take(200).Select(e =>
            (JsonNode)new JsonObject { ["id"] = e.Id, ["title"] = e.Name, ["cwd"] = e.Project,["status"]=e.Status,["latestTurnId"]=e.LastTurn }).ToArray()),
            ["unread"]=System.Text.Json.JsonSerializer.SerializeToNode(unread) });
    }
    void Catalog(JsonNode n)
    {
        lastCatalog = n; NotifyCatalog(n);
        var list = n.Rows("threads").Where(t => Guid.TryParse(t.Str("id"), out _))
            .Select(AsEntry).Select(e => historyEntries.TryGetValue(e.Id,out var indexed) && indexed.Project != "" ?
                e with { Project = indexed.Project } : e).Concat(historyEntries.Values).DistinctBy(e => e.Id).ToList();
        var signature = string.Join("\n", list.Select(e => e.Id + e.Name + e.Project + e.Status + unread.ContainsKey(e.Id)));
        if (signature == catalogSignature) return;
        entries = list; catalogSignature = signature; Populate(); SaveNavigation();
    }
    void Render(JsonNode snap)
    {
        var rendered = string.Concat(snap["messages"]?.ToJsonString(), snap["requests"]?.ToJsonString(), Live, Tools, snap.Str("instanceId"));
        if (rendered == messageSignature) return;
        bool bottom = messages.Children.Count == 0 || scroll.Offset.Y + scroll.Viewport.Height >= scroll.Extent.Height - 75;
        var previous = scroll.Offset;
        messageSignature = rendered; messages.Children.Clear();
        foreach (var m in snap.Rows("messages")) {
            var kind = m.Str("kind");
            var user = kind is "user" or "userMessage" or "steeringUserMessage";
            string name = user ? "你" : kind switch { "agentMessage" => "Codex", "reasoning" => "思考摘要", "commandExecution" => "命令", "fileChange" => "文件变更", _ => kind };
            var txt = m.Str("text");
            if (kind == "commandExecution") txt = string.Join("\n", new[] {m.Str("command"),m.Str("output")}.Where(s=>s.Length>0));
            if (kind == "fileChange" && txt.Length == 0) txt = string.Join("\n", m.Rows("changes").Select(c => c.Str("path")));
            if (txt.Length == 0 && m.Rows("images").Any()) txt = "［图片］";
            if (txt.Length == 0) continue;
            messages.Children.Add(MessageView(kind, name, txt, user, m.Str("id")));
            MessageActions(m,user);
        }
        foreach (var request in snap.Rows("requests")) RequestAction(request);
        Dispatcher.UIThread.Post(() => { if (bottom) scroll.ScrollToEnd(); else scroll.Offset = previous; }, DispatcherPriority.Loaded);
    }
}

