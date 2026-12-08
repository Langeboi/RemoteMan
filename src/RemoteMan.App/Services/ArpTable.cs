using System.Net;
using System.Runtime.InteropServices;

namespace RemoteMan.App.Services;

/// <summary>
/// MAC addresses from Windows' ARP cache, for devices on this PC's own network (the scan has just talked to them, so
/// they're in it). Off-link devices are never in it under their own address, so a MAC found here is the device's.
/// </summary>
public static class ArpTable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MibIpNetRow
    {
        public int Index;
        public int PhysAddrLen;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)] public byte[] PhysAddr;
        public uint Addr;
        public int Type;   // 1 other, 2 invalid, 3 dynamic, 4 static
    }

    [DllImport("iphlpapi.dll")]
    private static extern int GetIpNetTable(IntPtr table, ref int size, bool sort);

    private static Dictionary<string, string> _cache = new();
    private static DateTime _read;
    private static readonly object Lock = new();

    /// <summary>"AA:BB:CC:DD:EE:FF" for an IPv4 address, or null.</summary>
    public static string? Lookup(string address)
    {
        lock (Lock)
        {
            // The table is read at most every 2 s: a scan asks for hundreds of hosts.
            if (DateTime.UtcNow - _read > TimeSpan.FromSeconds(2)) { _cache = Read(); _read = DateTime.UtcNow; }
            return _cache.TryGetValue(address, out var mac) ? mac : null;
        }
    }

    private static Dictionary<string, string> Read()
    {
        var map = new Dictionary<string, string>();
        if (!OperatingSystem.IsWindows()) return map;
        try
        {
            var size = 0;
            GetIpNetTable(IntPtr.Zero, ref size, false);
            if (size <= 0) return map;
            var buf = Marshal.AllocHGlobal(size);
            try
            {
                if (GetIpNetTable(buf, ref size, false) != 0) return map;
                var count = Marshal.ReadInt32(buf);
                var rowSize = Marshal.SizeOf<MibIpNetRow>();
                for (var i = 0; i < count; i++)
                {
                    var row = Marshal.PtrToStructure<MibIpNetRow>(buf + 4 + i * rowSize);
                    if (row.Type is not (3 or 4) || row.PhysAddrLen != 6) continue;
                    var mac = row.PhysAddr.Take(6).ToArray();
                    if (mac.All(b => b == 0) || mac.All(b => b == 0xFF)) continue;
                    map[new IPAddress(row.Addr).ToString()] = string.Join(":", mac.Select(b => b.ToString("X2")));
                }
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or ExternalException) { }
        return map;
    }
}
