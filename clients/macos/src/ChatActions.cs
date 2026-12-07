using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace Suixing;

internal sealed partial class Workspace
{
    JsonObject? pendingModel;
    readonly JsonObject forkReceipts = new();
    string draftProject = "", draftTitle = "";
    string ProjectLabel => draftProject == "" ? "Codex 默认目录" : projectNames.GetValueOrDefault(draftProject) ?? draftProject;
    void ConfigureFeatures()
    {
        ProjectAction.Click += async (_,_) => await Do(ChooseProject);
        ModelAction.Click += async (_,_) => await Do(ChooseModel);
        ForkAction.Click += async (_,_) => await Do(Fork);
        FilesAction.Click += async (_,_) => await Do(Browse);
        ImageAction.Click += async (_,_) => await Do(AddImages);
        UpdateAction.Click += async (_,_) => await Do(UpdateMac);
        OverviewAction.Click += async (_,_) => await Do(Overview);
        AttentionOnly.IsCheckedChanged += (_,_) => { Populate(); if(loaded) SavePreferences(); };
        ThemeMode.SelectionChanged += (_,_) => { ApplyTheme(); if (loaded) SavePreferences(); };
        MonitorMode.IsCheckedChanged += (_,_) => { if (loaded) { SavePreferences(); MonitorOtherHosts(); } };
    }
    async Task<JsonNode> ThreadData(Target t,string path)
    {
        var n = await t.Client.Request($"threads/{t.Thread}/{path}", ct:lifetime.Token);
        Check(t); VerifyIdentity(n,t.Client,t.Instance);
        if (n.Str("threadId") != t.Thread) throw new IOException("会话身份不匹配。");
        return n;
    }
    async Task ChooseModel()
    {
        var t = Here(); var catalog = await ThreadData(t,t.DesktopTools ? "models?nextMessage=true" : "models");
        var models = catalog.Rows("models").ToList();
        if (models.Count == 0) throw new IOException("电脑未提供可用模型。");
        var picker = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, ItemsSource = models.Select(m => new Choice(m.Str("id"),m.Str("name"))).ToList() };
        var effort = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        string current = pendingModel?.Str("model") ?? catalog.Str("model");
        void Strength()
        {
            var m = models[picker.SelectedIndex]; var values = m.Rows("efforts").Select(x => x.ToString()).ToList();
            var desired = pendingModel?.Str("effort") ?? catalog.Str("effort");
            effort.ItemsSource = values.Select(s => new Choice(s,s == "" ? "默认" : s)).ToList();
            effort.SelectedIndex = values.Contains(desired) ? values.IndexOf(desired) : Math.Max(0,values.IndexOf(m.Str("defaultEffort")));
        }
        picker.SelectionChanged += (_,_) => { if (picker.SelectedIndex >= 0) Strength(); };
        picker.SelectedIndex = Math.Max(0,models.FindIndex(m => m.Str("id") == current));
        if (!await Dialog("选择模型",catalog.Str("warning"),"应用",new StackPanel { Spacing=8, Children={picker,Label("思考强度"),effort} })) return;
        Check(t,true);
        if (!Valid || picker.SelectedItem is not Choice model || effort.SelectedItem is not Choice power) return;
        var fields = new JsonObject { ["model"] = model.Id, ["effort"] = power.Id, ["expectedProvider"] = catalog.Str("provider"),
            ["expectedModel"] = catalog.Str("model"), ["expectedEffort"] = catalog.Str("effort"), ["catalogInstanceId"] = t.Instance };
        if (t.DesktopTools) { pendingModel = fields; Controls(); }
        else await Execute("model",fields);
    }
    async Task ChooseProject()
    {
        var t = Here(); var data = await t.Client.Request("projects",ct:lifetime.Token); Check(t); VerifyIdentity(data,t.Client,t.Instance);
        var choices = new List<Choice> { new("","Codex 默认目录") };
        choices.AddRange(data.Rows("projects").Select(p => new Choice(p.Str("id"),p.Str("name") + "  " + p.Str("path"))));
        var list = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, ItemsSource=choices,
            SelectedIndex=Math.Max(0,choices.FindIndex(p => p.Id == draftProject)) };
        var name = new TextBox { Text=draftTitle, Watermark="会话标题（可选）", MaxLength=120 };
        if (!await Dialog("创建会话","","保存",new StackPanel { Spacing=8, Children={list,name} })) return;
        Check(t); if (list.SelectedItem is Choice project) { draftProject=project.Id; draftTitle=name.Text ?? ""; note.Text="创建位置：" + project.Text; SaveDrafts(); }
    }
    async Task Fork()
    {
        if(forkReceipts.ContainsKey(selected))
        {
            var previous=forkReceipts[selected];
            if(await Confirm("核对上次 Fork","电脑已接收上次 Fork。请在 Windows 核对工作树或会话。\n"+previous.Str("threadId"),"已核对，清除提示"))
            { forkReceipts.Remove(selected); SaveDrafts(); }
            return;
        }
        var t = Here(); var data = await ThreadData(t,"fork-context");
        if (!data.Flag("canFork") || data.Str("activeTurnId") != "") throw new IOException(data.Str("reason") is {Length:>0} why ? why : "请等待任务结束。");
        var choices = new List<Choice> { new("same-directory","使用同一工作目录") };
        if (data.Flag("canWorktree")) choices.Add(new("worktree","使用单独的 Git 工作树"));
        var pick = await Choose("Fork 会话",choices,"从当前会话创建一个分支。"); if (pick == null) return;
        Check(t,true); await Execute("fork", new() { ["latestTurnId"] = data.Str("latestTurnId"), ["environment"] = pick.Id });
    }
    Button ActionButton(string name,Func<Task> action)
    {
        var b = Btn(name); b.Classes.Add("flat"); b.HorizontalAlignment=HorizontalAlignment.Left;
        b.Click += async (_,_) => await Do(action); return b;
    }
    void MessageActions(JsonNode m,bool user)
    {
        var row = new WrapPanel { HorizontalAlignment = user ? HorizontalAlignment.Right : HorizontalAlignment.Left };
        var edit = m["editTarget"] ?? (m.Str("turnId") == view?["editTarget"].Str("turnId") ? view?["editTarget"] : null);
        if (user && (Live && edit.Flag("allowed") || TextOnly && m.Str("text").Length > 0))
            row.Children.Add(ActionButton(Live ? "编辑并重新生成" : "编辑为新消息",async () => {
                if (!Valid) return;
                var t = Here();
                var text = new TextBox { Text = m.Str("text"), MaxLength=32000, MinHeight=110, MaxHeight=260, AcceptsReturn=true, TextWrapping=TextWrapping.Wrap };
                if (!await Dialog(Live ? "编辑消息" : "编辑为新消息", Live ? "将撤回此条消息及后续轮次，从这里重新生成。已修改的文件会保留。" : "编辑后的文字将放入输入框，发送后追加到当前会话。",
                    Live ? "重新生成" : "放入输入框",text)) return;
                Check(t,true); if (string.IsNullOrWhiteSpace(text.Text)) return;
                if (t.DesktopTools) { draft.Text=text.Text; draft.Focus(); return; }
                if (text.Text.Trim() == m.Str("text")) return;
                await Execute("edit",new() { ["editTurnId"]=edit.Str("turnId"), ["editFingerprint"]=edit.Str("fingerprint"), ["text"]=text.Text.Trim(), ["editInstanceId"]=t.Instance });
            }));
        foreach (var image in m.Rows("images"))
            row.Children.Add(ActionButton(image.Str("name") is { Length:>0 } n ? n : "查看图片",async () => {
                var t = Here(); var bytes = await t.Client.Image(t.Thread,t.Instance,image.Str("id"),null,lifetime.Token); Check(t);
                await ShowImage("会话图片",bytes);
            }));
        if (m.Str("kind") == "fileChange")
            foreach (var change in m.Rows("changes"))
                if (change.Str("diff") is {Length:>0} diff)
                    row.Children.Add(ActionButton(change.Str("path"),() => ShowText(change.Str("path"),diff,0)));
        if (row.Children.Count > 0) messages.Children.Add(row);
    }
    void RequestAction(JsonNode r)
    {
        var p = r["params"]; var id = r.Str("id"); var method = r.Str("method");
        var box = new StackPanel { Spacing=6 }; messages.Children.Add(box);
        box.Children.Add(Label(p.Str("command") is {Length:>0} cmd ? cmd : p.Str("reason") is {Length:>0} why ? why : "需要你处理"));
        if (method is "item/commandExecution/requestApproval" or "item/fileChange/requestApproval")
            foreach (var choice in new[]{new Choice("accept","允许本次"),new Choice("decline","拒绝")})
                box.Children.Add(ActionButton(choice.Text,() => Execute("decision",new() { ["requestId"]=id,["decision"]=choice.Id })));
        else if (method == "item/tool/requestUserInput")
        {
            var answers = new Dictionary<string,TextBox>();
            foreach (var q in p.Rows("questions"))
            {
                box.Children.Add(Label(q.Str("question"))); var field = new TextBox { MaxLength=4000 };
                if (q.Flag("isSecret")) field.PasswordChar='●';
                answers[q.Str("id")]=field;
                foreach (var opt in q.Rows("options"))
                {
                    var b = Btn(opt.Str("label")); ToolTip.SetTip(b,opt.Str("description")); b.Click += (_,_) => field.Text=opt.Str("label"); box.Children.Add(b);
                }
                box.Children.Add(field);
            }
            box.Children.Add(ActionButton("提交回答",async () => {
                var values = new JsonObject();
                foreach (var (key,f) in answers) { if (string.IsNullOrWhiteSpace(f.Text)) throw new IOException("请回答所有问题。"); values[key]=new JsonArray(JsonValue.Create(f.Text)); }
                await Execute("answer",new() { ["requestId"]=id, ["answers"]=values });
            }));
        }
        else box.Children.Add(Label("请在电脑上处理此类请求。"));
        box.IsEnabled = Live;
    }
    internal sealed record DraftImage(string Id,string Path);
    readonly Dictionary<string,List<DraftImage>> draftImages = new();
    List<DraftImage> ImagesForThread => draftImages.GetValueOrDefault(selected) ?? [];
    JsonNode? ImageState() => System.Text.Json.JsonSerializer.SerializeToNode(draftImages);
    void RestoreImages(JsonNode? node)
    {
        if (node is not JsonObject o) return;
        foreach (var pair in o)
            if (Guid.TryParseExact(pair.Key,"D",out _) && pair.Value is JsonArray a)
                draftImages[pair.Key]=a.OfType<JsonObject>().Select(x => new DraftImage(x.Str("Id"),x.Str("Path")))
                    .Where(i => Guid.TryParseExact(i.Id,"D",out _) && Path.IsPathFullyQualified(i.Path)).Take(5).ToList();
    }
    async Task AddImages()
    {
        var t=Here();
        var picker = new FilePickerOpenOptions { Title="添加图片",AllowMultiple=true,FileTypeFilter=[new("图片"){Patterns=["*.jpg","*.jpeg","*.png","*.webp","*.gif"]}] };
        var files=await StorageProvider.OpenFilePickerAsync(picker); Check(t,true);
        var images=ImagesForThread.ToList();
        foreach (var file in files)
        {
            var path=file.TryGetLocalPath() ?? throw new IOException("请选择本地图片。");
            if (new FileInfo(path).Length is < 1 or > 10*1024*1024) throw new IOException("每张图片上限为 10 MB。");
            images.Add(new(Guid.NewGuid().ToString(),path));
        }
        if (images.Count>5) throw new IOException("每条消息最多 5 张图片。");
        draftImages[selected]=images; SaveDrafts(); UpdateImages(); Controls();
    }
    void UpdateImages()
    {
        Attachments.Children.Clear();
        foreach (var item in ImagesForThread)
        {
            var b=Btn(Path.GetFileName(item.Path)+" ×"); ToolTip.SetTip(b,"移除图片"); b.Click += (_,_) => {
                if (writing) return; ImagesForThread.Remove(item); SaveDrafts(); UpdateImages(); Controls(); };
            Attachments.Children.Add(b);
        }
    }
    async Task<JsonArray> UploadImages(Target t)
    {
        if (!Live) throw new IOException("图片发送需要桌面实时连接。");
        var ids=new JsonArray();
        foreach (var image in ImagesForThread)
        {
            await using var input=File.OpenRead(image.Path);
            if (input.Length is < 1 or > 10*1024*1024) throw new IOException("图片大小已变化，请重新选择。");
            byte[] bytes=new byte[input.Length]; await input.ReadExactlyAsync(bytes,lifetime.Token);
            var identity = System.Text.Encoding.UTF8.GetBytes($"{t.Client.Host.HostId}/{t.Instance}/{t.Thread}/{image.Id}");
            var hash = System.Security.Cryptography.SHA256.HashData(identity);
            var uploadId = new Guid(hash.AsSpan(0,16)).ToString();
            Check(t,true); await t.Client.Image(t.Thread,t.Instance,uploadId,bytes,lifetime.Token); ids.Add(uploadId);
        }
        return ids;
    }
}
