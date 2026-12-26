using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Douze.ImageBench;

/// <summary>
/// Measures a run: wall time, managed allocations (<c>GC.GetTotalAllocatedBytes</c>), the peak of the managed heap (polled) and
/// of native malloc (macOS: <c>malloc_zone_statistics</c>, Linux: glibc <c>mallinfo2</c>, polled every 5 ms, above what was
/// in use when the run started), and the process' lifetime peak physical footprint (macOS: <c>proc_pid_rusage</c>, Linux:
/// <c>/proc/self/status</c> <c>VmHWM</c>).
/// </summary>
internal sealed class Meter : IDisposable
{
    private readonly Stopwatch _wall = Stopwatch.StartNew();
    private readonly long _allocated = GC.GetTotalAllocatedBytes(precise: true);
    private readonly long _mallocBase = MallocInUse();
    private readonly Thread _poller;
    private volatile bool _stop;
    private long _mallocPeak;
    private long _managedPeak;

    private Meter()
    {
        _mallocPeak = _mallocBase;
        _poller = new Thread(Poll) { IsBackground = true, Priority = ThreadPriority.AboveNormal };
        _poller.Start();
    }

    public static Meter Start()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        return new Meter();
    }

    private void Poll()
    {
        while (!_stop)
        {
            _mallocPeak = Math.Max(_mallocPeak, MallocInUse());
            _managedPeak = Math.Max(_managedPeak, GC.GetTotalMemory(forceFullCollection: false));
            Thread.Sleep(5);
        }
    }

    public Report Stop()
    {
        var wall = _wall.Elapsed;
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - _allocated;
        _stop = true;
        _poller.Join();

        return new Report(wall, allocated, _managedPeak, Math.Max(0, _mallocPeak - _mallocBase), PeakFootprint());
    }

    public void Dispose() => _stop = true;

    [StructLayout(LayoutKind.Sequential)]
    private struct MallocStatistics
    {
        public uint BlocksInUse;
        public nuint SizeInUse;
        public nuint MaxSizeInUse;
        public nuint SizeAllocated;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MallInfo2
    {
        public nuint Arena;
        public nuint OrdBlks;
        public nuint SmBlks;
        public nuint HBlks;
        public nuint HBlkHd;
        public nuint USmBlks;
        public nuint FSmBlks;
        public nuint UOrdBlks;
        public nuint FOrdBlks;
        public nuint KeepCost;
    }

    [DllImport("libSystem.dylib")]
    private static extern void malloc_zone_statistics(IntPtr zone, out MallocStatistics stats);

    [DllImport("libSystem.dylib")]
    private static extern unsafe int proc_pid_rusage(int pid, int flavor, ulong* buffer);

    [DllImport("libc", EntryPoint = "mallinfo2")]
    private static extern MallInfo2 LinuxMallInfo2();

    private static long MallocInUse()
    {
        if (OperatingSystem.IsMacOS())
        {
            malloc_zone_statistics(IntPtr.Zero, out var stats);
            return (long)stats.SizeInUse;
        }

        if (OperatingSystem.IsLinux())
        {
            var info = LinuxMallInfo2();
            return (long)(info.UOrdBlks + info.HBlkHd);
        }

        return 0;
    }

    private static unsafe long PeakFootprint()
    {
        if (OperatingSystem.IsMacOS())
        {
            // rusage_info_v4: a 16 byte uuid, then 64 bit fields; ri_lifetime_max_phys_footprint is the 29th of those.
            var buffer = stackalloc ulong[64];
            return proc_pid_rusage(Environment.ProcessId, 4, buffer) == 0 ? (long)buffer[2 + 28] : 0;
        }

        if (OperatingSystem.IsLinux())
        {
            foreach (var line in File.ReadLines("/proc/self/status"))
            {
                if (line.StartsWith("VmHWM:", StringComparison.Ordinal))
                {
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);

                    if (parts.Length >= 2 && long.TryParse(parts[1], CultureInfo.InvariantCulture, out var kb))
                    {
                        return kb * 1024;
                    }
                }
            }
        }

        return 0;
    }
}

internal sealed record Report(TimeSpan Wall, long Allocated, long ManagedPeak, long MallocPeak, long Footprint)
{
    public string Format(string what)
    {
        return string.Create(CultureInfo.InvariantCulture,
            $"{what} | wall {Wall.TotalSeconds:F2} s | allocated {Mb(Allocated)} | managed heap peak {Mb(ManagedPeak)} | malloc peak {Mb(MallocPeak)} | footprint peak {Mb(Footprint)}");
    }

    private static string Mb(long bytes) => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0 / 1024:F1} MB");
}
