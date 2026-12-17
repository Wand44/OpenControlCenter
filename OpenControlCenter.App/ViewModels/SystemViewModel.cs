using System.Collections.ObjectModel;
using System.Globalization;
using OpenControlCenter.App.Helpers;
using OpenControlCenter.App.Services;
using OpenControlCenter.Controls;
using OpenControlCenter.Services;
using OpenControlCenter.Utility;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;

namespace OpenControlCenter.App.ViewModels;

/// <summary>Battery FlexiCharger limits, keyboard/input locks, display/MUX, CPU/GPU power boosts, and platform tools.</summary>
public sealed partial class SystemViewModel : ObservableObject, IDisposable
{

    [ObservableProperty] public partial bool HideUnsupportedOptions { get; set; } = OpenControlCenter.Services.AppPreferencesStore.GetHideUnsupportedOptions();
    private void SyncHideUnsupportedOptions() => HideUnsupportedOptions = OpenControlCenter.Services.AppPreferencesStore.GetHideUnsupportedOptions();
    private void HandleHideUnsupportedOptionsChanged() => _dispatcher.TryEnqueue(() => { if (!_disposed) SyncHideUnsupportedOptions(); });
    private readonly IClevoHardwareService _hardware;
    private readonly LocService _loc;
    private readonly DispatcherQueue _dispatcher;
    private readonly VisibilityPollTimer _pollTimer;
    private readonly AsyncRefreshCoordinator<bool, SystemControlSnapshot> _refresher;
    private readonly Dictionary<string, long> _switchHoldUntilTicks = new(StringComparer.Ordinal);
    private readonly Action _onHardwareStateChanged;
    private readonly Action<bool> _onPowerLineChanged;
    private readonly Action _onLocChanged;
    private bool _loading;
    private bool _disposed;
    private bool _pollAttached;
    private bool _lastCapsSnapshot;
    private bool _lastNumSnapshot;
    private bool _lastScrollSnapshot;
    private bool _editingCustomBattery;
    private long _batteryEditHoldUntilTicks;
    private int _appliedBatteryModeIndex = -1;
    private int _appliedRefreshRateHz = -1;

    public SystemViewModel(IClevoHardwareService hardware, LocService loc, DispatcherQueue dispatcher)
    {
        AppPreferencesStore.HideUnsupportedOptionsChanged += HandleHideUnsupportedOptionsChanged;
        _hardware = hardware;
        _loc = loc;
        _dispatcher = dispatcher;

        _pollTimer = new VisibilityPollTimer(_dispatcher, TimeSpan.FromMilliseconds(750), RefreshState);
        _refresher = new AsyncRefreshCoordinator<bool, SystemControlSnapshot>(
            _dispatcher,
            "SystemViewModel.RefreshState",
            isActive: () => _pollAttached && !_disposed,
            mergeState: static (a, b) => a || b,
            fetch: _ => _hardware.GetSystemControlSnapshot(),
            apply: (_, sys) => ApplySystemSnapshot(sys),
            isSimulated: () => _hardware.IsSimulated);

        _onHardwareStateChanged = () => _dispatcher.TryEnqueue(() => { if (_pollAttached) RefreshState(); });
        _onPowerLineChanged = _ => _dispatcher.TryEnqueue(() => { if (_pollAttached) RefreshState(); });
        _onLocChanged = () => _dispatcher.TryEnqueue(() => { if (_pollAttached) Attach(); });

        _hardware.HardwareStateChanged += _onHardwareStateChanged;
        _hardware.PowerLineChanged += _onPowerLineChanged;
        _loc.Changed += _onLocChanged;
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
        _hardware.HardwareStateChanged -= _onHardwareStateChanged;
        _hardware.PowerLineChanged -= _onPowerLineChanged;
        _loc.Changed -= _onLocChanged;
    }

    // Battery & FlexiCharger
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCustomBatteryMode))]
    public partial int BatteryModeIndex { get; set; }

    [ObservableProperty] public partial double StartThreshold { get; set; } = 70;
    [ObservableProperty] public partial double StopThreshold { get; set; } = 80;
    [ObservableProperty] public partial int BatteryPercent { get; set; } = 100;
    [ObservableProperty] public partial string BatteryPercentText { get; set; } = "100%";
    [ObservableProperty] public partial string PowerSourceText { get; set; } = "";
    [ObservableProperty] public partial string VoltageText { get; set; } = "-- V";
    [ObservableProperty] public partial string RateLabelText { get; set; } = "";
    [ObservableProperty] public partial string ChargeRateText { get; set; } = "-- W";
    [ObservableProperty] public partial string ActiveLimitText { get; set; } = "";

    public bool IsCustomBatteryMode => BatteryModeIndex == 2;
    public bool IsBatteryInitialized { get; private set; }

    // Keyboard & Input Locks
    [ObservableProperty] public partial bool TouchpadEnabled { get; set; } = true;
    [ObservableProperty] public partial bool WinKeyLocked { get; set; }
    [ObservableProperty] public partial bool SwapWinFn { get; set; }
    [ObservableProperty] public partial bool SwapWinFnSupported { get; set; } = true;
    [ObservableProperty] public partial bool FnLocked { get; set; }
    [ObservableProperty] public partial bool CapsLockOn { get; set; }
    [ObservableProperty] public partial bool NumLockOn { get; set; }
    [ObservableProperty] public partial bool ScrollLockOn { get; set; }

    // Display & GPU MUX
    [ObservableProperty] public partial bool GpuMuxSupported { get; set; }
    [ObservableProperty] public partial bool GpuMuxDiscreteOnly { get; set; }
    [ObservableProperty] public partial string GpuMuxBadgeText { get; set; } = "";
    [ObservableProperty] public partial bool RefreshRateSupported { get; set; }
    [ObservableProperty] public partial string CurrentRefreshRateText { get; set; } = "144 Hz";
    [ObservableProperty] public partial int SelectedRefreshRateIndex { get; set; } = -1;
    public ObservableCollection<int> AvailableRefreshRates { get; } = new();

    // Power & Overclocking
    [ObservableProperty] public partial bool CpuPowerSupported { get; set; }
    [ObservableProperty] public partial double CpuPowerOffset { get; set; }
    [ObservableProperty] public partial string CpuModel { get; set; } = "";
    [ObservableProperty] public partial string CpuPowerBadgeText { get; set; } = "";
    [ObservableProperty] public partial bool NvidiaPresent { get; set; }
    [ObservableProperty] public partial double GpuTgpOffset { get; set; }
    [ObservableProperty] public partial string GpuModel { get; set; } = "";
    [ObservableProperty] public partial string GpuTgpBadgeText { get; set; } = "";
    [ObservableProperty] public partial bool CpuOcSupported { get; set; }
    [ObservableProperty] public partial bool CpuOcEnabled { get; set; }
    [ObservableProperty] public partial bool GpuOcAllModesSupported { get; set; }
    [ObservableProperty] public partial bool GpuOcAllModesEnabled { get; set; }
    [ObservableProperty] public partial bool XmpSupported { get; set; }
    [ObservableProperty] public partial bool XmpEnabled { get; set; }

    // Devices, Network & USB
    [ObservableProperty] public partial bool CameraEnabled { get; set; } = true;
    [ObservableProperty] public partial bool MicEnabled { get; set; } = true;
    [ObservableProperty] public partial bool AirplaneModeEnabled { get; set; }
    [ObservableProperty] public partial bool WakeOnLanSupported { get; set; }
    [ObservableProperty] public partial bool WakeOnLanEnabled { get; set; }
    [ObservableProperty] public partial bool EthernetLedSupported { get; set; }
    [ObservableProperty] public partial bool EthernetLedEnabled { get; set; }
    [ObservableProperty] public partial bool UsbResetSupported { get; set; }
    [ObservableProperty] public partial string ActionFeedbackText { get; set; } = "";
    [ObservableProperty] public partial bool ShowActionFeedback { get; set; }

    public Func<bool, Task<bool?>>? ConfirmGpuMuxRestartAsync { get; set; }

    public void Attach()
    {
        _pollAttached = true;
        RefreshState();
        _pollTimer.Attach();
    }

    public void Detach()
    {
        _pollAttached = false;
        _editingCustomBattery = false;
        _pollTimer.Detach();
    }

    private void HoldSwitchPoll(string key, int ms = 1800)
    {
        _switchHoldUntilTicks[key] = Environment.TickCount64 + ms;
    }

    private bool IsSwitchHeld(string key) =>
        _switchHoldUntilTicks.TryGetValue(key, out long until) && Environment.TickCount64 < until;

    private void RefreshState()
    {
        if (!_disposed)
        {
            _refresher.Request(false);
        }
    }

    private void ApplySystemSnapshot(SystemControlSnapshot sys)
    {
        _loading = true;
        try
        {
            ApplyBatterySnapshot(sys);
            ApplyInputLockSwitches(sys);
            ApplyDisplayAndPowerSnapshot(sys);
            ApplyDeviceSwitches(sys);
        }
        finally
        {
            _loading = false;
        }
    }

    private void ApplyBatterySnapshot(SystemControlSnapshot sys)
    {
        // Battery: keep unsaved Custom selection & thresholds intact while the user is editing them.
        int targetBatteryMode = sys.BatteryCharge.Mode switch
        {
            BatteryChargeMode.Recommended => 1,
            BatteryChargeMode.Custom => 2,
            _ => 0,
        };
        bool holdBatteryUi = _editingCustomBattery || Environment.TickCount64 < _batteryEditHoldUntilTicks;
        if (!holdBatteryUi)
        {
            IsBatteryInitialized = true;
            _appliedBatteryModeIndex = targetBatteryMode;
            BatteryModeIndex = targetBatteryMode;
            StartThreshold = sys.BatteryCharge.StartThreshold;
            StopThreshold = sys.BatteryCharge.StopThreshold;
        }
        BatteryPercent = sys.BatteryPercent;
        BatteryPercentText = string.Create(CultureInfo.CurrentCulture, $"{sys.BatteryPercent}%");

        BatteryTelemetry tel = sys.BatteryTelemetry;
        string acState = tel.IsCharging ? _loc["BatStateCharging"] : _loc["BatStatePluggedIn"];
        PowerSourceText = !tel.PowerOnline
            ? _loc["BatSourceBattery"]
            : LocService.Format("BatSourceAcFmt", acState);
        VoltageText = tel.VoltageMv > 0
            ? string.Create(CultureInfo.CurrentCulture, $"{tel.VoltageMv / 1000.0:0.00} V")
            : "-- V";
        bool isDischarging = tel.IsDischarging || (!tel.PowerOnline && !tel.IsCharging);
        RateLabelText = _loc[isDischarging ? "BatDischargeRate" : "BatChargeRate"];
        int rateMw = tel.IsCharging ? tel.ChargeRateMw : tel.DischargeRateMw;
        ChargeRateText = rateMw > 0
            ? string.Create(CultureInfo.CurrentCulture, $"{rateMw / 1000.0:0.0} W")
            : "-- W";
        ActiveLimitText = sys.BatteryCharge.Mode switch
        {
            BatteryChargeMode.Recommended => _loc["BatLimitRecommended"],
            BatteryChargeMode.Custom => LocService.Format("BatLimitCustomFmt", sys.BatteryCharge.StartThreshold, sys.BatteryCharge.StopThreshold),
            _ => _loc["BatLimitDisabled"],
        };
    }

    private void ApplyInputLockSwitches(SystemControlSnapshot sys)
    {
        _lastCapsSnapshot = sys.CapsLockOn;
        _lastNumSnapshot = sys.NumLockOn;
        _lastScrollSnapshot = sys.ScrollLockOn;

        if (!IsSwitchHeld("Touchpad")) TouchpadEnabled = sys.TouchpadEnabled;
        if (!IsSwitchHeld("WinKey")) WinKeyLocked = sys.WinKeyLocked;
        if (!IsSwitchHeld("SwapWinFn")) SwapWinFn = sys.SwapWinFn;
        SwapWinFnSupported = sys.SwapWinFnSupported;
        if (!IsSwitchHeld("FnLock")) FnLocked = sys.FnLocked;
        if (!IsSwitchHeld("Caps")) CapsLockOn = sys.CapsLockOn;
        if (!IsSwitchHeld("Num")) NumLockOn = sys.NumLockOn;
        if (!IsSwitchHeld("Scroll")) ScrollLockOn = sys.ScrollLockOn;
    }

    private void ApplyDisplayAndPowerSnapshot(SystemControlSnapshot sys)
    {
        GpuMuxSupported = sys.GpuMuxSupported;
        GpuMuxDiscreteOnly = sys.GpuMuxDiscreteOnly;
        GpuMuxBadgeText = sys.GpuMuxSupported ? _loc["ToolsGpuMuxReady"] : _loc["CommonNotSupported"];

        SyncRefreshRates(sys.AvailableRefreshRates, sys.CurrentRefreshRate);
        RefreshRateSupported = sys.AvailableRefreshRates.Length > 1;
        CurrentRefreshRateText = LocService.Format("ToolsRefreshCurrentFmt", sys.CurrentRefreshRate);

        CpuPowerSupported = sys.CpuPowerSupported;
        CpuPowerOffset = sys.CpuPowerOffset;
        CpuModel = sys.CpuModel;
        UpdateCpuBadge(sys.CpuPowerSupported, sys.CpuPowerOffset);

        NvidiaPresent = sys.NvidiaPresent;
        GpuTgpOffset = sys.GpuTgpOffset;
        GpuModel = sys.GpuModel;
        UpdateGpuBadge(sys.GpuTgpOffset);

        CpuOcSupported = sys.CpuOcSupported;
        CpuOcEnabled = sys.CpuOcEnabled;
        GpuOcAllModesSupported = sys.GpuOcAllModesSupported;
        GpuOcAllModesEnabled = sys.GpuOcAllModesEnabled;
        XmpSupported = sys.XmpSupported;
        XmpEnabled = sys.XmpEnabled;
    }

    private void ApplyDeviceSwitches(SystemControlSnapshot sys)
    {
        if (!IsSwitchHeld("Camera")) CameraEnabled = sys.CameraEnabled;
        if (!IsSwitchHeld("Mic")) MicEnabled = sys.MicrophoneEnabled;
        if (!IsSwitchHeld("Airplane")) AirplaneModeEnabled = sys.AirplaneModeEnabled;
        WakeOnLanSupported = sys.WakeOnLanSupported;
        if (!IsSwitchHeld("Wol")) WakeOnLanEnabled = sys.WakeOnLanEnabled;
        EthernetLedSupported = sys.EthernetLedSupported;
        if (!IsSwitchHeld("EthLed")) EthernetLedEnabled = sys.EthernetLedEnabled;
        UsbResetSupported = sys.UsbResetSupported;
    }

    public void SelectBatteryMode(int value)
    {
        if (!IsBatteryInitialized || _loading || value < 0 || value == _appliedBatteryModeIndex)
        {
            return;
        }

        _appliedBatteryModeIndex = value;
        BatteryModeIndex = value;
        if (value == 2)
        {
            _editingCustomBattery = true;
            _batteryEditHoldUntilTicks = Environment.TickCount64 + 30000;
            return;
        }

        _editingCustomBattery = false;
        _batteryEditHoldUntilTicks = Environment.TickCount64 + 1800;
        BatteryChargeMode mode = value == 0 ? BatteryChargeMode.Maximum : BatteryChargeMode.Recommended;
        int start = value == 0 ? 95 : 70;
        int stop = value == 0 ? 100 : 80;
        ActiveLimitText = mode == BatteryChargeMode.Recommended
            ? _loc["BatLimitRecommended"]
            : _loc["BatLimitDisabled"];

        if (_hardware.IsSimulated)
        {
            _hardware.SetBatteryChargeMode(mode, start, stop);
            Attach();
        }
        else
        {
            _ = Task.Run(() =>
            {
                _hardware.SetBatteryChargeMode(mode, start, stop);
                _dispatcher.TryEnqueue(() => { if (_pollAttached) RefreshState(); });
            });
        }
    }

    partial void OnStartThresholdChanged(double value)
    {
        if (!_loading)
        {
            _editingCustomBattery = true;
            _batteryEditHoldUntilTicks = Environment.TickCount64 + 30000;
        }
    }

    partial void OnStopThresholdChanged(double value)
    {
        if (!_loading)
        {
            _editingCustomBattery = true;
            _batteryEditHoldUntilTicks = Environment.TickCount64 + 30000;
        }
    }

    [RelayCommand]
    private void ApplyCustomBattery()
    {
        if (!double.IsFinite(StartThreshold) || !double.IsFinite(StopThreshold))
        {
            return;
        }

        int start = Math.Clamp((int)Math.Round(StartThreshold), 40, 98);
        int stop = Math.Clamp((int)Math.Round(StopThreshold), Math.Max(50, start + 1), 100);
        if (start >= stop)
        {
            return;
        }

        _loading = true;
        StartThreshold = start;
        StopThreshold = stop;
        _loading = false;

        _editingCustomBattery = false;
        _batteryEditHoldUntilTicks = Environment.TickCount64 + 1800;
        ActiveLimitText = LocService.Format("BatLimitCustomFmt", start, stop);

        if (_hardware.IsSimulated)
        {
            if (!_hardware.SetBatteryChargeMode(BatteryChargeMode.Custom, start, stop))
            {
                _editingCustomBattery = true;
            }
            Attach();
        }
        else
        {
            _ = Task.Run(() =>
            {
                bool ok = _hardware.SetBatteryChargeMode(BatteryChargeMode.Custom, start, stop);
                _dispatcher.TryEnqueue(() =>
                {
                    if (!ok)
                    {
                        _editingCustomBattery = true;
                    }
                    if (_pollAttached) RefreshState();
                });
            });
        }
    }

    partial void OnTouchpadEnabledChanged(bool value)
    {
        if (_loading) return;
        HoldSwitchPoll("Touchpad", 800);
        if (_hardware.IsSimulated) _hardware.SetTouchpadEnabled(value);
        else _ = Task.Run(() => _hardware.SetTouchpadEnabled(value));
    }

    partial void OnWinKeyLockedChanged(bool value)
    {
        if (_loading) return;
        HoldSwitchPoll("WinKey");
        if (_hardware.IsSimulated) _hardware.SetWinKeyLock(value);
        else _ = Task.Run(() => _hardware.SetWinKeyLock(value));
    }

    partial void OnSwapWinFnChanged(bool value)
    {
        if (_loading || !SwapWinFnSupported) return;
        HoldSwitchPoll("SwapWinFn");
        if (_hardware.IsSimulated) _hardware.SetSwapWinFn(value);
        else _ = Task.Run(() => _hardware.SetSwapWinFn(value));
    }

    partial void OnFnLockedChanged(bool value)
    {
        if (_loading) return;
        HoldSwitchPoll("FnLock");
        if (_hardware.IsSimulated) _hardware.SetFnLock(value);
        else _ = Task.Run(() => _hardware.SetFnLock(value));
    }

    partial void OnCapsLockOnChanged(bool value)
    {
        if (!_loading && value != _lastCapsSnapshot)
        {
            _lastCapsSnapshot = value;
            HoldSwitchPoll("Caps", 800);
            if (_hardware.IsSimulated) _hardware.ToggleCapsLock();
            else _ = Task.Run(() => _hardware.ToggleCapsLock());
        }
    }

    partial void OnNumLockOnChanged(bool value)
    {
        if (!_loading && value != _lastNumSnapshot)
        {
            _lastNumSnapshot = value;
            HoldSwitchPoll("Num", 800);
            if (_hardware.IsSimulated) _hardware.ToggleNumLock();
            else _ = Task.Run(() => _hardware.ToggleNumLock());
        }
    }

    partial void OnScrollLockOnChanged(bool value)
    {
        if (!_loading && value != _lastScrollSnapshot)
        {
            _lastScrollSnapshot = value;
            HoldSwitchPoll("Scroll", 800);
            if (_hardware.IsSimulated) _hardware.ToggleScrollLock();
            else _ = Task.Run(() => _hardware.ToggleScrollLock());
        }
    }

    partial void OnCameraEnabledChanged(bool value)
    {
        if (_loading) return;
        HoldSwitchPoll("Camera", 1200);
        if (_hardware.IsSimulated) _hardware.SetCameraEnabled(value);
        else _ = Task.Run(() => _hardware.SetCameraEnabled(value));
    }

    partial void OnMicEnabledChanged(bool value)
    {
        if (_loading) return;
        HoldSwitchPoll("Mic", 2000);
        if (_hardware.IsSimulated) _hardware.SetMicrophoneEnabled(value);
        else _ = Task.Run(() => _hardware.SetMicrophoneEnabled(value));
    }

    partial void OnAirplaneModeEnabledChanged(bool value)
    {
        if (_loading) return;
        HoldSwitchPoll("Airplane", 2500);
        if (_hardware.IsSimulated) _hardware.SetAirplaneMode(value);
        else _ = Task.Run(() => _hardware.SetAirplaneMode(value));
    }

    partial void OnWakeOnLanEnabledChanged(bool value)
    {
        if (!_loading && WakeOnLanSupported)
        {
            HoldSwitchPoll("Wol");
            if (_hardware.IsSimulated) _hardware.SetWakeOnLan(value);
            else _ = Task.Run(() => _hardware.SetWakeOnLan(value));
        }
    }

    partial void OnEthernetLedEnabledChanged(bool value)
    {
        if (!_loading && EthernetLedSupported)
        {
            HoldSwitchPoll("EthLed");
            if (_hardware.IsSimulated) _hardware.SetEthernetLed(value);
            else _ = Task.Run(() => _hardware.SetEthernetLed(value));
        }
    }

    partial void OnSelectedRefreshRateIndexChanged(int value)
    {
        if (_loading || value < 0 || value >= AvailableRefreshRates.Count)
        {
            return;
        }

        int hz = AvailableRefreshRates[value];
        if (hz == _appliedRefreshRateHz)
        {
            return;
        }

        _appliedRefreshRateHz = hz;
        CurrentRefreshRateText = LocService.Format("ToolsRefreshCurrentFmt", hz);
        if (_hardware.IsSimulated) _hardware.SetRefreshRate(hz);
        else _ = Task.Run(() => _hardware.SetRefreshRate(hz));
    }

    private void SyncRefreshRates(int[] rates, int currentHz)
    {
        if (!AvailableRefreshRates.SequenceEqual(rates))
        {
            SelectedRefreshRateIndex = -1;
            AvailableRefreshRates.Clear();
            foreach (int hz in rates)
            {
                AvailableRefreshRates.Add(hz);
            }
        }

        _appliedRefreshRateHz = currentHz;
        SelectedRefreshRateIndex = Array.IndexOf(rates, currentHz);
    }

    partial void OnCpuPowerOffsetChanged(double value)
    {
        if (_loading || !CpuPowerSupported)
        {
            return;
        }

        int watts = Math.Clamp((int)Math.Round(value), 0, 25);
        UpdateCpuBadge(true, watts);
        if (_hardware.IsSimulated) _hardware.SetCpuPowerOffset(watts);
        else _ = Task.Run(() => _hardware.SetCpuPowerOffset(watts));
    }

    partial void OnGpuTgpOffsetChanged(double value)
    {
        if (_loading || !NvidiaPresent)
        {
            return;
        }

        int watts = Math.Clamp((int)Math.Round(value), 0, 25);
        UpdateGpuBadge(watts);
        if (_hardware.IsSimulated) _hardware.SetGpuTgpOffset(watts);
        else _ = Task.Run(() => _hardware.SetGpuTgpOffset(watts));
    }

    partial void OnGpuMuxDiscreteOnlyChanged(bool value)
    {
        if (_loading || !GpuMuxSupported)
        {
            return;
        }

        _ = SwitchGpuMuxAsync(value);
    }

    private async Task SwitchGpuMuxAsync(bool discreteOnly)
    {
        bool? confirm = ConfirmGpuMuxRestartAsync is null ? false : await ConfirmGpuMuxRestartAsync(discreteOnly);
        if (confirm is null)
        {
            _loading = true;
            GpuMuxDiscreteOnly = !discreteOnly;
            _loading = false;
            return;
        }

        _hardware.SetGpuMuxMode(discreteOnly);
        ActionFeedbackText = _loc[discreteOnly ? "ToolsGpuMuxSwitchedDgpu" : "ToolsGpuMuxSwitchedHybrid"];
        ShowActionFeedback = true;
        if (confirm == true)
        {
            _hardware.RestartComputer();
        }
    }

    [RelayCommand]
    private void ResetKeyboardLocks()
    {
        _hardware.ResetKeyboardPreferences();
        ActionFeedbackText = _loc["ToolsKeyboardResetDone"];
        ShowActionFeedback = true;
        Attach();
    }

    [RelayCommand]
    private void ResetUsbHub()
    {
        if (!UsbResetSupported)
        {
            return;
        }

        _hardware.ResetUsbHub();
        ActionFeedbackText = _loc["ToolsUsbResetDone"];
        ShowActionFeedback = true;
    }

    private void UpdateCpuBadge(bool supported, int watts)
    {
        if (!supported)
        {
            CpuPowerBadgeText = _loc["ToolsCpuOcLocked"];
            return;
        }

        CpuPowerBadgeText = watts == 0
            ? _loc["ToolsCpuStockBadge"]
            : LocService.Format("ToolsPowerBoostMaxFmt", watts);
    }

    private void UpdateGpuBadge(int watts)
    {
        GpuTgpBadgeText = watts == 0
            ? _loc["ToolsGpuStockBadge"]
            : LocService.Format("ToolsPowerBoostMaxFmt", watts);
    }
}
