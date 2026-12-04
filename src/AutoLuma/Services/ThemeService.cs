using System.Windows;
using System.Windows.Media;
using AutoLuma.Models;
using Microsoft.Win32;

namespace AutoLuma.Services;

public static class ThemeService
{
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
            SetBrush(res, "SurfaceBgBrush", "#F5F7FA");
            SetBrush(res, "CardBgBrush", "#FFFFFF");
            SetBrush(res, "CardHoverBrush", "#EEF2F7");
            SetBrush(res, "BorderSubtleBrush", "#D8DEE9");
            SetBrush(res, "TextPrimaryBrush", "#161922");
            SetBrush(res, "TextSecondaryBrush", "#5B6475");
            SetBrush(res, "PillBgBrush", "#E8EDF5");
            SetBrush(res, "AccentBrush", "#2563EB");
            SetBrush(res, "AccentHoverBrush", "#1D4ED8");
            SetBrush(res, "AccentSoftBrush", "#DBEAFE");
            SetBrush(res, "AccentTextBrush", "#FFFFFF");
            SetBrush(res, "SliderTrackBrush", "#CBD5E1");
            SetBrush(res, "SuccessBrush", "#16A34A");
            SetBrush(res, "WarningBrush", "#D97706");
            SetBrush(res, "InputBgBrush", "#FFFFFF");
        }
        else
        {
            SetBrush(res, "SurfaceBgBrush", "#1C1E24");
            SetBrush(res, "CardBgBrush", "#262932");
            SetBrush(res, "CardHoverBrush", "#2F3340");
            SetBrush(res, "BorderSubtleBrush", "#383D4C");
            SetBrush(res, "TextPrimaryBrush", "#F3F5F9");
            SetBrush(res, "TextSecondaryBrush", "#9AA3B5");
            SetBrush(res, "PillBgBrush", "#181A20");
            SetBrush(res, "AccentBrush", "#4F8EF7");
            SetBrush(res, "AccentHoverBrush", "#6BA1FA");
            SetBrush(res, "AccentSoftBrush", "#223354");
            SetBrush(res, "AccentTextBrush", "#FFFFFF");
            SetBrush(res, "SliderTrackBrush", "#454B5C");
            SetBrush(res, "SuccessBrush", "#34D399");
            SetBrush(res, "WarningBrush", "#FBBF24");
            SetBrush(res, "InputBgBrush", "#1E2129");
        }
    }

    private static void SetBrush(ResourceDictionary resources, string key, string hex)
    {
        var color = (Color)ColorConverter.ConvertFromString(hex);
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        resources[key] = brush;
    }
}
