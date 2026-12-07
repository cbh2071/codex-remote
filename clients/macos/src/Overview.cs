using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;

namespace Suixing;

internal sealed partial class Workspace
{
    sealed record OverviewRow(Saved Device,Entry Thread)
    {
        public override string ToString() => $"{Device.Host.Name}  ·  {Thread.Project.Split('/','\\').LastOrDefault()}  ·  {Thread.Name}";
    }
    async Task Overview()
    {
        if(busy || writing) return;
        var window=new Window { Title="全部关注",Width=640,Height=540,WindowStartupLocation=WindowStartupLocation.CenterOwner };
        using var cancel=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var rows=new List<OverviewRow>(); var status=Label(""); var filterBox=new TextBox {Watermark="搜索电脑、项目或会话"};
        var attention=new CheckBox {Content="只看运行中 / 待处理",IsChecked=AttentionOnly.IsChecked};
        var list=new ListBox(); var open=Btn("打开会话"); open.IsEnabled=false; var reload=Btn("刷新");
        var grid=new Grid { Margin=new Thickness(16), RowSpacing=8, RowDefinitions=new("Auto,Auto,Auto,*,Auto") };
        Control[] elements=[filterBox,attention,status,list,Row(reload,open)];
        for(int i=0;i<elements.Length;i++){grid.Children.Add(elements[i]); Grid.SetRow(elements[i],i);}
        window.Content=grid; OverviewRow? chosen=null;
        void Display()
        {
            list.ItemsSource=rows.Where(r=>(attention.IsChecked!=true || r.Thread.Status is "active" or "needsInput") &&
                r.ToString().Contains(filterBox.Text ?? "",StringComparison.OrdinalIgnoreCase)).ToList();
        }
        var followed=devices.Hosts.Where(s=>s.Followed!=false).ToList();
        foreach(var s in followed)
            if(s.CacheKey!=null && new LocalState(s).Read("navigation") is {} nav)
                rows.AddRange(nav.Rows("threads").Select(n=>new OverviewRow(s,new(n.Str("id"),n.Str("title"),n.Str("cwd"),StatusOf(n)))));
        async Task RefreshOverview()
        {
            reload.IsEnabled=false; var issues=new List<string>(); var online=0; status.Text="正在读取已关注的电脑…";
            async Task Read(Saved s)
            {
                try
                {
                    using var client=new Bridge(s.Host,s.Host.PeerId!=null ? network.Start() : null);
                    var data=await client.Request("threads",ct:cancel.Token);
                    if(data.Str("hostId")!=s.Host.HostId || !Guid.TryParseExact(data.Str("instanceId"),"D",out _)) throw new IOException("电脑身份不匹配");
                    var names=new Dictionary<string,string>(); var collected=new Dictionary<string,Entry>();
                    var projects=await client.Request("projects",ct:cancel.Token);
                    void Verify(JsonNode n) { if(n.Str("hostId")!=s.Host.HostId || n.Str("instanceId")!=data.Str("instanceId")) throw new IOException("连接已变化"); }
                    Verify(projects); foreach(var p in projects.Rows("projects")) names[p.Str("id")]=p.Str("name");
                    void Add(JsonNode n)
                    {
                        var id=n.Str("id"); if(!Guid.TryParseExact(id,"D",out _)) return;
                        collected[id]=new(id,n.Str("title"),names.GetValueOrDefault(n.Str("projectId")) ?? n.Str("cwd"),StatusOf(n));
                    }
                    var seen=new HashSet<string>(); string cursor="";
                    do
                    {
                        if(!seen.Add(cursor)) throw new IOException("重复的历史页");
                        var page=await client.Request("thread-index"+(cursor=="" ? "" : "?cursor="+Uri.EscapeDataString(cursor)),ct:cancel.Token);
                        Verify(page); foreach(var n in page["page"].Rows("threads")) Add(n); cursor=page["page"].Str("nextCursor");
                    } while(cursor!="");
                    foreach(var n in data.Rows("threads"))
                    {
                        if(collected.TryGetValue(n.Str("id"),out var entry)) collected[entry.Id]=entry with {Status=StatusOf(n)};
                        else Add(n);
                    }
                    cancel.Token.ThrowIfCancellationRequested();
                    rows.RemoveAll(r=>r.Device.Host.HostId==s.Host.HostId); rows.AddRange(collected.Values.Select(e=>new OverviewRow(s,e))); online++; Display();
                }
                catch(Exception e) when(!cancel.IsCancellationRequested) { issues.Add(s.Host.Name+"："+e.Message); }
                catch(OperationCanceledException) {}
            }
            await Task.WhenAll(followed.Select(Read));
            if(!cancel.IsCancellationRequested){status.Text=$"{online} / {followed.Count} 台电脑在线  "+string.Join("  ",issues); reload.IsEnabled=true;}
        }
        void Open(){if(list.SelectedItem is OverviewRow r){chosen=r;window.Close();}}
        list.SelectionChanged+=(_,_)=>open.IsEnabled=list.SelectedItem!=null;
        list.DoubleTapped+=(_,_)=>Open(); open.Click+=(_,_)=>Open(); reload.Click+=async (_,_)=>await RefreshOverview();
        attention.IsCheckedChanged+=(_,_)=>Display(); filterBox.TextChanged+=(_,_)=>Display();
        window.Closed+=(_,_)=>cancel.Cancel(); window.Opened+=async (_,_)=>{Display(); await RefreshOverview();};
        await window.ShowDialog(this);
        if(chosen==null) return;
        if(stored?.Host.HostId!=chosen.Device.Host.HostId) Attach(chosen.Device);
        Select(chosen.Thread.Id,false); Populate(); await Sync();
    }
}
