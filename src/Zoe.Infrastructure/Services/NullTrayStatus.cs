using Zoe.Application.Interfaces;

namespace Zoe.Infrastructure.Services;

/// <summary>
/// Default tray status for non-UI hosts. The WPF app replaces it with the tray tooltip updater.
/// </summary>
public sealed class NullTrayStatus : ITrayStatus
{
    public void SetStatusLine(string? text)
    {
    }
}
