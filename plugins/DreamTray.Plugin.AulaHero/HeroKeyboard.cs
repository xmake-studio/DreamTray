using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DreamTray.Plugins.AulaHero;

/// <summary>The keyboard's two lighting zones, by the settings subcommand that addresses each.</summary>
internal enum LightZone : byte
{
    /// <summary>The per-key backlight.</summary>
    Keys = 1,
    /// <summary>The light bar ("light box") along the top edge.</summary>
    Bar = 6,
}

/// <summary>
/// One open connection to an AULA HERO magnetic keyboard over its vendor HID
/// channel, and the handful of commands this plugin needs.
///
/// The protocol is the one AULA's web driver speaks (hero.aulastar.com), as
/// documented by the open-source aula-hero-configurator project. Every packet is
/// 63 bytes behind report ID 9:
/// <code>
///   [0] command  [1] subcommand  [2] 0  [3] packet count  [4] packet index
///   [5] data length  [6..61] data  [62] checksum = 255 - ((9 + sum[0..61]) % 256)
/// </code>
/// A read is the write command with bit 0x80 set (0x84 reads what 0x04 writes),
/// and the keyboard answers every packet by echoing its header.
///
/// Lighting lives in settings subcommands 1 (keys) and 6 (light bar), each a
/// 7-byte record: mode, rainbow flag (7 = multicolour), R, G, B, brightness, speed.
/// Mode 0 is "off" in both zones, so going dark is the record with its mode byte
/// zeroed, and coming back is the record as it was.
///
/// The connection is opened per job and disposed after it: the keyboard can be
/// unplugged at any time, and holding nothing open between jobs means a replug
/// needs no handling at all.
/// </summary>
internal sealed class HeroKeyboard : IDisposable
{
    private const ushort VendorId = 0x372E;
    /// <summary>Wired HERO boards; 0x10B0 is a wireless HERO on its cable.</summary>
    private static readonly ushort[] ProductIds = [0x103E, 0x10B0];

    /// <summary>The vendor channel: the collection with this usage carries report 9.</summary>
    private const ushort VendorUsagePage = 0xFF60;
    private const ushort VendorUsage = 0x0061;

    private const byte ReportId = 9;
    private const int PacketLength = 63;
    private const int ReportLength = PacketLength + 1;

    /// <summary>Model id (read with 0x82 sub 1) to name. AULA's own table.</summary>
    private static readonly Dictionary<long, string> Models = new()
    {
        [18691697672195] = "HERO 68 HE",
        [18691697672212] = "HERO 68 AIR",
        [18691697672213] = "WIN68HE Ultra",
        [18691697672207] = "HERO 68 MINI",
        [18691697672218] = "HERO 68 HE NEO",
        [19791209299969] = "HERO 68 HE wireless",
        [21990232555523] = "HERO 68 HE wireless",
        [18691697672232] = "HERO 68 HE JIS",
        [18691697672197] = "HERO 84 HE",
        [18691697672245] = "HERO 84 HE JIS",
        [18691697672210] = "HERO 99",
        [18691697672255] = "HERO 99 HE",
        [18691697672214] = "HERO 87 HE",
        [18691697672216] = "HERO 100",
        [21990232555521] = "HERO 100",
    };

    private readonly SafeFileHandle _handle;
    private readonly ManualResetEvent _done = new(false);

    // The OVERLAPPED block and the report buffer live in unmanaged memory: the
    // kernel writes to both for as long as an I/O is in flight, so neither may be
    // moved by the GC or freed before the I/O has finished or been cancelled.
    private readonly nint _overlapped = Marshal.AllocHGlobal(Marshal.SizeOf<NativeOverlapped>());
    private readonly nint _report = Marshal.AllocHGlobal(ReportLength);

    private HeroKeyboard(SafeFileHandle handle) => _handle = handle;

    /// <summary>Open the first HERO keyboard's vendor channel, or null if none is plugged in.</summary>
    public static HeroKeyboard? Open()
    {
        foreach (string path in Native.HidInterfacePaths())
        {
            if (!IsHero(path)) continue;
            if (!Native.HasUsage(path, VendorUsagePage, VendorUsage, ReportLength)) continue;

            var handle = Native.CreateFile(path, Native.GENERIC_READ | Native.GENERIC_WRITE,
                Native.FILE_SHARE_READ | Native.FILE_SHARE_WRITE, 0, Native.OPEN_EXISTING,
                Native.FILE_FLAG_OVERLAPPED, 0);
            if (handle.IsInvalid) { handle.Dispose(); continue; }
            return new HeroKeyboard(handle);
        }
        return null;
    }

    private static bool IsHero(string path)
    {
        string p = path.ToLowerInvariant();
        return p.Contains($"vid_{VendorId:x4}") && ProductIds.Any(pid => p.Contains($"pid_{pid:x4}"));
    }

    // ---------------------------------------------------------------- commands

    /// <summary>The model name, or a placeholder carrying the raw id for a board AULA's table does not list.</summary>
    public string ReadModel()
    {
        var d = Transact([0x82, 1, 0, 1, 0, 6]);
        long id = 0;
        for (int i = 0; i < 6; i++) id = id * 256 + d[6 + i];
        return Models.TryGetValue(id, out var name) ? name : $"AULA keyboard (model {id})";
    }

    public int ReadFirmware()
    {
        var d = Transact([0x82, 2, 0, 1, 0, 1, 0]);
        return d[7] * 256 + d[6];
    }

    /// <summary>The zone's 7-byte lighting record: mode, rainbow, R, G, B, brightness, speed.</summary>
    public byte[] ReadLighting(LightZone zone) =>
        Transact([0x84, (byte)zone, 0, 1, 0, 0, 0])[6..13];

    public void WriteLighting(LightZone zone, byte[] record)
    {
        if (record.Length != 7) throw new ArgumentException("a lighting record is 7 bytes", nameof(record));
        // AULA's app declares 4 bytes for a multicolour light-bar record and 7
        // otherwise, while always sending all 7. Copied as-is: it is what the
        // firmware has been seen to accept.
        byte length = zone == LightZone.Bar && record[1] == 7 ? (byte)4 : (byte)7;
        Transact([0x04, (byte)zone, 0, 1, 0, length], record);
    }

    // ---------------------------------------------------------------- transport

    /// <summary>
    /// Send one packet and return the keyboard's reply (63 bytes, no report ID).
    /// Retried a few times: the keyboard occasionally drops a packet while busy
    /// scanning, and every command used here is safe to repeat.
    /// </summary>
    private byte[] Transact(byte[] header, byte[]? data = null, int timeoutMs = 400, int tries = 3)
    {
        var packet = new byte[ReportLength];
        packet[0] = ReportId;
        header.CopyTo(packet, 1);
        data?.CopyTo(packet, 7);
        int sum = ReportId;
        for (int i = 1; i < PacketLength; i++) sum += packet[i];
        packet[PacketLength] = (byte)(255 - sum % 256);

        for (int attempt = 0; attempt < tries; attempt++)
        {
            // Drop anything still queued from earlier, so the first reply read is
            // an answer to this packet rather than a leftover.
            Native.HidD_FlushQueue(_handle);

            Marshal.Copy(packet, 0, _report, ReportLength);
            if (!Io(write: true, 1000)) continue;

            long deadline = Environment.TickCount64 + timeoutMs;
            var reply = new byte[ReportLength];
            while (true)
            {
                int left = (int)(deadline - Environment.TickCount64);
                if (left <= 0 || !Io(write: false, left)) break;
                Marshal.Copy(_report, reply, 0, ReportLength);
                // A reply echoes the command, subcommand, packet count and index.
                if (reply[0] == ReportId && reply[1] == packet[1] && reply[2] == packet[2]
                    && reply[4] == packet[4] && reply[5] == packet[5])
                    return reply[1..];
            }
        }
        throw new IOException($"the keyboard did not answer command 0x{header[0]:X2}/{header[1]}");
    }

    /// <summary>
    /// One overlapped read or write of a whole report through <see cref="_report"/>.
    /// False on timeout. A timed-out I/O is cancelled and waited out before this
    /// returns, so the buffers are never left in the kernel's hands.
    /// </summary>
    private bool Io(bool write, int timeoutMs)
    {
        _done.Reset();
        Marshal.StructureToPtr(new NativeOverlapped { EventHandle = _done.SafeWaitHandle.DangerousGetHandle() },
            _overlapped, false);

        bool ok = write
            ? Native.WriteFile(_handle, _report, ReportLength, 0, _overlapped)
            : Native.ReadFile(_handle, _report, ReportLength, 0, _overlapped);
        if (!ok)
        {
            int error = Marshal.GetLastWin32Error();
            if (error != Native.ERROR_IO_PENDING) throw new Win32Exception(error);
            if (!_done.WaitOne(timeoutMs))
            {
                Native.CancelIoEx(_handle, _overlapped);
                Native.GetOverlappedResult(_handle, _overlapped, out _, true);
                return false;
            }
        }

        if (!Native.GetOverlappedResult(_handle, _overlapped, out int transferred, false))
        {
            int error = Marshal.GetLastWin32Error();
            if (error == Native.ERROR_OPERATION_ABORTED) return false;
            throw new Win32Exception(error);
        }
        return transferred == ReportLength;
    }

    public void Dispose()
    {
        _handle.Dispose();
        Marshal.FreeHGlobal(_overlapped);
        Marshal.FreeHGlobal(_report);
        _done.Dispose();
    }

    // ---------------------------------------------------------------- Win32

    private static class Native
    {
        public const uint GENERIC_READ = 0x80000000;
        public const uint GENERIC_WRITE = 0x40000000;
        public const uint FILE_SHARE_READ = 1;
        public const uint FILE_SHARE_WRITE = 2;
        public const uint OPEN_EXISTING = 3;
        public const uint FILE_FLAG_OVERLAPPED = 0x40000000;
        public const int ERROR_IO_PENDING = 997;
        public const int ERROR_OPERATION_ABORTED = 995;

        private const int DIGCF_PRESENT = 0x02;
        private const int DIGCF_DEVICEINTERFACE = 0x10;
        private static readonly nint InvalidHandle = -1;

        [StructLayout(LayoutKind.Sequential)]
        private struct SP_DEVICE_INTERFACE_DATA
        {
            public int cbSize;
            public Guid InterfaceClassGuid;
            public int Flags;
            public nint Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HIDP_CAPS
        {
            public ushort Usage;
            public ushort UsagePage;
            public ushort InputReportByteLength;
            public ushort OutputReportByteLength;
            public ushort FeatureReportByteLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] Reserved;
            public ushort NumberLinkCollectionNodes;
            public ushort NumberInputButtonCaps;
            public ushort NumberInputValueCaps;
            public ushort NumberInputDataIndices;
            public ushort NumberOutputButtonCaps;
            public ushort NumberOutputValueCaps;
            public ushort NumberOutputDataIndices;
            public ushort NumberFeatureButtonCaps;
            public ushort NumberFeatureValueCaps;
            public ushort NumberFeatureDataIndices;
        }

        [DllImport("hid.dll")]
        private static extern void HidD_GetHidGuid(out Guid guid);

        [DllImport("hid.dll")]
        private static extern bool HidD_GetPreparsedData(SafeFileHandle device, out nint preparsed);

        [DllImport("hid.dll")]
        private static extern bool HidD_FreePreparsedData(nint preparsed);

        [DllImport("hid.dll")]
        private static extern int HidP_GetCaps(nint preparsed, out HIDP_CAPS caps);

        [DllImport("hid.dll")]
        public static extern bool HidD_FlushQueue(SafeFileHandle device);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern nint SetupDiGetClassDevs(ref Guid classGuid, nint enumerator, nint parent, int flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInterfaces(
            nint set, nint info, ref Guid classGuid, int index, ref SP_DEVICE_INTERFACE_DATA data);

        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool SetupDiGetDeviceInterfaceDetail(
            nint set, ref SP_DEVICE_INTERFACE_DATA data, nint detail, int size, out int required, nint info);

        [DllImport("setupapi.dll")]
        private static extern bool SetupDiDestroyDeviceInfoList(nint set);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern SafeFileHandle CreateFile(
            string name, uint access, uint share, nint security, uint creation, uint flags, nint template);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool ReadFile(SafeFileHandle file, nint buffer, int count, nint read, nint overlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool WriteFile(SafeFileHandle file, nint buffer, int count, nint written, nint overlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetOverlappedResult(SafeFileHandle file, nint overlapped, out int transferred, bool wait);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CancelIoEx(SafeFileHandle file, nint overlapped);

        /// <summary>Device paths of every present HID collection.</summary>
        public static List<string> HidInterfacePaths()
        {
            var paths = new List<string>();
            HidD_GetHidGuid(out var guid);
            nint set = SetupDiGetClassDevs(ref guid, 0, 0, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
            if (set == InvalidHandle) return paths;
            try
            {
                for (int i = 0; ; i++)
                {
                    var data = new SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
                    if (!SetupDiEnumDeviceInterfaces(set, 0, ref guid, i, ref data)) break;

                    SetupDiGetDeviceInterfaceDetail(set, ref data, 0, 0, out int required, 0);
                    if (required <= 0) continue;
                    nint detail = Marshal.AllocHGlobal(required);
                    try
                    {
                        // SP_DEVICE_INTERFACE_DETAIL_DATA_W.cbSize: 8 on x64 (a DWORD padded
                        // to the struct's alignment), whatever the real buffer size.
                        Marshal.WriteInt32(detail, nint.Size == 8 ? 8 : 6);
                        if (SetupDiGetDeviceInterfaceDetail(set, ref data, detail, required, out _, 0))
                            paths.Add(Marshal.PtrToStringUni(detail + 4) ?? "");
                    }
                    finally { Marshal.FreeHGlobal(detail); }
                }
            }
            finally { SetupDiDestroyDeviceInfoList(set); }
            return paths;
        }

        /// <summary>
        /// True if the collection at <paramref name="path"/> is the one asked for.
        /// Opened with no access rights, which is enough to read the caps and works
        /// even on the collections Windows holds exclusively (the keyboard itself).
        /// </summary>
        public static bool HasUsage(string path, ushort usagePage, ushort usage, int outputLength)
        {
            using var handle = CreateFile(path, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, 0, OPEN_EXISTING, 0, 0);
            if (handle.IsInvalid) return false;
            if (!HidD_GetPreparsedData(handle, out nint preparsed)) return false;
            try
            {
                HidP_GetCaps(preparsed, out var caps);
                return caps.UsagePage == usagePage && caps.Usage == usage
                    && caps.OutputReportByteLength == outputLength;
            }
            finally { HidD_FreePreparsedData(preparsed); }
        }
    }
}
