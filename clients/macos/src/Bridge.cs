using System.Net;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;

namespace Suixing;

internal static class Fields
{
    public static string Str(this JsonNode? n, string key) => n?[key]?.ToString() ?? "";
    public static bool Flag(this JsonNode? n, string key) => n?[key]?.GetValue<bool>() == true;
    public static IEnumerable<JsonNode> Rows(this JsonNode? n, string key) =>
        (n?[key] as JsonArray ?? []).OfType<JsonNode>();
}
internal sealed record Host(string HostId, string Name, string Url, string Fingerprint, string Token, string? PeerId = null);
internal sealed record PairCode(Host Host, string Secret)
{
    public static PairCode Parse(string input)
    {
        var q = JsonNode.Parse(input) ?? throw new FormatException("配对码为空");
        if (q["v"]?.GetValue<int>() != 1 || !Guid.TryParse(q.Str("hostId"), out _))
            throw new FormatException("不是受支持的随行配对码");
        var raw = Address(q.Str("url"));
        var pin = q.Str("fingerprint"); var secret = q.Str("secret");
        if (!Hex64(pin) || !Hex64(secret)) throw new FormatException("配对码不完整");
        var now = DateTimeOffset.UtcNow;
        if (!DateTimeOffset.TryParse(q.Str("expiresAt"), out var expiry) || expiry <= now || expiry > now.AddMinutes(6))
            throw new FormatException("配对码已过期，或两台电脑的时钟不一致");
        return new(new(q.Str("hostId"), q.Str("name"), raw, pin, ""), secret);
    }
    public static string Address(string raw)
    {
        var match = System.Text.RegularExpressions.Regex.Match(raw, @"^https://([0-9.]+):([0-9]{1,5})$");
        if (!match.Success || !IPAddress.TryParse(match.Groups[1].Value, out var ip) ||
            ip.ToString() != match.Groups[1].Value || !int.TryParse(match.Groups[2].Value, out var port) || port is < 1 or > 65535)
            throw new FormatException("请选择桥接的私网 HTTPS 地址");
        var b = ip.GetAddressBytes();
        if (b.Length != 4 || !(b[0] == 10 || b[0] == 192 && b[1] == 168 ||
            b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 100 && b[1] is >= 64 and <= 127))
            throw new FormatException("仅支持局域网和 Tailscale IPv4");
        return raw;
    }
    public static bool Hex64(string s) => s.Length == 64 && s.All(Uri.IsHexDigit);
}

internal sealed class Bridge : IDisposable
{
    public Host Host { get; }
    readonly HttpClient http;
    readonly IWebProxy? proxy;
    public Bridge(Host host, IWebProxy? proxy = null)
    {
        Host = host;
        this.proxy = proxy;
        var handler = new HttpClientHandler { AllowAutoRedirect = false, UseProxy = proxy != null, Proxy = proxy, UseCookies = false };
        handler.ServerCertificateCustomValidationCallback = (_, cert, _, _) => Matches(cert);
        http = new(handler) { BaseAddress = new Uri(host.Url + "/api/v1/"), Timeout = TimeSpan.FromSeconds(70),
            MaxResponseContentBufferSize = 32 * 1024 * 1024 };
        if (host.Token.Length > 0) http.DefaultRequestHeaders.Authorization = new("Bearer", host.Token);
    }
    bool Matches(X509Certificate? cert)
    {
        if (cert is null) return false;
        using var leaf = X509CertificateLoader.LoadCertificate(cert.GetRawCertData());
        return DateTime.Now >= leaf.NotBefore && DateTime.Now <= leaf.NotAfter &&
            CryptographicOperations.FixedTimeEquals(leaf.GetCertHash(HashAlgorithmName.SHA256), Convert.FromHexString(Host.Fingerprint));
    }
    public async Task<JsonNode> Request(string path, JsonObject? body = null, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, path);
        if (body != null) req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var reply = await http.SendAsync(req, ct);
        var data = JsonNode.Parse(await reply.Content.ReadAsStringAsync(ct));
        if (!reply.IsSuccessStatusCode) throw new IOException(data.Str("error") is { Length: > 0 } message ? message : $"桥接返回 {(int)reply.StatusCode}");
        return data ?? throw new IOException("桥接响应为空");
    }
    internal async Task<byte[]> Image(string thread, string instance, string id, byte[]? upload, CancellationToken ct)
    {
        if (!Guid.TryParseExact(thread, "D", out _) || !Guid.TryParseExact(instance, "D", out _) ||
            !(Guid.TryParseExact(id,"D",out _) || PairCode.Hex64(id))) throw new IOException("图片标识无效。");
        var path = $"threads/{thread}/images/{id}?hostId={Host.HostId}&instanceId={instance}";
        using var req = new HttpRequestMessage(upload == null ? HttpMethod.Get : HttpMethod.Post, path);
        if (upload != null) req.Content = new ByteArrayContent(upload);
        using var res = await http.SendAsync(req, ct);
        if (!res.IsSuccessStatusCode) throw new IOException(JsonNode.Parse(await res.Content.ReadAsStringAsync(ct)).Str("error"));
        return upload == null ? await res.Content.ReadAsByteArrayAsync(ct) : [];
    }
    public static async Task<Host> Pair(PairCode code, IWebProxy? proxy = null)
    {
        using var client = new Bridge(code.Host, proxy);
        var reply = await client.Request("pair", new() { ["hostId"] = code.Host.HostId, ["secret"] = code.Secret,
            ["deviceName"] = "随行 Mac" });
        if (reply.Str("hostId") != code.Host.HostId || !PairCode.Hex64(reply.Str("token")))
            throw new IOException("配对响应身份不符");
        return code.Host with { Token = reply.Str("token"), Name = reply.Str("name") };
    }
    public async Task Listen(string instance, long after, Func<JsonNode,Task> receive, CancellationToken ct)
    {
        using var socket = new ClientWebSocket();
        socket.Options.Proxy = proxy;
        socket.Options.RemoteCertificateValidationCallback = (_, cert, _, _) => Matches(cert);
        socket.Options.SetRequestHeader("Authorization", "Bearer " + Host.Token);
        var url = new UriBuilder(Host.Url) { Scheme = "wss", Path = "/api/v1/events",
            Query = $"instance={Uri.EscapeDataString(instance)}&after={after}" }.Uri;
        await socket.ConnectAsync(url, ct);
        var buf = new byte[8192];
        while (!ct.IsCancellationRequested)
        {
            using var msg = new MemoryStream();
            WebSocketReceiveResult part;
            do
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(45));
                part = await socket.ReceiveAsync(new ArraySegment<byte>(buf), timeout.Token);
                if (part.MessageType != WebSocketMessageType.Text) throw new IOException("事件连接已断开");
                msg.Write(buf, 0, part.Count);
                if (msg.Length > 4 * 1024 * 1024) throw new IOException("桥接事件过大");
            } while (!part.EndOfMessage);
            var item = JsonNode.Parse(msg.ToArray()) ?? throw new IOException("桥接事件为空");
            await receive(item);
        }
    }
    public void Dispose() => http.Dispose();
}

