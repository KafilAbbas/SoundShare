using System.Windows;
using System.Windows.Media;
using SoundShare.Engine.Spatial;

namespace SoundShare.App.Controls;

/// <summary>
/// Miniature overhead radar showing the listener and active virtual speaker positions
/// (ear-level bed speakers in teal, elevated height speakers in sky blue).
/// </summary>
public sealed class SpatialStageView : FrameworkElement
{
    public static readonly DependencyProperty ModeProperty = DependencyProperty.Register(
        nameof(Mode),
        typeof(SpatialMode),
        typeof(SpatialStageView),
        new FrameworkPropertyMetadata(SpatialMode.Virtual714, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsSpatialEnabledProperty = DependencyProperty.Register(
        nameof(IsSpatialEnabled),
        typeof(bool),
        typeof(SpatialStageView),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty RoomSizeProperty = DependencyProperty.Register(
        nameof(RoomSize),
        typeof(double),
        typeof(SpatialStageView),
        new FrameworkPropertyMetadata(0.35, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Pen RingPen = FreezePen(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF), 1.0);
    private static readonly Pen HeightRingPen = FreezePen(Color.FromArgb(0x36, 0x38, 0xBD, 0xF8), 1.0, dashed: true);
    private static readonly Pen CrossPen = FreezePen(Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF), 1.0);
    private static readonly Brush BedBrush = FreezeBrush(Color.FromRgb(0x5E, 0xEA, 0xD4));
    private static readonly Brush HeightBrush = FreezeBrush(Color.FromRgb(0x38, 0xBD, 0xF8));
    private static readonly Brush InactiveBrush = FreezeBrush(Color.FromArgb(0x55, 0x64, 0x74, 0x8B));
    private static readonly Brush HeadBrush = FreezeBrush(Color.FromRgb(0xE2, 0xE8, 0xF0));
    private static readonly Brush RoomHaloBrush = FreezeBrush(Color.FromArgb(0x1A, 0x5E, 0xEA, 0xD4));
    private static readonly Brush HeightGlowBrush = FreezeBrush(Color.FromArgb(0x40, 0x38, 0xBD, 0xF8));

    public SpatialStageView()
    {
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;
    }

    public SpatialMode Mode
    {
        get => (SpatialMode)GetValue(ModeProperty);
        set => SetValue(ModeProperty, value);
    }

    public bool IsSpatialEnabled
    {
        get => (bool)GetValue(IsSpatialEnabledProperty);
        set => SetValue(IsSpatialEnabledProperty, value);
    }

    public double RoomSize
    {
        get => (double)GetValue(RoomSizeProperty);
        set => SetValue(RoomSizeProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 10 || h <= 10)
        {
            return;
        }

        var center = new Point(w * 0.5, h * 0.52);
        var maxR = Math.Min(w, h) * 0.40;
        var active = IsSpatialEnabled && Mode != SpatialMode.Off;

        if (active && RoomSize > 0.01)
        {
            var haloR = maxR * (0.55 + 0.52 * Math.Clamp(RoomSize, 0.0, 1.0));
            dc.DrawEllipse(RoomHaloBrush, null, center, haloR, haloR);
        }

        // Crosshairs + ear-level outer ring + inner height ring.
        dc.DrawLine(CrossPen, new Point(center.X - maxR, center.Y), new Point(center.X + maxR, center.Y));
        dc.DrawLine(CrossPen, new Point(center.X, center.Y - maxR), new Point(center.X, center.Y + maxR));
        dc.DrawEllipse(null, RingPen, center, maxR, maxR);
        dc.DrawEllipse(null, HeightRingPen, center, maxR * 0.62, maxR * 0.62);

        // Listener head + nose indicator pointing forward (up).
        dc.DrawEllipse(HeadBrush, null, center, 6.0, 7.0);
        var nose = new StreamGeometry();
        using (var ctx = nose.Open())
        {
            ctx.BeginFigure(new Point(center.X - 3.0, center.Y - 6.0), true, true);
            ctx.LineTo(new Point(center.X, center.Y - 11.0), true, false);
            ctx.LineTo(new Point(center.X + 3.0, center.Y - 6.0), true, false);
        }
        nose.Freeze();
        dc.DrawGeometry(HeadBrush, null, nose);

        var speakers = VirtualSpeakerLayouts.ForMode(Mode);
        foreach (var sp in speakers)
        {
            var isHeight = sp.ElevationDeg > 10f;
            var r = isHeight ? maxR * 0.62 : maxR;
            var rad = (sp.AzimuthDeg - 90.0) * (Math.PI / 180.0);
            var pt = new Point(center.X + Math.Cos(rad) * r, center.Y + Math.Sin(rad) * r);

            if (!active)
            {
                dc.DrawEllipse(InactiveBrush, null, pt, 3.8, 3.8);
                continue;
            }

            if (isHeight)
            {
                dc.DrawEllipse(HeightGlowBrush, null, pt, 7.5, 7.5);
                dc.DrawEllipse(HeightBrush, null, pt, 4.2, 4.2);
            }
            else
            {
                dc.DrawEllipse(BedBrush, null, pt, 4.5, 4.5);
            }
        }
    }

    private static Brush FreezeBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Pen FreezePen(Color color, double thickness, bool dashed = false)
    {
        var brush = FreezeBrush(color);
        var pen = new Pen(brush, thickness);
        if (dashed)
        {
            pen.DashStyle = new DashStyle(new[] { 3.0, 3.0 }, 0);
        }
        pen.Freeze();
        return pen;
    }
}
