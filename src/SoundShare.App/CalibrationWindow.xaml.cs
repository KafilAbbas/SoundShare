using System.Windows;
using System.Windows.Input;
using SoundShare.App.ViewModels;
using SoundShare.Engine.Audio;

namespace SoundShare.App;

public partial class CalibrationWindow : Window
{
    private readonly CalibrationViewModel _viewModel;

    public CalibrationWindow(IEnumerable<(string Id, string Name)> targets, FanOutEngine engine)
    {
        InitializeComponent();
        _viewModel = new CalibrationViewModel(targets, engine);
        _viewModel.CloseRequested += Close;
        DataContext = _viewModel;
    }

    protected override void OnClosed(EventArgs e)
    {
        _viewModel.Dispose();
        base.OnClosed(e);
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
