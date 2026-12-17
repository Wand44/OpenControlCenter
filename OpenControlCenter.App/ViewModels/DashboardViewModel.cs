using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using OpenControlCenter.App.Helpers;
using OpenControlCenter.App.Services;
using OpenControlCenter.Controls;
using OpenControlCenter.Services;
using OpenControlCenter.Utility;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;

namespace OpenControlCenter.App.ViewModels;

public sealed partial class StorageDriveItem : ObservableObject
{
    public string RootName { get; init; } = "";
    [ObservableProperty] public partial string DisplayName { get; set; } = "";
    [ObservableProperty] public partial string UsageText { get; set; } = "";
    [ObservableProperty] public partial double Percent { get; set; }
}

/// <summary>Live CPU/GPU thermals, fan speeds, applied performance/cooling modes, and system resource bars.</summary>
public sealed partial class DashboardViewModel : ObservableObject, IDisposable
{

    [ObservableProperty] public partial bool HideUnsupportedOptions { get; set; } = OpenControlCenter.Services.AppPreferencesStore.GetHideUnsupportedOptions();
    private void SyncHideUnsupportedOptions() => HideUnsupportedOptions = OpenControlCenter.Services.AppPreferencesStore.GetHideUnsupportedOptions();
    private void HandleHideUnsupportedOptionsChanged() => _dispatcher.TryEnqueue(() => { if (!_disposed) SyncHideUnsupportedOptions(); });
    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MemoryStatusEx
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

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out FileTime lpIdleTime, out FileTime lpKernelTime, out FileTime lpUserTime);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

    private readonly record struct ResourceSnapshot(
        double CpuPercent,
        double RamPercent,
        string RamUsageText,
        GpuUsageSnapshot Gpu,
        List<StorageDriveSnapshot>? Drives);

    private readonly record struct StorageDriveSnapshot(
        string RootName,
        string DisplayName,
        string UsageText,
        double Percent);

    private const int HistoryCapacity = 300;
    private static readonly TimeSpan FanTelemetryPollInterval = TimeSpan.FromMilliseconds(150);
    private readonly IClevoHardwareService _hardware;
    private readonly LocService _loc;
    private readonly DispatcherQueue _dispatcher;
    private readonly VisibilityPollTimer _pollTimer;
    private readonly VisibilityPollTimer _fanPollTimer;
    private readonly AsyncRefreshCoordinator<bool, (FanSnapshot Fan, long FanSampleTicks, SystemControlSnapshot Sys, ResourceSnapshot Res)> _refresher;
    private readonly AsyncRefreshCoordinator<bool, (FanTelemetrySnapshot Telemetry, long SampleTicks)> _fanRefresher;
    private readonly GpuUsageMonitor _gpuMonitor = new();
    private readonly object _cpuSampleLock = new();
    private readonly Action<Fan.Mode> _onFanProfileChanged;
    private readonly Action<PowerMode.Mode> _onPowerProfileChanged;
    private readonly Action<bool> _onPowerLineChanged;
    private readonly Action _onHardwareStateChanged;
    private readonly Action _onLocChanged;
    private bool _loading;
    private bool _disposed;
    private bool _attached;
    private bool _confirmingPowerSaver;
    private int _appliedPerformanceIndex = -1;
    private int _appliedFanModeIndex = -1;
    private int _storageTickCounter;
    private int _gpuAdapterTickCounter;
    private long _lastFanSampleTicks;
    private ulong _prevIdleTime;
    private ulong _prevKernelTime;
    private ulong _prevUserTime;
    private bool _hasCpuBaseline;

    public DashboardViewModel(IClevoHardwareService hardware, LocService loc, DispatcherQueue dispatcher)
    {
        AppPreferencesStore.HideUnsupportedOptionsChanged += HandleHideUnsupportedOptionsChanged;
        _hardware = hardware;
        _loc = loc;
        _dispatcher = dispatcher;

        SampleCpuUsagePercent();

        _pollTimer = new VisibilityPollTimer(_dispatcher, TimeSpan.FromSeconds(1), RefreshTelemetry);
        _fanPollTimer = new VisibilityPollTimer(_dispatcher, FanTelemetryPollInterval, RefreshFanTelemetry);
        _refresher = new AsyncRefreshCoordinator<bool, (FanSnapshot Fan, long FanSampleTicks, SystemControlSnapshot Sys, ResourceSnapshot Res)>(
            _dispatcher,
            "DashboardViewModel.RequestSnapshotRefresh",
            isActive: () => !_disposed,
            mergeState: static (a, b) => a || b,
            fetch: FetchTelemetrySnapshots,
            apply: (includeStaticSys, data) => ApplySnapshots(data.Fan, data.FanSampleTicks, data.Sys, data.Res, includeStaticSys),
            isSimulated: () => _hardware.IsSimulated);
        _fanRefresher = new AsyncRefreshCoordinator<bool, (FanTelemetrySnapshot Telemetry, long SampleTicks)>(
            _dispatcher,
            "DashboardViewModel.RequestFanTelemetryRefresh",
            isActive: () => !_disposed,
            mergeState: static (a, b) => a || b,
            fetch: _ => (_hardware.GetFanTelemetry(), MonotonicClock.NowTicks()),
            apply: (_, data) => ApplyFanTelemetry(data.Telemetry, data.SampleTicks),
            isSimulated: () => _hardware.IsSimulated);

        _onFanProfileChanged = _ => EnqueueRefreshIfAttached();
        _onPowerProfileChanged = _ => EnqueueRefreshIfAttached();
        _onPowerLineChanged = _ => EnqueueRefreshIfAttached();
        _onHardwareStateChanged = EnqueueRefreshIfAttached;
        _onLocChanged = OnLocalizationChanged;

        _hardware.FanProfileChanged += _onFanProfileChanged;
        _hardware.PowerProfileChanged += _onPowerProfileChanged;
        _hardware.PowerLineChanged += _onPowerLineChanged;
        _hardware.HardwareStateChanged += _onHardwareStateChanged;
        _loc.Changed += _onLocChanged;
        App.Current.ThemeChanged += OnThemeChanged;
    }

    private (FanSnapshot Fan, long FanSampleTicks, SystemControlSnapshot Sys, ResourceSnapshot Res) FetchTelemetrySnapshots(bool includeStaticSys)
    {
        bool includeDrives = includeStaticSys || (_storageTickCounter++ % 5 == 0);
        bool refreshGpuAdapters = includeStaticSys || (!_hardware.IsSimulated && (_gpuAdapterTickCounter++ % 10 == 0));
        SystemControlSnapshot sys = _hardware.GetSystemControlSnapshot();
        FanSnapshot fan = _hardware.GetFanSnapshot();
        long fanSampleTicks = MonotonicClock.NowTicks();
        ResourceSnapshot res = SampleResources(fan, sys, includeDrives, refreshGpuAdapters);
        return (fan, fanSampleTicks, sys, res);
    }

    private void EnqueueRefreshIfAttached() =>
        _dispatcher.TryEnqueue(() =>
        {
            if (_attached)
            {
                RefreshAll();
            }
        });

    private void OnLocalizationChanged() =>
        _dispatcher.TryEnqueue(() =>
        {
            OnPropertyChanged(nameof(PerformanceDetailText));
            OnPropertyChanged(nameof(ActivePowerModeText));
            if (_attached)
            {
                RefreshAll();
            }
        });

    private void OnThemeChanged()
    {
        if (_disposed)
        {
            return;
        }

        _dispatcher.TryEnqueue(() =>
        {
            bool isLight = App.Current?.IsLightTheme == true;
            if (!string.IsNullOrEmpty(CpuModel))
            {
                (CpuLogoData, CpuLogoBrush) = BrandLogos.ResolveCpuLogo(CpuModel, isLight);
            }
            if (!string.IsNullOrEmpty(GpuModel))
            {
                (GpuLogoData, GpuLogoBrush) = BrandLogos.ResolveGpuLogo(GpuModel, isLight);
            }
            OnPropertyChanged(nameof(CpuTemp));
            OnPropertyChanged(nameof(GpuTemp));
        });
    }

    public HistoryBuffer CpuTempHistory { get; } = new(HistoryCapacity);
    public HistoryBuffer GpuTempHistory { get; } = new(HistoryCapacity);
    public HistoryBuffer CpuDutyHistory { get; } = new(HistoryCapacity);
    public HistoryBuffer GpuDutyHistory { get; } = new(HistoryCapacity);
    public ObservableCollection<StorageDriveItem> StorageDrives { get; } = new();

    [ObservableProperty] public partial int HistoryRevision { get; set; }
    [ObservableProperty] public partial bool UseFahrenheit { get; set; }
    [ObservableProperty] public partial double CpuTemp { get; set; }
    [ObservableProperty] public partial double GpuTemp { get; set; }
    [ObservableProperty] public partial string CpuTempText { get; set; } = "--";
    [ObservableProperty] public partial string GpuTempText { get; set; } = "--";
    [ObservableProperty] public partial string CpuDutyText { get; set; } = "--";
    [ObservableProperty] public partial string GpuDutyText { get; set; } = "--";
    [ObservableProperty] public partial int CpuFanRpm { get; set; }
    [ObservableProperty] public partial int GpuFanRpm { get; set; }
    [ObservableProperty] public partial int Gpu2FanRpm { get; set; }
    [ObservableProperty] public partial double CpuFanDuty { get; set; }
    [ObservableProperty] public partial double GpuFanDuty { get; set; }
    [ObservableProperty] public partial double Gpu2FanDuty { get; set; }
    [ObservableProperty] public partial string CpuFanRpmText { get; set; } = "--";
    [ObservableProperty] public partial string GpuFanRpmText { get; set; } = "--";
    [ObservableProperty] public partial string Gpu2FanRpmText { get; set; } = "--";
    [ObservableProperty] public partial bool HasThirdFan { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PerformanceDetailText), nameof(ActivePowerModeText))]
    public partial int SelectedPerformanceIndex { get; set; } = 2;

    [ObservableProperty] public partial int SelectedFanModeIndex { get; set; }
    [ObservableProperty] public partial bool IsAntiDustSupported { get; set; }
    [ObservableProperty] public partial bool IsMaxQSupported { get; set; }
    [ObservableProperty] public partial string ActiveFanModeText { get; set; } = "";
    [ObservableProperty] public partial string FanOffsetText { get; set; } = "0%";
    [ObservableProperty] public partial bool OffsetSupported { get; set; }

    [ObservableProperty] public partial bool EnergyStarSupported { get; set; }
    [ObservableProperty] public partial bool EnergyStarEnabled { get; set; }
    [ObservableProperty] public partial bool DynamicTuningSupported { get; set; }
    [ObservableProperty] public partial bool DynamicTuningEnabled { get; set; }

    [ObservableProperty] public partial string PowerSourceText { get; set; } = "";
    [ObservableProperty] public partial int BatteryPercent { get; set; }
    [ObservableProperty] public partial string BatteryPercentText { get; set; } = "--%";
    [ObservableProperty] public partial string CpuModel { get; set; } = "";
    [ObservableProperty] public partial string GpuModel { get; set; } = "";
    [ObservableProperty] public partial string CpuLogoData { get; set; } = BrandLogos.IntelLogoPath;
    [ObservableProperty] public partial string GpuLogoData { get; set; } = BrandLogos.NvidiaLogoPath;
    [ObservableProperty] public partial SolidColorBrush CpuLogoBrush { get; set; } = new(BrandLogos.IntelColor);
    [ObservableProperty] public partial SolidColorBrush GpuLogoBrush { get; set; } = new(BrandLogos.NvidiaColor);
    [ObservableProperty] public partial double CpuUsagePercent { get; set; }
    [ObservableProperty] public partial string CpuUsageText { get; set; } = "0%";
    [ObservableProperty] public partial double RamUsagePercent { get; set; }
    [ObservableProperty] public partial string RamUsageText { get; set; } = "--";
    [ObservableProperty] public partial bool HasIntegratedGpu { get; set; } = true;
    [ObservableProperty] public partial string IntegratedGpuName { get; set; } = "";
    [ObservableProperty] public partial double IntegratedGpuUsagePercent { get; set; }
    [ObservableProperty] public partial string IntegratedGpuUsageText { get; set; } = "0%";
    [ObservableProperty] public partial bool IsIntegratedGpuDisabled { get; set; }
    [ObservableProperty] public partial bool HasDedicatedGpu { get; set; }
    [ObservableProperty] public partial string DedicatedGpuName { get; set; } = "";
    [ObservableProperty] public partial double DedicatedGpuUsagePercent { get; set; }
    [ObservableProperty] public partial string DedicatedGpuUsageText { get; set; } = "0%";
    [ObservableProperty] public partial bool IsDedicatedGpuDisabled { get; set; }
    [ObservableProperty] public partial bool HasStorageDrives { get; set; }

    public Func<Task<bool>>? ConfirmPowerSaverAsync { get; set; }

    public string ActivePowerModeText => SelectedPerformanceIndex switch
    {
        0 => _loc["PerfQuiet"],
        1 => _loc["PerfPowerSaver"],
        3 => _loc["PerfPerformance"],
        _ => _loc["PerfEntertainment"],
    };

    public string PerformanceDetailText => SelectedPerformanceIndex switch
    {
        0 => _loc["PerfQuietDetail"],
        1 => _loc["PerfPowerSaverDetail"],
        3 => _loc["PerfPerformanceDetail"],
        _ => _loc["PerfEntertainmentDetail"],
    };

    public string ChartScaleMaxText => Units.TemperatureWithUnit(100, UseFahrenheit);

    public void Attach()
    {
        _attached = true;
        UseFahrenheit = !App.Current.Options.Simulate && AppPreferencesStore.GetUseFahrenheit();
        RefreshAll();
        _pollTimer.Attach();
        _fanPollTimer.Attach();
    }

    public void Detach()
    {
        _attached = false;
        _pollTimer.Detach();
        _fanPollTimer.Detach();
    }

    public void RefreshUnitPreference()
    {
        UseFahrenheit = AppPreferencesStore.GetUseFahrenheit();
        OnPropertyChanged(nameof(ChartScaleMaxText));
        if (_attached) RefreshTelemetry();
    }

    public void RefreshAll() => RequestSnapshotRefresh(includeStaticSys: true);

    private void RefreshTelemetry() => RequestSnapshotRefresh(includeStaticSys: false);

    private void RefreshFanTelemetry()
    {
        if (!_disposed)
        {
            _fanRefresher.Request(false);
        }
    }

    private void RequestSnapshotRefresh(bool includeStaticSys)
    {
        if (!_disposed)
        {
            _refresher.Request(includeStaticSys);
        }
    }

    private void ApplySnapshots(FanSnapshot fan, long fanSampleTicks, SystemControlSnapshot sys, ResourceSnapshot res, bool includeStaticSys)
    {
        _loading = true;
        try
        {
            ApplyFanSnapshot(fan, fanSampleTicks);
            BatteryPercent = sys.BatteryPercent;
            BatteryPercentText = string.Create(CultureInfo.CurrentCulture, $"{sys.BatteryPercent}%");
            PowerSourceText = FormatPowerSource(sys);

            CpuUsagePercent = res.CpuPercent;
            CpuUsageText = Units.Percent(res.CpuPercent);
            RamUsagePercent = res.RamPercent;
            RamUsageText = res.RamUsageText;
            HasIntegratedGpu = res.Gpu.HasIntegratedGpu;
            IntegratedGpuName = res.Gpu.IntegratedName;
            IsIntegratedGpuDisabled = res.Gpu.IsIntegratedDisabled;
            IntegratedGpuUsagePercent = res.Gpu.IsIntegratedDisabled ? 0.0 : res.Gpu.IntegratedUsagePercent;
            IntegratedGpuUsageText = res.Gpu.IsIntegratedDisabled
                ? _loc["DashboardGpuMuxDisabled"]
                : Units.Percent(res.Gpu.IntegratedUsagePercent);
            HasDedicatedGpu = res.Gpu.HasDedicatedGpu;
            DedicatedGpuName = res.Gpu.DedicatedName;
            IsDedicatedGpuDisabled = res.Gpu.IsDedicatedDisabled;
            DedicatedGpuUsagePercent = res.Gpu.IsDedicatedDisabled ? 0.0 : res.Gpu.DedicatedUsagePercent;
            DedicatedGpuUsageText = res.Gpu.IsDedicatedDisabled
                ? _loc["DashboardGpuPowerSaverDisabled"]
                : Units.Percent(res.Gpu.DedicatedUsagePercent);
            if (res.Drives is { } drives)
            {
                SyncStorageDrives(drives);
            }

            if (includeStaticSys)
            {
                int perfIdx = sys.PowerMode switch
                {
                    PowerMode.Mode.Quiet => 0,
                    PowerMode.Mode.Powersaving => 1,
                    PowerMode.Mode.Performance => 3,
                    _ => 2,
                };
                if (!_confirmingPowerSaver)
                {
                    _appliedPerformanceIndex = perfIdx;
                    SelectedPerformanceIndex = perfIdx;
                }
                EnergyStarSupported = sys.EnergyStarSupported;
                EnergyStarEnabled = sys.EnergyStarEnabled;
                DynamicTuningSupported = sys.DynamicTuningSupported;
                DynamicTuningEnabled = sys.DynamicTuningEnabled;
                CpuModel = sys.CpuModel;
                GpuModel = sys.GpuModel;
                bool isLight = App.Current?.IsLightTheme == true;
                (CpuLogoData, CpuLogoBrush) = BrandLogos.ResolveCpuLogo(sys.CpuModel, isLight);
                (GpuLogoData, GpuLogoBrush) = BrandLogos.ResolveGpuLogo(sys.GpuModel, isLight);
            }
        }
        finally
        {
            _loading = false;
        }
    }

    private void ApplyFanTelemetry(FanTelemetrySnapshot telemetry, long sampleTicks)
    {
        if (sampleTicks < _lastFanSampleTicks)
        {
            return;
        }

        _lastFanSampleTicks = sampleTicks;
        double cpuTemp = telemetry.CpuFan.remote;
        double gpuTemp = telemetry.Gpu1Fan.remote;
        double cpuDuty = Math.Clamp(telemetry.CpuFan.percent, 0, 100);
        double gpuDuty = Math.Clamp(telemetry.Gpu1Fan.percent, 0, 100);

        CpuTemp = cpuTemp;
        GpuTemp = gpuTemp;
        CpuTempText = Units.TemperatureWithUnit(cpuTemp, UseFahrenheit);
        GpuTempText = Units.TemperatureWithUnit(gpuTemp, UseFahrenheit);
        CpuFanRpm = telemetry.CpuFan.rpm;
        GpuFanRpm = telemetry.Gpu1Fan.rpm;
        Gpu2FanRpm = telemetry.Gpu2Fan.rpm;
        CpuFanDuty = cpuDuty;
        GpuFanDuty = gpuDuty;
        Gpu2FanDuty = Math.Clamp(telemetry.Gpu2Fan.percent, 0, 100);
        CpuFanRpmText = Units.RpmNumber(telemetry.CpuFan.rpm);
        GpuFanRpmText = Units.RpmNumber(telemetry.Gpu1Fan.rpm);
        Gpu2FanRpmText = Units.RpmNumber(telemetry.Gpu2Fan.rpm);
        CpuDutyText = Units.Percent(cpuDuty);
        GpuDutyText = Units.Percent(gpuDuty);
        HasThirdFan = telemetry.HasThirdFan;
    }

    private void ApplyFanSnapshot(FanSnapshot fan, long fanSampleTicks)
    {
        ApplyFanTelemetry(new FanTelemetrySnapshot(fan.CpuFan, fan.Gpu1Fan, fan.Gpu2Fan, fan.HasThirdFan), fanSampleTicks);

        IsAntiDustSupported = fan.SupportedModes.IsAntiDustSupported;
        IsMaxQSupported = fan.SupportedModes.IsMaxQSupported;
        OffsetSupported = fan.OffsetSupported;
        FanOffsetText = string.Create(CultureInfo.CurrentCulture, $"{fan.Offset}%");
        int fanIdx = fan.Mode switch
        {
            Fan.Mode.Max => 1,
            Fan.Mode.MaxQ => 3,
            Fan.Mode.Custom => 4,
            _ => 0,
        };
        _appliedFanModeIndex = fanIdx;
        SelectedFanModeIndex = fanIdx;
        ActiveFanModeText = fan.Mode switch
        {
            Fan.Mode.Max => _loc["FanMax"],
            Fan.Mode.MaxQ => _loc["FanMaxQ"],
            Fan.Mode.Custom => _loc["FanCustom"],
            _ => _loc["FanAuto"],
        };

        CpuTempHistory.Add(CpuTemp);
        GpuTempHistory.Add(GpuTemp);
        CpuDutyHistory.Add(CpuFanDuty);
        GpuDutyHistory.Add(GpuFanDuty);
        HistoryRevision++;
    }

    partial void OnSelectedPerformanceIndexChanged(int value)
    {
        if (_loading || _confirmingPowerSaver || value < 0 || value == _appliedPerformanceIndex)
        {
            return;
        }

        if (value == 1 && ConfirmPowerSaverAsync is not null)
        {
            _ = ConfirmAndApplyPowerSaverAsync(_appliedPerformanceIndex);
            return;
        }

        ApplyPerformanceMode(value);
    }

    private async Task ConfirmAndApplyPowerSaverAsync(int previousIndex)
    {
        _confirmingPowerSaver = true;
        try
        {
            bool confirmed = ConfirmPowerSaverAsync is not null && await ConfirmPowerSaverAsync();
            if (_disposed)
            {
                return;
            }

            if (!confirmed)
            {
                _loading = true;
                SelectedPerformanceIndex = previousIndex >= 0 ? previousIndex : 2;
                _loading = false;
                return;
            }

            ApplyPerformanceMode(1);
        }
        finally
        {
            _confirmingPowerSaver = false;
        }
    }

    private void ApplyPerformanceMode(int value)
    {
        _appliedPerformanceIndex = value;
        PowerMode.Mode mode = value switch
        {
            0 => PowerMode.Mode.Quiet,
            1 => PowerMode.Mode.Powersaving,
            3 => PowerMode.Mode.Performance,
            _ => PowerMode.Mode.Entertainment,
        };
        OnPropertyChanged(nameof(PerformanceDetailText));
        OnPropertyChanged(nameof(ActivePowerModeText));
        if (_hardware.IsSimulated)
        {
            _hardware.SetPowerMode(mode);
            ApplyRefreshRateForPowerMode(mode);
            RefreshTelemetry();
        }
        else
        {
            _ = Task.Run(() =>
            {
                _hardware.SetPowerMode(mode);
                ApplyRefreshRateForPowerMode(mode);
                _dispatcher.TryEnqueue(() =>
                {
                    if (_attached) RefreshTelemetry();
                });
            });
        }
    }

    private void ApplyRefreshRateForPowerMode(PowerMode.Mode mode)
    {
        try
        {
            var rates = _hardware.GetSystemControlSnapshot().AvailableRefreshRates;
            if (rates == null || rates.Length == 0) return;
            int target = mode == PowerMode.Mode.Powersaving
                ? (rates.Contains(60) ? 60 : rates.Min())
                : rates.Max();
            _hardware.SetRefreshRate(target);
        }
        catch
        {
            // Refresh rate is a convenience; power mode was already applied.
        }
    }

    partial void OnSelectedFanModeIndexChanged(int value)
    {
        if (_loading || value < 0 || value == _appliedFanModeIndex)
        {
            return;
        }

        _appliedFanModeIndex = value;
        if (value == 2)
        {
            if (IsAntiDustSupported)
            {
                ActiveFanModeText = _loc["FanAntiDust"];
                if (_hardware.IsSimulated) _hardware.TriggerAntiDust();
                else _ = Task.Run(() => _hardware.TriggerAntiDust());
            }
            return;
        }

        Fan.Mode mode = value switch
        {
            1 => Fan.Mode.Max,
            3 => Fan.Mode.MaxQ,
            4 => Fan.Mode.Custom,
            _ => Fan.Mode.Auto,
        };
        ActiveFanModeText = mode switch
        {
            Fan.Mode.Max => _loc["FanMax"],
            Fan.Mode.MaxQ => _loc["FanMaxQ"],
            Fan.Mode.Custom => _loc["FanCustom"],
            _ => _loc["FanAuto"],
        };

        if (_hardware.IsSimulated)
        {
            _hardware.SetFanMode(mode);
            RefreshAll();
        }
        else
        {
            _ = Task.Run(() =>
            {
                _hardware.SetFanMode(mode);
                _dispatcher.TryEnqueue(RefreshAll);
            });
        }
    }

    partial void OnEnergyStarEnabledChanged(bool value)
    {
        if (!_loading && EnergyStarSupported)
        {
            if (_hardware.IsSimulated) _hardware.SetEnergyStar(value);
            else _ = Task.Run(() => _hardware.SetEnergyStar(value));
        }
    }

    partial void OnDynamicTuningEnabledChanged(bool value)
    {
        if (!_loading && DynamicTuningSupported)
        {
            if (_hardware.IsSimulated) _hardware.SetDynamicTuning(value);
            else _ = Task.Run(() => _hardware.SetDynamicTuning(value));
        }
    }

    [RelayCommand]
    private void TriggerAntiDust()
    {
        if (IsAntiDustSupported)
        {
            ActiveFanModeText = _loc["FanAntiDust"];
            if (_hardware.IsSimulated) _hardware.TriggerAntiDust();
            else _ = Task.Run(() => _hardware.TriggerAntiDust());
        }
    }

    private string FormatPowerSource(SystemControlSnapshot sys)
    {
        BatteryTelemetry tel = sys.BatteryTelemetry;
        if (!tel.PowerOnline)
        {
            return _loc["BatSourceBattery"];
        }

        string state;
        if (tel.IsCharging)
        {
            state = _loc["BatStateCharging"];
        }
        else if (sys.BatteryPercent >= 99)
        {
            state = _loc["BatStateFull"];
        }
        else
        {
            state = _loc["BatStatePluggedIn"];
        }
        return LocService.Format("BatSourceAcFmt", state);
    }

    private ResourceSnapshot SampleResources(
        FanSnapshot fan,
        SystemControlSnapshot sys,
        bool includeDrives,
        bool refreshGpuAdapters)
    {
        double cpuPct = SampleCpuUsagePercent();

        double ramPct = 0.0;
        string ramText = "--";
        var mem = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (GlobalMemoryStatusEx(ref mem) && mem.ullTotalPhys > 0)
        {
            ulong used = mem.ullTotalPhys - mem.ullAvailPhys;
            ramPct = Math.Clamp(used * 100.0 / mem.ullTotalPhys, 0.0, 100.0);
            const double oneGiB = 1024.0 * 1024.0 * 1024.0;
            ramText = string.Create(
                CultureInfo.CurrentCulture,
                $"{used / oneGiB:0.0} / {mem.ullTotalPhys / oneGiB:0.0} GB ({ramPct:0}%)");
        }

        GpuUsageSnapshot gpu = _hardware.IsSimulated
            ? SampleSimulatedGpuUsage(fan, sys)
            : _gpuMonitor.Sample(
                refreshGpuAdapters,
                sys.GpuMuxSupported,
                sys.GpuMuxDiscreteOnly,
                sys.NvidiaPresent,
                sys.GpuModel,
                sys.PowerMode == PowerMode.Mode.Powersaving);
        List<StorageDriveSnapshot>? drives = includeDrives ? SampleStorageDrives() : null;
        return new ResourceSnapshot(cpuPct, ramPct, ramText, gpu, drives);
    }

    private static GpuUsageSnapshot SampleSimulatedGpuUsage(FanSnapshot fan, SystemControlSnapshot sys)
    {
        bool muxDisabled = sys.GpuMuxSupported && sys.GpuMuxDiscreteOnly;
        bool powerSaverDisabled = sys.PowerMode == PowerMode.Mode.Powersaving;
        double iGpuPct = muxDisabled ? 0.0 : Math.Clamp(Math.Round(fan.CpuFan.percent * 0.35), 4.0, 35.0);
        double gpuFactor = muxDisabled ? 1.15 : 0.85;
        double dGpuPct = powerSaverDisabled ? 0.0 : Math.Clamp(Math.Round(fan.Gpu1Fan.percent * gpuFactor), 5.0, 100.0);
        string dGpuName = string.IsNullOrWhiteSpace(sys.GpuModel)
            ? "NVIDIA GeForce RTX 4060 Laptop GPU"
            : sys.GpuModel;

        return new GpuUsageSnapshot(
            HasIntegratedGpu: true,
            IntegratedName: "Intel(R) UHD Graphics",
            IntegratedUsagePercent: iGpuPct,
            IsIntegratedDisabled: muxDisabled,
            HasDedicatedGpu: true,
            DedicatedName: dGpuName,
            DedicatedUsagePercent: dGpuPct,
            IsDedicatedDisabled: powerSaverDisabled);
    }

    private double SampleCpuUsagePercent()
    {
        if (!GetSystemTimes(out FileTime idleFt, out FileTime kernelFt, out FileTime userFt))
        {
            return CpuUsagePercent;
        }

        ulong idle = ((ulong)idleFt.dwHighDateTime << 32) | idleFt.dwLowDateTime;
        ulong kernel = ((ulong)kernelFt.dwHighDateTime << 32) | kernelFt.dwLowDateTime;
        ulong user = ((ulong)userFt.dwHighDateTime << 32) | userFt.dwLowDateTime;

        lock (_cpuSampleLock)
        {
            if (!_hasCpuBaseline)
            {
                _prevIdleTime = idle;
                _prevKernelTime = kernel;
                _prevUserTime = user;
                _hasCpuBaseline = true;
                return CpuUsagePercent;
            }

            ulong idleDiff = idle >= _prevIdleTime ? idle - _prevIdleTime : 0;
            ulong kernelDiff = kernel >= _prevKernelTime ? kernel - _prevKernelTime : 0;
            ulong userDiff = user >= _prevUserTime ? user - _prevUserTime : 0;
            ulong totalDiff = kernelDiff + userDiff;

            _prevIdleTime = idle;
            _prevKernelTime = kernel;
            _prevUserTime = user;

            if (totalDiff == 0)
            {
                return CpuUsagePercent;
            }

            ulong busy = totalDiff > idleDiff ? totalDiff - idleDiff : 0;
            return Math.Clamp(busy * 100.0 / totalDiff, 0.0, 100.0);
        }
    }

    private static List<StorageDriveSnapshot> SampleStorageDrives()
    {
        var list = new List<StorageDriveSnapshot>();
        try
        {
            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady || drive.TotalSize <= 0)
                {
                    continue;
                }

                long total = drive.TotalSize;
                long used = Math.Max(0, total - drive.AvailableFreeSpace);
                double pct = Math.Clamp(used * 100.0 / total, 0.0, 100.0);
                string root = drive.Name.TrimEnd('\\');
                string label = string.IsNullOrWhiteSpace(drive.VolumeLabel)
                    ? root
                    : $"{drive.VolumeLabel} ({root})";
                list.Add(new StorageDriveSnapshot(root, label, FormatDriveCapacity(used, total, pct), pct));
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log("DashboardViewModel.SampleStorageDrives", ex);
        }
        return list;
    }

    private static string FormatDriveCapacity(long usedBytes, long totalBytes, double percent)
    {
        const double oneGiB = 1024.0 * 1024.0 * 1024.0;
        const double oneTiB = oneGiB * 1024.0;
        if (totalBytes >= (long)(1000.0 * oneGiB))
        {
            return string.Create(
                CultureInfo.CurrentCulture,
                $"{usedBytes / oneTiB:0.0} / {totalBytes / oneTiB:0.0} TB ({percent:0}%)");
        }

        return string.Create(
            CultureInfo.CurrentCulture,
            $"{usedBytes / oneGiB:0} / {totalBytes / oneGiB:0} GB ({percent:0}%)");
    }

    private void SyncStorageDrives(List<StorageDriveSnapshot> next)
    {
        bool sameShape = StorageDrives.Count == next.Count;
        if (sameShape)
        {
            for (int i = 0; i < next.Count; i++)
            {
                if (!string.Equals(StorageDrives[i].RootName, next[i].RootName, StringComparison.OrdinalIgnoreCase))
                {
                    sameShape = false;
                    break;
                }
            }
        }

        if (sameShape)
        {
            for (int i = 0; i < next.Count; i++)
            {
                StorageDriveItem target = StorageDrives[i];
                StorageDriveSnapshot src = next[i];
                target.DisplayName = src.DisplayName;
                target.UsageText = src.UsageText;
                target.Percent = src.Percent;
            }
        }
        else
        {
            StorageDrives.Clear();
            foreach (StorageDriveSnapshot src in next)
            {
                StorageDrives.Add(new StorageDriveItem
                {
                    RootName = src.RootName,
                    DisplayName = src.DisplayName,
                    UsageText = src.UsageText,
                    Percent = src.Percent
                });
            }
        }

        HasStorageDrives = StorageDrives.Count > 0;
    }

    public void Dispose()
    {
        AppPreferencesStore.HideUnsupportedOptionsChanged -= HandleHideUnsupportedOptionsChanged;
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _pollTimer.Dispose();
        _fanPollTimer.Dispose();
        _hardware.FanProfileChanged -= _onFanProfileChanged;
        _hardware.PowerProfileChanged -= _onPowerProfileChanged;
        _hardware.PowerLineChanged -= _onPowerLineChanged;
        _hardware.HardwareStateChanged -= _onHardwareStateChanged;
        _loc.Changed -= _onLocChanged;
        App.Current.ThemeChanged -= OnThemeChanged;
        _gpuMonitor.Dispose();
    }
}
