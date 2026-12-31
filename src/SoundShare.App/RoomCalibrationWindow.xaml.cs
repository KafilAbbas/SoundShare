using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SoundShare.App.Services;
using SoundShare.App.ViewModels;
using SoundShare.Engine.Audio;

namespace SoundShare.App;

public partial class RoomCalibrationWindow : Window
{
    private readonly RoomCalibrationViewModel _viewModel;
    private bool _updatingSlider;

    public RoomCalibrationWindow(FanOutEngine engine, AppSettings settings)
    {
        InitializeComponent();
        _viewModel = new RoomCalibrationViewModel(engine, settings);
        DataContext = _viewModel;
    }

    protected override void OnClosed(EventArgs e)
    {
        _viewModel.Dispose();
        base.OnClosed(e);
    }

    private void OnNodeDragged(RoomNodeViewModel node, float x, float y)
    {
        _viewModel.OnNodeDragged(node, x, y);
    }

    private void OnNodeDragCompleted(RoomNodeViewModel node)
    {
        _viewModel.OnNodeDragCompleted(node);
    }

    private void OnLabelLostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox box)
        {
            _viewModel.ApplySelectedLabel(box.Text);
        }
    }

    private void OnDelaySliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        // Ignore programmatic Value updates when switching SelectedNode in the device list.
        if (_updatingSlider || !IsLoaded || (!DelaySlider.IsMouseOver && !DelaySlider.IsKeyboardFocusWithin))
        {
            return;
        }

        _updatingSlider = true;
        try
        {
            _viewModel.ApplySelectedDelay((int)Math.Round(e.NewValue));
        }
        finally
        {
            _updatingSlider = false;
        }
    }

    private void OnTitleBarMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        try
        {
            DragMove();
        }
        catch
        {
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
