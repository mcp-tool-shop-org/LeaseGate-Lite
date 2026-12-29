using System.Runtime.InteropServices;

namespace LeaseGateLite.Daemon;

/// <summary>
/// Windows-native system metrics via GlobalMemoryStatusEx and performance counters.
/// Samples CPU and RAM on a background loop so callers read cached values without blocking.
/// </summary>
public sealed class WindowsSystemMetrics : ISystemMetrics, IDisposable
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private class MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;

        public MEMORYSTATUSEX()
        {
            dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX lpBuffer);

    private readonly CancellationTokenSource _cts = new();
    private readonly Task _samplerTask;
    private System.Diagnostics.PerformanceCounter? _cpuCounter;
    private volatile int _cachedCpuPercent;
    private volatile int _cachedAvailableRamPercent;
    private int _disposed;

    public WindowsSystemMetrics()
    {
        _cachedAvailableRamPercent = SampleAvailableRamPercentCore();
        _samplerTask = Task.Run(() => RunSamplerLoopAsync(_cts.Token));
    }

    /// <summary>
    /// Get system-wide CPU usage percentage (0-100) from the background sampler cache.
    /// Never blocks on PerformanceCounter initialization or sampling.
    /// </summary>
    public int GetCpuPercent()
    {
        return _cachedCpuPercent;
    }

    /// <summary>
    /// Get available RAM percentage (0-100) from the background sampler cache.
    /// </summary>
    public int GetAvailableRamPercent()
    {
        return _cachedAvailableRamPercent;
    }

    /// <summary>
    /// Get memory pressure percentage (0-100).
    /// This is the inverse of available RAM - higher means more pressure.
    /// Formula: 100 - availableRamPercent
    /// </summary>
    public int GetMemoryPressurePercent()
    {
        return 100 - GetAvailableRamPercent();
    }

    /// <summary>
    /// Get detailed memory info for diagnostics.
    /// </summary>
    public (ulong TotalPhysicalGB, ulong AvailablePhysicalGB, int AvailablePercent, int UsedPercent) GetMemoryDetails()
    {
        try
        {
            var memStatus = new MEMORYSTATUSEX();
            if (!GlobalMemoryStatusEx(memStatus) || memStatus.ullTotalPhys == 0)
            {
                return (0, 0, 0, 0);
            }

            var totalGB = memStatus.ullTotalPhys / (1024UL * 1024 * 1024);
            var availGB = memStatus.ullAvailPhys / (1024UL * 1024 * 1024);
            var availPercent = (int)Math.Round(100.0 * memStatus.ullAvailPhys / memStatus.ullTotalPhys);
            var usedPercent = 100 - availPercent;

            return (totalGB, availGB, availPercent, usedPercent);
        }
        catch
        {
            return (0, 0, 0, 0);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _cts.Cancel();
            _samplerTask.Wait(TimeSpan.FromMilliseconds(500));
        }
        catch
        {
            // Best-effort shutdown
        }
        finally
        {
            _cpuCounter?.Dispose();
            _cpuCounter = null;
            _cts.Dispose();
        }
    }

    private async Task RunSamplerLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            InitializeCpuCounter();

            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                _cachedCpuPercent = SampleCpuPercentCore();
                _cachedAvailableRamPercent = SampleAvailableRamPercentCore();
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
    }

    private void InitializeCpuCounter()
    {
        try
        {
            _cpuCounter = new System.Diagnostics.PerformanceCounter("Processor", "% Processor Time", "_Total");
            // First call to NextValue() always returns 0; prime the counter on the background thread.
            _ = _cpuCounter.NextValue();
        }
        catch
        {
            _cpuCounter?.Dispose();
            _cpuCounter = null;
            _cachedCpuPercent = 50;
        }
    }

    private int SampleCpuPercentCore()
    {
        try
        {
            if (_cpuCounter is null)
            {
                InitializeCpuCounter();
                return _cachedCpuPercent;
            }

            var cpuValue = _cpuCounter.NextValue();
            return Math.Clamp((int)Math.Round(cpuValue), 0, 100);
        }
        catch
        {
            return 50;
        }
    }

    private static int SampleAvailableRamPercentCore()
    {
        try
        {
            var memStatus = new MEMORYSTATUSEX();
            if (!GlobalMemoryStatusEx(memStatus) || memStatus.ullTotalPhys == 0)
            {
                return 35;
            }

            var availablePercent = (int)Math.Round(100.0 * memStatus.ullAvailPhys / memStatus.ullTotalPhys);
            return Math.Clamp(availablePercent, 0, 100);
        }
        catch
        {
            return 35;
        }
    }
}
