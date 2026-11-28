using Zoe.Application.Interfaces;

namespace Zoe.Infrastructure.Services;

/// <summary>
/// Default navigator for non-UI hosts. The WPF app replaces it with a navigator that shows the
/// main window on the Today tab for the requested date.
/// </summary>
public sealed class NullTodayViewNavigator : ITodayViewNavigator
{
    public void OpenTodayView(DateOnly localDate)
    {
    }
}
