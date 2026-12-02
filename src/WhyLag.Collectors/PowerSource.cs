using System.Runtime.InteropServices;
using WhyLag.Core;

namespace WhyLag.Collectors;

/// <summary>
/// Battery, energy saver and the Windows power mode. Laptops often stutter only in a power-saving state, and nobody
/// thinks of it. Plain Windows APIs, no admin rights; looked up every few seconds.
/// </summary>
public sealed class PowerSource : IMetricSource
{
    /// <summary>Power mode "Best power efficiency" (Settings → System → Power).</summary>
    private static readonly Guid BestEfficiencyOverlay = new("961cc777-2547-4f9d-8174-7d86181b8a7a");
    /// <summary>The classic "Power saver" plan.</summary>
    private static readonly Guid PowerSaverPlan = new("a1841308-3541-4fab-bc81-f71556f20b4a");
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    private DateTime _next;
    private (double? Battery, double Saver, double Efficiency)? _last;

    public string Name => WhyLag.Core.Localization.Loc.T("source.power");

    public void Start()
    {
    }

    public void Collect(Tick tick)
    {
        if (DateTime.UtcNow >= _next || _last is null)
        {
            _last = Read();
            _next = DateTime.UtcNow + Interval;
        }
        var (battery, saver, efficiency) = _last.Value;
        if (battery is { } b) tick.Set(MetricKeys.PowerOnBattery, b);
        tick.Set(MetricKeys.PowerSaver, saver);
        tick.Set(MetricKeys.PowerEfficiency, efficiency);
    }

    private static (double? Battery, double Saver, double Efficiency) Read()
    {
        double? battery = null;
        double saver = 0;
        if (GetSystemPowerStatus(out var status))
        {
            // 128 = no battery, 255 = unknown: then "on battery" means nothing.
            if (status.BatteryFlag is not (128 or 255) && status.ACLineStatus is 0 or 1) battery = status.ACLineStatus == 0 ? 1 : 0;
            saver = (status.SystemStatusFlag & 1) == 1 ? 1 : 0;
        }
        return (battery, saver, IsEfficiencyMode() ? 1 : 0);
    }

    internal static bool IsEfficiencyMode()
    {
        try
        {
            if (PowerGetEffectiveOverlayScheme(out var overlay) == 0 && overlay == BestEfficiencyOverlay) return true;
        }
        catch (EntryPointNotFoundException)
        {
            // older Windows without power modes
        }
        if (PowerGetActiveScheme(IntPtr.Zero, out var scheme) != 0 || scheme == IntPtr.Zero) return false;
        try
        {
            return Marshal.PtrToStructure<Guid>(scheme) == PowerSaverPlan;
        }
        finally
        {
            LocalFree(scheme);
        }
    }

    public void Dispose()
    {
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetEffectiveOverlayScheme(out Guid overlay);

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetActiveScheme(IntPtr rootKey, out IntPtr scheme);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
