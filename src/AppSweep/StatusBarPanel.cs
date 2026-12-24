using System.Windows;
using System.Windows.Controls;

namespace AppSweep;

/// <summary>
/// Three children: left, middle and right. The middle one is centered over the area that starts at <see cref="CenterFrom"/>.
/// When space is short it moves aside, then it is cut; it never covers the other two.
/// </summary>
public sealed class StatusBarPanel : Panel
{
    public static readonly DependencyProperty CenterFromProperty = DependencyProperty.Register(nameof(CenterFrom), typeof(double),
        typeof(StatusBarPanel), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsArrange));

    public double CenterFrom { get => (double)GetValue(CenterFromProperty); set => SetValue(CenterFromProperty, value); }

    protected override Size MeasureOverride(Size available)
    {
        // The version first, then the status, and the hint gets the rest.
        double left = available.Width;
        foreach (var i in new[] { 2, 0, 1 })
        {
            var child = InternalChildren[i];
            child.Measure(new Size(left, available.Height));
            left = Math.Max(0, left - child.DesiredSize.Width);
        }
        var sizes = InternalChildren.Cast<UIElement>().Select(c => c.DesiredSize).ToList();
        return new Size(sizes.Sum(s => s.Width), sizes.Max(s => s.Height));
    }

    protected override Size ArrangeOverride(Size final)
    {
        UIElement left = InternalChildren[0], middle = InternalChildren[1], right = InternalChildren[2];
        void Place(UIElement e, double x) => e.Arrange(new Rect(x, 0, e.DesiredSize.Width, final.Height));

        double rightX = Math.Max(0, final.Width - right.DesiredSize.Width), width = middle.DesiredSize.Width;
        Place(left, 0);
        Place(right, rightX);
        double centered = CenterFrom + (final.Width - CenterFrom - width) / 2;
        Place(middle, Math.Max(left.DesiredSize.Width, Math.Min(centered, rightX - width)));
        return final;
    }
}
