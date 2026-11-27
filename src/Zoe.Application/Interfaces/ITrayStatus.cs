namespace Zoe.Application.Interfaces;

public interface ITrayStatus
{
    // Shown in the tray tooltip under "Zoe". Null or empty clears it.
    void SetStatusLine(string? text);
}
