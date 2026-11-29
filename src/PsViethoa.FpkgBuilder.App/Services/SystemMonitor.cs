// Port từ PSVIETHOA STUDIO 2.1.0 (SystemMonitor.cs). Windows: CPU + nhiệt + ổ đĩa; macOS / Linux: tải CPU.
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Timer = System.Threading.Timer;

namespace PsViethoa.FpkgBuilder.App.Services;

/// <summary>One physical drive as shown in the sidebar.</summary>
public sealed record DiskSample(int Number, string Model, string Kind, string Letters, double ReadBps, double WriteBps, double BusyPercent, int? TempC, int? WarnC);

/// <summary>One reading of the whole machine. <paramref name="CpuTempSource"/>: "ASUS", "ACPI", or "ACPI-static"
/// (the firmware zone never moves, so it is not a real CPU reading and <paramref name="CpuTempC"/> is null).</summary>
public sealed record SystemSample(double CpuPercent, int? CpuTempC, string CpuTempSource, IReadOnlyList<DiskSample> Disks);

/// <summary>Nguồn số liệu của khung Hệ thống; lấy mẫu trên luồng nền, giao diện chỉ đọc <see cref="Latest"/>.</summary>
public interface ISystemMonitor : IDisposable
{
    SystemSample? Latest { get; }

    int Version { get; }

    /// <summary>Có đọc nhiệt độ CPU không (Windows, khi người dùng không tắt).</summary>
    bool HasCpuTemp { get; }

    /// <summary>Có đọc số liệu ổ đĩa không (Windows, khi người dùng không tắt).</summary>
    bool HasDisks { get; }
}

public static class SystemMonitors
{
    public static bool Supported => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() || OperatingSystem.IsLinux();

    /// <param name="cpuTemp">Đọc nhiệt độ CPU (tắt = không chạm ATKACPI / vùng nhiệt ACPI).</param>
    /// <param name="disks">Đọc tốc độ / nhiệt độ ổ (tắt = không có bộ đếm ổ đĩa, không IOCTL tới ổ).</param>
    public static ISystemMonitor? Create(bool cpuTemp, bool disks)
    {
        if (OperatingSystem.IsWindows())
        {
            return new SystemMonitor(cpuTemp, disks);
        }

        return OperatingSystem.IsMacOS() || OperatingSystem.IsLinux() ? new UnixCpuMonitor() : null;
    }
}

/// <summary>
/// CPU load, CPU temperature, per-drive read/write speed and drive temperatures, sampled on a background thread. Everything
/// comes from Windows itself, no admin rights and no kernel driver:
/// <list type="bullet">
/// <item>CPU % and disk speeds: PDH performance counters (the same numbers Task Manager shows), every second;</item>
/// <item>CPU temperature: the ASUS ATKACPI sensor on ASUS laptops, otherwise ACPI thermal zones, every 5 s. Many laptops expose a
/// fake zone fixed at ~28 °C; a zone that never moves is detected and hidden ("—");</item>
/// <item>drive temperature: IOCTL_STORAGE_QUERY_PROPERTY / StorageDeviceTemperatureProperty, every 30 s, internal drives only.</item>
/// </list>
/// Sensor queries go down to firmware / the storage driver. Some USB bridges and RAID drivers stall every I/O on the drive while
/// answering (whole PC frozen, issue #18), so USB / card / virtual drives are never asked, and any slow answer turns that sensor
/// off for the rest of the session.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class SystemMonitor : ISystemMonitor
{
    private static readonly TimeSpan ThermalEvery = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DiskTempEvery = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan IdentityEvery = TimeSpan.FromSeconds(30);
    private const int SlowQueryMs = 1500;

    private readonly Timer timer;
    private bool initialized;
    private IntPtr query;
    private IntPtr cpuCounter, readCounter, writeCounter, idleCounter, thermalCounter;
    private readonly Dictionary<int, (string Model, string Kind, bool External)> identity = [];
    private readonly Dictionary<int, (int? Temp, int? Warn)> temps = [];
    private DateTime lastIdentity = DateTime.MinValue, lastTemps = DateTime.MinValue, lastThermal = DateTime.MinValue;
    private int busy, disposed, released;
    private SafeFileHandle? atk;
    private bool atkTried, atkOff, diskTempsOff;
    private double? acpi;
    private int? asus;
    private double acpiMin = double.MaxValue, acpiMax = double.MinValue;
    private int acpiSamples;

    public SystemSample? Latest { get; private set; }

    public int Version { get; private set; }

    public bool HasCpuTemp { get; }

    public bool HasDisks { get; }

    public SystemMonitor(bool cpuTemp = true, bool disks = true)
    {
        HasCpuTemp = cpuTemp;
        HasDisks = disks;
        // PDH setup can take seconds on some machines: it runs on the timer thread, never on the UI thread.
        timer = new Timer(_ => Sample(), null, 1500, 1000);
    }

    private void Initialize()
    {
        initialized = true;
        try
        {
            if (PdhOpenQuery(null, IntPtr.Zero, out query) == 0)
            {
                if (PdhAddEnglishCounter(query, @"\Processor Information(_Total)\% Processor Utility", IntPtr.Zero, out cpuCounter) != 0)
                    PdhAddEnglishCounter(query, @"\Processor(_Total)\% Processor Time", IntPtr.Zero, out cpuCounter);
                if (HasDisks)
                {
                    PdhAddEnglishCounter(query, @"\PhysicalDisk(*)\Disk Read Bytes/sec", IntPtr.Zero, out readCounter);
                    PdhAddEnglishCounter(query, @"\PhysicalDisk(*)\Disk Write Bytes/sec", IntPtr.Zero, out writeCounter);
                    PdhAddEnglishCounter(query, @"\PhysicalDisk(*)\% Idle Time", IntPtr.Zero, out idleCounter);
                }

                if (HasCpuTemp && PdhAddEnglishCounter(query, @"\Thermal Zone Information(*)\Temperature", IntPtr.Zero, out thermalCounter) != 0) thermalCounter = IntPtr.Zero;
                PdhCollectQueryData(query);    // rates need two samples
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { query = IntPtr.Zero; }
    }

    private void Sample()
    {
        if (Volatile.Read(ref disposed) == 1 || Interlocked.Exchange(ref busy, 1) == 1) return;
        try
        {
            if (!initialized)
            {
                Initialize();
                return;
            }

            double cpu = 0;
            var read = new Dictionary<int, (string Letters, double Value)>();
            var write = new Dictionary<int, double>();
            var busyPct = new Dictionary<int, double>();
            var now = DateTime.UtcNow;
            var thermalDue = now - lastThermal >= ThermalEvery;
            if (query != IntPtr.Zero && PdhCollectQueryData(query) == 0)
            {
                if (cpuCounter != IntPtr.Zero && PdhGetFormattedCounterValue(cpuCounter, PdhFmtDouble | PdhFmtNoCap100, out _, out var v) == 0 && v.CStatus is 0 or 1)
                    cpu = Math.Clamp(v.DoubleValue, 0, 100);
                foreach (var (name, value) in ReadArray(readCounter))
                    if (ParseDisk(name) is { } d) read[d.Number] = (d.Letters, value);
                foreach (var (name, value) in ReadArray(writeCounter))
                    if (ParseDisk(name) is { } d) write[d.Number] = value;
                foreach (var (name, value) in ReadArray(idleCounter))
                    if (ParseDisk(name) is { } d) busyPct[d.Number] = Math.Clamp(100 - value, 0, 100);
                if (thermalDue)
                {
                    var zones = ReadArray(thermalCounter).Select(z => z.Value - 273.15).Where(c => c is > 5 and < 125).ToList();
                    acpi = zones.Count > 0 ? zones.Max() : null;
                }
            }

            if (thermalDue && HasCpuTemp)
            {
                lastThermal = now;
                asus = AsusCpuTemp();
                if (asus == null && acpi is { } zone)
                {
                    acpiMin = Math.Min(acpiMin, zone);
                    acpiMax = Math.Max(acpiMax, zone);
                    acpiSamples++;
                }
            }

            int? cpuTemp = null;
            var cpuTempSource = "";
            if (asus is { } a) { cpuTemp = a; cpuTempSource = "ASUS"; }
            else if (acpi is { } zone)
            {
                // A real sensor moves at least a little within a minute; the fixed firmware value does not.
                if (acpiSamples >= 12 && acpiMax - acpiMin < 0.05) cpuTempSource = "ACPI-static";
                else { cpuTemp = (int)Math.Round(zone); cpuTempSource = "ACPI"; }
            }

            if (now - lastIdentity > IdentityEvery)
            {
                lastIdentity = now;
                foreach (var n in read.Keys) if (!identity.ContainsKey(n)) identity[n] = Identify(n);
            }

            if (!diskTempsOff && now - lastTemps > DiskTempEvery)
            {
                lastTemps = now;
                foreach (var n in read.Keys)
                {
                    if (identity.TryGetValue(n, out var id) && id.External) continue;
                    var clock = Stopwatch.StartNew();
                    temps[n] = Temperature(n);
                    if (clock.ElapsedMilliseconds > SlowQueryMs)
                    {
                        diskTempsOff = true;
                        temps.Clear();
                        DebugLog.Write($"SystemMonitor: drive {n} took {clock.ElapsedMilliseconds} ms to report its temperature; drive temperatures off");
                        break;
                    }
                }
            }

            var disks = read.OrderBy(k => k.Key).Select(k =>
            {
                (string Model, string Kind, bool External) id = identity.TryGetValue(k.Key, out var i) ? i : (PsViethoa.FpkgBuilder.Core.Localization.Loc.F("Sys.Disk", k.Key), "", false);
                (int? Temp, int? Warn) t = temps.TryGetValue(k.Key, out var tt) ? tt : (null, null);
                return new DiskSample(k.Key, id.Model, id.Kind, k.Value.Letters, Math.Max(0, k.Value.Value), Math.Max(0, write.GetValueOrDefault(k.Key)), busyPct.GetValueOrDefault(k.Key), t.Temp, t.Warn);
            }).ToList();
            Latest = new SystemSample(cpu, cpuTemp, cpuTempSource, disks);
            Version++;
        }
        catch (Exception) { /* monitoring is best effort; never disturb the app */ }
        finally
        {
            Volatile.Write(ref busy, 0);
            if (Volatile.Read(ref disposed) == 1 && Interlocked.CompareExchange(ref busy, 1, 0) == 0) Release();
        }
    }

    /// <summary>PhysicalDisk instance names look like "0 C:" or "1 D: E:"; "_Total" is skipped.</summary>
    private static (int Number, string Letters)? ParseDisk(string name)
    {
        var space = name.IndexOf(' ');
        var head = space < 0 ? name : name[..space];
        if (!int.TryParse(head, out var n)) return null;
        return (n, space < 0 ? "" : name[(space + 1)..].Trim());
    }

    private static List<(string Name, double Value)> ReadArray(IntPtr counter)
    {
        var result = new List<(string, double)>();
        if (counter == IntPtr.Zero) return result;
        uint size = 0;
        var status = PdhGetFormattedCounterArray(counter, PdhFmtDouble | PdhFmtNoCap100, ref size, out _, IntPtr.Zero);
        if (status != PdhMoreData || size == 0) return result;
        var buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            if (PdhGetFormattedCounterArray(counter, PdhFmtDouble | PdhFmtNoCap100, ref size, out var count, buffer) != 0) return result;
            var stride = IntPtr.Size + 16;          // PDH_FMT_COUNTERVALUE_ITEM_W: name pointer + {CStatus, pad, double}
            for (var i = 0; i < count; i++)
            {
                var item = buffer + i * stride;
                var name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(item)) ?? "";
                var cstatus = Marshal.ReadInt32(item + IntPtr.Size);
                if (cstatus is not (0 or 1)) continue;
                result.Add((name, BitConverter.Int64BitsToDouble(Marshal.ReadInt64(item + IntPtr.Size + 8))));
            }
        }
        finally { Marshal.FreeHGlobal(buffer); }
        return result;
    }

    /// <summary>
    /// ASUS laptops: the ATK ACPI driver (installed with the ASUS System Control Interface) answers DSTS for device
    /// 0x00120094 = CPU temperature in °C, offset by 0x10000 ("present" bit). Read only, no admin rights needed.
    /// Returns null on any other machine, and for good once the driver answers slowly.
    /// </summary>
    private int? AsusCpuTemp()
    {
        if (atkOff) return null;
        if (!atkTried)
        {
            atkTried = true;
            var h = CreateFile(@"\\.\ATKACPI", 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (h.IsInvalid) h.Dispose(); else atk = h;
        }
        if (atk == null) return null;
        var input = new byte[16];
        BitConverter.GetBytes(0x53545344u).CopyTo(input, 0);   // "DSTS" = read device status
        BitConverter.GetBytes(8u).CopyTo(input, 4);
        BitConverter.GetBytes(0x00120094u).CopyTo(input, 8);
        var output = new byte[16];
        var clock = Stopwatch.StartNew();
        var ok = DeviceIoControl(atk, AtkControlCode, input, input.Length, output, output.Length, out _, IntPtr.Zero);
        if (clock.ElapsedMilliseconds > SlowQueryMs)
        {
            atkOff = true;
            DebugLog.Write($"SystemMonitor: ATKACPI took {clock.ElapsedMilliseconds} ms; ASUS sensor off");
            return null;
        }
        if (!ok) return null;
        var value = BitConverter.ToInt32(output, 0) - 0x10000;
        return value is > 5 and < 125 ? value : null;
    }

    // ── Drive identity and temperature (IOCTL_STORAGE_QUERY_PROPERTY, opened with no access rights: works without admin) ──
    private static SafeFileHandle OpenDisk(int n)
        => CreateFile($@"\\.\PhysicalDrive{n}", 0, 3 /* share read|write */, IntPtr.Zero, 3 /* OPEN_EXISTING */, 0, IntPtr.Zero);

    private static byte[]? QueryProperty(SafeFileHandle h, int propertyId)
    {
        var q = new byte[12];
        BitConverter.GetBytes(propertyId).CopyTo(q, 0);           // QueryType 0 = PropertyStandardQuery
        var output = new byte[1024];
        return DeviceIoControl(h, IoctlStorageQueryProperty, q, q.Length, output, output.Length, out var got, IntPtr.Zero) && got >= 8 ? output[..got] : null;
    }

    /// <summary>
    /// STORAGE_BUS_TYPE values whose temperature query goes through a bridge, a RAID miniport or nowhere: 1394, USB, RAID, iSCSI,
    /// SD, MMC, virtual, file-backed virtual, Storage Spaces.
    /// </summary>
    private static bool IsExternalBus(int bus) => bus is 4 or 7 or 8 or 9 or 12 or 13 or 14 or 15 or 16;

    private static (string Model, string Kind, bool External) Identify(int n)
    {
        using var h = OpenDisk(n);
        if (h.IsInvalid) return (PsViethoa.FpkgBuilder.Core.Localization.Loc.F("Sys.Disk", n), "", true);
        var model = PsViethoa.FpkgBuilder.Core.Localization.Loc.F("Sys.Disk", n);
        var bus = 0;
        var removable = false;
        if (QueryProperty(h, 0) is { Length: >= 32 } d)                          // StorageDeviceProperty
        {
            removable = d[10] != 0;                                              // STORAGE_DEVICE_DESCRIPTOR.RemovableMedia
            var productOffset = BitConverter.ToInt32(d, 16);
            bus = BitConverter.ToInt32(d, 28);
            if (productOffset > 0 && productOffset < d.Length)
            {
                var end = Array.IndexOf(d, (byte)0, productOffset);
                var text = Encoding.ASCII.GetString(d, productOffset, (end < 0 ? d.Length : end) - productOffset).Trim();
                if (text.Length > 0) model = text;
            }
        }
        var seek = QueryProperty(h, 7) is { Length: >= 9 } s ? s[8] != 0 : (bool?)null;   // StorageDeviceSeekPenaltyProperty
        var kind = bus switch { 17 => "NVMe", 7 => "USB", 11 => seek == true ? "HDD" : "SATA SSD", _ => seek == true ? "HDD" : seek == false ? "SSD" : "" };
        return (model, kind, removable || IsExternalBus(bus));
    }

    private static (int? Temp, int? Warn) Temperature(int n)
    {
        using var h = OpenDisk(n);
        if (h.IsInvalid) return (null, null);
        // StorageDeviceTemperatureProperty (52): STORAGE_TEMPERATURE_DATA_DESCRIPTOR, first STORAGE_TEMPERATURE_INFO at offset 24.
        if (QueryProperty(h, 52) is not { Length: >= 28 } t) return (null, null);
        var warning = BitConverter.ToInt16(t, 10);
        var count = BitConverter.ToUInt16(t, 12);
        if (count == 0) return (null, null);
        var temp = BitConverter.ToInt16(t, 26);
        return temp is > 0 and < 150 ? (temp, warning is > 30 and < 150 ? warning : null) : (null, null);
    }

    /// <summary>
    /// Never blocks the caller (the UI thread): when a sample is running — possibly stuck in a sensor query — the native handles are
    /// released by that sample when it returns, so PdhCloseQuery never races PdhCollectQueryData.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 1) return;
        timer.Dispose();
        if (Interlocked.CompareExchange(ref busy, 1, 0) == 0) Release();
    }

    private void Release()
    {
        if (Interlocked.Exchange(ref released, 1) == 1) return;
        atk?.Dispose();
        atk = null;
        if (query != IntPtr.Zero) { PdhCloseQuery(query); query = IntPtr.Zero; }
    }

    // ── P/Invoke ─────────────────────────────────────────────────────────────
    private const uint PdhFmtDouble = 0x00000200, PdhFmtNoCap100 = 0x00008000;
    private const int PdhMoreData = unchecked((int)0x800007D2);
    private const int IoctlStorageQueryProperty = 0x002D1400;
    private const int AtkControlCode = 0x0022240C;

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhFmtCounterValue { public int CStatus; private int pad; public double DoubleValue; }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern int PdhOpenQuery(string? dataSource, IntPtr userData, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern int PdhAddEnglishCounter(IntPtr query, string path, IntPtr userData, out IntPtr counter);
    [DllImport("pdh.dll")] private static extern int PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll")] private static extern int PdhGetFormattedCounterValue(IntPtr counter, uint format, out uint type, out PdhFmtCounterValue value);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern int PdhGetFormattedCounterArray(IntPtr counter, uint format, ref uint bufferSize, out uint itemCount, IntPtr itemBuffer);
    [DllImport("pdh.dll")] private static extern int PdhCloseQuery(IntPtr query);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, int code, byte[] input, int inputSize, byte[] output, int outputSize, out int returned, IntPtr overlapped);
}

/// <summary>
/// macOS / Linux: system-wide CPU load only — Linux from /proc/stat, macOS from host_statistics(HOST_CPU_LOAD_INFO), the call
/// Activity Monitor uses. No subprocess, no privileges. Any failure stops sampling for good instead of retrying every second.
/// </summary>
public sealed class UnixCpuMonitor : ISystemMonitor
{
    private readonly Timer timer;
    private ulong lastBusy, lastTotal;
    private bool primed, failed;
    private int busy, disposed;
    private uint machHost;

    public SystemSample? Latest { get; private set; }

    public int Version { get; private set; }

    public bool HasCpuTemp => false;

    public bool HasDisks => false;

    public UnixCpuMonitor()
    {
        timer = new Timer(_ => Sample(), null, 500, 1000);
    }

    private void Sample()
    {
        if (failed || Volatile.Read(ref disposed) == 1 || Interlocked.Exchange(ref busy, 1) == 1) return;
        try
        {
            if (!TryReadTicks(out var busyTicks, out var totalTicks))
            {
                failed = true;
                return;
            }

            // macOS ticks are 32-bit and wrap after a few weeks of uptime: skip the one sample that goes backwards.
            if (primed && totalTicks > lastTotal && busyTicks >= lastBusy)
            {
                var percent = 100.0 * (busyTicks - lastBusy) / (totalTicks - lastTotal);
                Latest = new SystemSample(Math.Clamp(percent, 0, 100), null, "", Array.Empty<DiskSample>());
                Version++;
            }

            lastBusy = busyTicks;
            lastTotal = totalTicks;
            primed = true;
        }
        catch (Exception ex)
        {
            failed = true;
            DebugLog.Write("UnixCpuMonitor: " + ex.Message);
        }
        finally
        {
            Volatile.Write(ref busy, 0);
        }
    }

    private bool TryReadTicks(out ulong busyTicks, out ulong totalTicks)
    {
        busyTicks = totalTicks = 0;
        if (OperatingSystem.IsLinux())
        {
            // "cpu  user nice system idle iowait irq softirq steal ..."
            using var reader = new StreamReader("/proc/stat");
            var line = reader.ReadLine();
            if (line == null || !line.StartsWith("cpu ", StringComparison.Ordinal)) return false;
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 5) return false;
            for (var i = 1; i < parts.Length && i <= 8; i++)
            {
                if (!ulong.TryParse(parts[i], out var value)) return false;
                totalTicks += value;
                if (i != 4 && i != 5) busyTicks += value;   // idle + iowait are not busy
            }

            return true;
        }

        if (OperatingSystem.IsMacOS())
        {
            if (machHost == 0) machHost = mach_host_self();
            var ticks = new uint[CpuStateMax];
            var count = (uint)CpuStateMax;
            if (host_statistics(machHost, HostCpuLoadInfo, ticks, ref count) != 0 || count < CpuStateMax) return false;
            // user, system, idle, nice
            busyTicks = (ulong)ticks[0] + ticks[1] + ticks[3];
            totalTicks = busyTicks + ticks[2];
            return true;
        }

        return false;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 1) return;
        timer.Dispose();
    }

    private const int HostCpuLoadInfo = 3;
    private const int CpuStateMax = 4;

    [DllImport("libc")] private static extern uint mach_host_self();

    [DllImport("libc")] private static extern int host_statistics(uint host, int flavor, [Out] uint[] info, ref uint count);
}
