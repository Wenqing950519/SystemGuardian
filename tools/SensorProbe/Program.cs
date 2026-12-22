// Sensor Probe：實測本機可讀取的感測器。全部為唯讀查詢，不需系統管理員權限，不安裝任何驅動。
using System.Diagnostics;
using System.Text;
using Guardian.Core.Native;
using SensorProbe.Extra;

Console.OutputEncoding = Encoding.UTF8;
static string F(double? v, string unit = "") => v is null ? "N/A" : $"{v:0.##}{unit}";
static void Section(string s) => Console.WriteLine($"\n## {s}");
var clock = new Stopwatch();
void Timed(string label, Action a) { clock.Restart(); try { a(); } catch (Exception e) { Console.WriteLine($"  例外：{e.GetType().Name} {e.Message}"); } Console.WriteLine($"  （{label} 耗時 {clock.Elapsed.TotalMilliseconds:0.0} ms）"); }

if (args.Contains("--nvml-fields"))
{
    using var n = Nvml.TryOpen();
    for (uint i = 1; i < 340; i++) if (n?.Field(i) is double v) Console.WriteLine($"field {i} = {v}");
    Console.WriteLine($"core={n?.CoreTemperature} limits={n?.ThermalLimits}");
    return;
}
if (args.Contains("--watch-gpu"))
{
    // 只查 PnP 電源紀錄，不碰驅動，用來驗證獨顯能否休眠以及輪詢是否把它喚醒。
    var id = DevicePower.FindDisplayDevice(@"PCI\VEN_10DE");
    var seconds = int.Parse(args[Array.IndexOf(args, "--watch-gpu") + 1]);
    var counts = new Dictionary<DevicePowerState, int>(); var last = (DevicePowerState)99;
    for (var watch = Stopwatch.StartNew(); id is not null && watch.Elapsed.TotalSeconds < seconds; Thread.Sleep(500))
    {
        var state = DevicePower.Query(id);
        counts[state] = counts.GetValueOrDefault(state) + 1;
        if (state != last) Console.WriteLine($"{DateTime.Now:HH:mm:ss} {state}");
        last = state;
    }
    Console.WriteLine(string.Join("  ", counts.Select(c => $"{c.Key}={c.Value * 0.5:0}s")));
    return;
}
if (args.Contains("--bench"))
{
    void Bench(string label, int n, Action a)
    {
        a(); a();
        var me = Process.GetCurrentProcess(); me.Refresh(); var c0 = me.TotalProcessorTime; var w = Stopwatch.StartNew();
        for (var i = 0; i < n; i++) a();
        w.Stop(); me.Refresh();
        Console.WriteLine($"{label,-34} CPU {(me.TotalProcessorTime - c0).TotalMilliseconds / n,7:0.000} ms   wall {w.Elapsed.TotalMilliseconds / n,7:0.000} ms");
    }
    PdhQuery Q(params string[] p) { var q = new PdhQuery(); foreach (var x in p) q.Add(x); q.Collect(); return q; }
    var gpuId = DevicePower.FindDisplayDevice(@"PCI\VEN_10DE");
    using var bAcpi = AsusAcpi.TryOpen(out _); using var bNvml = Nvml.TryOpen(); var bNvapi = NvApi.TryOpen();
    using var bDisk = StorageDevice.TryOpen(1); using var bDisk0 = StorageDevice.TryOpen(0);
    if (gpuId is not null) Bench("DevicePower (PnP)", 100, () => DevicePower.Query(gpuId));
    if (bAcpi is not null) { Bench("ATKACPI CPU temp", 40, () => bAcpi.ReadTemperature(AsusAcpi.CpuTemperature)); Bench("ATKACPI fan x2", 40, () => { bAcpi.ReadFanRpm(AsusAcpi.CpuFan); bAcpi.ReadFanRpm(AsusAcpi.GpuFan); }); }
    using var q1 = Q(@"\Processor Information(_Total)\% Processor Utility", @"\Processor Information(_Total)\Actual Frequency", @"\Processor Information(_Total)\Performance Limit Flags"); Bench("PDH Processor Information", 60, () => q1.Collect());
    using var q2 = Q(@"\Thermal Zone Information(*)\High Precision Temperature"); Bench("PDH Thermal Zone", 40, () => q2.Collect());
    using var q3 = Q(@"\Energy Meter(RAPL_Package0_PKG)\Power"); Bench("PDH Energy Meter", 40, () => q3.Collect());
    using var q4 = Q(@"\Memory\Pages Input/sec", @"\Memory\Pages Output/sec"); Bench("PDH Memory", 60, () => q4.Collect());
    using var q5 = Q(@"\PhysicalDisk(*)\% Idle Time", @"\PhysicalDisk(*)\Disk Read Bytes/sec", @"\PhysicalDisk(*)\Disk Write Bytes/sec"); Bench("PDH PhysicalDisk", 60, () => q5.Collect());
    using var q6 = new PdhQuery(); var e6 = q6.Add(@"\GPU Engine(*)\Utilization Percentage"); var m6 = q6.Add(@"\GPU Process Memory(*)\Dedicated Usage"); q6.Collect(); Bench("PDH GPU Engine+Memory", 40, () => { q6.Collect(); q6.ReadAll(e6, (_, _) => { }); q6.ReadAll(m6, (_, _) => { }); });
    if (bNvml is not null) Bench("NVML full read", 40, () => { _ = bNvml.CoreTemperature; _ = bNvml.PowerWatts; _ = bNvml.Utilization; _ = bNvml.Memory; _ = bNvml.ClockReasons; _ = bNvml.GraphicsClock; });
    if (bNvapi is not null) Bench("NvAPI hotspot", 40, () => bNvapi.ReadAll());
    Bench("NVML init+shutdown", 6, () => { using var x = Nvml.TryOpen(); });
    if (bDisk0 is not null) Bench("NVMe SMART (Crucial)", 20, () => bDisk0.ReadNvmeHealth(out _));
    if (bDisk is not null) Bench("NVMe SMART (WD)", 20, () => bDisk.ReadNvmeHealth(out _));
    Bench("Battery", 20, () => Battery.Read());
    var pt = new ProcessTable(); var pl = new List<RawProcess>(); Bench("Process table", 40, () => pt.Read(pl)); Console.WriteLine($"processes={pl.Count}");
    return;
}
Console.WriteLine($"Sensor Probe  {DateTime.Now:yyyy-MM-dd HH:mm:ss}  elevated={Environment.IsPrivilegedProcess}");

Section("獨顯電源狀態（PnP，不喚醒裝置）");
var nv = DevicePower.FindDisplayDevice(@"PCI\VEN_10DE");
Timed("DevicePower", () => Console.WriteLine($"  NVIDIA: {nv ?? "N/A"} → {(nv is null ? "N/A" : DevicePower.Query(nv))}"));

Section("ASUS ATKACPI（韌體，唯讀 DSTS）");
AsusAcpi? acpi = null;
Timed("Open", () => { acpi = AsusAcpi.TryOpen(out var e); Console.WriteLine($"  open: {(acpi is null ? "失敗 error=" + e : "OK")}"); });
if (acpi is not null)
{
    foreach (var (n, id) in new[] { ("CPU 風扇", AsusAcpi.CpuFan), ("GPU 風扇", AsusAcpi.GpuFan), ("中置風扇", AsusAcpi.MidFan), ("CPU 溫度", AsusAcpi.CpuTemperature), ("GPU 溫度", AsusAcpi.GpuTemperature) })
        Timed(n, () => Console.WriteLine($"  {n}: raw=0x{acpi.ReadRaw(id):X8} rpm={F(acpi.ReadFanRpm(id))} temp={F(acpi.ReadTemperature(id))}"));
}

Section("PDH 效能計數器");
using var pdh = new PdhQuery();
string[] paths =
[
    @"\Processor Information(_Total)\% Processor Utility", @"\Processor Information(_Total)\% Processor Time", @"\Processor Information(_Total)\% Processor Performance",
    @"\Processor Information(_Total)\Processor Frequency", @"\Processor Information(_Total)\Actual Frequency", @"\Processor Information(_Total)\% Performance Limit", @"\Processor Information(_Total)\Performance Limit Flags",
    @"\Thermal Zone Information(*)\High Precision Temperature", @"\Thermal Zone Information(*)\% Passive Limit", @"\Thermal Zone Information(*)\Throttle Reasons",
    @"\Energy Meter(RAPL_Package0_PKG)\Power", @"\Energy Meter(_Total)\Power",
    @"\Memory\Pages Input/sec", @"\Memory\Pages/sec", @"\Memory\Page Reads/sec", @"\Memory\Modified Page List Bytes", @"\Paging File(_Total)\% Usage",
    @"\PhysicalDisk(*)\% Idle Time", @"\PhysicalDisk(*)\Disk Read Bytes/sec", @"\PhysicalDisk(*)\Disk Write Bytes/sec", @"\PhysicalDisk(*)\Avg. Disk sec/Transfer",
];
var counters = paths.Select(p => (p, h: pdh.Add(p))).ToList();
pdh.Collect(); Thread.Sleep(1000);
Timed("PDH Collect（系統）", () => pdh.Collect());
foreach (var (p, h) in counters)
{
    if (h == 0) { Console.WriteLine($"  {p}: 計數器不存在"); continue; }
    if (p.Contains("(*)")) pdh.ReadAll(h, (n, v) => Console.WriteLine($"  {p}[{n}] = {v:0.###}")); else Console.WriteLine($"  {p} = {F(pdh.Read(h))}");
}

Section("PDH GPU 計數器（每程序）");
using var gpuPdh = new PdhQuery();
nint engine = gpuPdh.Add(@"\GPU Engine(*)\Utilization Percentage"), dedicated = gpuPdh.Add(@"\GPU Process Memory(*)\Dedicated Usage"), adapterMemory = gpuPdh.Add(@"\GPU Adapter Memory(*)\Dedicated Usage");
gpuPdh.Collect(); Thread.Sleep(1000);
Timed("PDH Collect（GPU）", () => gpuPdh.Collect());
Timed("GPU Engine 解析", () => { var n = 0; gpuPdh.ReadAll(engine, (i, v) => { n++; if (v > 1) Console.WriteLine($"  {i} = {v:0.0}%"); }); Console.WriteLine($"  執行個體數：{n}"); });
Timed("GPU Process Memory 解析", () => gpuPdh.ReadAll(dedicated, (i, v) => { if (v > 50e6) Console.WriteLine($"  {i} = {v / 1048576:0} MiB"); }));
gpuPdh.ReadAll(adapterMemory, (i, v) => Console.WriteLine($"  adapter {i} = {v / 1048576:0} MiB"));

Section("D3DKMT 顯示卡效能資料（工作管理員來源）");
Timed("D3DKMT", () => { foreach (var a in D3dkmt.ReadAll()) Console.WriteLine($"  LUID 0x{a.Luid:X}: temp={F(a.Celsius, "°C")} power={F(a.PowerPercent, "%")} fan={a.FanRpm} memClk={a.MemoryFrequency / 1e6:0}MHz warn={F(a.WarningCelsius)} max={F(a.MaxCelsius)}"); });

Section("AMD ADL PMLog（780M / APU）");
AmdPmLog? adl = null;
Timed("ADL 初始化", () => adl = AmdPmLog.TryOpen());
if (adl is null) Console.WriteLine("  N/A");
else { Timed("ADL 讀取", () => adl.Refresh()); foreach (var i in adl.Supported()) Console.WriteLine($"  sensor[{i}] = {adl.Value(i)}"); }

Section("NVML（RTX 4050）");
Nvml? nvml = null;
Timed("nvmlInit", () => nvml = Nvml.TryOpen());
if (nvml is null) Console.WriteLine("  N/A");
else
{
    Timed("NVML 讀取", () =>
    {
        Console.WriteLine($"  core={F(nvml.CoreTemperature, "°C")} power={F(nvml.PowerWatts, "W")}/{F(nvml.PowerLimitWatts, "W")} util={nvml.Utilization} P{nvml.PerformanceState} gfx={nvml.GraphicsClock}MHz mem={nvml.MemoryClock}MHz");
        Console.WriteLine($"  VRAM={nvml.Memory?.Used / 1048576}/{nvml.Memory?.Total / 1048576} MiB  reasons={nvml.ClockReasons}  limits={nvml.ThermalLimits}");
    });
    Console.WriteLine($"  熱降頻累計 SW={F(nvml.SoftwareThermalSeconds, "s")} HW={F(nvml.HardwareThermalSeconds, "s")}  記憶體溫度 field82={F(nvml.Field(82))}  T.Limit margin field={F(nvml.Field(251))}");
}

Section("NvAPI 溫度感測器（未公開介面）");
NvApi? nvapi = null;
Timed("NvAPI 初始化", () => nvapi = NvApi.TryOpen());
if (nvapi is null) Console.WriteLine("  N/A");
else Timed("NvAPI 讀取", () => { Console.WriteLine($"  mask=0x{nvapi.Mask:X}"); var all = nvapi.ReadAll(); for (var i = 0; i < all.Length; i++) if (all[i] is not null) Console.WriteLine($"  [{i}] = {all[i]:0.00}°C"); });

Section("實體磁碟");
for (var i = 0; i < 6; i++)
{
    using var disk = StorageDevice.TryOpen(i);
    if (disk is null) continue;
    Timed($"Disk {i}", () =>
    {
        Console.WriteLine($"  [{i}] {disk.ReadIdentity()}");
        var t = disk.ReadTemperature(out var te); Console.WriteLine($"      溫度：{t?.ToString() ?? "N/A error=" + te}");
        Console.WriteLine($"      Identify WCTEMP/CCTEMP：{disk.ReadNvmeTemperatureLimits()}");
        var h = disk.ReadNvmeHealth(out var he); Console.WriteLine($"      SMART：{h?.ToString() ?? "N/A error=" + he}");
    });
}

Section("電池");
Timed("Battery", () => Console.WriteLine($"  {Battery.Read()?.ToString() ?? "N/A"}"));

Section("程序");
var table = new ProcessTable(); var list = new List<RawProcess>();
Timed("NtQuerySystemInformation", () => table.Read(list));
Timed("第二次", () => table.Read(list));
foreach (var p in list.OrderByDescending(p => p.PrivateBytes).Take(8)) Console.WriteLine($"  {p.Name,-28} pid={p.Pid,-6} ppid={p.ParentPid,-6} ws={p.WorkingSet / 1048576,6}MB priv={p.PrivateBytes / 1048576,6}MB path={ProcessTable.TryGetPath(p.Pid) ?? "N/A"}");
nvml?.Dispose(); adl?.Dispose(); acpi?.Dispose();
