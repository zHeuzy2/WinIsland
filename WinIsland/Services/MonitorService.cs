using System.Net.NetworkInformation;
using static WinIsland.Native;

namespace WinIsland.Services;

/// <summary>
/// Samples CPU, memory and network throughput once per second and publishes an
/// immutable <see cref="MonitorSnapshot"/> with a short rolling history for the
/// sparklines. Everything comes from cheap kernel counters (no WMI, no perf
/// counters), so running it in the background costs next to nothing.
/// </summary>
public sealed class MonitorService
{
    public const int HistoryLength = 40;

    private readonly AppState _state;
    private readonly Queue<float> _cpu = new(), _ram = new(), _down = new(), _up = new();

    private ulong _lastIdle, _lastKernel, _lastUser;
    private long _lastRx = -1, _lastTx = -1;
    private DateTime _lastNetSample;

    public MonitorService(AppState state) => _state = state;

    public void Start()
    {
        var t = new Thread(Loop) { IsBackground = true, Name = "WinIsland.Monitor", Priority = ThreadPriority.BelowNormal };
        t.Start();
    }

    private void Loop()
    {
        // Prime the CPU baseline so the first published value is meaningful.
        SampleCpu();
        SampleNet(out _, out _);
        while (true)
        {
            Thread.Sleep(1000);
            try { Publish(); }
            catch { /* never kill the sampler */ }
        }
    }

    private void Publish()
    {
        float cpu = SampleCpu();

        var mem = new MEMORYSTATUSEX { dwLength = (uint)System.Runtime.InteropServices.Marshal.SizeOf<MEMORYSTATUSEX>() };
        GlobalMemoryStatusEx(ref mem);
        double totalGb = mem.ullTotalPhys / 1073741824.0;
        double usedGb = (mem.ullTotalPhys - mem.ullAvailPhys) / 1073741824.0;
        float ram = totalGb > 0 ? (float)(usedGb / totalGb * 100.0) : 0f;

        SampleNet(out double down, out double up);

        Push(_cpu, cpu);
        Push(_ram, ram);
        Push(_down, (float)down);
        Push(_up, (float)up);

        _state.Monitor = new MonitorSnapshot
        {
            HasData = true,
            CpuPercent = cpu,
            RamPercent = ram,
            RamUsedGb = usedGb,
            RamTotalGb = totalGb,
            NetDownBps = down,
            NetUpBps = up,
            CpuHistory = Padded(_cpu),
            RamHistory = Padded(_ram),
            DownHistory = Padded(_down),
            UpHistory = Padded(_up),
        };
    }

    /// <summary>Busy fraction (0..100) since the previous call.</summary>
    private float SampleCpu()
    {
        if (!GetSystemTimes(out var idleFt, out var kernelFt, out var userFt)) return 0;
        ulong idle = idleFt.Value, kernel = kernelFt.Value, user = userFt.Value;
        ulong dIdle = idle - _lastIdle, dKernel = kernel - _lastKernel, dUser = user - _lastUser;
        _lastIdle = idle; _lastKernel = kernel; _lastUser = user;

        // Kernel time includes idle time.
        ulong total = dKernel + dUser;
        if (total == 0) return 0;
        double busy = 1.0 - (double)dIdle / total;
        return (float)Math.Clamp(busy * 100.0, 0, 100);
    }

    /// <summary>Bytes/sec received and sent across active physical-ish adapters.</summary>
    private void SampleNet(out double downBps, out double upBps)
    {
        downBps = upBps = 0;
        long rx = 0, tx = 0;
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            try
            {
                var s = ni.GetIPStatistics();
                rx += s.BytesReceived;
                tx += s.BytesSent;
            }
            catch { }
        }

        var now = DateTime.UtcNow;
        if (_lastRx >= 0)
        {
            double secs = (now - _lastNetSample).TotalSeconds;
            if (secs > 0.2)
            {
                // Counters can go backwards when adapters disappear; clamp to 0.
                downBps = Math.Max(0, rx - _lastRx) / secs;
                upBps = Math.Max(0, tx - _lastTx) / secs;
            }
        }
        _lastRx = rx; _lastTx = tx; _lastNetSample = now;
    }

    private static void Push(Queue<float> q, float v)
    {
        q.Enqueue(v);
        while (q.Count > HistoryLength) q.Dequeue();
    }

    private static float[] Padded(Queue<float> q)
    {
        var arr = new float[HistoryLength];
        int offset = HistoryLength - q.Count;
        int i = 0;
        foreach (var v in q) arr[offset + i++] = v;
        return arr;
    }

    /// <summary>Human-readable throughput, e.g. "1,2 MB/s".</summary>
    public static string FormatRate(double bps)
    {
        string[] units = { "B/s", "KB/s", "MB/s", "GB/s" };
        int u = 0;
        while (bps >= 1000 && u < units.Length - 1) { bps /= 1024; u++; }
        return bps >= 100 || u == 0 ? $"{bps:0} {units[u]}" : $"{bps:0.0} {units[u]}";
    }
}
