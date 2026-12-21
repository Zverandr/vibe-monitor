using Microsoft.Win32;

namespace CpuRamMonitor;

/// <summary>
/// Версия Windows: название редакции, выпуск (22H2, SP1) и номер сборки.
/// </summary>
public readonly record struct WindowsInfo(string Name, string Release, string Build, bool Is64Bit);

/// <summary>
/// Читает версию Windows из реестра. На Windows 11 ProductName по-прежнему
/// содержит «Windows 10», поэтому редакция уточняется по номеру сборки.
/// </summary>
public static class WindowsInfoReader
{
    public static WindowsInfo Read()
    {
        string product = string.Empty;
        string release = string.Empty;
        string build = string.Empty;
        string ubr = string.Empty;
        string csd = string.Empty;
        int major = 0;
        int minor = 0;

        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows NT\CurrentVersion");

            if (key is not null)
            {
                product = (key.GetValue("ProductName") as string ?? string.Empty).Trim();
                release = (key.GetValue("DisplayVersion") as string
                           ?? key.GetValue("ReleaseId") as string
                           ?? string.Empty).Trim();
                build = (key.GetValue("CurrentBuildNumber") as string
                         ?? key.GetValue("CurrentBuild") as string
                         ?? string.Empty).Trim();
                ubr = key.GetValue("UBR")?.ToString()?.Trim() ?? string.Empty;
                csd = (key.GetValue("CSDVersion") as string ?? string.Empty).Trim();

                if (key.GetValue("CurrentMajorVersionNumber") is int maj)
                {
                    major = maj;
                }

                if (key.GetValue("CurrentMinorVersionNumber") is int min)
                {
                    minor = min;
                }
            }
        }
        catch
        {
            // Политика безопасности может скрывать ветку реестра — покажем то, что есть.
        }

        // Windows 11 продолжает сообщать «Windows 10 Pro»: уточняем по сборке.
        if (int.TryParse(build, out int buildNumber) && buildNumber >= 22000)
        {
            product = RenameWindows10(product);
        }

        // На Windows 7 вместо DisplayVersion есть только CSDVersion.
        if (release.Length == 0 && csd.Length > 0)
        {
            release = csd.Replace("Service Pack", "SP").Replace("  ", " ").Trim();
        }

        if (product.Length == 0)
        {
            product = major > 0 ? $"Windows {major}.{minor}" : "Windows";
        }

        string fullBuild = build.Length > 0 && ubr.Length > 0 ? $"{build}.{ubr}" : build;

        return new WindowsInfo(product, release, fullBuild, Environment.Is64BitOperatingSystem);
    }

    private static string RenameWindows10(string product)
    {
        int index = product.IndexOf("Windows 10", StringComparison.OrdinalIgnoreCase);
        if (index < 0)
        {
            return product;
        }

        return product.Remove(index, "Windows 10".Length).Insert(index, "Windows 11");
    }
}
