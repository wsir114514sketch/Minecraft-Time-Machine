using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace GtnhBackupManager;

/// <summary>
/// Lightweight background system monitor sampling CPU, RAM, and GPU VRAM usage every 2 seconds.
/// Uses native Windows APIs (GetSystemTimes, GlobalMemoryStatusEx, nvidia-smi / DXGI+PDH) with zero external packages.
/// </summary>
public sealed class SystemMetricsService : IDisposable
{
    private const double BytesPerGb = 1024.0 * 1024.0 * 1024.0;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _snapLock = new();
    private SystemMetricsInfo _snapshot = new(0, 0, 0, 0, false, 0, 0, 0, null);
    private long _lastAccessUtcTicks;
    private volatile bool _hasSampledOnce;
    private int _wakeTriggerRunning;

    private bool _hasPrevCpu;
    private ulong _prevIdle;
    private ulong _prevKernel;
    private ulong _prevUser;

    private string? _nvidiaSmiPath;
    private bool _nvidiaChecked;

    private IntPtr _pdhQuery = IntPtr.Zero;
    private IntPtr _pdhCounter = IntPtr.Zero;
    private bool _dxgiAttempted;
    private string? _dxgiGpuName;
    private ulong _dxgiTotalVramBytes;

    public SystemMetricsService()
    {
        // Lazy mode: start sleeping (0 CPU / 0 nvidia-smi calls) until UI polls GetSnapshot().
    }

    public bool IsSleeping
    {
        get
        {
            var last = Interlocked.Read(ref _lastAccessUtcTicks);
            if (last == 0) return true;
            return (DateTimeOffset.UtcNow.Ticks - last) > TimeSpan.FromSeconds(15).Ticks;
        }
    }

    public void Start(CancellationToken appStopping)
    {
        appStopping.Register(() =>
        {
            try { _cts.Cancel(); } catch { }
        });

        _ = Task.Run(async () =>
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(2000, _cts.Token);
                    if (!IsSleeping)
                    {
                        SampleOnce();
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    // Keep sampling loop alive on transient probe errors.
                }
            }
        });
    }

    public SystemMetricsInfo GetSnapshot()
    {
        var wasSleeping = IsSleeping || !_hasSampledOnce;
        Interlocked.Exchange(ref _lastAccessUtcTicks, DateTimeOffset.UtcNow.Ticks);

        if (wasSleeping && Interlocked.CompareExchange(ref _wakeTriggerRunning, 1, 0) == 0)
        {
            _ = Task.Run(() =>
            {
                try { SampleOnce(); }
                finally { Interlocked.Exchange(ref _wakeTriggerRunning, 0); }
            });
        }

        lock (_snapLock)
        {
            return _snapshot;
        }
    }

    private void SampleOnce()
    {
        var cpu = SampleCpuPercent();
        var (ramPct, ramUsedGb, ramTotalGb) = SampleRam();
        var (vramAvail, vramPct, vramUsedGb, vramTotalGb, gpuName) = SampleVram();
        _hasSampledOnce = true;

        var next = new SystemMetricsInfo(
            Math.Round(cpu, 1),
            Math.Round(ramPct, 1),
            Math.Round(ramUsedGb, 2),
            Math.Round(ramTotalGb, 2),
            vramAvail,
            Math.Round(vramPct, 1),
            Math.Round(vramUsedGb, 2),
            Math.Round(vramTotalGb, 2),
            gpuName
        );

        lock (_snapLock)
        {
            _snapshot = next;
        }
    }

    private double SampleCpuPercent()
    {
        if (!GetSystemTimes(out var idleFt, out var kernelFt, out var userFt))
        {
            return 0;
        }

        var idle = ToUInt64(idleFt);
        var kernel = ToUInt64(kernelFt);
        var user = ToUInt64(userFt);

        if (!_hasPrevCpu)
        {
            _prevIdle = idle;
            _prevKernel = kernel;
            _prevUser = user;
            _hasPrevCpu = true;
            return 0;
        }

        var dIdle = idle >= _prevIdle ? idle - _prevIdle : 0;
        var dKernel = kernel >= _prevKernel ? kernel - _prevKernel : 0;
        var dUser = user >= _prevUser ? user - _prevUser : 0;

        _prevIdle = idle;
        _prevKernel = kernel;
        _prevUser = user;

        var total = dKernel + dUser;
        if (total == 0) return 0;

        var busy = total > dIdle ? total - dIdle : 0;
        return Math.Clamp(busy * 100.0 / total, 0, 100);
    }

    private static (double Percent, double UsedGb, double TotalGb) SampleRam()
    {
        var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref mem) || mem.ullTotalPhys == 0)
        {
            return (0, 0, 0);
        }

        var total = mem.ullTotalPhys;
        var used = total >= mem.ullAvailPhys ? total - mem.ullAvailPhys : 0;
        var pct = Math.Clamp(used * 100.0 / total, 0, 100);
        return (pct, used / BytesPerGb, total / BytesPerGb);
    }

    private (bool Available, double Percent, double UsedGb, double TotalGb, string? GpuName) SampleVram()
    {
        // Tier 1: NVIDIA GPUs via nvidia-smi (fast, accurate dedicated VRAM)
        var nvidia = TrySampleNvidiaSmi();
        if (nvidia.Available)
        {
            return nvidia;
        }

        // Tier 2: Universal Windows WDDM 2.0+ fallback (AMD / Intel / any GPU via DXGI + PDH)
        return TrySampleDxgiPdh();
    }

    private (bool Available, double Percent, double UsedGb, double TotalGb, string? GpuName) TrySampleNvidiaSmi()
    {
        try
        {
            if (!_nvidiaChecked)
            {
                _nvidiaChecked = true;
                _nvidiaSmiPath = ResolveNvidiaSmiPath();
            }

            if (string.IsNullOrEmpty(_nvidiaSmiPath))
            {
                return (false, 0, 0, 0, null);
            }

            var psi = new ProcessStartInfo
            {
                FileName = _nvidiaSmiPath,
                Arguments = "--query-gpu=name,memory.used,memory.total --format=csv,noheader,nounits",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi);
            if (proc == null) return (false, 0, 0, 0, null);

            var output = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(2000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return (false, 0, 0, 0, null);
            }

            if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(output))
            {
                return (false, 0, 0, 0, null);
            }

            string? bestName = null;
            double bestUsedMib = 0;
            double bestTotalMib = 0;

            foreach (var rawLine in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = rawLine.Split(',');
                if (parts.Length < 3) continue;
                var name = parts[0].Trim();
                if (!double.TryParse(parts[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var usedMib)) continue;
                if (!double.TryParse(parts[2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var totalMib)) continue;
                if (totalMib > bestTotalMib)
                {
                    bestName = name;
                    bestUsedMib = usedMib;
                    bestTotalMib = totalMib;
                }
            }

            if (bestTotalMib <= 0) return (false, 0, 0, 0, null);

            var pct = Math.Clamp(bestUsedMib * 100.0 / bestTotalMib, 0, 100);
            return (true, pct, bestUsedMib / 1024.0, bestTotalMib / 1024.0, bestName);
        }
        catch
        {
            return (false, 0, 0, 0, null);
        }
    }

    private static string? ResolveNvidiaSmiPath()
    {
        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var candidates = new[]
        {
            Path.Combine(winDir, "System32", "nvidia-smi.exe"),
            Path.Combine(progFiles, "NVIDIA Corporation", "NVSMI", "nvidia-smi.exe")
        };

        foreach (var c in candidates)
        {
            if (File.Exists(c)) return c;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (var dir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    var full = Path.Combine(dir.Trim(), "nvidia-smi.exe");
                    if (File.Exists(full)) return full;
                }
                catch { }
            }
        }

        return null;
    }

    private (bool Available, double Percent, double UsedGb, double TotalGb, string? GpuName) TrySampleDxgiPdh()
    {
        try
        {
            if (!_dxgiAttempted)
            {
                _dxgiAttempted = true;
                InitDxgiPdh();
            }

            if (_pdhQuery == IntPtr.Zero || _pdhCounter == IntPtr.Zero || _dxgiTotalVramBytes == 0)
            {
                return (false, 0, 0, 0, null);
            }

            if (PdhCollectQueryData(_pdhQuery) != 0)
            {
                return (false, 0, 0, 0, null);
            }

            if (PdhGetFormattedCounterValue(_pdhCounter, PDH_FMT_LARGE, IntPtr.Zero, out var val) != 0 || val.CStatus != 0)
            {
                return (false, 0, 0, 0, null);
            }

            var usedBytes = Math.Max(0L, val.longValue);
            var totalGb = _dxgiTotalVramBytes / BytesPerGb;
            var usedGb = usedBytes / BytesPerGb;
            var pct = Math.Clamp(usedBytes * 100.0 / _dxgiTotalVramBytes, 0, 100);
            return (true, pct, usedGb, totalGb, _dxgiGpuName);
        }
        catch
        {
            return (false, 0, 0, 0, null);
        }
    }

    private void InitDxgiPdh()
    {
        var iidFactory1 = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
        if (CreateDXGIFactory1(ref iidFactory1, out var factoryPtr) != 0 || factoryPtr == IntPtr.Zero)
        {
            return;
        }

        try
        {
            var vtable = Marshal.ReadIntPtr(factoryPtr);
            // IDXGIFactory1::EnumAdapters1 is slot 12 (IUnknown:3 + IDXGIObject:4 + IDXGIFactory:5)
            var enumAdapters1Ptr = Marshal.ReadIntPtr(vtable, 12 * IntPtr.Size);
            var enumAdapters1 = Marshal.GetDelegateForFunctionPointer<EnumAdapters1Delegate>(enumAdapters1Ptr);

            string? bestName = null;
            ulong bestDedicated = 0;
            uint bestLow = 0;
            int bestHigh = 0;

            for (uint idx = 0; idx < 16; idx++)
            {
                var hr = enumAdapters1(factoryPtr, idx, out var adapterPtr);
                if (hr != 0 || adapterPtr == IntPtr.Zero) break;

                try
                {
                    var aVtable = Marshal.ReadIntPtr(adapterPtr);
                    // IDXGIAdapter1::GetDesc1 is slot 10 (IUnknown:3 + IDXGIObject:4 + IDXGIAdapter:3)
                    var getDesc1Ptr = Marshal.ReadIntPtr(aVtable, 10 * IntPtr.Size);
                    var getDesc1 = Marshal.GetDelegateForFunctionPointer<GetDesc1Delegate>(getDesc1Ptr);

                    if (getDesc1(adapterPtr, out var desc) == 0)
                    {
                        const uint DXGI_ADAPTER_FLAG_SOFTWARE = 2;
                        if ((desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) != 0) continue;

                        var ded = desc.DedicatedVideoMemory.ToUInt64();
                        if (ded > bestDedicated)
                        {
                            bestDedicated = ded;
                            bestName = desc.Description;
                            bestLow = desc.AdapterLuidLow;
                            bestHigh = desc.AdapterLuidHigh;
                        }
                    }
                }
                finally
                {
                    Marshal.Release(adapterPtr);
                }
            }

            if (bestDedicated == 0) return;

            _dxgiGpuName = bestName;
            _dxgiTotalVramBytes = bestDedicated;

            if (PdhOpenQueryW(null, IntPtr.Zero, out var query) != 0 || query == IntPtr.Zero)
            {
                return;
            }

            var counterPath = $"\\GPU Adapter Memory(luid_0x{bestHigh:x8}_0x{bestLow:x8}_phys_0)\\Dedicated Usage";
            if (PdhAddEnglishCounterW(query, counterPath, IntPtr.Zero, out var counter) != 0 || counter == IntPtr.Zero)
            {
                PdhCloseQuery(query);
                return;
            }

            _pdhQuery = query;
            _pdhCounter = counter;
            PdhCollectQueryData(_pdhQuery);
        }
        finally
        {
            Marshal.Release(factoryPtr);
        }
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { }
        _cts.Dispose();
        if (_pdhQuery != IntPtr.Zero)
        {
            try { PdhCloseQuery(_pdhQuery); } catch { }
            _pdhQuery = IntPtr.Zero;
            _pdhCounter = IntPtr.Zero;
        }
    }

    private static ulong ToUInt64(FILETIME ft) => ((ulong)ft.dwHighDateTime << 32) | ft.dwLowDateTime;

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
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
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_ADAPTER_DESC1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public UIntPtr DedicatedVideoMemory;
        public UIntPtr DedicatedSystemMemory;
        public UIntPtr SharedSystemMemory;
        public uint AdapterLuidLow;
        public int AdapterLuidHigh;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PDH_FMT_COUNTERVALUE_LARGE
    {
        public uint CStatus;
        public long longValue;
    }

    private const uint PDH_FMT_LARGE = 0x00000400;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumAdapters1Delegate(IntPtr factory, uint adapter, out IntPtr ppAdapter);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDesc1Delegate(IntPtr adapter, out DXGI_ADAPTER_DESC1 pDesc);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out FILETIME lpIdleTime, out FILETIME lpKernelTime, out FILETIME lpUserTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr ppFactory);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern int PdhOpenQueryW(string? szDataSource, IntPtr dwUserData, out IntPtr phQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern int PdhAddEnglishCounterW(IntPtr hQuery, string szFullCounterPath, IntPtr dwUserData, out IntPtr phCounter);

    [DllImport("pdh.dll")]
    private static extern int PdhCollectQueryData(IntPtr hQuery);

    [DllImport("pdh.dll")]
    private static extern int PdhGetFormattedCounterValue(IntPtr hCounter, uint dwFormat, IntPtr lpdwType, out PDH_FMT_COUNTERVALUE_LARGE pValue);

    [DllImport("pdh.dll")]
    private static extern int PdhCloseQuery(IntPtr hQuery);
}
