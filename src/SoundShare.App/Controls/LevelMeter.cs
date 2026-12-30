using System.Windows;
using System.Windows.Media;

namespace SoundShare.App.Controls;

public sealed class LevelMeter : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value),
        typeof(double),
        typeof(LevelMeter),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsActiveProperty = DependencyProperty.Register(
        nameof(IsActive),
        typeof(bool),
        typeof(LevelMeter),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Brush TrackBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF)));

    private static readonly Brush FillBrush = Freeze(new LinearGradientBrush(
        Color.FromRgb(0x5E, 0xEA, 0xD4),
        Color.FromRgb(0x38, 0xBD, 0xF8),
        new Point(0, 0),
        new Point(1, 0)));

    private static readonly Brush MutedFillBrush = Freeze(new LinearGradientBrush(
        Color.FromRgb(0x94, 0xA3, 0xB8),
        Color.FromRgb(0x64, 0x74, 0x8B),
        new Point(0, 0),
        new Point(1, 0)));

    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public bool IsActive
    {
        get => (bool)GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    public LevelMeter()
    {
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        var radius = height / 2.0;
        drawingContext.DrawRoundedRectangle(TrackBrush, null, new Rect(0, 0, width, height), radius, radius);

        var value = Math.Clamp(Value, 0.0, 1.0);
        if (!IsActive || value <= 0.004)
        {
            return;
        }

        var shaped = Math.Pow(value, 0.65);
        var fillWidth = Math.Max(height, shaped * width);
        drawingContext.DrawRoundedRectangle(IsEnabled ? FillBrush : MutedFillBrush, null, new Rect(0, 0, fillWidth, height), radius, radius);
    }

    private static Brush Freeze(Brush brush)
    {
        brush.Freeze();
        return brush;
    }
}
