using System.Globalization;
using Guardian.Core.Model;
using Guardian.Core.Native;
using Microsoft.Win32;

namespace Guardian.Core.Sensors;

public interface ISnapshotSource : IDisposable
{
    Snapshot Read(long now);
}

/// <summary>整合所有真實感測來源。Read 由取樣執行緒呼叫，僅做快速查詢；慢速來源在各自執行緒更新。</summary>
public sealed class SensorHub : ISnapshotSource
{
    private readonly PdhQuery _pdh = new();
    private readonly nint _usage, _clock, _limit, _power, _zone, _pagesIn, _pagesOut, _pageFile, _idle, _read, _write;
    private readonly GpuWorker _gpu;
    private readonly SlowWorker _slow = new();
    private readonly double? _baseClock;
    private readonly bool _primed;
    private AsusAcpi? _acpi;
    private int _acpiFailures;
    private long _acpiRetry, _fanNext, _planNext;
    private string? _plan;
    private double? _cpuFan, _gpuFan;
    private readonly Dictionary<int, (string Volumes, double Active, double Read, double Write)> _diskIo = [];

    public string? GpuLuid => _gpu.Luid;
    public string GpuName => _gpu.Name;
    public void ReportGpuActivity(double percent) => _gpu.ReportActivity(percent);
    public void SetInterval(int sampleSeconds) => _gpu.SetInterval(sampleSeconds);

    public SensorHub(int sampleSeconds)
    {
        _gpu = new GpuWorker(sampleSeconds);
        _usage = _pdh.Add(@"\Processor Information(_Total)\% Processor Time");
        _clock = _pdh.Add(@"\Processor Information(_Total)\Actual Frequency");
        _limit = _pdh.Add(@"\Processor Information(_Total)\% Performance Limit");
        _power = _pdh.Add(@"\Energy Meter(RAPL_Package0_PKG)\Power");
        _zone = _pdh.Add(@"\Thermal Zone Information(*)\High Precision Temperature");
        _pagesIn = _pdh.Add(@"\Memory\Pages Input/sec");
        _pagesOut = _pdh.Add(@"\Memory\Pages Output/sec");
        _pageFile = _pdh.Add(@"\Paging File(_Total)\% Usage");
        _idle = _pdh.Add(@"\PhysicalDisk(*)\% Idle Time");
        _read = _pdh.Add(@"\PhysicalDisk(*)\Disk Read Bytes/sec");
        _write = _pdh.Add(@"\PhysicalDisk(*)\Disk Write Bytes/sec");
        _primed = _pdh.Collect();
        _acpi = AsusAcpi.TryOpen(out _);
        using var cpu = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
        _baseClock = cpu?.GetValue("~MHz") is int mhz && mhz > 0 ? mhz : null;
    }

    public Snapshot Read(long now)
    {
        var collected = _primed && _pdh.Collect();
        double? P(nint c) => collected ? _pdh.Read(c) : null;

        double? zone = null;
        if (collected) _pdh.ReadAll(_zone, (_, v) => { var c = v / 10 - 273.15; if (c is > 0 and < 125) zone = Math.Max(zone ?? c, c); });
        var (firmware, cpuFan, gpuFan) = ReadAcpi();
        if (Environment.TickCount64 >= _planNext) { _planNext = Environment.TickCount64 + 20_000; _plan = PowerPlan.ActiveName(); }
        var temperature = firmware ?? zone;
        var usage = P(_usage) is double u ? Math.Clamp(u, 0, 100) : (double?)null;
        var clock = P(_clock) is double mhz && mhz is > 100 and < 8000 ? mhz : (double?)null;
        var limit = P(_limit);
        var throttle = clock is null || usage is null || temperature is null || _baseClock is null ? ThrottleState.Unknown
            // 此計數器也會因電源計畫的上限而下降，必須同時高溫才能稱為熱降頻。
            : limit < 99 && temperature >= 88 ? ThrottleState.Reported
            : usage >= 70 && temperature >= 88 && clock < _baseClock * 0.9 ? ThrottleState.Inferred : ThrottleState.None;

        return new Snapshot
        {
            Time = now,
            Cpu = new CpuReading { Temperature = temperature, ZoneTemperature = zone, Usage = usage, ClockMhz = clock, BaseClockMhz = _baseClock, PerformanceLimitPct = limit, PowerW = P(_power) is double mw && mw is > 0 and < 250_000 ? mw / 1000 : null, Throttle = throttle },
            Gpu = _gpu.Latest(),
            Memory = ReadMemory(P(_pagesIn), P(_pagesOut), P(_pageFile)),
            Disks = ReadDisks(collected),
            Battery = _slow.Battery,
            Cooling = new CoolingReading { CpuFanRpm = cpuFan, GpuFanRpm = gpuFan, PowerPlan = _plan },
            UptimeSeconds = Environment.TickCount64 / 1000.0,
        };
    }

    private (double? Temperature, double? CpuFan, double? GpuFan) ReadAcpi()
    {
        var now = Environment.TickCount64;
        if (_acpi is null)
        {
            if (now < _acpiRetry) return (null, null, null);
            _acpi = AsusAcpi.TryOpen(out _);
            if (_acpi is null) { _acpiRetry = now + 60_000; return (null, null, null); }
        }
        double? temperature = _acpi.ReadTemperature(AsusAcpi.CpuTemperature);
        if (now >= _fanNext)
        {
            _fanNext = now + 4000;
            _cpuFan = _acpi.ReadFanRpm(AsusAcpi.CpuFan); _gpuFan = _acpi.ReadFanRpm(AsusAcpi.GpuFan);
        }
        if (temperature is not null) _acpiFailures = 0;
        else if (++_acpiFailures >= 5) { _acpi.Dispose(); _acpi = null; _acpiFailures = 0; _acpiRetry = now + 30_000; _cpuFan = _gpuFan = null; }
        return (temperature, _cpuFan, _gpuFan);
    }

    private static MemoryReading ReadMemory(double? pagesIn, double? pagesOut, double? pageFile)
    {
        var m = new Kernel32.MemoryStatusEx { Length = 64 };
        var p = new Kernel32.PerformanceInformation();
        unsafe { p.Size = (uint)sizeof(Kernel32.PerformanceInformation); }
        var hasMemory = Kernel32.GlobalMemoryStatusEx(ref m);
        var hasCommit = Kernel32.GetPerformanceInfo(ref p, p.Size);
        const double mb = 1048576;
        return new MemoryReading
        {
            UsagePct = hasMemory ? (1 - (double)m.AvailPhys / m.TotalPhys) * 100 : null, TotalMb = hasMemory ? m.TotalPhys / mb : null, AvailableMb = hasMemory ? m.AvailPhys / mb : null,
            CommitUsedMb = hasCommit ? (double)p.CommitTotal * p.PageSize / mb : null, CommitLimitMb = hasCommit ? (double)p.CommitLimit * p.PageSize / mb : null,
            PagesInPerSec = pagesIn, PagesOutPerSec = pagesOut, PageFilePct = pageFile,
        };
    }

    private IReadOnlyList<DiskReading> ReadDisks(bool collected)
    {
        _diskIo.Clear();
        if (collected)
        {
            _pdh.ReadAll(_idle, (name, idle) => { if (TryDisk(name, out var i, out var v)) _diskIo[i] = (v, Math.Clamp(100 - idle, 0, 100), 0, 0); });
            _pdh.ReadAll(_read, (name, x) => { if (TryDisk(name, out var i, out _) && _diskIo.TryGetValue(i, out var d)) _diskIo[i] = d with { Read = x / 1e6 }; });
            _pdh.ReadAll(_write, (name, x) => { if (TryDisk(name, out var i, out _) && _diskIo.TryGetValue(i, out var d)) _diskIo[i] = d with { Write = x / 1e6 }; });
        }
        var disks = new List<DiskReading>(2);
        foreach (var disk in _slow.Disks())
        {
            if (!_diskIo.TryGetValue(disk.Index, out var io)) { disks.Add(disk); continue; }
            _slow.ReportActivity(disk.Index, io.Active);
            disks.Add(disk with { Volumes = io.Volumes, ActivePct = io.Active, ReadMBs = io.Read, WriteMBs = io.Write });
        }
        return disks;
    }

    /// <summary>解析 PDH 實體磁碟名稱，例如 "1 C: E:"。</summary>
    private static bool TryDisk(ReadOnlySpan<char> name, out int index, out string volumes)
    {
        volumes = "";
        var space = name.IndexOf(' ');
        if (!int.TryParse(space < 0 ? name : name[..space], NumberStyles.None, CultureInfo.InvariantCulture, out index)) return false;
        if (space > 0) volumes = name[(space + 1)..].ToString();
        return true;
    }

    public void Dispose() { _gpu.Dispose(); _slow.Dispose(); _pdh.Dispose(); _acpi?.Dispose(); }
}
