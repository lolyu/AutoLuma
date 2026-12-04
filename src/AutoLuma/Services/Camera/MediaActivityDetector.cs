using Microsoft.Win32;

namespace AutoLuma.Services.Camera;

/// <summary>
/// Inspects Windows CapabilityAccessManager privacy metadata to detect whether another app
/// is currently using a webcam or microphone (e.g., Teams, Zoom, Discord, Meet) so AutoLuma
/// never touches the camera or flashes its LED during calls.
/// </summary>
public static class MediaActivityDetector
{
    private const string ConsentStoreRoot = @"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore";

    public static bool IsCameraOrMicInUseByAnotherApp(out string? activeAppName)
    {
        activeAppName = FindActiveApp("webcam") ?? FindActiveApp("microphone");
        return activeAppName is not null;
    }

    private static string? FindActiveApp(string capability)
    {
        try
        {
            using var capKey = Registry.CurrentUser.OpenSubKey($@"{ConsentStoreRoot}\{capability}", writable: false);
            if (capKey is null)
            {
                return null;
            }

            return ScanSubKeys(capKey);
        }
        catch
        {
            return null;
        }
    }

    private static string? ScanSubKeys(RegistryKey root)
    {
        foreach (string subName in root.GetSubKeyNames())
        {
            try
            {
                using var sub = root.OpenSubKey(subName, writable: false);
                if (sub is null)
                {
                    continue;
                }

                if (subName.Equals("NonPackaged", StringComparison.OrdinalIgnoreCase))
                {
                    string? nested = ScanSubKeys(sub);
                    if (nested is not null)
                    {
                        return nested;
                    }

                    continue;
                }

                // Skip AutoLuma itself.
                if (subName.Contains("AutoLuma", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                object? startObj = sub.GetValue("LastUsedTimeStart");
                object? stopObj = sub.GetValue("LastUsedTimeStop");
                if (startObj is long start && start > 0 && stopObj is long stop && stop == 0)
                {
                    return CleanAppName(subName);
                }
            }
            catch
            {
            }
        }

        return null;
    }

    private static string CleanAppName(string rawSubKey)
    {
        // NonPackaged keys look like C:#Program Files#...#ms-teams.exe
        int hashIdx = rawSubKey.LastIndexOf('#');
        if (hashIdx >= 0 && hashIdx < rawSubKey.Length - 1)
        {
            return rawSubKey[(hashIdx + 1)..];
        }

        // Packaged keys look like MSTeams_8wekyb3d8bbwe
        int underscoreIdx = rawSubKey.IndexOf('_');
        if (underscoreIdx > 0)
        {
            return rawSubKey[..underscoreIdx];
        }

        return rawSubKey;
    }
}
