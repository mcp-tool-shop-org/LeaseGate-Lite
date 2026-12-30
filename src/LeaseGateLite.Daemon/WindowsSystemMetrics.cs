using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace LeaseGateLite.Daemon;

/// <summary>
/// Cross-platform fallback metrics provider used when the daemon runs without a custom provider on non-Windows hosts.
/// Surfaces probe unavailability so <see cref="DaemonState"/> enters degraded mode cleanly.
/// </summary>
internal sealed class UnsupportedPlatformSystemMetrics : ISystemMetrics
{
    public int GetCpuPercent() => throw new PlatformNotSupportedException("Windows system metrics are unavailable on this platform.");
    public int GetAvailableRamPercent() => throw new PlatformNotSupportedException("Windows system metrics are unavailable on this platform.");
}

/// <summary>
/// Windows-native system metrics via GlobalMemoryStatusEx and performance counters.
/// Samples CPU and RAM on a background loop so callers read cached values without blocking,
/// and propagates hardware probe errors so the daemon enters degraded mode rather than fabricating readings.
/// </summary>
public sealed class WindowsSystemMetrics : ISystemMetrics, IDisposable
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private sealed class MEMORYSTATUSEX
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
            dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>();
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX lpBuffer);

    private readonly CancellationTokenSource _cts = new();
    private readonly Task? _samplerTask;
    private readonly Func<int>? _customCpuProbe;
    private readonly Func<int>? _customRamProbe;
    private System.Diagnostics.PerformanceCounter? _cpuCounter;
    private volatile int _cachedCpuPercent;
    private volatile int _cachedAvailableRamPercent;
    private volatile string? _cpuProbeError;
    private volatile string? _ramProbeError;
    private int _disposed;

    [SupportedOSPlatform("windows")]
    public WindowsSystemMetrics()
    {
        try
        {
            _cachedAvailableRamPercent = SampleWindowsRamPercent();
        }
        catch (Exception ex)
        {
            _ramProbeError = $"RAM probe failed: {ex.Message}";
        }

        _samplerTask = Task.Run(() => RunWindowsSamplerLoopAsync(_cts.Token));
    }

    /// <summary>
    /// Test seam accepting injectable probe delegates so clamping, zero-memory guards,
    /// error propagation, and idempotent disposal can be verified on any OS.
    /// </summary>
    internal WindowsSystemMetrics(Func<int> cpuProbe, Func<int> ramProbe)
    {
        _customCpuProbe = cpuProbe ?? throw new ArgumentNullException(nameof(cpuProbe));
        _customRamProbe = ramProbe ?? throw new ArgumentNullException(nameof(ramProbe));
    }

    /// <summary>
    /// Get system-wide CPU usage percentage (0-100).
    /// Throws <see cref="InvalidOperationException"/> when the underlying hardware probe fails
    /// so <see cref="DaemonState"/> engages degraded mode.
    /// </summary>
    public int GetCpuPercent()
    {
        if (_customCpuProbe is not null)
        {
            return Math.Clamp(_customCpuProbe(), 0, 100);
        }

        var error = _cpuProbeError;
        if (!string.IsNullOrEmpty(error))
        {
            throw new InvalidOperationException(error);
        }

        return _cachedCpuPercent;
    }

    /// <summary>
    /// Get available RAM percentage (0-100).
    /// Throws <see cref="InvalidOperationException"/> when the underlying memory probe fails
    /// so <see cref="DaemonState"/> engages degraded mode.
    /// </summary>
    public int GetAvailableRamPercent()
    {
        if (_customRamProbe is not null)
        {
            return Math.Clamp(_customRamProbe(), 0, 100);
        }

        var error = _ramProbeError;
        if (!string.IsNullOrEmpty(error))
        {
            throw new InvalidOperationException(error);
        }

        return _cachedAvailableRamPercent;
    }

    /// <summary>
    /// Get memory pressure percentage (0-100).
    /// Formula: 100 - availableRamPercent.
    /// </summary>
    public int GetMemoryPressurePercent()
    {
        return 100 - GetAvailableRamPercent();
    }

    /// <summary>
    /// Computes available RAM percentage from total and available physical byte counts,
    /// guarding against <c>totalPhys == 0</c>.
    /// </summary>
    internal static int ComputeAvailableRamPercent(ulong totalPhys, ulong availPhys)
    {
        if (totalPhys == 0)
        {
            throw new InvalidOperationException("Physical memory probe reported zero total RAM.");
        }

        var availablePercent = (int)Math.Round(100.0 * availPhys / totalPhys);
        return Math.Clamp(availablePercent, 0, 100);
    }

    /// <summary>
    /// Get detailed memory info for diagnostics.
    /// </summary>
    public (ulong TotalPhysicalGB, ulong AvailablePhysicalGB, int AvailablePercent, int UsedPercent) GetMemoryDetails()
    {
        if (!OperatingSystem.IsWindows())
        {
            return (0, 0, 0, 0);
        }

        return ReadWindowsMemoryDetails();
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
            _samplerTask?.Wait(TimeSpan.FromMilliseconds(500));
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

    [SupportedOSPlatform("windows")]
    private async Task RunWindowsSamplerLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            InitializeCpuCounter();

            // Prime briefly after counter creation so cold-start warmup yields a real sample promptly.
            if (_cpuCounter is not null)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken).ConfigureAwait(false);
                UpdateCpuSample();
            }

            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                UpdateCpuSample();
                UpdateRamSample();
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
    }

    [SupportedOSPlatform("windows")]
    private void InitializeCpuCounter()
    {
        try
        {
            _cpuCounter = new System.Diagnostics.PerformanceCounter("Processor", "% Processor Time", "_Total");
            // First call to NextValue() primes the counter baseline on the background thread.
            _ = _cpuCounter.NextValue();
            _cpuProbeError = null;
        }
        catch (Exception ex)
        {
            _cpuCounter?.Dispose();
            _cpuCounter = null;
            _cpuProbeError = $"CPU performance counter initialization failed: {ex.Message}";
        }
    }

    [SupportedOSPlatform("windows")]
    private void UpdateCpuSample()
    {
        try
        {
            if (_cpuCounter is null)
            {
                InitializeCpuCounter();
                if (_cpuCounter is null)
                {
                    return;
                }
            }

            var cpuValue = _cpuCounter.NextValue();
            _cachedCpuPercent = Math.Clamp((int)Math.Round(cpuValue), 0, 100);
            _cpuProbeError = null;
        }
        catch (Exception ex)
        {
            _cpuProbeError = $"CPU performance counter sample failed: {ex.Message}";
        }
    }

    [SupportedOSPlatform("windows")]
    private void UpdateRamSample()
    {
        try
        {
            _cachedAvailableRamPercent = SampleWindowsRamPercent();
            _ramProbeError = null;
        }
        catch (Exception ex)
        {
            _ramProbeError = $"RAM probe failed: {ex.Message}";
        }
    }

    [SupportedOSPlatform("windows")]
    private static int SampleWindowsRamPercent()
    {
        var memStatus = new MEMORYSTATUSEX();
        if (!GlobalMemoryStatusEx(memStatus))
        {
            var win32Error = Marshal.GetLastWin32Error();
            throw new InvalidOperationException($"GlobalMemoryStatusEx failed with error {win32Error}.");
        }

        return ComputeAvailableRamPercent(memStatus.ullTotalPhys, memStatus.ullAvailPhys);
    }

    [SupportedOSPlatform("windows")]
    private static (ulong TotalPhysicalGB, ulong AvailablePhysicalGB, int AvailablePercent, int UsedPercent) ReadWindowsMemoryDetails()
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
            var availPercent = ComputeAvailableRamPercent(memStatus.ullTotalPhys, memStatus.ullAvailPhys);
            var usedPercent = 100 - availPercent;

            return (totalGB, availGB, availPercent, usedPercent);
        }
        catch
        {
            return (0, 0, 0, 0);
        }
    }
}
