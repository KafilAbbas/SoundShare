using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using SoundShare.App.ViewModels;

namespace SoundShare.App.Controls;

/// <summary>
/// Interactive top-down X/Y 3D panner stage for dragging ADM audio objects
/// around the listener. Ring glow indicates Z elevation above the ear plane.
/// </summary>
public sealed class ObjectPannerCanvas : FrameworkElement
{
    public static readonly DependencyProperty ObjectsProperty = DependencyProperty.Register(
        nameof(Objects),
        typeof(ObservableCollection<SpatialObjectViewModel>),
        typeof(ObjectPannerCanvas),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnObjectsChanged));

    public static readonly DependencyProperty SelectedObjectProperty = DependencyProperty.Register(
        nameof(SelectedObject),
        typeof(SpatialObjectViewModel),
        typeof(ObjectPannerCanvas),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault | FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Brush StageBg = FreezeBrush(Color.FromArgb(0x28, 0x05, 0x0B, 0x14));
    private static readonly Pen OuterRingPen = FreezePen(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF), 1.0);
    private static readonly Pen InnerRingPen = FreezePen(Color.FromArgb(0x22, 0x38, 0xBD, 0xF8), 1.0, dashed: true);
    private static readonly Pen CrossPen = FreezePen(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF), 1.0);
    private static readonly Brush HeadBrush = FreezeBrush(Color.FromRgb(0xE2, 0xE8, 0xF0));
    private static readonly Brush DotBrush = FreezeBrush(Color.FromRgb(0x5E, 0xEA, 0xD4));
    private static readonly Brush HeightDotBrush = FreezeBrush(Color.FromRgb(0x38, 0xBD, 0xF8));
    private static readonly Brush MutedDotBrush = FreezeBrush(Color.FromRgb(0x64, 0x74, 0x8B));
    private static readonly Pen SelectedPen = FreezePen(Colors.White, 2.0);
    private static readonly Typeface LabelTypeface = new("Segoe UI Variable Display, Segoe UI");
    private static readonly Brush LabelBrush = FreezeBrush(Color.FromRgb(0xEC, 0xF2, 0xFB));

    private SpatialObjectViewModel? _dragging;

    public ObjectPannerCanvas()
    {
        Focusable = true;
        ClipToBounds = true;
        Cursor = Cursors.Cross;
    }

    public ObservableCollection<SpatialObjectViewModel>? Objects
    {
        get => (ObservableCollection<SpatialObjectViewModel>?)GetValue(ObjectsProperty);
        set => SetValue(ObjectsProperty, value);
    }

    public SpatialObjectViewModel? SelectedObject
    {
        get => (SpatialObjectViewModel?)GetValue(SelectedObjectProperty);
        set => SetValue(SelectedObjectProperty, value);
    }

    private static void OnObjectsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var view = (ObjectPannerCanvas)d;
        if (e.OldValue is ObservableCollection<SpatialObjectViewModel> oldCol)
        {
            oldCol.CollectionChanged -= view.OnCollectionChanged;
            foreach (var item in oldCol)
            {
                item.PropertyChanged -= view.OnItemPropertyChanged;
            }
        }

        if (e.NewValue is ObservableCollection<SpatialObjectViewModel> newCol)
        {
            newCol.CollectionChanged += view.OnCollectionChanged;
            foreach (var item in newCol)
            {
                item.PropertyChanged += view.OnItemPropertyChanged;
            }
        }

        view.InvalidateVisual();
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
        {
            foreach (SpatialObjectViewModel item in e.OldItems)
            {
                item.PropertyChanged -= OnItemPropertyChanged;
            }
        }

        if (e.NewItems is not null)
        {
            foreach (SpatialObjectViewModel item in e.NewItems)
            {
                item.PropertyChanged += OnItemPropertyChanged;
            }
        }

        InvalidateVisual();
    }

    private void OnItemPropertyChanged(object? sender, PropertyChangedEventArgs e) => InvalidateVisual();

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (Objects is null)
        {
            return;
        }

        var pos = e.GetPosition(this);
        SpatialObjectViewModel? hit = null;
        var bestDist = 20.0;

        foreach (var obj in Objects)
        {
            var pt = ToScreen(obj.X, obj.Y);
            var dist = (pt - pos).Length;
            if (dist < bestDist)
            {
                bestDist = dist;
                hit = obj;
            }
        }

        if (hit is not null)
        {
            SelectedObject = hit;
            _dragging = hit;
            CaptureMouse();
            e.Handled = true;
        }
        else if (SelectedObject is not null)
        {
            MoveObjectTo(SelectedObject, pos);
            _dragging = SelectedObject;
            CaptureMouse();
            e.Handled = true;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_dragging is null || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        MoveObjectTo(_dragging, e.GetPosition(this));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_dragging is not null)
        {
            _dragging = null;
            ReleaseMouseCapture();
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 20 || h <= 20)
        {
            return;
        }

        var rect = new Rect(0, 0, w, h);
        dc.DrawRoundedRectangle(StageBg, OuterRingPen, rect, 14, 14);

        var (cx, cy, radius) = GetGeometry();
        var center = new Point(cx, cy);

        dc.DrawLine(CrossPen, new Point(cx - radius, cy), new Point(cx + radius, cy));
        dc.DrawLine(CrossPen, new Point(cx, cy - radius), new Point(cx, cy + radius));
        dc.DrawEllipse(null, OuterRingPen, center, radius, radius);
        dc.DrawEllipse(null, InnerRingPen, center, radius * 0.55, radius * 0.55);

        // Listener head + forward nose cone.
        dc.DrawEllipse(HeadBrush, null, center, 8, 9.5);
        var nose = new StreamGeometry();
        using (var ctx = nose.Open())
        {
            ctx.BeginFigure(new Point(cx - 4, cy - 8), true, true);
            ctx.LineTo(new Point(cx, cy - 15), true, false);
            ctx.LineTo(new Point(cx + 4, cy - 8), true, false);
        }
        nose.Freeze();
        dc.DrawGeometry(HeadBrush, null, nose);

        var objects = Objects;
        if (objects is null)
        {
            return;
        }

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        foreach (var obj in objects)
        {
            var pt = ToScreen(obj.X, obj.Y);
            var isSelected = ReferenceEquals(obj, SelectedObject);
            var isElevated = obj.Z > 0.15;
            var fill = obj.Muted ? MutedDotBrush : isElevated ? HeightDotBrush : DotBrush;
            var dotR = 8.0 + Math.Clamp(obj.Size, 0.0, 1.0) * 6.0;

            if (isElevated && !obj.Muted)
            {
                dc.DrawEllipse(null, InnerRingPen, pt, dotR + 5.0, dotR + 5.0);
            }

            dc.DrawEllipse(fill, isSelected ? SelectedPen : null, pt, dotR, dotR);

            var label = new FormattedText(
                obj.Name,
                System.Globalization.CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                LabelTypeface,
                11,
                LabelBrush,
                dpi);
            dc.DrawText(label, new Point(pt.X - label.Width * 0.5, pt.Y + dotR + 4));
        }
    }

    private void MoveObjectTo(SpatialObjectViewModel obj, Point pos)
    {
        var (cx, cy, radius) = GetGeometry();
        if (radius <= 1)
        {
            return;
        }

        var x = Math.Clamp((pos.X - cx) / radius, -1.0, 1.0);
        var y = Math.Clamp((cy - pos.Y) / radius, -1.0, 1.0);
        obj.X = Math.Round(x, 2);
        obj.Y = Math.Round(y, 2);
    }

    private Point ToScreen(double x, double y)
    {
        var (cx, cy, radius) = GetGeometry();
        return new Point(cx + x * radius, cy - y * radius);
    }

    private (double Cx, double Cy, double Radius) GetGeometry()
    {
        var radius = Math.Max(10.0, Math.Min(ActualWidth, ActualHeight) * 0.41);
        return (ActualWidth * 0.5, ActualHeight * 0.5, radius);
    }

    private static Brush FreezeBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Pen FreezePen(Color color, double thickness, bool dashed = false)
    {
        var pen = new Pen(FreezeBrush(color), thickness);
        if (dashed)
        {
            pen.DashStyle = new DashStyle(new[] { 3.0, 3.0 }, 0);
        }
        pen.Freeze();
        return pen;
    }
}
