using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Avalonia.Styling;
using Avalonia.Platform.Storage;

namespace Suixing;

internal sealed partial class Workspace
{
    static string SettingsFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"org.suixing.mac","preferences.json");
    void LoadPreferences()
    {
        if (!File.Exists(SettingsFile)) return;
        try
        {
            var p=JsonNode.Parse(File.ReadAllText(SettingsFile));
            manual.IsChecked=p.Flag("manual"); MonitorMode.IsChecked=p.Flag("monitor"); AttentionOnly.IsChecked=p.Flag("attention"); ThemeMode.SelectedIndex=Math.Clamp(p?["theme"]?.GetValue<int>() ?? 0,0,2);
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException) { note.Text="无法读取显示设置。"; }
    }
    void ApplyTheme() => RequestedThemeVariant=ThemeMode.SelectedIndex switch {1=>ThemeVariant.Light,2=>ThemeVariant.Dark,_=>ThemeVariant.Default};
    void SavePreferences()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsFile)!);
        var value=new JsonObject { ["manual"]=manual.IsChecked==true,["monitor"]=MonitorMode.IsChecked==true,["attention"]=AttentionOnly.IsChecked==true,["theme"]=ThemeMode.SelectedIndex };
        File.WriteAllText(SettingsFile+".tmp",value.ToJsonString()); File.Move(SettingsFile+".tmp",SettingsFile,true);
    }
    readonly Dictionary<string,string> noticed = new();
    readonly Dictionary<string,string> unread = new();
    static string StatusOf(JsonNode n) => n["status"] is JsonObject s ? s.Str("type") : n.Str("status");
    void NotifyCatalog(JsonNode catalog)
    {
        foreach(var t in catalog.Rows("threads")) UpdateAttention(t.Str("id"),StatusOf(t),t.Str("latestTurnId"));
    }
    void UpdateAttention(string key,string status,string turn)
    {
            if(key=="" || status=="") return;
            var old=noticed.GetValueOrDefault(key); noticed[key]=status;
            if(old==null || old==status) return;
            if (status!="needsInput" && !(old is "active" or "needsInput" && status is "completed" or "failed" or "interrupted")) return;
            if (selected!=key || !IsActive) { unread[key]=turn; Populate(); SaveNavigation(); }
            if(IsActive || MonitorMode.IsChecked!=true || !OperatingSystem.IsMacOS()) return;
            NotifyMac(status);
    }
    static void NotifyMac(string status)
    {
            var info=new ProcessStartInfo("/usr/bin/osascript") { UseShellExecute=false };
            info.ArgumentList.Add("-e"); info.ArgumentList.Add(status=="needsInput" ?
                "display notification \"有一个会话需要处理\" with title \"Codex 随行\"" : "display notification \"有一个任务已结束\" with title \"Codex 随行\"");
            using var p=Process.Start(info);
    }
    CancellationTokenSource? otherMonitors;
    void MonitorOtherHosts()
    {
        otherMonitors?.Cancel();
        if(!loaded || manual.IsChecked==true || MonitorMode.IsChecked!=true || stored==null) return;
        var watcher=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token); otherMonitors=watcher;
        _=Run();
        async Task Run()
        {
            try { await Task.WhenAll(devices.Hosts.Where(s=>s.Followed!=false && s.Host.HostId!=stored.Host.HostId)
                .Select(s=>MonitorHost(s,watcher.Token))); }
            catch(OperationCanceledException) when(watcher.IsCancellationRequested) {}
            finally { if(otherMonitors==watcher) otherMonitors=null; watcher.Dispose(); }
        }
    }
    async Task MonitorHost(Saved saved,CancellationToken ct)
    {
        var prior=new Dictionary<string,string>();
        string instance=""; long sequence=0; int delay=1;
        while(!ct.IsCancellationRequested)
        {
            try
            {
                using var bridge=new Bridge(saved.Host,saved.Host.PeerId==null ? null : network.Start());
                var status=await bridge.Request("status",ct:ct);
                if(status.Str("hostId")!=saved.Host.HostId || !Guid.TryParse(status.Str("instanceId"),out _)) throw new IOException("电脑身份不匹配");
                if(status.Str("instanceId")!=instance){instance=status.Str("instanceId");prior.Clear();sequence=0;}
                await bridge.Listen(instance,sequence,n=>{
                    ct.ThrowIfCancellationRequested();
                    if(n.Str("instanceId")!=instance) throw new IOException("桥接已重启");
                    void Track(string id,string value)
                    {
                        if(value=="" || id=="") return;
                        var old=prior.GetValueOrDefault(id); prior[id]=value;
                        if(old!=null && old!=value && (value=="needsInput" || old is "active" or "needsInput" && value is "completed" or "failed" or "interrupted"))
                            NotifyMac(value);
                    }
                    if(n.Str("type")=="catalog") foreach(var row in n["data"].Rows("threads")) Track(row.Str("id"),StatusOf(row));
                    if(n.Str("type")=="threadUpdated") Track(n["data"].Str("threadId"),n["data"].Str("status"));
                    sequence=n["sequence"]?.GetValue<long>() ?? sequence; delay=1; return Task.CompletedTask;
                },ct);
            }
            catch(Exception) when(!ct.IsCancellationRequested) { await Task.Delay(TimeSpan.FromSeconds(delay),ct); delay=Math.Min(30,delay*2); }
        }
    }
    static readonly HttpClient releases = new() { Timeout=TimeSpan.FromMinutes(5), DefaultRequestHeaders={ { "User-Agent","Suixing-Mac-Controller" } } };
    internal static (Version Version,JsonNode Asset)? MacRelease(JsonNode row,string assetName)
    {
        const string prefix="macos-v"; var tag=row.Str("tag_name");
        if(row.Flag("draft") || row.Flag("prerelease") || !tag.StartsWith(prefix,StringComparison.Ordinal) ||
            !Version.TryParse(tag[prefix.Length..],out var v)) return null;
        var asset=row.Rows("assets").FirstOrDefault(a=>a.Str("name")==assetName && a.Str("browser_download_url")==
            $"https://github.com/cbh2071/codex-remote/releases/download/{tag}/{assetName}" && a.Str("digest").StartsWith("sha256:",StringComparison.Ordinal) && PairCode.Hex64(a.Str("digest")[7..]));
        return asset==null ? null : (v,asset);
    }
    bool updating;
    async Task UpdateMac()
    {
        if(updating) return; updating=true; UpdateAction.IsEnabled=false;
        try
        {
            var arch=RuntimeInformation.ProcessArchitecture==Architecture.Arm64 ? "arm64" : "x64";
            string name=$"Suixing-osx-{arch}.zip"; (Version Version,JsonNode Asset)? latest=null;
            for(int page=1;;page++)
            {
                var rows=JsonNode.Parse(await releases.GetStringAsync($"https://api.github.com/repos/cbh2071/codex-remote/releases?per_page=100&page={page}",lifetime.Token))!.AsArray();
                foreach(var row in rows.OfType<JsonNode>()) if(MacRelease(row,name) is {} match && (latest==null || match.Version>latest.Value.Version)) latest=match;
                if(rows.Count<100) break;
            }
            if(latest==null) throw new IOException("公开仓库暂未提供此架构的 Mac 安装包。");
            var version=typeof(Workspace).Assembly.GetName().Version!;
            if(latest.Value.Version<=version) { note.Text=$"Mac 控制端已是最新版 {latest.Value.Version}"; return; }
            if(!await Confirm("Mac 控制端更新",$"下载 {latest.Value.Version} 并在 Finder 中打开安装包？","下载")) return;
            var asset=latest.Value.Asset; var path=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),"Downloads",
                $"Suixing-{latest.Value.Version}-osx-{arch}.zip");
            var tmp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
            try
            {
                using(var src=await releases.GetStreamAsync(asset.Str("browser_download_url"),lifetime.Token))
                await using(var dest=File.Create(tmp)) await src.CopyToAsync(dest,lifetime.Token);
                await using(var file=File.OpenRead(tmp))
                    if(!Convert.ToHexString(await SHA256.HashDataAsync(file,lifetime.Token)).Equals(asset.Str("digest")[7..],StringComparison.OrdinalIgnoreCase)) throw new IOException("下载校验失败。");
                File.Move(tmp,path,true);
            } finally { File.Delete(tmp); }
            var item=await StorageProvider.TryGetFileFromPathAsync(path);
            if(item!=null) await Launcher.LaunchFileAsync(item);
            note.Text="新版已下载并校验。退出随行后，用解压出的 Suixing.app 替换旧版。";
        } finally { updating=false; UpdateAction.IsEnabled=true; }
    }
}
