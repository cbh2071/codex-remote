using System.Text.Json.Nodes;
namespace Suixing;

internal static class Diagnostics
{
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

