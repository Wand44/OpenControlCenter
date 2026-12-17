using System.Collections.ObjectModel;
using System.Globalization;
using System.Reflection;
using System.Text;
using OpenControlCenter.App.Services;
using OpenControlCenter.App.Startup;
using OpenControlCenter.Controls;
using OpenControlCenter.Services;
using OpenControlCenter.Utility;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace OpenControlCenter.App.ViewModels;

public sealed record CapabilityDisplayRow(string RawKey, string Name, bool IsSupported, string StatusText);

public sealed record SettingsPeerViewModels(
    ShellViewModel Shell,
    DashboardViewModel Dashboard,
    FansViewModel Fans);

/// <summary>Appearance (theme, temperature units), 17-language selector, startup, OSD, AcpiBridge security, hardware capabilities, reset, and About.</summary>
public sealed partial class SettingsViewModel : ObservableObject, IDisposable
{
    private const string DriverErrorMsgKey = "DlgDriverErrorMsg";

    private readonly IClevoHardwareService _hardware;
    private readonly LocService _loc;
    private readonly AppThemeService _themeService;
    private readonly LaunchOptions _options;
    private readonly ShellViewModel _shellVm;
    private readonly DashboardViewModel _dashboardVm;
    private readonly FansViewModel _fansVm;
    private readonly DispatcherQueue _dispatcher;
    private readonly Action _onLocChanged;
    private bool _loading;
    private bool _disposed;
    private bool _attached;

    public SettingsViewModel(
        IClevoHardwareService hardware,
        LocService loc,
        AppThemeService themeService,
        LaunchOptions options,
        SettingsPeerViewModels peers,
        DispatcherQueue dispatcher)
    {
        _hardware = hardware;
        _loc = loc;
        _themeService = themeService;
        _options = options;
        _shellVm = peers.Shell;
        _dashboardVm = peers.Dashboard;
        _fansVm = peers.Fans;
        _dispatcher = dispatcher;
        _onLocChanged = () => _dispatcher.TryEnqueue(() =>
        {
            if (_disposed)
            {
                return;
            }
            RebuildThemeOptions();
            if (_attached)
            {
                Attach();
            }
        });
        _loc.Changed += _onLocChanged;
        RebuildThemeOptions();
        SelectedThemeIndex = (int)_themeService.Current;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _loc.Changed -= _onLocChanged;
    }

    public IReadOnlyList<LanguageOption> Languages { get; } = LocService.AvailableLanguages;

    public ObservableCollection<string> ThemeOptions { get; } = new();
    public ObservableCollection<CapabilityDisplayRow> Capabilities { get; } = new();

    public string AppVersion { get; } =
        typeof(SettingsViewModel).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    [ObservableProperty] public partial int SelectedThemeIndex { get; set; }
    [ObservableProperty] public partial int SelectedLanguageIndex { get; set; }
    [ObservableProperty] public partial bool UseFahrenheit { get; set; }
    [ObservableProperty] public partial bool ShowOsd { get; set; } = true;
    [ObservableProperty] public partial bool StartWithWindows { get; set; }
    [ObservableProperty] public partial bool HideUnsupportedOptions { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanUninstallDriver))]
    public partial bool DriverWorking { get; set; }

    [ObservableProperty] public partial string DriverStatusBadge { get; set; } = "";
    [ObservableProperty] public partial string DriverDescriptionText { get; set; } = "";
    [ObservableProperty] public partial string? DriverErrorText { get; set; } = "";
    [ObservableProperty] public partial bool HasDriverError { get; set; }
    [ObservableProperty] public partial string DriverActionButtonText { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanUninstallDriver))]
    public partial bool IsDriverBusy { get; set; }

    public bool CanUninstallDriver => DriverWorking && !IsDriverBusy;

    [ObservableProperty] public partial string CpuName { get; set; } = "";
    [ObservableProperty] public partial string GpuName { get; set; } = "";
    [ObservableProperty] public partial string EcVersion { get; set; } = "";
    [ObservableProperty] public partial string CopyButtonLabel { get; set; } = "";
    [ObservableProperty] public partial string StatusBannerText { get; set; } = "";
    [ObservableProperty] public partial InfoBarSeverity StatusBannerSeverity { get; set; } = InfoBarSeverity.Informational;
    [ObservableProperty] public partial bool ShowStatusBanner { get; set; }

    public Func<string, string, Task<bool>>? ConfirmActionAsync { get; set; }
    public Func<string, string, Task<bool>>? ConfirmRestartAsync { get; set; }
    public Func<string, string, Task>? ShowAlertAsync { get; set; }

    public void Attach()
    {
        _attached = true;
        _loading = true;
        try
        {
            RebuildThemeOptions();
            SelectedThemeIndex = (int)_themeService.Current;
            UseFahrenheit = !_options.Simulate && AppPreferencesStore.GetUseFahrenheit();
            ShowOsd = _options.Simulate || OsdOverlay.IsEnabled;
            HideUnsupportedOptions = !_options.Simulate && AppPreferencesStore.GetHideUnsupportedOptions();

            int langIdx = -1;
            for (int i = 0; i < Languages.Count; i++)
            {
                if (string.Equals(Languages[i].Code, LocService.CurrentLanguage, StringComparison.OrdinalIgnoreCase))
                {
                    langIdx = i;
                    break;
                }
            }
            SelectedLanguageIndex = Math.Max(0, langIdx);
            CopyButtonLabel = _loc["SettingsCopyAll"];

            if (_options.Simulate)
            {
                StartWithWindows = _hardware.IsRunAtStartupEnabled();
                RefreshSystemAndCapabilities();
            }
        }
        finally
        {
            _loading = false;
        }

        if (!_options.Simulate)
        {
            _ = RefreshHardwareInfoAsync();
        }
    }

    public void Detach()
    {
        _attached = false;
    }

    private async Task RefreshHardwareInfoAsync()
    {
        try
        {
            (bool startupEnabled, SystemInfoSnapshot info) = await Task.Run(() =>
                (_hardware.IsRunAtStartupEnabled(), _hardware.GetSystemInfo()));

            _dispatcher.TryEnqueue(() =>
            {
                if (_disposed || !_attached)
                {
                    return;
                }

                _loading = true;
                try
                {
                    StartWithWindows = startupEnabled;
                    ApplySystemInfo(info);
                }
                finally
                {
                    _loading = false;
                }
            });
        }
        catch (Exception ex)
        {
            AppLogger.Log("SettingsViewModel.RefreshHardwareInfoAsync", ex);
        }
    }

    private void RebuildThemeOptions()
    {
        string[] next =
        {
            _loc["SettingsThemeSystem"],
            _loc["SettingsThemeDarkMica"],
            _loc["SettingsThemeLightMica"],
            _loc["SettingsThemeAmoled"],
            _loc["SettingsThemeGlassMica"],
        };

        if (ThemeOptions.Count == next.Length)
        {
            for (int i = 0; i < next.Length; i++)
            {
                if (!string.Equals(ThemeOptions[i], next[i], StringComparison.Ordinal))
                {
                    ThemeOptions[i] = next[i];
                }
            }
            return;
        }

        ThemeOptions.Clear();
        foreach (string item in next)
        {
            ThemeOptions.Add(item);
        }
    }

    private void RefreshSystemAndCapabilities()
    {
        ApplySystemInfo(_hardware.GetSystemInfo());
    }

    private void ApplySystemInfo(SystemInfoSnapshot info)
    {
        DriverWorking = info.DriverWorking;
        DriverErrorText = info.DriverPackageError ?? "";
        HasDriverError = !string.IsNullOrWhiteSpace(info.DriverPackageError);

        DriverStatusBadge = info.DriverWorking
            ? _loc["SettingsStatusInstalled"]
            : _loc["SettingsStatusNotInstalled"];
        DriverActionButtonText = info.DriverWorking
            ? _loc["SettingsReinstall"]
            : _loc["SettingsInstallDriver"];
        DriverDescriptionText = _loc["SettingsDriverDesc"];

        CpuName = info.CpuName;
        GpuName = info.GpuName;
        EcVersion = info.EcVersion;

        var nextRows = new List<CapabilityDisplayRow>(info.Capabilities.Count);
        foreach (CapabilityItem item in info.Capabilities)
        {
            string localized = LocService.Get("Cap_" + item.RawKey, item.Name);
            string status = _loc[item.IsSupported ? "SettingsSupported" : "SettingsNotSupported"];
            nextRows.Add(new CapabilityDisplayRow(item.RawKey, localized, item.IsSupported, status));
        }

        if (CapabilitiesEqual(Capabilities, nextRows))
        {
            return;
        }

        if (Capabilities.Count == nextRows.Count)
        {
            for (int i = 0; i < nextRows.Count; i++)
            {
                if (Capabilities[i] != nextRows[i])
                {
                    Capabilities[i] = nextRows[i];
                }
            }
            return;
        }

        Capabilities.Clear();
        foreach (CapabilityDisplayRow row in nextRows)
        {
            Capabilities.Add(row);
        }
    }

    private static bool CapabilitiesEqual(IReadOnlyList<CapabilityDisplayRow> current, IReadOnlyList<CapabilityDisplayRow> next)
    {
        if (current.Count != next.Count)
        {
            return false;
        }

        for (int i = 0; i < current.Count; i++)
        {
            if (current[i] != next[i])
            {
                return false;
            }
        }
        return true;
    }

    partial void OnSelectedThemeIndexChanged(int value)
    {
        if (_loading || !Enum.IsDefined(typeof(AppThemePreference), value))
        {
            return;
        }

        _themeService.SetTheme((AppThemePreference)value);
    }

    partial void OnSelectedLanguageIndexChanged(int value)
    {
        if (_loading || value < 0 || value >= Languages.Count)
        {
            return;
        }

        _loc.SetLanguage(Languages[value].Code);
    }

    partial void OnUseFahrenheitChanged(bool value)
    {
        if (_loading)
        {
            return;
        }

        if (!_options.Simulate)
        {
            AppPreferencesStore.SetUseFahrenheit(value);
        }
        _dashboardVm.RefreshUnitPreference();
        _fansVm.RefreshUnitPreference();
    }

    partial void OnShowOsdChanged(bool value)
    {
        if (!_loading && !_options.Simulate)
        {
            OsdOverlay.IsEnabled = value;
        }
    }

    partial void OnStartWithWindowsChanged(bool value)
    {
        if (_loading)
        {
            return;
        }

        _hardware.SetRunAtStartup(value);
    }

    partial void OnHideUnsupportedOptionsChanged(bool value)
    {
        if (_loading || _options.Simulate)
        {
            return;
        }

        AppPreferencesStore.SetHideUnsupportedOptions(value);
    }

    [RelayCommand]
    private void VerifyDriverPackage()
    {
        bool ok = _hardware.VerifyDriverPackage(out string? err);
        DriverErrorText = err;
        HasDriverError = !string.IsNullOrWhiteSpace(err);
        ShowBanner(ok ? InfoBarSeverity.Success : InfoBarSeverity.Error,
            ok ? _loc["SettingsDriverValid"] : err ?? _loc["SettingsDriverTampered"]);
    }

    [RelayCommand]
    private async Task InstallOrReinstallDriverAsync()
    {
        if (!await EnsureElevatedForDriverActionAsync(_loc["SettingsDriverTitle"]))
        {
            return;
        }

        string title = DriverWorking ? _loc["SettingsReinstall"] : _loc["SettingsInstallDriver"];
        string promptKey = DriverWorking ? "DlgDriverReinstallConfirm" : "DlgDriverInstallConfirm";
        if (ConfirmActionAsync is not null && !await ConfirmActionAsync(title, _loc[promptKey]))
        {
            return;
        }

        IsDriverBusy = true;
        DriverStatusBadge = _loc["SettingsStatusInstalling"];
        DriverDescriptionText = _loc["SettingsDriverInstalling"];
        bool reboot = false;
        bool ok;
        try
        {
            ok = await Task.Run(() => _hardware.InstallDriver(out reboot, force: true));
            if (ok)
            {
                await Task.Run(() => _hardware.SetRunAtStartup(true));
            }

            _loading = true;
            try
            {
                StartWithWindows = _hardware.IsRunAtStartupEnabled();
            }
            finally
            {
                _loading = false;
            }

            RefreshSystemAndCapabilities();
            _dashboardVm.RefreshAll();
            _fansVm.Attach();
            _shellVm.RebuildNotices();
        }
        finally
        {
            DriverDescriptionText = _loc["SettingsDriverDesc"];
            IsDriverBusy = false;
        }

        if (!ok)
        {
            ShowBanner(InfoBarSeverity.Error, _loc[DriverErrorMsgKey]);
            if (ShowAlertAsync is not null)
            {
                await ShowAlertAsync(_loc["DlgDriverErrorTitle"], _loc[DriverErrorMsgKey]);
            }
            return;
        }

        ShowBanner(
            reboot ? InfoBarSeverity.Warning : InfoBarSeverity.Success,
            _loc[reboot ? "SettingsStatusPendingRestart" : "SettingsStatusInstalled"]);

        if (ConfirmRestartAsync is not null && await ConfirmRestartAsync(_loc["DlgDriverInstalledTitle"], _loc["DlgDriverInstalledMsg"]))
        {
            DriverStatusBadge = _loc["SettingsStatusRestarting"];
            await Task.Run(() => _hardware.RestartComputer());
            await Task.Delay(1000);
            App.Current.Quit();
        }
    }

    [RelayCommand]
    private async Task UninstallDriverAsync()
    {
        if (!await EnsureElevatedForDriverActionAsync(_loc["SettingsUninstall"]))
        {
            return;
        }

        if (ConfirmActionAsync is not null && !await ConfirmActionAsync(_loc["SettingsUninstall"], _loc["DlgDriverUninstallConfirm"]))
        {
            return;
        }

        IsDriverBusy = true;
        DriverStatusBadge = _loc["SettingsStatusRemoving"];
        DriverDescriptionText = _loc["SettingsDriverRemoving"];
        bool ok;
        try
        {
            ok = await Task.Run(() => _hardware.UninstallDriver());
            _loading = true;
            try
            {
                StartWithWindows = _hardware.IsRunAtStartupEnabled();
            }
            finally
            {
                _loading = false;
            }

            RefreshSystemAndCapabilities();
            _shellVm.RebuildNotices();

            if (ok)
            {
                DriverWorking = false;
                DriverStatusBadge = _loc["SettingsStatusPendingRestart"];
                DriverActionButtonText = _loc["SettingsInstallDriver"];
            }
        }
        finally
        {
            DriverDescriptionText = _loc["SettingsDriverDesc"];
            IsDriverBusy = false;
        }

        if (!ok)
        {
            ShowBanner(InfoBarSeverity.Error, _loc["DlgDriverUninstallErr"]);
            if (ShowAlertAsync is not null)
            {
                await ShowAlertAsync(_loc["SettingsUninstall"], _loc["DlgDriverUninstallErr"]);
            }
            return;
        }

        ShowBanner(InfoBarSeverity.Warning, _loc["SettingsStatusPendingRestart"]);
        if (ConfirmRestartAsync is not null && await ConfirmRestartAsync(_loc["DlgDriverInstalledTitle"], _loc["DlgDriverUninstallDone"]))
        {
            DriverStatusBadge = _loc["SettingsStatusRestarting"];
            await Task.Run(() => _hardware.RestartComputer());
            await Task.Delay(1000);
            App.Current.Quit();
        }
    }

    private async Task<bool> EnsureElevatedForDriverActionAsync(string title)
    {
        if (_hardware.IsSimulated || Program.IsAdministrator())
        {
            return true;
        }

        if (Program.TryRelaunchElevated(_options))
        {
            App.Current.Quit();
            return false;
        }

        ShowBanner(InfoBarSeverity.Error, _loc[DriverErrorMsgKey]);
        if (ShowAlertAsync is not null)
        {
            await ShowAlertAsync(title, _loc[DriverErrorMsgKey]);
        }
        return false;
    }

    [RelayCommand]
    private void RefreshCapabilities()
    {
        RefreshSystemAndCapabilities();
    }

    [RelayCommand]
    private async Task CopyCapabilitiesAsync()
    {
        try
        {
            var sb = new StringBuilder();
            sb.AppendLine(_loc["SettingsDiagHeader"]);
            sb.AppendLine(LocService.Format("SettingsDiagTimestampFmt", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)));
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"CPU: {CpuName}"));
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"GPU: {GpuName}"));
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"EC: {EcVersion}"));
            sb.AppendLine();
            foreach (CapabilityDisplayRow row in Capabilities)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{row.Name} ({row.RawKey}): {row.StatusText}"));
            }

            var pkg = new DataPackage();
            pkg.SetText(sb.ToString());
            Clipboard.SetContent(pkg);
            Clipboard.Flush();

            CopyButtonLabel = _loc["SettingsCopied"];
            await Task.Delay(1800);
            CopyButtonLabel = _loc["SettingsCopyAll"];
        }
        catch (Exception ex)
        {
            AppLogger.Log("SettingsViewModel.CopyCapabilitiesAsync", ex);
            ShowBanner(InfoBarSeverity.Warning, _loc["SettingsCopyError"]);
        }
    }

    [RelayCommand]
    private async Task ResetFactoryDefaultsAsync()
    {
        if (ConfirmActionAsync is not null && !await ConfirmActionAsync(_loc["DlgResetConfirmTitle"], _loc["DlgResetConfirmMsg"]))
        {
            return;
        }

        await Task.Run(() => _hardware.ApplyFactoryDefaults());
        Attach();
        _dashboardVm.RefreshAll();
        _fansVm.Attach();
        ShowBanner(InfoBarSeverity.Success, _loc["DlgResetDone"]);
    }

    [RelayCommand]
    private static async Task OpenExternalUrlAsync(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) && uri.Scheme == Uri.UriSchemeHttps)
        {
            await Windows.System.Launcher.LaunchUriAsync(uri);
        }
    }

    private void ShowBanner(InfoBarSeverity severity, string message)
    {
        StatusBannerSeverity = severity;
        StatusBannerText = message;
        ShowStatusBanner = true;
    }
}
