using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Suixing;

internal sealed record Saved(Host Host, string? Pending);
internal static class Keychain
{
    const string Framework = "/System/Library/Frameworks/Security.framework/Security";
    const int NotFound = -25300;
    static readonly byte[] Service = Encoding.UTF8.GetBytes("org.suixing.mac.bridge");
    static readonly byte[] Account = Encoding.UTF8.GetBytes("paired-host");
    [DllImport(Framework)] static extern int SecKeychainFindGenericPassword(IntPtr chain, uint sl, byte[] service, uint al, byte[] account, out uint size, out IntPtr data, out IntPtr item);
    [DllImport(Framework)] static extern int SecKeychainAddGenericPassword(IntPtr chain, uint sl, byte[] service, uint al, byte[] account, uint length, byte[] data, IntPtr item);
    [DllImport(Framework)] static extern int SecKeychainItemModifyAttributesAndData(IntPtr item, IntPtr attrs, uint length, byte[] data);
    [DllImport(Framework)] static extern int SecKeychainItemDelete(IntPtr item);
    [DllImport(Framework)] static extern int SecKeychainItemFreeContent(IntPtr attrs, IntPtr data);
    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")] static extern void CFRelease(IntPtr obj);
    static (Saved?, IntPtr) Find()
    {
        var status = SecKeychainFindGenericPassword(0, (uint)Service.Length, Service, (uint)Account.Length, Account, out var length, out var data, out var item);
        if (status == NotFound) return (null, 0);
        Check(status);
        try
        {
            var bytes = new byte[length]; Marshal.Copy(data, bytes, 0, bytes.Length);
            return (JsonSerializer.Deserialize<Saved>(bytes) ?? throw new IOException("钥匙串记录无效"), item);
        }
        catch { CFRelease(item); throw; }
        finally { SecKeychainItemFreeContent(0, data); }
    }
    static void Check(int code) { if (code != 0) throw new IOException($"钥匙串操作失败（{code}）"); }
    public static Saved? Load()
    {
        var (value, item) = Find();
        if (item != 0) CFRelease(item);
        return value;
    }
    public static void Write(Saved? value)
    {
        var (_, item) = Find();
        try
        {
            if (value == null) { if (item != 0) Check(SecKeychainItemDelete(item)); return; }
            var b = JsonSerializer.SerializeToUtf8Bytes(value);
            Check(item == 0 ? SecKeychainAddGenericPassword(0, (uint)Service.Length, Service, (uint)Account.Length, Account, (uint)b.Length, b, 0)
                : SecKeychainItemModifyAttributesAndData(item, 0, (uint)b.Length, b));
        }
        finally { if (item != 0) CFRelease(item); }
    }
}

