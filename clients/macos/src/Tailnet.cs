using System.Net;
using System.Diagnostics;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;

namespace Suixing;

internal sealed record Peer(string Id, string Name, string Ip, bool Online)
{
    public override string ToString() => $"{Name} · {Ip}" + (Online ? "" : " · 离线");
}

internal static class Tailnet
{
    static Process Command(params string[] args)
    {
        string[] paths = ["/Applications/Tailscale.app/Contents/MacOS/Tailscale",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),"Applications/Tailscale.app/Contents/MacOS/Tailscale"),
            "/opt/homebrew/bin/tailscale", "/usr/local/bin/tailscale"];
        var path = paths.FirstOrDefault(File.Exists) ?? throw new IOException("请先在 Mac 安装并连接 Tailscale，或使用局域网配对码。");
        var start = new ProcessStartInfo(path) { UseShellExecute=false, RedirectStandardOutput=true,
            RedirectStandardInput=true, RedirectStandardError=true };
        start.Environment["TAILSCALE_BE_CLI"]="1";
        foreach (var arg in args) start.ArgumentList.Add(arg);
        return Process.Start(start) ?? throw new IOException("无法启动系统 Tailscale 命令行。");
    }
    static void Stop(Process p) { if (!p.HasExited) { try { p.Kill(); } catch(InvalidOperationException) {} } }
    public static bool IsTailIp(string value) => IPAddress.TryParse(value, out var ip) &&
        ip.ToString() == value && ip.GetAddressBytes() is [100, >= 64 and <= 127, _, _];
    public static List<Peer> Peers(JsonNode status)
    {
        var self = status["Self"];
        if (status.Str("BackendState") != "Running" || !ulong.TryParse(self.Str("UserID"), out var owner) ||
            owner == 0 || self.Str("ID") == "" || self.Rows("Tags").Any())
            throw new IOException("请在 Mac 的 Tailscale 中连接 Windows 所属的个人账号，然后重新查找电脑。");
        var result = new List<Peer>();
        foreach (var pair in status["Peer"] as JsonObject ?? [])
        {
            var p = pair.Value;
            var ip = p.Rows("TailscaleIPs").Select(x => x.ToString()).FirstOrDefault(IsTailIp);
            if (ip == null || p.Str("ID").Length == 0 || p.Str("ID") == self.Str("ID") ||
                p.Str("OS") != "windows" || p.Str("UserID") != self.Str("UserID") ||
                p.Flag("Expired") || p.Flag("ShareeNode") || p.Rows("Tags").Any()) continue;
            result.Add(new(p.Str("ID"), p.Str("HostName") is { Length: > 0 } name ? name : ip, ip, p.Flag("Online")));
        }
        return result.OrderByDescending(x => x.Online).ThenBy(x => x.Name).ThenBy(x => x.Ip).ToList();
    }
    public static async Task<JsonNode> Status(CancellationToken ct)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromSeconds(10));
        using var p=Command("status","--json");
        try
        {
            var output=p.StandardOutput.ReadToEndAsync(deadline.Token); p.BeginErrorReadLine();
            await p.WaitForExitAsync(deadline.Token);
            if(p.ExitCode!=0) throw new IOException("系统 Tailscale 未连接，请先在 Mac 上打开 Tailscale。");
            return JsonNode.Parse(await output) ?? throw new IOException("系统 Tailscale 未返回设备列表。");
        } finally { Stop(p); }
    }
    public static Host Identify(X509Certificate2 cert, Peer peer)
    {
        const string prefix = "CN=CodexRemote-";
        if (DateTime.Now < cert.NotBefore || DateTime.Now > cert.NotAfter || cert.Issuer != cert.Subject ||
            !cert.Subject.StartsWith(prefix, StringComparison.Ordinal) || !Guid.TryParseExact(cert.Subject[prefix.Length..], "D", out var id))
            throw new IOException("此节点没有提供有效的随行桥接证书。");
        return new(id.ToString(), peer.Name, $"https://{peer.Ip}:48761", cert.GetCertHashString(HashAlgorithmName.SHA256), "", peer.Id);
    }
    public static async Task<Host> Connect(Peer peer, IEnumerable<Host> known, CancellationToken ct)
    {
        async Task Verify()
        {
            if (!Peers(await Status(ct)).Any(p => p.Online && p.Id == peer.Id && p.Ip == peer.Ip))
                throw new IOException("设备状态已变化，请重新选择。");
        }
        await Verify();
        Host? candidate = null;
        // The daemon dials the selected node. Bootstrap the pin before using ordinary system routes.
        using (var p=Command("nc",peer.Ip,"48761"))
        try
        {
            p.BeginErrorReadLine();
            using var pipe=new CliPipe(p.StandardOutput.BaseStream,p.StandardInput.BaseStream);
            using var tls=new SslStream(pipe,false,(_,cert,_,_)=>{
                if(cert==null) return false;
                using var leaf=X509CertificateLoader.LoadCertificate(cert.GetRawCertData());
                candidate=Identify(leaf,peer); return true;
            });
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost=peer.Ip },ct);
        } finally { Stop(p); }
        if (candidate == null) throw new IOException("无法识别桥接。");
        await Verify();
        var previous = Trusted(candidate, known);
        using var bridge = new Bridge(candidate with { Token = previous?.Token ?? "" });
        var reply = previous == null ? await bridge.Request("tailnet-pair", new() { ["hostId"] = candidate.HostId }, ct)
            : await bridge.Request("status", ct:ct);
        if (reply.Str("hostId") != candidate.HostId || (previous == null && !PairCode.Hex64(reply.Str("token"))))
            throw new IOException("桥接返回的身份凭据无效。");
        return candidate with { Name = previous?.Name ?? reply.Str("name"), Token = previous?.Token ?? reply.Str("token") };
    }
    internal static Host? Trusted(Host candidate, IEnumerable<Host> known)
    {
        var matches = known.Where(h => h.HostId == candidate.HostId || candidate.PeerId != null && h.PeerId == candidate.PeerId);
        foreach (var h in matches)
        {
            if (h.HostId != candidate.HostId || !h.Fingerprint.Equals(candidate.Fingerprint, StringComparison.OrdinalIgnoreCase) ||
                h.PeerId != null && candidate.PeerId != null && h.PeerId != candidate.PeerId)
                throw new IOException("已保存的电脑身份或证书发生变化。请先在 Windows 核对，再移除旧记录。");
        }
        return known.FirstOrDefault(h => h.HostId == candidate.HostId);
    }
    sealed class CliPipe(Stream input, Stream output) : Stream
    {
        public override bool CanRead=>true;
        public override bool CanWrite=>true;
        public override bool CanSeek=>false;
        public override long Length=>throw new NotSupportedException();
        public override long Position { get=>throw new NotSupportedException(); set=>throw new NotSupportedException(); }
        public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();
        public override void SetLength(long value)=>throw new NotSupportedException();
        public override int Read(byte[] b,int i,int n)=>input.Read(b,i,n);
        public override ValueTask<int> ReadAsync(Memory<byte> b,CancellationToken ct=default)=>input.ReadAsync(b,ct);
        public override void Write(byte[] b,int i,int n)=>output.Write(b,i,n);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> b,CancellationToken ct=default)=>output.WriteAsync(b,ct);
        public override void Flush()=>output.Flush();
    }
}
