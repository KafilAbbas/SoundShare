using System.Windows;
using System.Windows.Media;
using SoundShare.Engine.Models;

namespace SoundShare.App.Controls;

public sealed class KindIcon : FrameworkElement
{
    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(
        nameof(Kind),
        typeof(AudioEndpointKind),
        typeof(KindIcon),
        new FrameworkPropertyMetadata(AudioEndpointKind.Other, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty AccentProperty = DependencyProperty.Register(
        nameof(Accent),
        typeof(Brush),
        typeof(KindIcon),
        new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Geometry HeadphoneBand = Geometry.Parse("M4.2,15 L4.2,12 A7.8,7.8 0 0 1 19.8,12 L19.8,15");
    private static readonly Geometry MicBoom = Geometry.Parse("M20,18.6 C20,21.4 17.6,21.8 14.8,21.8");

    public KindIcon()
    {
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;
    }

    public AudioEndpointKind Kind
    {
        get => (AudioEndpointKind)GetValue(KindProperty);
        set => SetValue(KindProperty, value);
    }

    public Brush Accent
    {
        get => (Brush)GetValue(AccentProperty);
        set => SetValue(AccentProperty, value);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var scale = Math.Min(ActualWidth, ActualHeight) / 24.0;
        if (scale <= 0)
        {
            return;
        }

        var brush = Accent ?? Brushes.White;
        var pen = new Pen(brush, 1.7)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };

        drawingContext.PushTransform(new ScaleTransform(scale, scale));

        switch (Kind)
        {
            case AudioEndpointKind.Headphones:
            case AudioEndpointKind.BluetoothHeadphones:
                DrawHeadphones(drawingContext, brush, pen, false);
                break;
            case AudioEndpointKind.Headset:
                DrawHeadphones(drawingContext, brush, pen, true);
                break;
            case AudioEndpointKind.Speakers:
            case AudioEndpointKind.BluetoothSpeaker:
                DrawSpeaker(drawingContext, brush, pen);
                break;
            case AudioEndpointKind.Hdmi:
                DrawDisplay(drawingContext, pen);
                break;
            case AudioEndpointKind.Usb:
                DrawUsb(drawingContext, brush, pen);
                break;
            case AudioEndpointKind.Virtual:
                DrawChip(drawingContext, pen);
                break;
            default:
                drawingContext.DrawEllipse(null, pen, new Point(12, 12), 7, 7);
                drawingContext.DrawEllipse(brush, null, new Point(12, 12), 2.4, 2.4);
                break;
        }

        drawingContext.Pop();
    }

    private static void DrawHeadphones(DrawingContext dc, Brush brush, Pen pen, bool boom)
    {
        dc.DrawGeometry(null, pen, HeadphoneBand);
        dc.DrawRoundedRectangle(brush, null, new Rect(2.8, 13.2, 4.6, 7.6), 2.2, 2.2);
        dc.DrawRoundedRectangle(brush, null, new Rect(16.6, 13.2, 4.6, 7.6), 2.2, 2.2);

        if (boom)
        {
            dc.DrawGeometry(null, pen, MicBoom);
        }
    }

    private static void DrawSpeaker(DrawingContext dc, Brush brush, Pen pen)
    {
        dc.DrawRoundedRectangle(null, pen, new Rect(4, 2.6, 16, 18.8), 4, 4);
        dc.DrawEllipse(brush, null, new Point(12, 8.6), 2.4, 2.4);
        dc.DrawEllipse(null, pen, new Point(12, 16.2), 3.6, 3.6);
    }

    private static void DrawDisplay(DrawingContext dc, Pen pen)
    {
        dc.DrawRoundedRectangle(null, pen, new Rect(2.6, 4.6, 18.8, 12.4), 2.2, 2.2);
        dc.DrawLine(pen, new Point(12, 17), new Point(12, 20.4));
        dc.DrawLine(pen, new Point(8, 20.6), new Point(16, 20.6));
    }

    private static void DrawUsb(DrawingContext dc, Brush brush, Pen pen)
    {
        dc.DrawRoundedRectangle(null, pen, new Rect(8, 7.4, 8, 7.6), 2, 2);
        dc.DrawLine(pen, new Point(10.2, 7.4), new Point(10.2, 4.4));
        dc.DrawLine(pen, new Point(13.8, 7.4), new Point(13.8, 4.4));
        dc.DrawLine(pen, new Point(12, 15), new Point(12, 20.6));
        dc.DrawEllipse(brush, null, new Point(12, 20.9), 1.5, 1.5);
    }

    private static void DrawChip(DrawingContext dc, Pen pen)
    {
        dc.DrawRoundedRectangle(null, pen, new Rect(6, 6, 12, 12), 2.6, 2.6);
        dc.DrawRectangle(null, pen, new Rect(9.4, 9.4, 5.2, 5.2));

        var thin = new Pen(pen.Brush, 1.4) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        foreach (var offset in new[] { 9.4, 12.0, 14.6 })
        {
            dc.DrawLine(thin, new Point(offset, 2.6), new Point(offset, 6));
            dc.DrawLine(thin, new Point(offset, 18), new Point(offset, 21.4));
            dc.DrawLine(thin, new Point(2.6, offset), new Point(6, offset));
            dc.DrawLine(thin, new Point(18, offset), new Point(21.4, offset));
        }
    }
}
