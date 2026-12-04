using System.Runtime.InteropServices;
using static AutoLuma.Services.Display.DisplayNativeMethods;

namespace AutoLuma.Services.Display;

public sealed record DisplayTargetMetadata(
    string GdiDeviceName,
    string FriendlyName,
    string DevicePath,
    string NormalizedHardwareId,
    bool IsInternal);

internal static class DisplayConfigHelper
{
    public static Dictionary<string, List<DisplayTargetMetadata>> QueryActiveTargetsByGdiName()
    {
        var result = new Dictionary<string, List<DisplayTargetMetadata>>(StringComparer.OrdinalIgnoreCase);

        if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out uint pathCount, out uint modeCount) != 0
            || pathCount == 0)
        {
            return result;
        }

        var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
        var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];

        if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero) != 0)
        {
            return result;
        }

        for (int i = 0; i < pathCount; i++)
        {
            var path = paths[i];

            var sourceName = new DISPLAYCONFIG_SOURCE_DEVICE_NAME
            {
                header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
                {
                    type = DISPLAYCONFIG_DEVICE_INFO_TYPE.GetSourceName,
                    size = (uint)Marshal.SizeOf<DISPLAYCONFIG_SOURCE_DEVICE_NAME>(),
                    adapterId = path.sourceInfo.adapterId,
                    id = path.sourceInfo.id
                }
            };

            if (DisplayConfigGetDeviceInfo(ref sourceName) != 0 || string.IsNullOrWhiteSpace(sourceName.viewGdiDeviceName))
            {
                continue;
            }

            var targetName = new DISPLAYCONFIG_TARGET_DEVICE_NAME
            {
                header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
                {
                    type = DISPLAYCONFIG_DEVICE_INFO_TYPE.GetTargetName,
                    size = (uint)Marshal.SizeOf<DISPLAYCONFIG_TARGET_DEVICE_NAME>(),
                    adapterId = path.targetInfo.adapterId,
                    id = path.targetInfo.id
                }
            };

            if (DisplayConfigGetDeviceInfo(ref targetName) != 0)
            {
                continue;
            }

            bool isInternal = IsInternalOutputTechnology(targetName.outputTechnology);
            string normalizedId = NormalizeHardwareId(targetName.monitorDevicePath);

            var metadata = new DisplayTargetMetadata(
                GdiDeviceName: sourceName.viewGdiDeviceName.Trim(),
                FriendlyName: targetName.monitorFriendlyDeviceName?.Trim() ?? string.Empty,
                DevicePath: targetName.monitorDevicePath?.Trim() ?? string.Empty,
                NormalizedHardwareId: normalizedId,
                IsInternal: isInternal);

            if (!result.TryGetValue(metadata.GdiDeviceName, out var list))
            {
                list = new List<DisplayTargetMetadata>();
                result[metadata.GdiDeviceName] = list;
            }

            list.Add(metadata);
        }

        return result;
    }

    public static bool IsInternalOutputTechnology(DISPLAYCONFIG_VIDEO_OUTPUT_TECHNOLOGY tech) => tech switch
    {
        DISPLAYCONFIG_VIDEO_OUTPUT_TECHNOLOGY.Internal => true,
        DISPLAYCONFIG_VIDEO_OUTPUT_TECHNOLOGY.DisplayportEmbedded => true,
        DISPLAYCONFIG_VIDEO_OUTPUT_TECHNOLOGY.Lvds => true,
        DISPLAYCONFIG_VIDEO_OUTPUT_TECHNOLOGY.UdiEmbedded => true,
        _ => false
    };

    /// <summary>
    /// Normalizes both DisplayConfig device paths (\\?\DISPLAY#LEN41B5#4&amp;...#{guid})
    /// and WMI InstanceNames (DISPLAY\LEN41B5\4&amp;..._0) to a common PnP key for matching.
    /// </summary>
    public static string NormalizeHardwareId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        string s = raw.Trim();
        if (s.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            s = s[4..];
        }

        s = s.Replace('#', '\\');

        int guidIndex = s.IndexOf(@"\{", StringComparison.Ordinal);
        if (guidIndex >= 0)
        {
            s = s[..guidIndex];
        }

        int underscoreSuffix = s.LastIndexOf('_');
        if (underscoreSuffix > 0 && underscoreSuffix >= s.Length - 3)
        {
            bool allDigits = true;
            for (int i = underscoreSuffix + 1; i < s.Length; i++)
            {
                if (!char.IsDigit(s[i]))
                {
                    allDigits = false;
                    break;
                }
            }

            if (allDigits)
            {
                s = s[..underscoreSuffix];
            }
        }

        return s.ToUpperInvariant();
    }
}
