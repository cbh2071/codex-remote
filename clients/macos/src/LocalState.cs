using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Suixing;

// A key per paired host lives in Keychain. Snapshots are display-only until revalidated.
internal sealed class LocalState(Saved saved)
{
    readonly string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "org.suixing.mac", "sessions", Guid.Parse(saved.Host.HostId).ToString());
    readonly byte[] key = Convert.FromBase64String(saved.CacheKey!);
    static string Name(string id) => id is "navigation" or "drafts" ? id : Guid.Parse(id).ToString();
    public JsonObject? Read(string id)
    {
        try
        {
            var file = new FileInfo(Path.Combine(root, Name(id)));
            if (!file.Exists || file.Length is < 28 or > 8_000_028) return null;
            var bytes = File.ReadAllBytes(file.FullName); var plain = new byte[bytes.Length - 28];
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(bytes.AsSpan(0,12), bytes.AsSpan(28), bytes.AsSpan(12,16), plain);
            return JsonNode.Parse(plain) as JsonObject;
        }
        catch (Exception e) when (e is IOException or CryptographicException or System.Text.Json.JsonException or UnauthorizedAccessException) { return null; }
    }
    public void Write(string id, JsonObject content)
    {
        var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(content);
        if (bytes.Length > 8_000_000) return;
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, Name(id)); var output = new byte[28 + bytes.Length];
        RandomNumberGenerator.Fill(output.AsSpan(0,12));
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(output.AsSpan(0,12), bytes, output.AsSpan(28), output.AsSpan(12,16));
        File.WriteAllBytes(path + ".tmp", output); File.Move(path + ".tmp", path, true);
        if (id is "drafts" or "navigation") return;
        long total = 0; int count = 0;
        foreach (var file in new DirectoryInfo(root).EnumerateFiles().Where(f => Guid.TryParseExact(f.Name,"D",out _))
            .OrderByDescending(f => f.LastWriteTimeUtc))
        {
            total += file.Length;
            if (++count > 24 || total > 32_000_000) file.Delete();
        }
    }
    public void Forget()
    {
        if (!Directory.Exists(root)) return;
        foreach (var file in Directory.EnumerateFiles(root)) File.Delete(file);
        Directory.Delete(root);
    }
}
