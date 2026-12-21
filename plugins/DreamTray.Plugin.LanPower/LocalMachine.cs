using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace DreamTray.Plugins.LanPower;

/// <summary>
/// This PC: its adapters, what power states it supports, and carrying out a
/// power action. Nothing here holds state.
/// </summary>
internal static class LocalMachine
{
    /// <summary>
    /// Every adapter that is up and has an IPv4 address and a 6-byte MAC. Virtual
    /// adapters come along too; a wake sent to their MAC costs one packet and is
    /// harmless, while guessing which adapter has WoL would miss sometimes.
    /// </summary>
    public static List<NicInfo> Nics()
    {
        var list = new List<NicInfo>();
        foreach (var (ni, ua) in Ipv4Addresses())
        {
            byte[] mac;
            try { mac = ni.GetPhysicalAddress().GetAddressBytes(); } catch { continue; }
            if (mac.Length != 6 || mac.All(b => b == 0)) continue;
            list.Add(new NicInfo
            {
                Mac = Convert.ToHexString(mac),
                Ip = ua.Address.ToString(),
                Prefix = ua.PrefixLength,
                Wireless = ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211,
            });
        }
        // Wired first: that is the one a wake is most likely to go through.
        return list.OrderBy(n => n.Wireless).ToList();
    }

    /// <summary>(adapter, IPv4 address) for every adapter that is up, loopback and tunnels excluded.</summary>
    public static IEnumerable<(NetworkInterface Nic, UnicastIPAddressInformation Address)> Ipv4Addresses()
    {
        NetworkInterface[] nics;
        try { nics = NetworkInterface.GetAllNetworkInterfaces(); }
        catch { yield break; }
        foreach (var ni in nics)
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            IPInterfaceProperties props;
            try { props = ni.GetIPProperties(); } catch { continue; }
            foreach (var ua in props.UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                if (ua.PrefixLength is <= 0 or >= 31) continue;          // point-to-point VPN links
                yield return (ni, ua);
            }
        }
    }

    /// <summary>The directed broadcast address of <paramref name="ip"/>/<paramref name="prefix"/>.</summary>
    public static IPAddress? Broadcast(string? ip, int prefix)
    {
        if (prefix is <= 0 or >= 31 || !IPAddress.TryParse(ip, out var addr) ||
            addr.AddressFamily != AddressFamily.InterNetwork) return null;
        uint value = BinaryPrimitives.ReadUInt32BigEndian(addr.GetAddressBytes());
        uint mask = uint.MaxValue << (32 - prefix);
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value | ~mask);
        return new IPAddress(bytes);
    }

    /// <summary>Directed broadcast of every local subnet, then the limited broadcast.</summary>
    public static List<IPAddress> BroadcastAddresses()
    {
        var list = new List<IPAddress>();
        foreach (var (_, ua) in Ipv4Addresses())
            if (Broadcast(ua.Address.ToString(), ua.PrefixLength) is { } b && !list.Contains(b)) list.Add(b);
        list.Add(IPAddress.Broadcast);
        return list;
    }

    // ------------------------------------------------------------------ capabilities

    /// <summary>"sleep" and/or "hibernate", as this machine's firmware and settings allow.</summary>
    public static List<string> Capabilities()
    {
        var caps = new List<string>();
        // SYSTEM_POWER_CAPABILITIES is a run of BOOLEANs at the start; only those are read.
        var buf = new byte[256];
        try
        {
            if (!GetPwrCapabilities(buf)) return [PowerAction.Sleep];
        }
        catch
        {
            return [PowerAction.Sleep];
        }
        bool s1 = buf[3] != 0, s2 = buf[4] != 0, s3 = buf[5] != 0, s4 = buf[6] != 0;
        bool hiberFile = buf[8] != 0, aoac = buf[20] != 0;
        if (s1 || s2 || s3 || aoac) caps.Add(PowerAction.Sleep);
        if (s4 && hiberFile) caps.Add(PowerAction.Hibernate);
        return caps;
    }

    public static bool IsElevated
    {
        get
        {
            try
            {
                using var id = WindowsIdentity.GetCurrent();
                return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }
    }

    // ------------------------------------------------------------------ actions

    /// <summary>
    /// Start a shutdown or restart. Returns at once — the system carries on on its
    /// own — with null on success or the reason it was refused.
    /// </summary>
    public static string? BeginShutdown(bool restart, bool forceApps)
    {
        EnableShutdownPrivilege();
        uint flags = SHUTDOWN_GRACE_OVERRIDE | (restart ? SHUTDOWN_RESTART : SHUTDOWN_POWEROFF);
        // Without FORCE_SELF an app holding unsaved work asks the person at the PC
        // what to do, and the shutdown waits for the answer. That is the safe default
        // for a command sent from another room; FORCE_OTHERS is the same choice for
        // the apps of other signed-in users, without which Windows refuses outright.
        if (forceApps) flags |= SHUTDOWN_FORCE_SELF | SHUTDOWN_FORCE_OTHERS;
        uint err = InitiateShutdownW(null, "DreamTray: requested from another PC on the network", 0, flags,
            SHTDN_REASON_MAJOR_OTHER | SHTDN_REASON_MINOR_OTHER | SHTDN_REASON_FLAG_PLANNED);
        if (err == 0) return null;
        return err == ERROR_SHUTDOWN_USERS_LOGGED_ON
            ? "other users are signed in to that PC"
            : new Win32Exception((int)err).Message;
    }

    /// <summary>
    /// Sleep or hibernate. Blocks until the machine has resumed, so call it off the
    /// UI thread. Wake events stay enabled: Wake-on-LAN is one.
    /// </summary>
    public static string? Suspend(bool hibernate)
    {
        EnableShutdownPrivilege();
        if (SetSuspendState(hibernate, false, false)) return null;
        return new Win32Exception(Marshal.GetLastWin32Error()).Message;
    }

    /// <summary>
    /// SetSuspendState and InitiateShutdown need SeShutdownPrivilege enabled, and an
    /// interactive user holds it disabled by default.
    /// </summary>
    private static void EnableShutdownPrivilege()
    {
        if (!OpenProcessToken(Process.GetCurrentProcess().Handle, TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out var token))
            return;
        try
        {
            if (!LookupPrivilegeValueW(null, "SeShutdownPrivilege", out long luid)) return;
            var tp = new TOKEN_PRIVILEGES { Count = 1, Luid = luid, Attributes = SE_PRIVILEGE_ENABLED };
            AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
        }
        finally
        {
            CloseHandle(token);
        }
    }

    // ------------------------------------------------------------------ interop

    private const uint TOKEN_ADJUST_PRIVILEGES = 0x20, TOKEN_QUERY = 0x8;
    private const int SE_PRIVILEGE_ENABLED = 2;
    private const uint SHUTDOWN_FORCE_OTHERS = 0x1, SHUTDOWN_FORCE_SELF = 0x2, SHUTDOWN_RESTART = 0x4,
        SHUTDOWN_POWEROFF = 0x8, SHUTDOWN_GRACE_OVERRIDE = 0x20;
    private const uint SHTDN_REASON_MAJOR_OTHER = 0, SHTDN_REASON_MINOR_OTHER = 0, SHTDN_REASON_FLAG_PLANNED = 0x80000000;
    private const uint ERROR_SHUTDOWN_USERS_LOGGED_ON = 1190;

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct TOKEN_PRIVILEGES
    {
        public int Count;
        public long Luid;
        public int Attributes;
    }

    [DllImport("powrprof.dll")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool GetPwrCapabilities([Out] byte[] capabilities);

    [DllImport("powrprof.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool SetSuspendState(
        [MarshalAs(UnmanagedType.U1)] bool hibernate,
        [MarshalAs(UnmanagedType.U1)] bool force,
        [MarshalAs(UnmanagedType.U1)] bool wakeupEventsDisabled);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint InitiateShutdownW(string? machine, string? message, uint gracePeriod, uint flags, uint reason);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupPrivilegeValueW(string? system, string name, out long luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TOKEN_PRIVILEGES state,
        int bufferLength, IntPtr previous, IntPtr returnLength);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}

/// <summary>Wake-on-LAN magic packets.</summary>
internal static class WakeOnLan
{
    /// <summary>
    /// Sends the magic packet for every MAC, three times, out of every local
    /// adapter. A limited broadcast (255.255.255.255) from a socket bound to "any"
    /// leaves through one adapter only — whichever the routing table picks — so
    /// each adapter gets a socket of its own; the target's own subnet broadcast is
    /// added in case it lives behind a router that forwards directed broadcasts.
    /// Blocks for ~200 ms; call it off the UI thread.
    /// </summary>
    public static int Send(IReadOnlyList<string> macs, IEnumerable<IPAddress> extraTargets)
    {
        var payloads = macs.Select(Payload).Where(p => p != null).Cast<byte[]>().ToList();
        if (payloads.Count == 0) return 0;

        var targets = new List<IPEndPoint>();
        foreach (var ip in extraTargets) targets.Add(new IPEndPoint(ip, 9));

        var sockets = new List<(UdpClient Client, IPAddress? Subnet)>();
        foreach (var (_, ua) in LocalMachine.Ipv4Addresses())
        {
            try
            {
                var c = new UdpClient(new IPEndPoint(ua.Address, 0)) { EnableBroadcast = true };
                sockets.Add((c, LocalMachine.Broadcast(ua.Address.ToString(), ua.PrefixLength)));
            }
            catch { /* address went away */ }
        }
        if (sockets.Count == 0) sockets.Add((new UdpClient { EnableBroadcast = true }, null));

        int sent = 0;
        try
        {
            for (int round = 0; round < 3; round++)
            {
                foreach (var (c, subnet) in sockets)
                    foreach (var p in payloads)
                    {
                        sent += TrySend(c, p, new IPEndPoint(IPAddress.Broadcast, 9));
                        sent += TrySend(c, p, new IPEndPoint(IPAddress.Broadcast, 7));
                        if (subnet != null) sent += TrySend(c, p, new IPEndPoint(subnet, 9));
                        foreach (var t in targets) sent += TrySend(c, p, t);
                    }
                if (round < 2) Thread.Sleep(100);
            }
        }
        finally
        {
            foreach (var (c, _) in sockets) c.Dispose();
        }
        return sent;
    }

    private static int TrySend(UdpClient c, byte[] p, IPEndPoint ep)
    {
        try { c.Send(p, p.Length, ep); return 1; }
        catch { return 0; }
    }

    /// <summary>Six 0xFF bytes, then the MAC sixteen times.</summary>
    private static byte[]? Payload(string mac)
    {
        byte[] m;
        try { m = Convert.FromHexString(NetworkKey.Normalize(mac)); } catch { return null; }
        if (m.Length != 6) return null;
        var p = new byte[6 + 16 * 6];
        p.AsSpan(0, 6).Fill(0xFF);
        for (int i = 0; i < 16; i++) m.CopyTo(p, 6 + i * 6);
        return p;
    }
}

/// <summary>
/// Opens the plugin's UDP port in Windows Firewall. Without the rule, nothing
/// reaches this PC unasked: it can find and control others (their replies come
/// back through the firewall's own state) but cannot be found or controlled.
/// </summary>
internal static class Firewall
{
    private const string RuleName = "DreamTray LAN power (UDP 4749)";

    /// <summary>Null when the port is open, otherwise what stood in the way.</summary>
    public static string? EnsureRule(Action<string> log)
    {
        try
        {
            if (Netsh($"advfirewall firewall show rule name=\"{RuleName}\"") == 0) return null;
            if (!LocalMachine.IsElevated)
                return "DreamTray is not running as administrator, so it could not open UDP port 4749 in Windows Firewall. " +
                       "Other PCs will not find this one until it is opened.";
            // remoteip=localsubnet: reachable from the LAN on any network profile —
            // home networks are often left marked "Public" — and from nowhere else.
            int code = Netsh($"advfirewall firewall add rule name=\"{RuleName}\" dir=in action=allow protocol=UDP " +
                             $"localport={Wire.Port} remoteip=localsubnet profile=any " +
                             "description=\"DreamTray: find PCs on the local network and sleep/shut down/wake them.\"");
            if (code == 0)
            {
                log("lanpower: firewall rule added");
                return null;
            }
            return $"Could not add the Windows Firewall rule (netsh exit code {code}).";
        }
        catch (Exception e)
        {
            return "Could not check Windows Firewall: " + e.Message;
        }
    }

    private static int Netsh(string args)
    {
        var psi = new ProcessStartInfo("netsh.exe", args)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var p = Process.Start(psi)!;
        p.StandardOutput.ReadToEnd();
        p.StandardError.ReadToEnd();
        if (!p.WaitForExit(15000)) { try { p.Kill(); } catch { } return -1; }
        return p.ExitCode;
    }
}
