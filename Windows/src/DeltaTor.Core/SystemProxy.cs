using System.Runtime.InteropServices;
using DeltaTor.Core.Util;
using Microsoft.Win32;

namespace DeltaTor.Core;

/// <summary>
/// Points WinINET (the per-user Windows proxy Edge/Chrome/IE read) at the
/// winning Tor instance's own HTTPTunnelPort (an HTTP CONNECT front Tor
/// opens next to its SOCKS5 port). Applied only in System proxy mode after
/// bootstrap reaches 100% with the "No VPN and System Proxy" toggle off;
/// the values that were there before are saved once and restored when the
/// proxy is cleared (disconnect, teardown, mode change to Tun, app exit).
/// </summary>
public static class SystemProxy
{
    private const string KeyPath =
        @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    private const int InternetOptionSettingsChanged = 39;
    private const int InternetOptionRefresh = 37;

    private static readonly object Lock = new();
    private static bool _applied;
    private static bool _prevEnabled;
    private static string _prevServer = "";

    [DllImport("wininet.dll", SetLastError = true)]
    private static extern bool InternetSetOption(
        IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);

    /// <summary>True while this app owns the machine proxy (must be cleared later).</summary>
    public static bool IsApplied
    {
        get { lock (Lock) return _applied; }
    }

    /// <summary>Enable the machine proxy at host:port (HTTP-proxy form).
    /// <paramref name="port"/> is the winner's Tor HTTPTunnelPort. No-op-safe
    /// on failure.</summary>
    public static void Apply(string host, int port)
    {
        lock (Lock)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(KeyPath, writable: true);
                if (key == null)
                {
                    AppLog.W("SystemProxy", "Internet Settings key missing; system proxy not set");
                    return;
                }
if (!_applied)
                {
                    _prevEnabled = key.GetValue("ProxyEnable") is int pe && pe != 0;
                    _prevServer = key.GetValue("ProxyServer") as string ?? "";
                }
                // Bare host:port — the HTTP-proxy form the Windows settings
                // page expects: Address 127.0.0.1, Port 9071. No scheme, no
                // "socks=" prefix (which Windows shows as garbage and many
                // apps turn into "http://socks=..."). The port is Tor's own
                // HTTPTunnelPort, which speaks HTTP CONNECT — no custom bridge.
                var target = $"{host}:{port}";
                key.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
                key.SetValue("ProxyServer", target, RegistryValueKind.String);
                NotifyWinInet();
                _applied = true;
                // Journal what was here before, plus what we set: on a shutdown
                // this app cannot react to (TerminateProcess runs no managed
                // code) that is the difference between a working machine and one
                // whose every request goes to a proxy nobody is running.
                SystemJournal.Record(s =>
                {
                    s.ProxyCaptured = true;
                    s.ProxyWasEnabled = _prevEnabled;
                    s.ProxyWasServer = _prevServer;
                    s.ProxyApplied = target;
                });
                AppLog.I("SystemProxy", $"System proxy set to {target} (Tor HTTPTunnelPort)");
            }
            catch (Exception e)
            {
                AppLog.W("SystemProxy", $"Failed to set system proxy: {e.Message}");
            }
        }
    }

    /// <summary>Put the pre-app values back. No-op when nothing was applied.</summary>
    public static void Clear()
    {
        lock (Lock)
        {
            if (!_applied) return;
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(KeyPath, writable: true);
                if (key != null)
                {
                    key.SetValue("ProxyEnable", _prevEnabled ? 1 : 0, RegistryValueKind.DWord);
                    key.SetValue("ProxyServer", _prevServer, RegistryValueKind.String);
                }
                NotifyWinInet();
                AppLog.I("SystemProxy", "System proxy restored to the previous value");
            }
            catch (Exception e)
            {
                AppLog.W("SystemProxy", $"Failed to restore system proxy: {e.Message}");
            }
            finally
            {
                _applied = false;
                // Only this app's own journal entry goes; the DNS half of the
                // same journal belongs to SystemDns and is cleared by it.
                SystemJournal.Record(s =>
                {
                    s.ProxyCaptured = false;
                    s.ProxyApplied = "";
                });
            }
        }
    }

    /// <summary>
    /// Undo a proxy a previous run left behind after a shutdown or a kill.
    ///
    /// Only acts when the live value is still exactly the one that run set: if
    /// the user or another program has pointed the proxy somewhere else since,
    /// their value is the current intent and must not be overwritten. Returns
    /// true when a leftover was actually cleared.
    /// </summary>
    public static bool RecoverLeftover()
    {
        lock (Lock)
        {
            try
            {
                var journal = SystemJournal.Peek();
                if (journal is null || !journal.ProxyCaptured) return false;

                using var key = Registry.CurrentUser.OpenSubKey(KeyPath, writable: true);
                if (key is null) return false;

                var liveEnabled = key.GetValue("ProxyEnable") is int pe && pe != 0;
                var liveServer = key.GetValue("ProxyServer") as string ?? "";

                // The value we installed is still there: it is our leftover.
                var ours = liveEnabled &&
                           string.Equals(liveServer, journal.ProxyApplied, StringComparison.OrdinalIgnoreCase);
                if (!ours)
                {
                    AppLog.I("SystemProxy",
                        $"leftover proxy journal found, but the live value ({liveServer}) is not ours; leaving it alone");
                    return false;
                }

                key.SetValue("ProxyEnable", journal.ProxyWasEnabled ? 1 : 0, RegistryValueKind.DWord);
                key.SetValue("ProxyServer", journal.ProxyWasServer, RegistryValueKind.String);
                NotifyWinInet();
                AppLog.I("SystemProxy",
                    $"cleared a leftover system proxy ({journal.ProxyApplied}) from an unclean shutdown");
                SystemJournal.Record(s =>
                {
                    s.ProxyCaptured = false;
                    s.ProxyApplied = "";
                });
                return true;
            }
            catch (Exception e)
            {
                AppLog.W("SystemProxy", $"could not recover a leftover proxy: {e.Message}");
                return false;
            }
        }
    }

    /// <summary>Broadcast the registry change to running apps (WinINET).</summary>
    private static void NotifyWinInet()
    {
        InternetSetOption(IntPtr.Zero, InternetOptionSettingsChanged, IntPtr.Zero, 0);
        InternetSetOption(IntPtr.Zero, InternetOptionRefresh, IntPtr.Zero, 0);
    }
}
