using System.Runtime.Versioning;
using Microsoft.Win32;

namespace Zoe.Windows.Services;

[SupportedOSPlatform("windows")]
public sealed class RegistryRunKey : IRunKey
{
    public const string RunSubKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string ValueName = "Zoe";

    public string? GetValue()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunSubKeyPath, writable: false);
        return key?.GetValue(ValueName) as string;
    }

    public void SetValue(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);

        using var key = Registry.CurrentUser.CreateSubKey(RunSubKeyPath, writable: true)
            ?? throw new InvalidOperationException($@"Could not open registry key HKCU\{RunSubKeyPath}.");
        key.SetValue(ValueName, value, RegistryValueKind.String);
    }

    public void DeleteValue()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunSubKeyPath, writable: true);
        key?.DeleteValue(ValueName, throwOnMissingValue: false);
    }
}
