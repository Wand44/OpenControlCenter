using System.Collections.ObjectModel;
using System.Globalization;
using OpenControlCenter.App.Helpers;
using OpenControlCenter.App.Services;
using OpenControlCenter.Controls;
using OpenControlCenter.Services;
using OpenControlCenter.Utility;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Windows.UI;

namespace OpenControlCenter.App.ViewModels;

public sealed record KeyboardEffectItem(
    KeyboardEffect Effect,
    string Name,
    string TypeBadge,
    bool IsSoftware,
    bool IsIteHardware)
{
    public string FullLabel => $"{Name} {TypeBadge}";
}

/// <summary>Backlight brightness, static 1/3-zone/per-key colors, Hardware &amp; Software animations, chassis LEDs, and sleep timer.</summary>
public sealed partial class LightingViewModel : ObservableObject, IDisposable
{

    [ObservableProperty] public partial bool HideUnsupportedOptions { get; set; } = OpenControlCenter.Services.AppPreferencesStore.GetHideUnsupportedOptions();
    private void SyncHideUnsupportedOptions() => HideUnsupportedOptions = OpenControlCenter.Services.AppPreferencesStore.GetHideUnsupportedOptions();
    private void HandleHideUnsupportedOptionsChanged() => _dispatcher.TryEnqueue(() => { if (!_disposed) SyncHideUnsupportedOptions(); });
    private static readonly Dictionary<string, string> KeyboardTypeKeyMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Single-Color White (5-Level)"] = "KbTypeWhite5",
        ["Single-Color White (2-Level)"] = "KbTypeWhite2",
        ["Single-Line RGB (1-Zone)"] = "KbTypeSingleRgb",
        ["Multi-Line RGB (ITE Per-Key)"] = "KbTypeMultiItePerKey",
        ["Multi-Line RGB (Per-Key)"] = "KbTypeMultiPerKey",
        ["Multi-Line RGB (3-Zone)"] = "KbTypeMulti3Zone",
    };

    private readonly IClevoHardwareService _hardware;
    private readonly LocService _loc;
    private readonly DispatcherQueue _dispatcher;
    private readonly AsyncRefreshCoordinator<bool, KeyboardSnapshot> _refresher;
    private readonly Action _onBacklightChanged;
    private readonly Action<bool> _onPowerLineChanged;
    private readonly Action _onLocChanged;
    private bool _loading;
    private bool _disposed;
    private bool _attached;
    private bool _initializedTab;
    private int _appliedBrightnessIndex = -1;
    private int _appliedAnimationSpeedIndex = -1;
    private int _appliedEffectId = int.MinValue;
    private byte _appliedEffectUniqId;
    private uint _appliedEffectCommandCode;
    private Color _appliedHardwareColor;

    public bool IsSyncingUi => _loading;
    public bool IsSnapshotLoaded { get; private set; }

    public LightingViewModel(IClevoHardwareService hardware, LocService loc, DispatcherQueue dispatcher)
    {
        AppPreferencesStore.HideUnsupportedOptionsChanged += HandleHideUnsupportedOptionsChanged;
        _hardware = hardware;
        _loc = loc;
        _dispatcher = dispatcher;
        _refresher = new AsyncRefreshCoordinator<bool, KeyboardSnapshot>(
            _dispatcher,
            "LightingViewModel.RequestRefresh",
            isActive: () => _attached && !_disposed,
            mergeState: static (a, b) => a || b,
            fetch: _ => _hardware.GetKeyboardSnapshot(),
            apply: (_, snap) => ApplySnapshot(snap),
            isSimulated: () => _hardware.IsSimulated);

        _onBacklightChanged = () => _dispatcher.TryEnqueue(() => { if (_attached) RequestRefresh(); });
        _onPowerLineChanged = _ => _dispatcher.TryEnqueue(() => { if (_attached) RequestRefresh(); });
        _onLocChanged = () => _dispatcher.TryEnqueue(() => { if (_attached) RequestRefresh(); });

        _hardware.BacklightChanged += _onBacklightChanged;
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
        _hardware.BacklightChanged -= _onBacklightChanged;
        _hardware.PowerLineChanged -= _onPowerLineChanged;
        _loc.Changed -= _onLocChanged;
    }

    public ObservableCollection<KeyboardEffectItem> Effects { get; } = new();
    public ObservableCollection<string> LayoutOptions { get; } = new();

    [ObservableProperty] public partial KeyboardSnapshot? PreviewSnapshot { get; set; }
    [ObservableProperty] public partial int PreviewRevision { get; set; }
    [ObservableProperty] public partial int SelectedLayoutIndex { get; set; }
    [ObservableProperty] public partial string ResolvedLayoutKey { get; set; } = "clevo_15_nh";
    [ObservableProperty] public partial string KeyboardTypeName { get; set; } = "";
    [ObservableProperty] public partial bool SupportsBacklight { get; set; } = true;
    [ObservableProperty] public partial bool SupportsRgb { get; set; } = true;
    [ObservableProperty] public partial bool SupportsHardwareEffects { get; set; } = true;
    [ObservableProperty] public partial bool SupportsMultiZone { get; set; }
    [ObservableProperty] public partial bool SupportsIteDirectHid { get; set; }
    [ObservableProperty] public partial bool IsMonochrome { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsColorSelectionEnabled), nameof(ColorDisabledMessage), nameof(HasColorDisabledMessage))]
    public partial bool LightOn { get; set; } = true;

    [ObservableProperty] public partial int BrightnessIndex { get; set; } = 4;
    [ObservableProperty] public partial bool Brightness5Steps { get; set; } = true;

    /// <summary>0 = Static Colors, 1 = Effects.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStaticTab), nameof(IsEffectsTab))]
    public partial int LightingTabIndex { get; set; }

    /// <summary>0 = All Zones, 1 = Left, 2 = Center, 3 = Right.</summary>
    [ObservableProperty] public partial int SelectedZoneIndex { get; set; }

    [ObservableProperty] public partial Color PickerColor { get; set; } = Color.FromArgb(255, 0, 120, 215);
    [ObservableProperty] public partial Color AllZoneColor { get; set; } = Color.FromArgb(255, 0, 120, 215);
    [ObservableProperty] public partial Color LeftZoneColor { get; set; } = Color.FromArgb(255, 0, 120, 215);
    [ObservableProperty] public partial Color CenterZoneColor { get; set; } = Color.FromArgb(255, 0, 120, 215);
    [ObservableProperty] public partial Color RightZoneColor { get; set; } = Color.FromArgb(255, 0, 120, 215);
    [ObservableProperty] public partial string HexColorText { get; set; } = "#0078D7";
    [ObservableProperty] public partial double RedValue { get; set; }
    [ObservableProperty] public partial double GreenValue { get; set; } = 120;
    [ObservableProperty] public partial double BlueValue { get; set; } = 215;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsColorSelectionEnabled), nameof(ColorDisabledMessage), nameof(HasColorDisabledMessage))]
    public partial bool AnimationActive { get; set; }

    [ObservableProperty] public partial bool SoftwareEffectsAllowed { get; set; }
    [ObservableProperty] public partial bool IsRunningOnBattery { get; set; }
    [ObservableProperty] public partial string SoftwareAnimationsSubtitle { get; set; } = "";
    [ObservableProperty] public partial KeyboardEffectItem? SelectedEffect { get; set; }
    [ObservableProperty] public partial int AnimationSpeedIndex { get; set; } = 1;
    [ObservableProperty] public partial bool HasEffects { get; set; }
    [ObservableProperty] public partial string EmptyEffectsHint { get; set; } = "";

    [ObservableProperty] public partial bool LightBarSupported { get; set; }
    [ObservableProperty] public partial bool LightBarEnabled { get; set; }
    [ObservableProperty] public partial bool LogoLedSupported { get; set; }
    [ObservableProperty] public partial bool LogoLedEnabled { get; set; }
    [ObservableProperty] public partial bool TouchpadLedSupported { get; set; }
    [ObservableProperty] public partial bool TouchpadLedEnabled { get; set; }
    [ObservableProperty] public partial bool BootEffectSupported { get; set; }
    [ObservableProperty] public partial bool BootEffectEnabled { get; set; }
    [ObservableProperty] public partial bool SleepTimerSupported { get; set; } = true;
    [ObservableProperty] public partial double SleepHours { get; set; }
    [ObservableProperty] public partial double SleepMinutes { get; set; }
    [ObservableProperty] public partial double SleepSeconds { get; set; } = 30;
    [ObservableProperty] public partial string SleepTimerSummary { get; set; } = "00:00:30";

    public bool IsStaticTab => LightingTabIndex == 0;
    public bool IsEffectsTab => LightingTabIndex == 1;

    public bool IsColorSelectionEnabled =>
        LightOn && !IsMonochrome && !(AnimationActive && IsColorCyclingEffect(SelectedEffect?.Effect));

    public bool HasColorDisabledMessage => !string.IsNullOrEmpty(ColorDisabledMessage);

    public string ColorDisabledMessage
    {
        get
        {
            if (IsMonochrome)
            {
                return _loc["KbColorDisabledMono"];
            }
            if (!LightOn)
            {
                return _loc["KbColorDisabledOff"];
            }
            if (AnimationActive && SelectedEffect is { } eff && IsColorCyclingEffect(eff.Effect))
            {
                return LocService.Format("KbColorDisabledEffectFmt", eff.Name);
            }
            return "";
        }
    }

    public string ZoneModeTitle
    {
        get
        {
            if (!SupportsRgb)
            {
                return _loc["KbColorModeMono"];
            }

            return SupportsMultiZone ? _loc["KbColorModeRgb"] : _loc["KbColorModeSingleLine"];
        }
    }

    public void Attach()
    {
        _attached = true;
        RequestRefresh();
    }

    public void Detach()
    {
        _attached = false;
    }

    private void RequestRefresh()
    {
        if (!_disposed)
        {
            _refresher.Request(false);
        }
    }

    private void ApplySnapshot(KeyboardSnapshot snap)
    {
        _loading = true;
        try
        {
            PreviewSnapshot = snap;

            SupportsBacklight = snap.Capabilities.SupportsBacklight;
            SupportsRgb = snap.Capabilities.SupportsRgb;
            SupportsHardwareEffects = snap.Capabilities.SupportsHardwareEffects;
            SupportsMultiZone = snap.Capabilities.SupportsMultiZone;
            SupportsIteDirectHid = snap.Capabilities.SupportsIteDirectHid;
            IsMonochrome = !snap.Capabilities.SupportsRgb;
            KeyboardTypeName = LocalizeKeyboardType(snap.Capabilities.KeyboardTypeName);
            LightOn = snap.LightOn;
            int brightnessIdx = Math.Clamp(snap.BrightnessStep, 0, Math.Max(1, snap.Capabilities.MaxBrightnessLevels));
            _appliedBrightnessIndex = brightnessIdx;
            BrightnessIndex = brightnessIdx;
            Brightness5Steps = snap.Capabilities.MaxBrightnessLevels >= 4;

            AllZoneColor = TemperatureScale.ToUiColor(snap.Zones.All);
            LeftZoneColor = TemperatureScale.ToUiColor(snap.Zones.Left);
            CenterZoneColor = TemperatureScale.ToUiColor(snap.Zones.Center);
            RightZoneColor = TemperatureScale.ToUiColor(snap.Zones.Right);

            ClevoRgbColor targetRgb = SelectedZoneIndex switch
            {
                1 => snap.Zones.Left,
                2 => snap.Zones.Center,
                3 => snap.Zones.Right,
                _ => snap.Zones.All,
            };
            Color activeUiColor = TemperatureScale.ToUiColor(targetRgb);
            _appliedHardwareColor = activeUiColor;
            SyncColorFields(activeUiColor);

            AnimationActive = snap.AnimationActive;
            SoftwareEffectsAllowed = snap.SoftwareEffectsAllowed;
            IsRunningOnBattery = snap.IsRunningOnBattery;
            SoftwareAnimationsSubtitle = snap.IsRunningOnBattery
                ? _loc["KbSoftwareAnimationsBatterySubtitle"]
                : _loc["KbSoftwareAnimationsSubtitle"];
            int speedIdx = Math.Clamp(snap.AnimationSpeed - 1, 0, 2);
            _appliedAnimationSpeedIndex = speedIdx;
            AnimationSpeedIndex = speedIdx;

            if (EffectsDiffer(snap.AvailableEffects))
            {
                Effects.Clear();
                foreach (KeyboardEffect eff in snap.AvailableEffects)
                {
                    Effects.Add(new KeyboardEffectItem(
                        eff,
                        eff.LocalizedName,
                        eff.TypeLabel,
                        eff.IsSoftware,
                        eff.IsIteHardwareEffect));
                }
            }
            HasEffects = Effects.Count > 0;
            string noEffectsText = snap.IsRunningOnBattery ? _loc["KbNoEffectsBattery"] : _loc["KbNoEffectsTurnOn"];
            EmptyEffectsHint = HasEffects ? "" : noEffectsText;

            KeyboardEffect? active = snap.ActiveEffect;
            KeyboardEffectItem? matchedEffect = active is not null
                ? Effects.FirstOrDefault(item =>
                    item.Effect.Id == active.Id &&
                    item.Effect.UniqId == active.UniqId &&
                    item.Effect.HardwareCommandCode == active.HardwareCommandCode)
                : Effects.FirstOrDefault();
            if (matchedEffect is not null)
            {
                _appliedEffectId = matchedEffect.Effect.Id;
                _appliedEffectUniqId = matchedEffect.Effect.UniqId;
                _appliedEffectCommandCode = matchedEffect.Effect.HardwareCommandCode;
            }
            else
            {
                _appliedEffectId = int.MinValue;
                _appliedEffectUniqId = 0;
                _appliedEffectCommandCode = 0;
            }
            SelectedEffect = matchedEffect;

            if (!_initializedTab)
            {
                _initializedTab = true;
                if (snap.AnimationActive && LightingTabIndex == 0 && active is not null)
                {
                    LightingTabIndex = 1;
                }
            }

            LightBarSupported = snap.LightBarSupported;
            LightBarEnabled = snap.LightBarEnabled;
            LogoLedSupported = snap.LogoLedSupported;
            LogoLedEnabled = snap.LogoLedEnabled;
            TouchpadLedSupported = snap.TouchpadLedSupported;
            TouchpadLedEnabled = snap.TouchpadLedEnabled;
            BootEffectSupported = snap.Capabilities.SupportsBootEffectOverride;
            BootEffectEnabled = snap.BootEffectOverride;
            SleepTimerSupported = snap.SleepTimerSupported;

            TimeSpan sleep = TimeSpan.FromSeconds(Math.Max(0, snap.SleepTimeoutSeconds));
            SleepHours = (int)sleep.TotalHours;
            SleepMinutes = sleep.Minutes;
            SleepSeconds = sleep.Seconds;
            UpdateSleepSummary();

            OnPropertyChanged(nameof(ZoneModeTitle));
            OnPropertyChanged(nameof(IsColorSelectionEnabled));
            OnPropertyChanged(nameof(ColorDisabledMessage));
            OnPropertyChanged(nameof(HasColorDisabledMessage));

            SyncLayoutOptions();
            int savedLayout = KeyboardLayoutCatalog.ClampOptionIndex(AppPreferencesStore.GetKeyboardLayoutPreset());
            SelectedLayoutIndex = savedLayout;
            ResolvedLayoutKey = KeyboardLayoutCatalog.GetAssetKey((KeyboardLayoutId)savedLayout);

            PreviewRevision++;
            IsSnapshotLoaded = true;
        }
        finally
        {
            _loading = false;
        }
    }

    partial void OnSelectedLayoutIndexChanged(int value)
    {
        if (_loading || value < 0)
        {
            return;
        }

        int clamped = KeyboardLayoutCatalog.ClampOptionIndex(value);
        AppPreferencesStore.SetKeyboardLayoutPreset(clamped);
        ResolvedLayoutKey = KeyboardLayoutCatalog.GetAssetKey((KeyboardLayoutId)clamped);
        PreviewRevision++;
    }

    partial void OnLightOnChanged(bool value)
    {
        if (!_loading)
        {
            if (_hardware.IsSimulated)
            {
                _hardware.SetBacklightOn(value);
                Attach();
            }
            else
            {
                _ = Task.Run(() =>
                {
                    _hardware.SetBacklightOn(value);
                    _dispatcher.TryEnqueue(() => { if (_attached) RequestRefresh(); });
                });
            }
        }
    }

    public void SelectBrightnessStep(int value)
    {
        if (!IsSnapshotLoaded || _loading || value < 0 || value == _appliedBrightnessIndex)
        {
            return;
        }

        _appliedBrightnessIndex = value;
        BrightnessIndex = value;
        if (_hardware.IsSimulated)
        {
            _hardware.SetBrightnessStep(value);
            Attach();
        }
        else
        {
            _ = Task.Run(() =>
            {
                _hardware.SetBrightnessStep(value);
                _dispatcher.TryEnqueue(() => { if (_attached) RequestRefresh(); });
            });
        }
    }

    partial void OnSelectedZoneIndexChanged(int value)
    {
        if (_loading || PreviewSnapshot is null || value < 0)
        {
            return;
        }

        ClevoRgbColor c = value switch
        {
            1 => PreviewSnapshot.Zones.Left,
            2 => PreviewSnapshot.Zones.Center,
            3 => PreviewSnapshot.Zones.Right,
            _ => PreviewSnapshot.Zones.All,
        };
        _loading = true;
        Color uiColor = TemperatureScale.ToUiColor(c);
        _appliedHardwareColor = uiColor;
        SyncColorFields(uiColor);
        _loading = false;
    }

    public void CommitPickerColor(Color value)
    {
        if (!IsSnapshotLoaded || _loading)
        {
            return;
        }

        Color opaque = Color.FromArgb(255, value.R, value.G, value.B);
        _loading = true;
        SyncColorFields(opaque);
        _loading = false;
        ApplyCurrentColorToHardware(opaque);
    }

    public void CommitRgbSliders(double r, double g, double b)
    {
        if (!IsSnapshotLoaded || _loading)
        {
            return;
        }

        Color c = Color.FromArgb(
            255,
            (byte)Math.Clamp((int)Math.Round(r), 0, 255),
            (byte)Math.Clamp((int)Math.Round(g), 0, 255),
            (byte)Math.Clamp((int)Math.Round(b), 0, 255));
        _loading = true;
        SyncColorFields(c);
        _loading = false;
        ApplyCurrentColorToHardware(c);
    }

    public void CommitHexInput(string? rawHex)
    {
        if (!TryParseHexColor(rawHex, out Color parsed))
        {
            _loading = true;
            HexColorText = FormatHex(PickerColor);
            _loading = false;
            return;
        }

        _loading = true;
        SyncColorFields(parsed);
        _loading = false;
        ApplyCurrentColorToHardware(parsed);
    }

    [RelayCommand]
    private void SelectPresetColor(string hex)
    {
        if (!TryParseHexColor(hex, out Color parsed))
        {
            return;
        }

        _loading = true;
        SyncColorFields(parsed);
        _loading = false;
        ApplyCurrentColorToHardware(parsed);
    }

    partial void OnAnimationActiveChanged(bool value)
    {
        if (!_loading)
        {
            if (_hardware.IsSimulated)
            {
                _hardware.SetAnimationActive(value);
                Attach();
            }
            else
            {
                _ = Task.Run(() =>
                {
                    _hardware.SetAnimationActive(value);
                    _dispatcher.TryEnqueue(() => { if (_attached) RequestRefresh(); });
                });
            }
        }
    }

    partial void OnSoftwareEffectsAllowedChanged(bool value)
    {
        if (!_loading && !IsRunningOnBattery)
        {
            if (_hardware.IsSimulated)
            {
                _hardware.SetSoftwareEffectsAllowed(value);
                Attach();
            }
            else
            {
                _ = Task.Run(() =>
                {
                    _hardware.SetSoftwareEffectsAllowed(value);
                    _dispatcher.TryEnqueue(() => { if (_attached) RequestRefresh(); });
                });
            }
        }
    }

    public void SelectEffectItem(KeyboardEffectItem? value)
    {
        if (!IsSnapshotLoaded || _loading || value is null)
        {
            return;
        }

        if (value.Effect.Id == _appliedEffectId &&
            value.Effect.UniqId == _appliedEffectUniqId &&
            value.Effect.HardwareCommandCode == _appliedEffectCommandCode)
        {
            return;
        }

        _appliedEffectId = value.Effect.Id;
        _appliedEffectUniqId = value.Effect.UniqId;
        _appliedEffectCommandCode = value.Effect.HardwareCommandCode;
        SelectedEffect = value;
        if (_hardware.IsSimulated)
        {
            _hardware.SelectEffect(value.Effect);
            Attach();
        }
        else
        {
            KeyboardEffect eff = value.Effect;
            _ = Task.Run(() => _hardware.SelectEffect(eff));
        }
    }

    public void SelectAnimationSpeed(int value)
    {
        if (!IsSnapshotLoaded || _loading || value < 0 || value == _appliedAnimationSpeedIndex)
        {
            return;
        }

        _appliedAnimationSpeedIndex = value;
        AnimationSpeedIndex = value;
        int speed = value + 1;
        if (_hardware.IsSimulated)
        {
            _hardware.SetAnimationSpeed(speed);
            Attach();
        }
        else
        {
            _ = Task.Run(() =>
            {
                _hardware.SetAnimationSpeed(speed);
                _dispatcher.TryEnqueue(() => { if (_attached) RequestRefresh(); });
            });
        }
    }

    partial void OnBootEffectEnabledChanged(bool value)
    {
        if (!_loading && BootEffectSupported)
        {
            if (_hardware.IsSimulated) _hardware.SetBootEffectOverride(value);
            else _ = Task.Run(() => _hardware.SetBootEffectOverride(value));
        }
    }

    partial void OnLightBarEnabledChanged(bool value)
    {
        if (!_loading && LightBarSupported)
        {
            Color c = PickerColor;
            if (_hardware.IsSimulated) _hardware.SetLightBar(value, c.R, c.G, c.B, 100);
            else _ = Task.Run(() => _hardware.SetLightBar(value, c.R, c.G, c.B, 100));
        }
    }

    partial void OnLogoLedEnabledChanged(bool value)
    {
        if (!_loading && LogoLedSupported)
        {
            Color c = PickerColor;
            if (_hardware.IsSimulated) _hardware.SetLogoLed(value, c.R, c.G, c.B);
            else _ = Task.Run(() => _hardware.SetLogoLed(value, c.R, c.G, c.B));
        }
    }

    partial void OnTouchpadLedEnabledChanged(bool value)
    {
        if (!_loading && TouchpadLedSupported)
        {
            Color c = PickerColor;
            if (_hardware.IsSimulated) _hardware.SetTouchpadLed(value, c.R, c.G, c.B);
            else _ = Task.Run(() => _hardware.SetTouchpadLed(value, c.R, c.G, c.B));
        }
    }

    [RelayCommand]
    private void ApplySleepTimeout()
    {
        int h = Math.Clamp((int)Math.Round(SleepHours), 0, 99);
        int m = Math.Clamp((int)Math.Round(SleepMinutes), 0, 59);
        int s = Math.Clamp((int)Math.Round(SleepSeconds), 0, 59);
        int totalSeconds = h * 3600 + m * 60 + s;
        UpdateSleepSummary();
        if (_hardware.IsSimulated) _hardware.SetSleepTimeout(totalSeconds);
        else _ = Task.Run(() => _hardware.SetSleepTimeout(totalSeconds));
    }

    private void ApplyCurrentColorToHardware(Color color)
    {
        if (!SupportsRgb || color == _appliedHardwareColor)
        {
            return;
        }

        _appliedHardwareColor = color;
        int zoneIndex = SupportsMultiZone ? SelectedZoneIndex - 1 : -1;
        if (_hardware.IsSimulated)
        {
            _hardware.SetStaticColor(color.R, color.G, color.B, zoneIndex, persist: true);
            Attach();
        }
        else
        {
            _ = Task.Run(() =>
            {
                _hardware.SetStaticColor(color.R, color.G, color.B, zoneIndex, persist: true);
                _dispatcher.TryEnqueue(() => { if (_attached) RequestRefresh(); });
            });
        }
    }

    private void SyncColorFields(Color color)
    {
        PickerColor = Color.FromArgb(255, color.R, color.G, color.B);
        RedValue = color.R;
        GreenValue = color.G;
        BlueValue = color.B;
        HexColorText = FormatHex(color);
    }

    private void UpdateSleepSummary()
    {
        int h = Math.Clamp((int)Math.Round(SleepHours), 0, 99);
        int m = Math.Clamp((int)Math.Round(SleepMinutes), 0, 59);
        int s = Math.Clamp((int)Math.Round(SleepSeconds), 0, 59);
        SleepTimerSummary = string.Create(CultureInfo.InvariantCulture, $"{h:00}:{m:00}:{s:00}");
    }

    private static string FormatHex(Color c) => string.Create(CultureInfo.InvariantCulture, $"#{c.R:X2}{c.G:X2}{c.B:X2}");

    private static bool TryParseHexColor(string? text, out Color color)
    {
        color = Colors.Black;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        string clean = text.Trim().TrimStart('#');
        if (clean.Length != 6 || !uint.TryParse(clean, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgb))
        {
            return false;
        }

        color = Color.FromArgb(255, (byte)((rgb >> 16) & 0xFF), (byte)((rgb >> 8) & 0xFF), (byte)(rgb & 0xFF));
        return true;
    }

    private string LocalizeKeyboardType(string? rawName) =>
        rawName is not null && KeyboardTypeKeyMap.TryGetValue(rawName, out string? locKey)
            ? _loc[locKey]
            : rawName ?? string.Empty;

    private static bool IsColorCyclingEffect(KeyboardEffect? eff) =>
        eff is not null && !eff.UsesUserColor;

    private bool EffectsDiffer(KeyboardEffect[] available)
    {
        if (Effects.Count != available.Length)
        {
            return true;
        }

        for (int i = 0; i < available.Length; i++)
        {
            KeyboardEffectItem cur = Effects[i];
            KeyboardEffect next = available[i];
            if (cur.Effect.Id != next.Id ||
                cur.Effect.UniqId != next.UniqId ||
                cur.Effect.HardwareCommandCode != next.HardwareCommandCode ||
                !string.Equals(cur.Name, next.LocalizedName, StringComparison.Ordinal) ||
                !string.Equals(cur.TypeBadge, next.TypeLabel, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private void SyncLayoutOptions()
    {
        IReadOnlyList<KeyboardLayoutOption> catalog = KeyboardLayoutCatalog.Options;
        bool changed = LayoutOptions.Count != catalog.Count;
        if (!changed)
        {
            for (int i = 0; i < catalog.Count; i++)
            {
                if (!string.Equals(LayoutOptions[i], _loc[catalog[i].LocalizationKey], StringComparison.Ordinal))
                {
                    changed = true;
                    break;
                }
            }
        }

        if (!changed)
        {
            return;
        }

        LayoutOptions.Clear();
        foreach (KeyboardLayoutOption option in catalog)
        {
            LayoutOptions.Add(_loc[option.LocalizationKey]);
        }
    }
}
