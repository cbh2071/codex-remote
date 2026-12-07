using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;

namespace Suixing;

internal sealed partial class Workspace
{
    async Task<JsonNode> FileRequest(Target t,string route,JsonObject fields)
    {
        fields["hostId"]=t.Client.Host.HostId; fields["instanceId"]=t.Instance;
        var result=await t.Client.Request($"threads/{t.Thread}/{route}",fields,lifetime.Token); Check(t);
        return result;
    }
    async Task OpenLink(string messageId,string link)
    {
        if (Uri.TryCreate(link,UriKind.Absolute,out var url) && url.Scheme is "https" or "http" && url.UserInfo.Length==0)
        { await Launcher.LaunchUriAsync(url); return; }
        var file=await FileRequest(Here(),"preview",new(){["messageId"]=messageId,["link"]=link});
        await ShowFile(file);
    }
    async Task Browse()
    {
        var t=Here(); string path="",tab="list";
        var window=new Window { Title="项目侧栏", Width=580, Height=550, WindowStartupLocation=WindowStartupLocation.CenterOwner };
        var location=Label(""); var items=new ListBox(); var up=Btn("上一级");
        var open=Btn("打开"); var files=Btn("文件"); var side=Btn("侧边聊天"); var agents=Btn("子智能体");
        var bar=Row(files,side,agents); var footer=Row(up,open);
        var grid=new Grid {Margin=new Thickness(15), RowDefinitions=new("Auto,Auto,*,Auto"),RowSpacing=8};
        grid.Children.Add(bar); grid.Children.Add(location); Grid.SetRow(location,1);
        grid.Children.Add(items); Grid.SetRow(items,2); grid.Children.Add(footer); Grid.SetRow(footer,3); window.Content=grid;
        long revision=0; bool closed=false;
        async Task Load()
        {
            var version=++revision; items.ItemsSource=null; open.IsEnabled=false; up.IsEnabled=tab=="list" && path.Length>0;
            location.Text=tab=="list" ? path=="" ? "项目根目录" : path : tab=="sideChat" ? "侧边聊天" : "子智能体";
            try
            {
                var data=await FileRequest(t,"sidebar",new(){["action"]=tab=="list" ? "list" : "children",["path"]=path});
                if (closed || version!=revision) return;
                var rows=data.Rows("entries").Where(x=>tab=="list" || x.Str("kind")==tab).Select(x=>new Choice(
                    tab!="list" ? x.Str("id") : (x.Flag("directory") ? "dir/" : "file/")+x.Str("name"),
                    (x.Flag("directory") ? "▸ " : "")+(x.Str("name") is {Length:>0} name ? name : x.Str("id")))).ToList();
                items.ItemsSource=rows; if (rows.Count==0) location.Text+=" · 空";
                if (data.Flag("truncated")) location.Text+=" · 显示前 2000 项";
            }
            catch(Exception e) { if (!closed && version==revision) location.Text=e.Message; }
        }
        async Task OpenItem()
        {
            if(items.SelectedItem is not Choice pick) return;
            try
            {
                Check(t);
                if(tab!="list")
                {
                    if(!Guid.TryParseExact(pick.Id,"D",out _)) return;
                    window.Close(); Select(pick.Id,false); Populate(); await ReadHistory(); return;
                }
                var name=pick.Id[(pick.Id.IndexOf('/')+1)..]; var child=path=="" ? name : path+"/"+name;
                if(pick.Id.StartsWith("dir/",StringComparison.Ordinal)) { path=child; await Load(); return; }
                var version=revision; var file=await FileRequest(t,"sidebar",new(){["action"]="open",["path"]=child});
                if(!closed && version==revision) await ShowFile(file,window);
            }
            catch(Exception e) { if(!closed) location.Text=e.Message; }
        }
        files.Click+=async (_,_)=>{tab="list"; await Load();}; side.Click+=async (_,_)=>{tab="sideChat"; await Load();};
        agents.Click+=async (_,_)=>{tab="agent"; await Load();}; up.Click+=async (_,_)=>{var i=path.LastIndexOf('/'); path=i<0 ? "" : path[..i]; await Load();};
        items.SelectionChanged+=(_,_)=>open.IsEnabled=items.SelectedItem is Choice;
        items.DoubleTapped+=async (_,_)=>await OpenItem(); open.Click+=async (_,_)=>await OpenItem();
        window.Opened+=async (_,_)=>await Load(); window.Closed+=(_,_)=>closed=true; await window.ShowDialog(this);
    }
    async Task PreviewWindow(string title,Control content, Window? owner=null)
    {
        var win=new Window {Title=title,Width=750,Height=560,Content=content,WindowStartupLocation=WindowStartupLocation.CenterOwner};
        await win.ShowDialog(owner ?? this);
    }
    Task ShowText(string name,string text,int line,Window? owner=null)
    {
        if(name.EndsWith(".md",StringComparison.OrdinalIgnoreCase) && line==0)
            return PreviewWindow(name,new ScrollViewer { Content=new Border { Padding=new Thickness(16),Child=Prose(text) } },owner);
        var box=new TextBox { Text=text, IsReadOnly=true, AcceptsReturn=true, FontFamily=Mono, Margin=new Thickness(10) };
        box.AttachedToVisualTree+=(_,_)=>Avalonia.Threading.Dispatcher.UIThread.Post(()=>{
            int offset=0;
            for(int i=1;i<line;i++){int next=text.IndexOf('\n',offset); if(next<0) break; offset=next+1;}
            box.Focus(); box.CaretIndex=offset;
        });
        return PreviewWindow(name,box,owner);
    }
    async Task ShowImage(string name,byte[] bytes,Window? owner=null)
    {
        using var input=new MemoryStream(bytes); using var bitmap=new Bitmap(input);
        await PreviewWindow(name,new Image {Source=bitmap,Stretch=Avalonia.Media.Stretch.Uniform},owner);
    }
    async Task ShowFile(JsonNode file,Window? owner=null)
    {
        var name=Path.GetFileName(file.Str("name")); var mime=file.Str("mime");
        if(mime=="text/plain") { await ShowText(name,file.Str("text"),file["line"]?.GetValue<int>() ?? 0,owner); return; }
        var bytes=Convert.FromBase64String(file.Str("data"));
        if(mime.StartsWith("image/",StringComparison.Ordinal)) { await ShowImage(name,bytes,owner); return; }
        var ext=Path.GetExtension(name).ToLowerInvariant();
        if(ext is not (".pdf" or ".xlsx" or ".docx" or ".pptx")) throw new IOException("不支持此文档类型。");
        var dir=Path.Combine(Path.GetTempPath(),"org.suixing.mac.previews"); Directory.CreateDirectory(dir);
        foreach (var stale in new DirectoryInfo(dir).EnumerateFiles()) if(stale.LastWriteTimeUtc<DateTime.UtcNow.AddDays(-1)) stale.Delete();
        var path=Path.Combine(dir,Guid.NewGuid().ToString()+ext); await File.WriteAllBytesAsync(path,bytes,lifetime.Token);
        var local=await StorageProvider.TryGetFileFromPathAsync(path);
        if(local==null || !await Launcher.LaunchFileAsync(local)) throw new IOException("系统没有打开此文档的应用。");
    }
}
