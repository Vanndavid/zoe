namespace Zoe.Windows.Services;

/// <summary>
/// Abstraction over the per-user Windows Run registry value for Zoe
/// (<c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run</c>, value <c>Zoe</c>).
/// </summary>
public interface IRunKey
{
    string? GetValue();

    void SetValue(string value);

    void DeleteValue();
}
