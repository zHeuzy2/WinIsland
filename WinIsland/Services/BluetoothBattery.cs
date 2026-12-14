using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace WinIsland.Services;

/// <summary>
/// Reads Bluetooth battery levels from the PnP device tree. Windows stores the
/// level that headsets report over Hands-Free (and BLE devices over the Battery
/// Service) in the device property {104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2 —
/// the same value Settings › Bluetooth shows. SetupAPI reads it in a few ms.
/// </summary>
internal static class BluetoothBattery
{
    public readonly record struct Level(int Percent, bool IsAudio);

    private static readonly Regex Address = new(@"(?<![0-9A-F])[0-9A-F]{12}(?![0-9A-F])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Service UUIDs of audio profiles: Hands-Free (111E/111F), Headset (1108/1112), A2DP sink (110B).
    private static readonly string[] AudioServices = { "0000111E", "0000111F", "00001108", "00001112", "0000110B" };

    /// <summary>Battery level by Bluetooth address (12 uppercase hex digits).</summary>
    public static Dictionary<string, Level> Read()
    {
        var result = new Dictionary<string, Level>();
        IntPtr set = SetupDiGetClassDevsW(IntPtr.Zero, null, IntPtr.Zero, DIGCF_PRESENT | DIGCF_ALLCLASSES);
        if (set == new IntPtr(-1)) return result;
        try
        {
            var data = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
            var key = new DEVPROPKEY { fmtid = new Guid("104EA319-6EE2-4701-BD47-8DDBF425BBE5"), pid = 2 };
            var idBuf = new StringBuilder(512);
            var buf = new byte[4];
            for (uint i = 0; SetupDiEnumDeviceInfo(set, i, ref data); i++)
            {
                if (!SetupDiGetDeviceInstanceIdW(set, ref data, idBuf, idBuf.Capacity, out _)) continue;
                string id = idBuf.ToString();
                if (!id.StartsWith("BTHENUM\\", StringComparison.OrdinalIgnoreCase)
                    && !id.StartsWith("BTHLE", StringComparison.OrdinalIgnoreCase)) continue;
                if (!SetupDiGetDevicePropertyW(set, ref data, ref key, out uint type, buf, (uint)buf.Length, out _, 0)) continue;
                if (type != DEVPROP_TYPE_BYTE) continue;
                int pct = buf[0];
                if (pct > 100) continue;

                var matches = Address.Matches(id);
                if (matches.Count == 0) continue;
                string addr = matches[^1].Value.ToUpperInvariant();
                bool audio = AudioServices.Any(s => id.Contains("{" + s, StringComparison.OrdinalIgnoreCase));
                // A device can expose the level on several service nodes; keep the audio one.
                if (!result.TryGetValue(addr, out var existing) || (audio && !existing.IsAudio))
                    result[addr] = new Level(pct, audio || (existing.IsAudio));
            }
        }
        catch { }
        finally { SetupDiDestroyDeviceInfoList(set); }
        return result;
    }

    private const uint DIGCF_PRESENT = 0x2, DIGCF_ALLCLASSES = 0x4;
    private const uint DEVPROP_TYPE_BYTE = 0x3;

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVPROPKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevsW(IntPtr classGuid, string? enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInfo(IntPtr set, uint index, ref SP_DEVINFO_DATA data);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInstanceIdW(IntPtr set, ref SP_DEVINFO_DATA data,
        StringBuilder id, int size, out int required);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDevicePropertyW(IntPtr set, ref SP_DEVINFO_DATA data, ref DEVPROPKEY key,
        out uint type, byte[] buffer, uint size, out uint required, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
}
