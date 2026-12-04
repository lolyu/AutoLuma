namespace AutoLuma.Models;

public enum BrightnessMode
{
    Manual = 0,
    Daylight = 1,
    Camera = 2,
    Smart = 3
}

public enum DisplayControlMethod
{
    Unsupported = 0,
    Wmi = 1,
    DdcCi = 2
}

public enum AppThemePreference
{
    System = 0,
    Dark = 1,
    Light = 2
}

public enum ManualDragBehavior
{
    SwitchToManual = 0,
    AdjustMonitorOffset = 1,
    LearnPreference = 2
}

public enum LocationSourceMode
{
    Auto = 0,
    Manual = 1
}
