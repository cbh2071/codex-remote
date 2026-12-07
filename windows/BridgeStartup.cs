using Microsoft.Win32;

namespace CodexRemote;

static class BridgeStartup
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string Entry = "CodexRemote";
    static string Command => $"\"{Environment.ProcessPath}\" --tray";
    public static bool Enabled => string.Equals(Registry.GetValue(@"HKEY_CURRENT_USER\" + RunKey, Entry, null) as string, Command, StringComparison.OrdinalIgnoreCase);
    public static void SetEnabled(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled) key.SetValue(Entry, Command);
        else key.DeleteValue(Entry, false);
    }
}

sealed record NetworkPreference(bool Tailscale, string Address)
{
    public int Select(NetworkEndpoint[] endpoints)
    {
        int index = Array.FindIndex(endpoints, e => e.Tailscale == Tailscale && e.Url == Address);
        if (index >= 0) return index;
        index = Array.FindIndex(endpoints, e => e.Tailscale == Tailscale);
        return index >= 0 ? index : endpoints.Length == 0 ? -1 : 0;
    }
}
