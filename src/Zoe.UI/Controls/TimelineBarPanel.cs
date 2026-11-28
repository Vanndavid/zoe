using System.Windows;
using System.Windows.Controls;

namespace Zoe.UI.Controls;

/// <summary>
/// Arranges children horizontally according to their fractional start and width along a timeline bar.
/// </summary>
public sealed class TimelineBarPanel : Panel
{
    private const double MinSegmentWidth = 1.5;

    public static readonly DependencyProperty StartFractionProperty =
        DependencyProperty.RegisterAttached(
            "StartFraction",
            typeof(double),
            typeof(TimelineBarPanel),
            new FrameworkPropertyMetadata(
                0.0,
                FrameworkPropertyMetadataOptions.AffectsParentMeasure | FrameworkPropertyMetadataOptions.AffectsParentArrange));

    public static readonly DependencyProperty WidthFractionProperty =
        DependencyProperty.RegisterAttached(
            "WidthFraction",
            typeof(double),
            typeof(TimelineBarPanel),
            new FrameworkPropertyMetadata(
                0.0,
                FrameworkPropertyMetadataOptions.AffectsParentMeasure | FrameworkPropertyMetadataOptions.AffectsParentArrange));

    public static double GetStartFraction(DependencyObject element) =>
        (double)element.GetValue(StartFractionProperty);

    public static void SetStartFraction(DependencyObject element, double value) =>
        element.SetValue(StartFractionProperty, value);

    public static double GetWidthFraction(DependencyObject element) =>
        (double)element.GetValue(WidthFractionProperty);

    public static void SetWidthFraction(DependencyObject element, double value) =>
        element.SetValue(WidthFractionProperty, value);

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsInfinity(availableSize.Width) ? 0.0 : availableSize.Width;
        var height = double.IsInfinity(availableSize.Height) ? 28.0 : availableSize.Height;

        foreach (UIElement child in InternalChildren)
        {
            var widthFraction = ClampFraction(GetWidthFraction(child));
            var childWidth = width * widthFraction;
            child.Measure(new Size(Math.Max(0.0, childWidth), height));
        }

        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (UIElement child in InternalChildren)
        {
            var startFraction = ClampFraction(GetStartFraction(child));
            var widthFraction = ClampFraction(GetWidthFraction(child));

            var x = finalSize.Width * startFraction;
            var width = finalSize.Width * widthFraction;

            if (widthFraction > 0.0 && width < MinSegmentWidth && finalSize.Width > 0.0)
            {
                width = Math.Min(MinSegmentWidth, finalSize.Width - x);
            }

            if (x + width > finalSize.Width)
            {
                width = Math.Max(0.0, finalSize.Width - x);
            }

            child.Arrange(new Rect(x, 0.0, Math.Max(0.0, width), finalSize.Height));
        }

        return finalSize;
    }

    private static double ClampFraction(double value) =>
        double.IsFinite(value) ? Math.Clamp(value, 0.0, 1.0) : 0.0;
}
