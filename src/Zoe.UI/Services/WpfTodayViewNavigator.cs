using Zoe.Application.Interfaces;

namespace Zoe.UI.Services;

public sealed class WpfTodayViewNavigator : ITodayViewNavigator
{
    private readonly Action<DateOnly> _openTodayView;

    public WpfTodayViewNavigator(Action<DateOnly> openTodayView)
    {
        _openTodayView = openTodayView ?? throw new ArgumentNullException(nameof(openTodayView));
    }

    public void OpenTodayView(DateOnly localDate) => _openTodayView(localDate);
}
