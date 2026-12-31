using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using SoundShare.App.ViewModels;

namespace SoundShare.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private bool _syncingPassword;

    public MainWindow()
    {
        InitializeComponent();
        _viewModel = new MainViewModel();
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        DataContext = _viewModel;
    }

    protected override void OnClosed(EventArgs e)
    {
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.Dispose();
        base.OnClosed(e);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_syncingPassword)
        {
            return;
        }

        if (e.PropertyName == nameof(MainViewModel.RelayPin) && HostPasswordBox.Visibility == Visibility.Visible)
        {
            SyncPasswordBox(HostPasswordBox, _viewModel.RelayPin);
        }
        else if (e.PropertyName == nameof(MainViewModel.ClientPassword) && ClientPasswordBox.Visibility == Visibility.Visible)
        {
            SyncPasswordBox(ClientPasswordBox, _viewModel.ClientPassword);
        }
    }

    private void SyncPasswordBox(System.Windows.Controls.PasswordBox box, string value)
    {
        if (box.Password == value)
        {
            return;
        }

        _syncingPassword = true;
        try
        {
            box.Password = value;
        }
        finally
        {
            _syncingPassword = false;
        }
    }

    private void OnHostPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingPassword)
        {
            return;
        }

        _syncingPassword = true;
        try
        {
            _viewModel.RelayPin = HostPasswordBox.Password;
        }
        finally
        {
            _syncingPassword = false;
        }
    }

    private void OnToggleHostPasswordClick(object sender, RoutedEventArgs e)
    {
        var show = HostShowPasswordToggle.IsChecked == true;
        HostShowPasswordToggle.Content = show ? "Hide" : "Show";

        if (show)
        {
            HostPasswordTextBox.Visibility = Visibility.Visible;
            HostPasswordBox.Visibility = Visibility.Collapsed;
        }
        else
        {
            SyncPasswordBox(HostPasswordBox, _viewModel.RelayPin);
            HostPasswordBox.Visibility = Visibility.Visible;
            HostPasswordTextBox.Visibility = Visibility.Collapsed;
        }
    }

    private void OnClientPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingPassword)
        {
            return;
        }

        _syncingPassword = true;
        try
        {
            _viewModel.ClientPassword = ClientPasswordBox.Password;
        }
        finally
        {
            _syncingPassword = false;
        }
    }

    private void OnToggleClientPasswordClick(object sender, RoutedEventArgs e)
    {
        var show = ClientShowPasswordToggle.IsChecked == true;
        ClientShowPasswordToggle.Content = show ? "Hide" : "Show";

        if (show)
        {
            ClientPasswordTextBox.Visibility = Visibility.Visible;
            ClientPasswordBox.Visibility = Visibility.Collapsed;
        }
        else
        {
            SyncPasswordBox(ClientPasswordBox, _viewModel.ClientPassword);
            ClientPasswordBox.Visibility = Visibility.Visible;
            ClientPasswordTextBox.Visibility = Visibility.Collapsed;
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

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
