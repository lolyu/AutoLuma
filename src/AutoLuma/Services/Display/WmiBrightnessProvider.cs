using System.Management;
using System.Text;

namespace AutoLuma.Services.Display;

public sealed record WmiDisplayEntry(
    string InstanceName,
    string NormalizedHardwareId,
    int CurrentBrightness,
    string FriendlyName);

internal sealed class WmiBrightnessProvider
{
    private readonly object _lock = new();

    public IReadOnlyList<WmiDisplayEntry> EnumerateDisplays()
    {
        var results = new List<WmiDisplayEntry>();
        var friendlyNames = QueryFriendlyNamesByHardwareId();

        lock (_lock)
        {
            try
            {
                var scope = new ManagementScope(@"\\.\root\wmi");
                scope.Connect();

                using var searcher = new ManagementObjectSearcher(
                    scope,
                    new ObjectQuery("SELECT InstanceName, CurrentBrightness FROM WmiMonitorBrightness WHERE Active = True"));

                using var collection = searcher.Get();
                foreach (ManagementBaseObject item in collection)
                {
                    using (item)
                    {
                        string? instanceName = item["InstanceName"]?.ToString();
                        if (string.IsNullOrWhiteSpace(instanceName))
                        {
                            continue;
                        }

                        int brightness = Convert.ToInt32(item["CurrentBrightness"] ?? 50);
                        string normalizedId = DisplayConfigHelper.NormalizeHardwareId(instanceName);
                        friendlyNames.TryGetValue(normalizedId, out string? name);

                        results.Add(new WmiDisplayEntry(
                            InstanceName: instanceName,
                            NormalizedHardwareId: normalizedId,
                            CurrentBrightness: Math.Clamp(brightness, 0, 100),
                            FriendlyName: name ?? string.Empty));
                    }
                }
            }
            catch
            {
                // Desktop PCs without internal LCD panels typically have no WmiMonitorBrightness instances.
            }
        }

        return results;
    }

    public bool TrySetBrightness(string instanceName, int brightness)
    {
        byte target = (byte)Math.Clamp(brightness, 0, 100);

        lock (_lock)
        {
            try
            {
                var scope = new ManagementScope(@"\\.\root\wmi");
                scope.Connect();

                string escaped = instanceName.Replace("\\", "\\\\").Replace("'", "\\'");
                using var searcher = new ManagementObjectSearcher(
                    scope,
                    new ObjectQuery($"SELECT * FROM WmiMonitorBrightnessMethods WHERE InstanceName = '{escaped}'"));

                using var collection = searcher.Get();
                foreach (ManagementObject obj in collection)
                {
                    using (obj)
                    {
                        obj.InvokeMethod("WmiSetBrightness", new object[] { (uint)0, target });
                        return true;
                    }
                }
            }
            catch
            {
                return false;
            }
        }

        return false;
    }

    private static Dictionary<string, string> QueryFriendlyNamesByHardwareId()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var scope = new ManagementScope(@"\\.\root\wmi");
            scope.Connect();

            using var searcher = new ManagementObjectSearcher(
                scope,
                new ObjectQuery("SELECT InstanceName, UserFriendlyName FROM WmiMonitorID WHERE Active = True"));

            using var collection = searcher.Get();
            foreach (ManagementBaseObject item in collection)
            {
                using (item)
                {
                    string? instanceName = item["InstanceName"]?.ToString();
                    if (string.IsNullOrWhiteSpace(instanceName))
                    {
                        continue;
                    }

                    if (item["UserFriendlyName"] is ushort[] chars && chars.Length > 0)
                    {
                        var sb = new StringBuilder();
                        foreach (ushort c in chars)
                        {
                            if (c == 0)
                            {
                                break;
                            }

                            sb.Append((char)c);
                        }

                        string decoded = sb.ToString().Trim();
                        if (!string.IsNullOrWhiteSpace(decoded))
                        {
                            map[DisplayConfigHelper.NormalizeHardwareId(instanceName)] = decoded;
                        }
                    }
                }
            }
        }
        catch
        {
        }

        return map;
    }
}
