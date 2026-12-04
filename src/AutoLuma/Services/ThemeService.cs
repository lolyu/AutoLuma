using System.Windows;
using System.Windows.Media;
using AutoLuma.Models;
using Microsoft.Win32;

namespace AutoLuma.Services;

public static class ThemeService
{
    public static event EventHandler? ThemeApplied;

    public static bool IsSystemLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", false);
            if (key?.GetValue("AppsUseLightTheme") is int value)
            {
                return value != 0;
            }
        }
        catch
        {
        }

        return false;
    }

    public static bool ShouldUseLightTheme(AppThemePreference preference) => preference switch
    {
        AppThemePreference.Light => true,
        AppThemePreference.Dark => false,
        _ => IsSystemLightTheme()
    };

    public static Color GetBorderColor(AppThemePreference preference)
    {
        bool light = ShouldUseLightTheme(preference);
        return (Color)ColorConverter.ConvertFromString(light ? "#D4DBE6" : "#3A4052");
    }

    public static void ApplyTheme(AppThemePreference preference)
    {
        var app = Application.Current;
        if (app is null)
        {
            return;
        }

        bool light = ShouldUseLightTheme(preference);
        var res = app.Resources;

        if (light)
        {
            SetBrush(res, "SurfaceBgBrush", "#F4F6FA");
            SetBrush(res, "FlyoutSurfaceBrush", "#EFF3F9");
            SetBrush(res, "SidebarBgBrush", "#EAEFF7");
            SetBrush(res, "CardBgBrush", "#FFFFFF");
            SetBrush(res, "CardHoverBrush", "#F1F5FB");
            SetBrush(res, "BorderSubtleBrush", "#D6DDE8");
            SetBrush(res, "TextPrimaryBrush", "#141821");
            SetBrush(res, "TextSecondaryBrush", "#5A6475");
            SetBrush(res, "PillBgBrush", "#E6ECF5");
            SetBrush(res, "AccentBrush", "#2563EB");
            SetBrush(res, "AccentHoverBrush", "#1D4ED8");
            SetBrush(res, "AccentSoftBrush", "#DBEAFE");
            SetBrush(res, "AccentTextBrush", "#FFFFFF");
            SetBrush(res, "SmartBadgeBgBrush", "#EDE9FE");
            SetBrush(res, "SmartBadgeFgBrush", "#6D28D9");
            SetBrush(res, "SliderTrackBrush", "#CBD5E1");
            SetBrush(res, "ToggleTrackOffBrush", "#CBD5E1");
            SetBrush(res, "SuccessBrush", "#15803D");
            SetBrush(res, "SuccessSoftBrush", "#DCFCE7");
            SetBrush(res, "WarningBrush", "#B45309");
            SetBrush(res, "InputBgBrush", "#FFFFFF");
            SetBrush(res, "GraphGridBrush", "#E2E8F0");
        }
        else
        {
            SetBrush(res, "SurfaceBgBrush", "#1B1D23");
            SetBrush(res, "FlyoutSurfaceBrush", "#1E2027");
            SetBrush(res, "SidebarBgBrush", "#16181E");
            SetBrush(res, "CardBgBrush", "#252832");
            SetBrush(res, "CardHoverBrush", "#2E3240");
            SetBrush(res, "BorderSubtleBrush", "#363B4B");
            SetBrush(res, "TextPrimaryBrush", "#F3F5FA");
            SetBrush(res, "TextSecondaryBrush", "#9BA4B6");
            SetBrush(res, "PillBgBrush", "#15171D");
            SetBrush(res, "AccentBrush", "#4F8EF7");
            SetBrush(res, "AccentHoverBrush", "#6AA2FA");
            SetBrush(res, "AccentSoftBrush", "#203354");
            SetBrush(res, "AccentTextBrush", "#FFFFFF");
            SetBrush(res, "SmartBadgeBgBrush", "#2D234A");
            SetBrush(res, "SmartBadgeFgBrush", "#C4B5FD");
            SetBrush(res, "SliderTrackBrush", "#434A5C");
            SetBrush(res, "ToggleTrackOffBrush", "#434A5C");
            SetBrush(res, "SuccessBrush", "#34D399");
            SetBrush(res, "SuccessSoftBrush", "#17372B");
            SetBrush(res, "WarningBrush", "#FBBF24");
            SetBrush(res, "InputBgBrush", "#1A1D24");
            SetBrush(res, "GraphGridBrush", "#313646");
        }

        ThemeApplied?.Invoke(null, EventArgs.Empty);
    }

    private static void SetBrush(ResourceDictionary resources, string key, string hex)
    {
        var color = (Color)ColorConverter.ConvertFromString(hex);
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        resources[key] = brush;
    }
}
