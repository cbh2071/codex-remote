using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;

namespace Suixing;

internal sealed record Peer(string Id, string Name, string Ip, bool Online)
{
    public override string ToString() => $"{Name} · {Ip}" + (Online ? "" : " · 离线");
}

internal sealed class Tailnet(string? stateDirectory = null) : IDisposable
{
    const string Lib = "tailscale";
    [DllImport(Lib)] static extern int tailscale_new();
    [DllImport(Lib)] static extern int tailscale_set_dir(int id, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);
    [DllImport(Lib)] static extern int tailscale_set_hostname(int id, string value);
    [DllImport(Lib)] static extern int tailscale_set_logfd(int id, int fd);
    [DllImport(Lib)] static extern int tailscale_loopback(int id, [Out] byte[] addr, nuint length, [Out] byte[] proxy, [Out] byte[] local);
    [DllImport(Lib)] static extern int tailscale_close(int id);
    int handle = -1;
    HttpClient? local;
    WebProxy? proxy;
    public static bool IsTailIp(string value) => IPAddress.TryParse(value, out var ip) &&
        ip.ToString() == value && ip.GetAddressBytes() is [100, >= 64 and <= 127, _, _];
    public static List<Peer> Peers(JsonNode status)
    {
        var self = status["Self"];
        if (status.Str("BackendState") != "Running" || !ulong.TryParse(self.Str("UserID"), out var owner) ||
            owner == 0 || self.Str("ID") == "" || self.Rows("Tags").Any())
            throw new IOException("请先使用个人账号登录内置 Tailscale。");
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
    public WebProxy Start()
    {
        if (proxy != null) return proxy;
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("内置 Tailscale 需要 macOS。");
        var dir = stateDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Library", "Application Support", "org.suixing.mac", "tailnet");
        Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        handle = tailscale_new();
        try
        {
            byte[] addr = new byte[256], pw = new byte[33], control = new byte[33];
            if (handle < 0 || tailscale_set_dir(handle, dir) != 0 || tailscale_set_hostname(handle, "codex-mac") != 0 ||
                tailscale_set_logfd(handle, -1) != 0 || tailscale_loopback(handle, addr, 256, pw, control) != 0)
                throw new IOException("内置 Tailscale 未能启动。");
            static string Value(byte[] bytes) => Encoding.ASCII.GetString(bytes).TrimEnd('\0');
            if (!IPEndPoint.TryParse(Value(addr), out var ep) || !ep.Address.Equals(IPAddress.Loopback) ||
                Value(pw).Length != 32 || Value(control).Length != 32) throw new IOException("内置网络端点无效。");
            local = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false }) {
                BaseAddress = new($"http://{ep}/localapi/v0/"), Timeout = TimeSpan.FromSeconds(12) };
            local.DefaultRequestHeaders.Host = "local-tailscaled.sock";
            local.DefaultRequestHeaders.Add("Sec-Tailscale", "localapi");
            local.DefaultRequestHeaders.Authorization = new("Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes(":" + Value(control))));
            return proxy = new WebProxy($"socks5://{ep}") { Credentials = new NetworkCredential("tsnet", Value(pw)) };
        }
        catch { Dispose(); throw; }
    }
    public async Task<JsonNode> Status(CancellationToken ct, bool login = false)
    {
        Start();
        if (login) { using var reply = await local!.PostAsync("login-interactive", new ByteArrayContent([]), ct); reply.EnsureSuccessStatusCode(); }
        return JsonNode.Parse(await local!.GetStringAsync("status?peers=true", ct))!;
    }
    public static Host Identify(X509Certificate2 cert, Peer peer)
    {
        const string prefix = "CN=CodexRemote-";
        if (DateTime.Now < cert.NotBefore || DateTime.Now > cert.NotAfter || cert.Issuer != cert.Subject ||
            !cert.Subject.StartsWith(prefix, StringComparison.Ordinal) || !Guid.TryParseExact(cert.Subject[prefix.Length..], "D", out var id))
            throw new IOException("此节点没有提供有效的随行桥接证书。");
        return new(id.ToString(), peer.Name, $"https://{peer.Ip}:48761", cert.GetCertHashString(HashAlgorithmName.SHA256), "", peer.Id);
    }
    public async Task<Host> Connect(Peer peer, IEnumerable<Host> known, CancellationToken ct)
    {
        async Task Verify()
        {
            if (!Peers(await Status(ct)).Any(p => p.Online && p.Id == peer.Id && p.Ip == peer.Ip))
                throw new IOException("设备状态已变化，请重新选择。");
        }
        await Verify();
        Host? candidate = null;
        // First TLS contact is confined to the authenticated node's SOCKS tunnel. No bearer is sent.
        using (var probe = new HttpClient(new HttpClientHandler { UseProxy = true, Proxy = Start(), AllowAutoRedirect = false,
            ServerCertificateCustomValidationCallback = (_, cert, _, _) => cert != null && (candidate = Identify(cert, peer)) != null })
            { Timeout = TimeSpan.FromSeconds(15) })
        using (await probe.GetAsync($"https://{peer.Ip}:48761/api/v1/status", HttpCompletionOption.ResponseHeadersRead, ct)) { }
        if (candidate == null) throw new IOException("无法识别桥接。");
        await Verify();
        var previous = Trusted(candidate, known);
        using var bridge = new Bridge(candidate with { Token = previous?.Token ?? "" }, Start());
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
    public void Dispose()
    {
        local?.Dispose(); local = null; proxy = null;
        if (handle >= 0) { tailscale_close(handle); handle = -1; }
    }
}
