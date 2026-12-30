using Microsoft.Win32;

namespace FastAsk.Services;

/// <summary>Manages standard Windows per-user startup registration under HKCU Run.</summary>
internal static class StartupRegistrationService
{
    const bool IsLogEnabled = true;

    /// <summary>Enables or removes the FastAsk background entry in the current user's Run key.</summary>
    /// <param name="enabled">True to start silently in the system tray at sign-in; false to remove the entry.</param>
    public static void Apply(bool enabled)
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(StartupRegistryKeyPath, writable: true)
            ?? Registry.CurrentUser.CreateSubKey(StartupRegistryKeyPath, writable: true);
        if (key is null)
            throw new InvalidOperationException("Could not open HKCU Run registry key.");

        if (enabled)
        {
            string expectedValue = $"\"{ThisExePath}\" --background";
            string? current = key.GetValue(StartupRegistryValueName) as string;
            if (!string.Equals(current, expectedValue, StringComparison.Ordinal))
            {
                key.SetValue(StartupRegistryValueName, expectedValue, RegistryValueKind.String);
                Log($"Startup registry entry set; value={expectedValue}", isRun: IsLogEnabled);
            }
        }
        else if (key.GetValue(StartupRegistryValueName) is not null)
        {
            key.DeleteValue(StartupRegistryValueName, throwOnMissingValue: false);
            Log("Startup registry entry removed.", isRun: IsLogEnabled);
        }
    }
}
