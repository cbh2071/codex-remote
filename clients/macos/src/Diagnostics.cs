using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
namespace Suixing;

internal static class Diagnostics
{
    public static int SelfTest()
    {
        static void Expect(bool value,string reason) { if (!value) throw new InvalidOperationException(reason); }
        static void Refuses(Action call) { try { call(); } catch (IOException) { return; } throw new InvalidOperationException("Expected rejection"); }
        var status=JsonNode.Parse("""{"BackendState":"Running","Self":{"ID":"mac","UserID":42},"Peer":{}}""")!;
        var peers=status["Peer"]!.AsObject();
        var baseline=JsonNode.Parse("""{"ID":"pc","HostName":"PC","OS":"windows","UserID":42,"Online":true,"TailscaleIPs":["100.64.0.5"]}""")!;
        peers["pc"]=baseline;
        foreach(var (field,v) in new (string,JsonNode)[]{("Expired",true),("ShareeNode",true),("Tags",new JsonArray("tag:shared")),
            ("UserID",99),("OS","linux"),("ID","mac"),("TailscaleIPs",new JsonArray("192.168.0.7"))})
        { var excluded=baseline.DeepClone(); excluded[field]=v; peers[field]=excluded; }
        var peer=Tailnet.Peers(status).Single(); Expect(peer.Id=="pc","Peer filtering");
        status["Self"]!["Tags"]=new JsonArray("tag:shared"); Refuses(()=>Tailnet.Peers(status));
        var id=Guid.NewGuid(); using var rsa=RSA.Create(2048);
        using var cert=new CertificateRequest("CN=CodexRemote-"+id,rsa,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.Now.AddMinutes(-1),DateTimeOffset.Now.AddMinutes(10));
        var host=Tailnet.Identify(cert,peer); Expect(host.HostId==id.ToString() && PairCode.Hex64(host.Fingerprint),"Certificate identity");
        Expect(Tailnet.Trusted(host,[host])==host,"Pinned host");
        Refuses(()=>Tailnet.Trusted(host with {Fingerprint=new string('0',64)},[host]));
        Refuses(()=>Tailnet.Trusted(host with {HostId=Guid.NewGuid().ToString()},[host]));
        Refuses(()=>Tailnet.Trusted(host with {PeerId="other"},[host]));
        var saved=new Saved(host,"pending"); var legacy=System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new {saved.Host,saved.Pending});
        var devices=Devices.Decode(legacy); var switched=devices.Select(new(host with {HostId=Guid.NewGuid().ToString()},null));
        Expect(devices.Active==host.HostId && switched.Hosts.Single(h=>h.Host.HostId==host.HostId).Pending=="pending","Legacy migration or pending operation isolation");
        var cache=new LocalState(saved with {CacheKey=Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))});
        try { cache.Write(id.ToString(),new(){["text"]="fixture"}); Expect(cache.Read(id.ToString()).Str("text")=="fixture","Cache round trip");
            var other=new LocalState(saved with {CacheKey=Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))});
            Expect(other.Read(id.ToString())==null,"Cache trust isolation"); }
        finally { cache.Forget(); }
        var row=new JsonObject {["tag_name"]="macos-v0.3.0", ["assets"]=new JsonArray(new JsonObject {["name"]="a.zip",
            ["browser_download_url"]="https://github.com/cbh2071/codex-remote/releases/download/macos-v0.3.0/a.zip",["digest"]="sha256:"+new string('1',64)})};
        Expect(Workspace.MacRelease(row,"a.zip")!=null && Workspace.MacRelease(row,"b.zip")==null,"Mac release filtering");
        row["tag_name"]="v0.3.0"; Expect(Workspace.MacRelease(row,"a.zip")==null,"Other platform release");
        Console.WriteLine("PASS peer filtering, identity/pin rejection, Keychain migration, host isolation, authenticated cache, Mac asset filtering.");
        return 0;
    }
    public static async Task<int> TailnetCheck()
    {
        var path=Directory.CreateTempSubdirectory("suixing-tailnet-test-");
        try
        {
            using var net=new Tailnet(path.FullName);
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var status=await net.Status(timeout.Token);
            if (status.Str("BackendState").Length==0) throw new InvalidDataException("LocalAPI returned no backend state");
            Console.WriteLine("PASS packaged native node and authenticated LocalAPI"); return 0;
        }
        finally { path.Delete(true); }
    }
    // The supplied file belongs to --phone-test, a separate bridge identity.
    public static async Task<int> ReadOnly(string fixtureFile)
    {
        try
        {
            var array = JsonNode.Parse(await File.ReadAllTextAsync(fixtureFile))!.AsArray();
            var code = PairCode.Parse(array[0]!.ToJsonString());
            using (var bad = new Bridge(code.Host with { Fingerprint = new string('0', 64) }))
            {
                try { await bad.Request("status"); throw new InvalidOperationException("fingerprint unexpectedly accepted"); }
                catch (HttpRequestException) { }
            }
            var host = await Bridge.Pair(code);
            using var client = new Bridge(host);
            var status = await client.Request("status");
            for (var attempt = 0; attempt < 25 && !status.Flag("compatible"); attempt++)
            {
                await Task.Delay(1000);
                status = await client.Request("status");
            }
            var list = await client.Request("threads");
            var instance = status.Str("instanceId");
            if (status.Str("hostId") != host.HostId || instance != list.Str("instanceId") || !status.Flag("compatible"))
                throw new InvalidOperationException($"host match: {status.Str("hostId") == host.HostId}, instance match: {instance == list.Str("instanceId")}, compatible: {status.Flag("compatible")}.");
            var threads = list.Rows("threads").ToList();
            if (threads.Count == 0) throw new InvalidOperationException("no thread available");
            var id = threads[0].Str("id");
            var history = await client.Request("threads/" + id);
            if (history.Str("threadId") != id || history.Str("instanceId") != instance || history["messages"] is not JsonArray)
                throw new InvalidOperationException("history mismatch");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(28));
            bool seen = false;
            try { await client.Listen(instance, 0, n => { if (n.Str("instanceId") == instance) { seen = true; deadline.Cancel(); } return Task.CompletedTask; }, deadline.Token); }
            catch (OperationCanceledException) when (seen) {}
            if (!seen) throw new InvalidOperationException("no events");
            Console.WriteLine($"PASS pin rejection, pairing, identity, {threads.Count} threads, {history.Rows("messages").Count()} message rows, WSS event. No control operation sent.");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
    }
}

