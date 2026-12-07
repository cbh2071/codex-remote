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
    record Entry(string Id, string Name, string Project) { public override string ToString() => Name; }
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
            if (manual.IsChecked == true) { events?.Cancel(); coalesce.Stop(); }
            else if (api != null) await Do(Sync);
        };
        create.Click += (_,_) => StartDraft();
        send.Click += async (_,_) => await Do(() => Execute(creating ? "create" : Active ? "steer" : "send"));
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
        draft.TextChanged += (_,_) => Controls();
        draft.KeyDown += async (_,e) => { if (e.Key == Key.Enter && e.KeyModifiers.HasFlag(KeyModifiers.Meta) && send.IsEnabled)
            { e.Handled = true; await Do(() => Execute(creating ? "create" : Active ? "steer" : "send")); } };
        coalesce.Tick += async (_,_) => { coalesce.Stop(); await Do(ReadHistory); };
        Closed += (_,_) => { coalesce.Stop(); lifetime.Cancel(); events?.Cancel(); api?.Dispose(); };
        Opened += async (_,_) => await Do(async () => {
#if DEBUG
            if (Environment.GetEnvironmentVariable("SUIXING_RENDER_DIR") is { Length: > 0 } directory)
            {
                await CaptureExample(directory);
                return;
            }
#endif
            if (!OperatingSystem.IsMacOS()) { note.Text = "请在 macOS 上配对电脑。"; return; }
            stored = Keychain.Load();
            if (stored != null) { Attach(stored); await Sync(); }
            else note.Text = "在 Windows 随行桥接里复制配对码，然后点左侧「配对电脑」。";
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
        bool valid = ready && fresh && !busy && !writing && stored?.Pending == null;
        bool live = view != null && view["live"]?.GetValue<bool>() != false;
        bool requests = view.Rows("requests").Any();
        UpdateAppearance();
        send.IsEnabled = valid && (creating || live && !requests) && !string.IsNullOrWhiteSpace(draft.Text);
        draft.IsEnabled = !writing && (creating || live);
        stop.IsVisible = live && Active; stop.IsEnabled = valid;
        activate.IsVisible = view != null && !live; activate.IsEnabled = valid;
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
        note.Text = newChat ? "将在 Windows 的默认工作目录创建会话。" : "正在读取会话…";
        draft.Text = drafts.GetValueOrDefault(newChat ? "new" : id, ""); Controls();
    }
    void Populate()
    {
        rebuilding = true;
        try {
            var list = entries.Where(e => (e.Name + " " + e.Project).Contains(filter.Text ?? "", StringComparison.OrdinalIgnoreCase)).ToList();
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
    void Catalog(JsonNode n)
    {
        var list = n.Rows("threads").Where(t => Guid.TryParse(t.Str("id"), out _))
            .Select(t => new Entry(t.Str("id"), t.Str("title") is {Length:>0} s ? s : "未命名会话", t.Str("cwd"))).ToList();
        var signature = string.Join("\n", list.Select(e => e.Id + e.Name + e.Project));
        if (signature == catalogSignature) return;
        entries = list; catalogSignature = signature; Populate();
    }
    void Render(JsonNode snap)
    {
        var rendered = snap["messages"]?.ToJsonString() ?? "";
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
            messages.Children.Add(MessageView(kind, name, txt, user));
        }
        Dispatcher.UIThread.Post(() => { if (bottom) scroll.ScrollToEnd(); else scroll.Offset = previous; }, DispatcherPriority.Loaded);
    }
}

