using System.Globalization;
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

/// <summary>Fan monitoring, all 5 Clevo fan modes (unsupported kept disabled), offset, and dual 4-point curve editors.</summary>
public sealed partial class FansViewModel : ObservableObject, IDisposable
{

    [ObservableProperty] public partial bool HideUnsupportedOptions { get; set; } = OpenControlCenter.Services.AppPreferencesStore.GetHideUnsupportedOptions();
    private void SyncHideUnsupportedOptions() => HideUnsupportedOptions = OpenControlCenter.Services.AppPreferencesStore.GetHideUnsupportedOptions();
    private void HandleHideUnsupportedOptionsChanged() => _dispatcher.TryEnqueue(() => { if (!_disposed) SyncHideUnsupportedOptions(); });
    private static readonly TimeSpan TelemetryPollInterval = TimeSpan.FromMilliseconds(150);

    private readonly IClevoHardwareService _hardware;
    private readonly LocService _loc;
    private readonly DispatcherQueue _dispatcher;
    private readonly VisibilityPollTimer _pollTimer;
    private readonly AsyncRefreshCoordinator<bool, (FanSnapshot? Full, FanTelemetrySnapshot Telemetry, SystemInfoSnapshot? Info)> _refresher;
    private readonly Action<Fan.Mode> _onFanProfileChanged;
    private readonly Action _onHardwareStateChanged;
    private readonly Action _onLocChanged;
    private bool _loading;
    private bool _disposed;
    private bool _attached;
    private bool _brandingLoaded;
    private string _cpuName = "";
    private string _gpuName = "";
    private int _appliedModeIndex = -1;

    public FansViewModel(IClevoHardwareService hardware, LocService loc, DispatcherQueue dispatcher)
    {
        AppPreferencesStore.HideUnsupportedOptionsChanged += HandleHideUnsupportedOptionsChanged;
        _hardware = hardware;
        _loc = loc;
        _dispatcher = dispatcher;

        _pollTimer = new VisibilityPollTimer(_dispatcher, TelemetryPollInterval, RefreshTelemetry);
        _refresher = new AsyncRefreshCoordinator<bool, (FanSnapshot? Full, FanTelemetrySnapshot Telemetry, SystemInfoSnapshot? Info)>(
            _dispatcher,
            "FansViewModel.RequestRefresh",
            isActive: () => !_disposed,
            mergeState: static (a, b) => a || b,
            fetch: fullAttach =>
            {
                if (fullAttach)
                {
                    FanSnapshot snap = _hardware.GetFanSnapshot();
                    FanTelemetrySnapshot telemetry = new(snap.CpuFan, snap.Gpu1Fan, snap.Gpu2Fan, snap.HasThirdFan);
                    SystemInfoSnapshot? info = !_brandingLoaded ? _hardware.GetSystemInfo() : null;
                    return (snap, telemetry, info);
                }

                return (null, _hardware.GetFanTelemetry(), null);
            },
            apply: (fullAttach, data) => ApplyFanRefresh(data.Full, data.Telemetry, data.Info, fullAttach),
            isSimulated: () => _hardware.IsSimulated);

        _onFanProfileChanged = _ => _dispatcher.TryEnqueue(() => { if (_attached) Attach(); });
        _onHardwareStateChanged = () => _dispatcher.TryEnqueue(() => { if (_attached) Attach(); });
        _onLocChanged = () => _dispatcher.TryEnqueue(() =>
        {
            OnPropertyChanged(nameof(ModeDescription));
            OnPropertyChanged(nameof(OffsetText));
            if (_attached) RefreshTelemetry();
        });

        _hardware.FanProfileChanged += _onFanProfileChanged;
        _hardware.HardwareStateChanged += _onHardwareStateChanged;
        _loc.Changed += _onLocChanged;
        App.Current.ThemeChanged += OnThemeChanged;
    }

    private void OnThemeChanged()
    {
        if (_disposed || !_brandingLoaded)
        {
            return;
        }

        _dispatcher.TryEnqueue(() =>
        {
            bool isLight = App.Current?.IsLightTheme == true;
            (CpuLogoData, CpuLogoBrush) = BrandLogos.ResolveCpuLogo(_cpuName, isLight);
            (GpuLogoData, GpuLogoBrush) = BrandLogos.ResolveGpuLogo(_gpuName, isLight);
        });
    }

    [ObservableProperty] public partial bool UseFahrenheit { get; set; }

    /// <summary>0 = Auto, 1 = Max, 2 = Anti-Dust, 3 = Max-Q, 4 = Custom.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ModeDescription), nameof(IsCustomMode))]
    public partial int SelectedModeIndex { get; set; }

    [ObservableProperty] public partial bool IsAutoSupported { get; set; } = true;
    [ObservableProperty] public partial bool IsMaxSupported { get; set; } = true;
    [ObservableProperty] public partial bool IsAntiDustSupported { get; set; }
    [ObservableProperty] public partial bool IsMaxQSupported { get; set; }
    [ObservableProperty] public partial bool IsCustomSupported { get; set; } = true;

    [ObservableProperty] public partial bool OffsetSupported { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OffsetText))]
    public partial double FanOffset { get; set; }

    [ObservableProperty] public partial int CpuFanRpm { get; set; }
    [ObservableProperty] public partial int GpuFanRpm { get; set; }
    [ObservableProperty] public partial int Gpu2FanRpm { get; set; }
    [ObservableProperty] public partial double CpuTemp { get; set; }
    [ObservableProperty] public partial double GpuTemp { get; set; }
    [ObservableProperty] public partial double Gpu2Temp { get; set; }
    [ObservableProperty] public partial double CpuDuty { get; set; }
    [ObservableProperty] public partial double GpuDuty { get; set; }
    [ObservableProperty] public partial double Gpu2Duty { get; set; }
    [ObservableProperty] public partial string CpuTempText { get; set; } = "--";
    [ObservableProperty] public partial string GpuTempText { get; set; } = "--";
    [ObservableProperty] public partial string Gpu2TempText { get; set; } = "--";
    [ObservableProperty] public partial string CpuFanRpmText { get; set; } = "--";
    [ObservableProperty] public partial string GpuFanRpmText { get; set; } = "--";
    [ObservableProperty] public partial string Gpu2FanRpmText { get; set; } = "--";
    [ObservableProperty] public partial string CpuDutyText { get; set; } = "--";
    [ObservableProperty] public partial string GpuDutyText { get; set; } = "--";
    [ObservableProperty] public partial string Gpu2DutyText { get; set; } = "--";
    [ObservableProperty] public partial bool HasThirdFan { get; set; }

    [ObservableProperty] public partial FanCurveData CpuCurve { get; set; } = new([40, 60, 80, 100], [35, 50, 85, 100]);
    [ObservableProperty] public partial FanCurveData GpuCurve { get; set; } = new([40, 60, 80, 100], [35, 50, 85, 100]);
    [ObservableProperty] public partial string CurveStatusText { get; set; } = "";
    [ObservableProperty] public partial string CpuLogoData { get; set; } = BrandLogos.IntelLogoPath;
    [ObservableProperty] public partial string GpuLogoData { get; set; } = BrandLogos.NvidiaLogoPath;
    [ObservableProperty] public partial SolidColorBrush CpuLogoBrush { get; set; } = new(BrandLogos.IntelColor);
    [ObservableProperty] public partial SolidColorBrush GpuLogoBrush { get; set; } = new(BrandLogos.NvidiaColor);

    public bool IsModeInitialized { get; private set; }

    public bool IsCustomMode => SelectedModeIndex == 4;

    public string OffsetText => string.Create(CultureInfo.CurrentCulture, $"{Math.Round(FanOffset):0}%");

    public string ModeDescription => SelectedModeIndex switch
    {
        1 => _loc["FanMaxDesc"],
        2 => _loc["FanAntiDustDesc"],
        3 => _loc["FanMaxQDesc"],
        4 => _loc["FanCustomDesc"],
        _ => _loc["FanAutoDesc"],
    };

    public void Attach()
    {
        _attached = true;
        UseFahrenheit = AppPreferencesStore.GetUseFahrenheit();
        RequestRefresh(fullAttach: true);
        _pollTimer.Attach();
    }

    public void Detach()
    {
        _attached = false;
        _pollTimer.Detach();
    }

    public void RefreshUnitPreference()
    {
        UseFahrenheit = AppPreferencesStore.GetUseFahrenheit();
        if (_attached) RefreshTelemetry();
    }

    private void ApplyBranding(SystemInfoSnapshot info)
    {
        _cpuName = info.CpuName;
        _gpuName = info.GpuName;
        bool isLight = App.Current?.IsLightTheme == true;
        (CpuLogoData, CpuLogoBrush) = BrandLogos.ResolveCpuLogo(_cpuName, isLight);
        (GpuLogoData, GpuLogoBrush) = BrandLogos.ResolveGpuLogo(_gpuName, isLight);
    }

    private void RefreshTelemetry() => RequestRefresh(fullAttach: false);

    private void RequestRefresh(bool fullAttach)
    {
        if (!_disposed)
        {
            _refresher.Request(fullAttach);
        }
    }

    private void ApplyFanRefresh(
        FanSnapshot? snap,
        FanTelemetrySnapshot telemetry,
        SystemInfoSnapshot? brandingInfo,
        bool fullAttach)
    {
        if (fullAttach && snap is not null)
        {
            _loading = true;
            try
            {
                IsAutoSupported = snap.SupportedModes.IsAutoSupported;
                IsMaxSupported = snap.SupportedModes.IsMaxSupported;
                IsAntiDustSupported = snap.SupportedModes.IsAntiDustSupported;
                IsMaxQSupported = snap.SupportedModes.IsMaxQSupported;
                IsCustomSupported = snap.SupportedModes.IsCustomSupported;

                OffsetSupported = snap.OffsetSupported;
                FanOffset = snap.Offset;

                int modeIdx = snap.Mode switch
                {
                    Fan.Mode.Max => 1,
                    Fan.Mode.MaxQ => 3,
                    Fan.Mode.Custom => 4,
                    _ => 0,
                };
                _appliedModeIndex = modeIdx;
                SelectedModeIndex = modeIdx;
                IsModeInitialized = true;

                CpuCurve = CurveFromFanInfo(snap.CpuFan);
                GpuCurve = CurveFromFanInfo(snap.Gpu1Fan);
                CurveStatusText = _loc["FanCurveDefaultStatus"];

                if (brandingInfo is not null && !_brandingLoaded)
                {
                    _brandingLoaded = true;
                    ApplyBranding(brandingInfo);
                }

                ApplyTelemetry(telemetry);
            }
            finally
            {
                _loading = false;
            }
        }
        else
        {
            ApplyTelemetry(telemetry);
        }
    }

    private void ApplyTelemetry(FanTelemetrySnapshot telemetry)
    {
        CpuTemp = telemetry.CpuFan.remote;
        GpuTemp = telemetry.Gpu1Fan.remote;
        Gpu2Temp = telemetry.Gpu2Fan.remote;
        CpuFanRpm = telemetry.CpuFan.rpm;
        GpuFanRpm = telemetry.Gpu1Fan.rpm;
        Gpu2FanRpm = telemetry.Gpu2Fan.rpm;
        CpuDuty = Math.Clamp(telemetry.CpuFan.percent, 0, 100);
        GpuDuty = Math.Clamp(telemetry.Gpu1Fan.percent, 0, 100);
        Gpu2Duty = Math.Clamp(telemetry.Gpu2Fan.percent, 0, 100);

        CpuTempText = Units.TemperatureWithUnit(CpuTemp, UseFahrenheit);
        GpuTempText = Units.TemperatureWithUnit(GpuTemp, UseFahrenheit);
        Gpu2TempText = Units.TemperatureWithUnit(Gpu2Temp, UseFahrenheit);
        CpuFanRpmText = Units.RpmValue(CpuFanRpm);
        GpuFanRpmText = Units.RpmValue(GpuFanRpm);
        Gpu2FanRpmText = Units.RpmValue(Gpu2FanRpm);
        CpuDutyText = Units.Percent(CpuDuty);
        GpuDutyText = Units.Percent(GpuDuty);
        Gpu2DutyText = Units.Percent(Gpu2Duty);
        HasThirdFan = telemetry.HasThirdFan;
    }

    public void SelectFanMode(int value)
    {
        if (!IsModeInitialized || value < 0 || value == _appliedModeIndex)
        {
            return;
        }

        _appliedModeIndex = value;
        SelectedModeIndex = value;

        if (value == 2)
        {
            if (IsAntiDustSupported)
            {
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
        if (_hardware.IsSimulated)
        {
            _hardware.SetFanMode(mode);
            RefreshTelemetry();
        }
        else
        {
            _ = Task.Run(() =>
            {
                _hardware.SetFanMode(mode);
                _dispatcher.TryEnqueue(RefreshTelemetry);
            });
        }
    }

    partial void OnFanOffsetChanged(double value)
    {
        if (_loading || !OffsetSupported)
        {
            return;
        }

        byte offset = (byte)Math.Clamp((int)Math.Round(value), 0, 100);
        if (_hardware.IsSimulated)
        {
            _hardware.SetFanOffset(offset);
            RefreshTelemetry();
        }
        else
        {
            _ = Task.Run(() =>
            {
                _hardware.SetFanOffset(offset);
                _dispatcher.TryEnqueue(RefreshTelemetry);
            });
        }
    }

    public void CommitCpuCurve(FanCurveData curve)
    {
        CpuCurve = curve;
        CurveStatusText = _loc["FanCurveDefaultStatus"];
    }

    public void CommitGpuCurve(FanCurveData curve)
    {
        GpuCurve = curve;
        CurveStatusText = _loc["FanCurveDefaultStatus"];
    }

    [RelayCommand]
    private void ApplyCurves()
    {
        _loading = true;
        _appliedModeIndex = 4;
        SelectedModeIndex = 4;
        _loading = false;
        CurveStatusText = _loc["FanCurveAppliedStatus"];

        if (_hardware.IsSimulated)
        {
            _hardware.ApplyCustomFanCurves(CpuCurve, GpuCurve);
            RefreshTelemetry();
        }
        else
        {
            FanCurveData cpu = CpuCurve;
            FanCurveData gpu = GpuCurve;
            _ = Task.Run(() =>
            {
                _hardware.ApplyCustomFanCurves(cpu, gpu);
                _dispatcher.TryEnqueue(RefreshTelemetry);
            });
        }
    }

    [RelayCommand]
    private void ResetCurves()
    {
        FanCurveData def = _hardware.GetDefaultFanCurve();
        CpuCurve = def;
        GpuCurve = def;
        CurveStatusText = _loc["FanCurveResetStatus"];
    }

    private static FanCurveData CurveFromFanInfo(FanInfo info) =>
        new([info.T1, info.T2, info.T3, info.T4], [info.D1, info.D2, info.D3, info.D4]);

    public void Dispose()
    {
        AppPreferencesStore.HideUnsupportedOptionsChanged -= HandleHideUnsupportedOptionsChanged;
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _pollTimer.Dispose();
        _hardware.FanProfileChanged -= _onFanProfileChanged;
        _hardware.HardwareStateChanged -= _onHardwareStateChanged;
        _loc.Changed -= _onLocChanged;
        App.Current.ThemeChanged -= OnThemeChanged;
    }
}
