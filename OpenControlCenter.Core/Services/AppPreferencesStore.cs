#nullable enable
using System;
using System.Globalization;
using OpenControlCenter.Utility;
using Microsoft.Win32;

namespace OpenControlCenter.Services
{
    public enum AppThemePreference
    {
        System = 0,
        DarkMica = 1,
        LightMica = 2,
        AmoledBlack = 3,
        GlassMica = 4
    }

    public static class AppPreferencesStore
    {
        public const string RegistryKeyPath = @"HKEY_CURRENT_USER\Software\OpenControlCenter";

        public static AppThemePreference GetThemePreference()
        {
            int raw = ReadInt("AppTheme", (int)AppThemePreference.System);
            return ResolveThemePreference(raw);
        }

        internal static AppThemePreference ResolveThemePreference(int? raw) =>
            raw.HasValue && Enum.IsDefined(typeof(AppThemePreference), raw.Value)
                ? (AppThemePreference)raw.Value
                : AppThemePreference.System;

        public static void SetThemePreference(AppThemePreference theme) =>
            WriteInt("AppTheme", (int)theme);

        public static bool GetUseFahrenheit() => ReadInt("UseFahrenheit", 0) != 0;

        public static void SetUseFahrenheit(bool useFahrenheit) =>
            WriteInt("UseFahrenheit", useFahrenheit ? 1 : 0);

        public static bool GetHideUnsupportedOptions() => ReadInt("HideUnsupportedOptions", 0) != 0;

        public static void SetHideUnsupportedOptions(bool value)
        {
            WriteInt("HideUnsupportedOptions", value ? 1 : 0);
            HideUnsupportedOptionsChanged?.Invoke();
        }

        public static event Action? HideUnsupportedOptionsChanged;

        public static int GetKeyboardLayoutPreset() => ReadInt("KeyboardLayoutPreset", 0);

        public static void SetKeyboardLayoutPreset(int preset) =>
            WriteInt("KeyboardLayoutPreset", preset);

        private static int ReadInt(string name, int fallback)
        {
            try
            {
                object? val = Registry.GetValue(RegistryKeyPath, name, null);
                if (val != null) return Convert.ToInt32(val, CultureInfo.InvariantCulture);
            }
            catch (Exception ex)
            {
                AppLogger.Log("AppPreferencesStore.ReadInt:" + name, ex);
            }
            return fallback;
        }

        private static void WriteInt(string name, int value)
        {
            try
            {
                Registry.SetValue(RegistryKeyPath, name, value, RegistryValueKind.DWord);
            }
            catch (Exception ex)
            {
                AppLogger.Log("AppPreferencesStore.WriteInt:" + name, ex);
            }
        }
    }
}
