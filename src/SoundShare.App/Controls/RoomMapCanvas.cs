using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using SoundShare.App.ViewModels;
using SoundShare.Engine.Spatial;

namespace SoundShare.App.Controls;

/// <summary>
/// Interactive 3D-perspective room diagram for placing local speakers and Wi-Fi
/// phones/tablets around the listener (Left/Right X, Front/Rear Y, Top/Bottom Z).
/// Supports drag-and-drop repositioning, role color coding, elevation drop-lines,
/// and live delay/ping indicators.
/// </summary>
public sealed class RoomMapCanvas : FrameworkElement
{
    public static readonly DependencyProperty NodesProperty =
        DependencyProperty.Register(
            nameof(Nodes),
            typeof(ObservableCollection<RoomNodeViewModel>),
            typeof(RoomMapCanvas),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnNodesChanged));

    public static readonly DependencyProperty SelectedNodeProperty =
        DependencyProperty.Register(
            nameof(SelectedNode),
            typeof(RoomNodeViewModel),
            typeof(RoomMapCanvas),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Brush BgBrush = new SolidColorBrush(Color.FromRgb(11, 16, 26));
    private static readonly Brush FloorBrush = new SolidColorBrush(Color.FromArgb(40, 94, 234, 212));
    private static readonly Pen GridPen = new(new SolidColorBrush(Color.FromArgb(30, 255, 255, 255)), 1);
    private static readonly Pen CeilingPen = new(new SolidColorBrush(Color.FromArgb(45, 56, 189, 248)), 1) { DashStyle = DashStyles.Dash };
    private static readonly Pen PillarPen = new(new SolidColorBrush(Color.FromArgb(35, 148, 163, 184)), 1);
    private static readonly Brush ListenerBrush = new SolidColorBrush(Color.FromRgb(236, 242, 251));
    private static readonly Brush WifiBrush = new SolidColorBrush(Color.FromRgb(94, 234, 212));
    private static readonly Brush LocalBrush = new SolidColorBrush(Color.FromRgb(56, 189, 248));
    private static readonly Brush HeightBrush = new SolidColorBrush(Color.FromRgb(192, 132, 252));
    private static readonly Brush SubBrush = new SolidColorBrush(Color.FromRgb(251, 191, 36));
    private static readonly Brush PingBrush = new SolidColorBrush(Color.FromRgb(251, 113, 133));
    private static readonly Brush DimTextBrush = new SolidColorBrush(Color.FromRgb(148, 163, 184));
    private static readonly Brush TextBrush = new SolidColorBrush(Color.FromRgb(236, 242, 251));
    private static readonly Typeface LabelFont = new("Segoe UI");

    private RoomNodeViewModel? _dragging;

    public RoomMapCanvas()
    {
        ClipToBounds = true;
        Cursor = Cursors.Hand;
    }

    public ObservableCollection<RoomNodeViewModel>? Nodes
    {
        get => (ObservableCollection<RoomNodeViewModel>?)GetValue(NodesProperty);
        set => SetValue(NodesProperty, value);
    }

    public RoomNodeViewModel? SelectedNode
    {
        get => (RoomNodeViewModel?)GetValue(SelectedNodeProperty);
        set => SetValue(SelectedNodeProperty, value);
    }

    public event Action<RoomNodeViewModel, float, float>? NodeDragged;

    public event Action<RoomNodeViewModel>? NodeDragCompleted;

    private static void OnNodesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var canvas = (RoomMapCanvas)d;
        if (e.OldValue is ObservableCollection<RoomNodeViewModel> oldCol)
        {
            oldCol.CollectionChanged -= canvas.OnCollectionChanged;
            foreach (var item in oldCol)
            {
                item.PropertyChanged -= canvas.OnNodePropertyChanged;
            }
        }
        if (e.NewValue is ObservableCollection<RoomNodeViewModel> newCol)
        {
            newCol.CollectionChanged += canvas.OnCollectionChanged;
            foreach (var item in newCol)
            {
                item.PropertyChanged += canvas.OnNodePropertyChanged;
            }
        }
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
        {
            foreach (RoomNodeViewModel item in e.OldItems)
            {
                item.PropertyChanged -= OnNodePropertyChanged;
            }
        }
        if (e.NewItems is not null)
        {
            foreach (RoomNodeViewModel item in e.NewItems)
            {
                item.PropertyChanged += OnNodePropertyChanged;
            }
        }
        InvalidateVisual();
    }

    private void OnNodePropertyChanged(object? sender, PropertyChangedEventArgs e) => InvalidateVisual();

    private Rect GetRoomBounds()
    {
        var padX = 48.0;
        var padTop = 52.0;
        var padBottom = 42.0;
        var w = Math.Max(80.0, ActualWidth - padX * 2);
        var h = Math.Max(80.0, ActualHeight - padTop - padBottom);
        var side = Math.Min(w, h);
        return new Rect((ActualWidth - side) / 2.0, padTop + (h - side) / 2.0, side, side);
    }

    private Point Project(RoomCoordinate coord, Rect floor)
    {
        // Floor coordinates: X (-1..+1 left..right), Y (-1..+1 rear..front)
        var fx = floor.Left + (coord.X + 1.0) * 0.5 * floor.Width;
        var fy = floor.Top + (1.0 - (coord.Y + 1.0) * 0.5) * floor.Height;
        // Subtle 3D elevation lift toward top + gentle perspective squeeze for height/sub.
        var elevOffset = -coord.Z * 26.0;
        return new Point(fx, fy + elevOffset);
    }

    protected override void OnRender(DrawingContext dc)
    {
        var full = new Rect(0, 0, ActualWidth, ActualHeight);
        dc.DrawRoundedRectangle(BgBrush, GridPen, full, 14, 14);

        var floor = GetRoomBounds();
        var ceiling = new Rect(floor.Left + 18, floor.Top - 26, Math.Max(20, floor.Width - 36), Math.Max(20, floor.Height - 20));

        // 3D wireframe box (floor + ceiling + 4 vertical corner lines).
        dc.DrawRoundedRectangle(FloorBrush, GridPen, floor, 12, 12);
        dc.DrawRoundedRectangle(null, CeilingPen, ceiling, 10, 10);
        dc.DrawLine(PillarPen, floor.TopLeft, ceiling.TopLeft);
        dc.DrawLine(PillarPen, floor.TopRight, ceiling.TopRight);
        dc.DrawLine(PillarPen, floor.BottomLeft, ceiling.BottomLeft);
        dc.DrawLine(PillarPen, floor.BottomRight, ceiling.BottomRight);

        // Crosshair axes.
        var center = new Point(floor.Left + floor.Width / 2.0, floor.Top + floor.Height / 2.0);
        dc.DrawLine(GridPen, new Point(floor.Left, center.Y), new Point(floor.Right, center.Y));
        dc.DrawLine(GridPen, new Point(center.X, floor.Top), new Point(center.X, floor.Bottom));

        // Cardinal labels.
        DrawCenteredText(dc, "FRONT (TV / Screen)", new Point(center.X, floor.Top - 40), 10.5, DimTextBrush);
        DrawCenteredText(dc, "REAR / BACK", new Point(center.X, floor.Bottom + 10), 10.5, DimTextBrush);
        DrawCenteredText(dc, "LEFT", new Point(floor.Left - 26, center.Y - 7), 10, DimTextBrush);
        DrawCenteredText(dc, "RIGHT", new Point(floor.Right + 26, center.Y - 7), 10, DimTextBrush);

        // Listener head at center.
        dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(40, 236, 242, 251)), new Pen(ListenerBrush, 1.5), center, 16, 16);
        dc.DrawEllipse(ListenerBrush, null, new Point(center.X, center.Y - 6), 3.5, 3.5);
        DrawCenteredText(dc, "YOU", new Point(center.X, center.Y + 18), 9, DimTextBrush);

        if (Nodes is null)
        {
            return;
        }

        foreach (var node in Nodes)
        {
            var coord = new RoomCoordinate(node.X, node.Y, node.Z);
            var ground = Project(new RoomCoordinate(node.X, node.Y, 0f), floor);
            var pt = Project(coord, floor);

            // Elevation drop-line when Top/Height or Bottom/Sub.
            if (MathF.Abs(node.Z) > 0.15f)
            {
                dc.DrawLine(new Pen(DimTextBrush, 1) { DashStyle = DashStyles.Dot }, ground, pt);
                dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(70, 255, 255, 255)), null, ground, 5, 3);
            }

            var fill = node.IsPinging
                ? PingBrush
                : node.Role == OutputRole.Height
                    ? HeightBrush
                    : node.Role == OutputRole.Sub
                        ? SubBrush
                        : node.IsRelayClient
                            ? WifiBrush
                            : LocalBrush;

            var isSelected = ReferenceEquals(node, SelectedNode);
            var radius = isSelected ? 15.0 : 12.0;
            if (isSelected || node.IsPinging)
            {
                dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(55, 255, 255, 255)), new Pen(fill, 2), pt, radius + 6, radius + 6);
            }

            dc.DrawEllipse(fill, new Pen(new SolidColorBrush(Color.FromRgb(10, 13, 20)), 2), pt, radius, radius);

            var tag = node.Role switch
            {
                OutputRole.Height => "▲",
                OutputRole.Sub => "▼",
                _ => node.IsRelayClient ? "W" : "L"
            };
            DrawCenteredText(dc, tag, new Point(pt.X, pt.Y - 7), 10.5, Brushes.Black);

            var caption = $"{node.Label} ({node.DelayMs} ms)";
            DrawCenteredText(dc, caption, new Point(pt.X, pt.Y + radius + 3), 10, isSelected ? TextBrush : DimTextBrush);
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (Nodes is null)
        {
            return;
        }

        var pos = e.GetPosition(this);
        var floor = GetRoomBounds();
        RoomNodeViewModel? hit = null;
        var bestDist = 26.0;

        foreach (var node in Nodes)
        {
            var pt = Project(new RoomCoordinate(node.X, node.Y, node.Z), floor);
            var dist = (pt - pos).Length;
            if (dist < bestDist)
            {
                bestDist = dist;
                hit = node;
            }
        }

        if (hit is not null)
        {
            SelectedNode = hit;
            _dragging = hit;
            CaptureMouse();
            e.Handled = true;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_dragging is null)
        {
            return;
        }

        var pos = e.GetPosition(this);
        var floor = GetRoomBounds();
        var x = (float)Math.Clamp(((pos.X - floor.Left) / floor.Width) * 2.0 - 1.0, -1.0, 1.0);
        var y = (float)Math.Clamp((1.0 - (pos.Y - floor.Top) / floor.Height) * 2.0 - 1.0, -1.0, 1.0);
        NodeDragged?.Invoke(_dragging, x, y);
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_dragging is not null)
        {
            var finished = _dragging;
            _dragging = null;
            ReleaseMouseCapture();
            NodeDragCompleted?.Invoke(finished);
        }
    }

    private void DrawCenteredText(DrawingContext dc, string text, Point center, double size, Brush brush)
    {
        var formatted = new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            LabelFont,
            size,
            brush,
            VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawText(formatted, new Point(center.X - formatted.Width / 2.0, center.Y));
    }
}
