using System.Windows;
using System.Windows.Input;
using SoundShare.App.ViewModels;

namespace SoundShare.App;

public partial class SpatialSandboxWindow : Window
{
    private readonly SpatialSandboxViewModel _viewModel;

    public SpatialSandboxWindow()
    {
        InitializeComponent();
        _viewModel = new SpatialSandboxViewModel();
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
