using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace SoundShare.App;

public partial class App : Application
{
    public App()
    {
        DispatcherUnhandledException += OnUnhandledException;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var tuneIndex = Array.IndexOf(e.Args, "--screenshot-tune");
        if (tuneIndex >= 0 && tuneIndex + 1 < e.Args.Length)
        {
            var tunePath = e.Args[tuneIndex + 1];
            var engine = new SoundShare.Engine.Audio.FanOutEngine();
            var targets = new List<(string Id, string Name)>
            {
                ("a", "Speakers (Realtek(R) Audio)"),
                ("b", "Headphones (Kafil's Redmi Buds 5C)")
            };
            var tune = new CalibrationWindow(targets, engine);
            MainWindow = tune;
            tune.Show();

            if (e.Args.Contains("--manual", StringComparer.OrdinalIgnoreCase)
                && tune.DataContext is ViewModels.CalibrationViewModel tuneVm)
            {
                tuneVm.IsManual = true;
            }

            var tuneTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1400) };
            tuneTimer.Tick += (_, _) =>
            {
                tuneTimer.Stop();
                try
                {
                    SaveSnapshot(tune, tunePath);
                }
                catch (Exception ex)
                {
                    File.WriteAllText(tunePath + ".error.txt", ex.ToString());
                }
                tune.Close();
                engine.Dispose();
                Shutdown();
            };
            tuneTimer.Start();
            return;
        }

        var roomIndex = Array.IndexOf(e.Args, "--screenshot-room");
        if (roomIndex >= 0 && roomIndex + 1 < e.Args.Length)
        {
            var roomPath = e.Args[roomIndex + 1];
            var engine = new SoundShare.Engine.Audio.FanOutEngine();
            var settings = Services.AppSettings.Load();
            var room = new RoomCalibrationWindow(engine, settings);
            MainWindow = room;
            room.Show();

            var roomTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
            roomTimer.Tick += (_, _) =>
            {
                roomTimer.Stop();
                try
                {
                    SaveSnapshot(room, roomPath);
                }
                catch (Exception ex)
                {
                    File.WriteAllText(roomPath + ".error.txt", ex.ToString());
                }
                room.Close();
                engine.Dispose();
                Shutdown();
            };
            roomTimer.Start();
            return;
        }

        var checkIndex = Array.IndexOf(e.Args, "--check-default");
        if (checkIndex >= 0 && checkIndex + 1 < e.Args.Length)
        {
            var devices = SoundShare.Engine.Audio.AudioDeviceCatalog.EnumerateRenderDevices(out var defaultId);
            var name = devices.FirstOrDefault(d => string.Equals(d.Id, defaultId, StringComparison.OrdinalIgnoreCase))?.Name ?? "(none)";
            var ok = defaultId is not null
                     && Services.DefaultDeviceSwitcher.TrySetDefault(defaultId, Services.DefaultDeviceSwitcher.MultimediaRole, out var error)
                     && error is null;
            File.WriteAllText(e.Args[checkIndex + 1], $"defaultId={defaultId}\ndefaultName={name}\nok={ok}\n");
            Shutdown();
            return;
        }

        var window = new MainWindow();
        MainWindow = window;
        window.Show();

        if (e.Args.Contains("--demo", StringComparer.OrdinalIgnoreCase)
            && window.DataContext is ViewModels.MainViewModel demoVm)
        {
            demoVm.ArmDemo();
        }

        var pageIndex = Array.IndexOf(e.Args, "--page");
        if (pageIndex >= 0 && pageIndex + 1 < e.Args.Length
            && window.DataContext is ViewModels.MainViewModel pageVm)
        {
            var pageName = e.Args[pageIndex + 1].Trim().ToLowerInvariant();
            pageVm.NavigateTo(pageName switch
            {
                "sound" or "eq" or "3d" => ViewModels.AppPage.Sound,
                "network" or "wifi" or "relay" or "clients" => ViewModels.AppPage.Network,
                "system" or "stats" or "telemetry" => ViewModels.AppPage.Telemetry,
                _ => ViewModels.AppPage.Outputs
            });
        }

        var index = Array.IndexOf(e.Args, "--screenshot");
        if (index < 0 || index + 1 >= e.Args.Length)
        {
            return;
        }

        var path = e.Args[index + 1];
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1600) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            try
            {
                SaveSnapshot(window, path);
            }
            catch (Exception ex)
            {
                File.WriteAllText(path + ".error.txt", ex.ToString());
            }
            window.Close();
            Shutdown();
        };
        timer.Start();
    }

    private static void SaveSnapshot(Window window, string path)
    {
        if (window.Content is not FrameworkElement root)
        {
            return;
        }

        root.UpdateLayout();

        var width = (int)Math.Ceiling(window.ActualWidth > 0 ? window.ActualWidth : root.ActualWidth);
        var height = (int)Math.Ceiling(window.ActualHeight > 0 ? window.ActualHeight : root.ActualHeight);
        if (width <= 0 || height <= 0)
        {
            return;
        }

        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));

        var folder = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(folder))
        {
            Directory.CreateDirectory(folder);
        }

        using var stream = File.Create(path);
        encoder.Save(stream);

        if (window.FindName("RefreshButton") is FrameworkElement refresh && window.FindName("ShellBorder") is FrameworkElement shell)
        {
            var refreshRight = refresh.TransformToAncestor(root).Transform(new Point(refresh.ActualWidth, 0)).X;
            var refreshTop = refresh.TransformToAncestor(root).Transform(new Point(0, 0)).Y;
            var shellRight = shell.TransformToAncestor(root).Transform(new Point(shell.ActualWidth, 0)).X;
            File.WriteAllText(path + ".bounds.txt", $"root={root.ActualWidth:0.0} shellRight={shellRight:0.0} refreshRight={refreshRight:0.0} refreshTop={refreshTop:0.0} refreshWidth={refresh.ActualWidth:0.0}");
        }
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(
            e.Exception.Message,
            "SoundShare",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }
}
