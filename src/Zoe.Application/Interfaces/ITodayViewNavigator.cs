namespace Zoe.Application.Interfaces;

public interface ITodayViewNavigator
{
    // Opens the main window on the Today tab showing the given local date.
    void OpenTodayView(DateOnly localDate);
}
