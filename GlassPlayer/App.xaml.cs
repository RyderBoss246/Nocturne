using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;

namespace GlassPlayer;

public partial class App : Application
{
    public App()
    {
        DispatcherUnhandledException += (_, e) =>
        {
            Report(e.Exception);
            e.Handled = true;
            if (MainWindow == null || !MainWindow.IsVisible) Shutdown(); // failed while starting
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Report(e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => e.SetObserved();
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // a new version that has just been downloaded: take the old one's place, start again from there, and be done (Updates.cs)
        if (e.Args is ["--replace", var home, var process, var version] && int.TryParse(process, out int id))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var sign = TestMode.Background ? null : new Window
            {
                Title = "Nocturne", Width = 300, Height = 90, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, ShowActivated = false,
                WindowStartupLocation = WindowStartupLocation.CenterScreen, Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(12, 12, 15)),
                Content = new System.Windows.Controls.TextBlock { Text = "Updating Nocturne…", FontSize = 15, Foreground = System.Windows.Media.Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
            };
            sign?.Show();
            Task.Run(() => Updates.Replace(home, id, version)).ContinueWith(t => { if (t.Exception != null) Report(t.Exception.InnerException); Dispatcher.BeginInvoke(() => Shutdown()); });
            return;
        }
        new MainWindow().Show();
    }

    static void Report(Exception? ex)
    {
        string path = "";
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GlassPlayer");
            Directory.CreateDirectory(dir);
            path = Path.Combine(dir, "crash.log");
            File.AppendAllText(path, $"{DateTime.Now}\n{ex}\n\n");
        }
        catch { }
        if (TestMode.Background) return; // a test run never pops a box up over what you're doing
        MessageBox.Show("Nocturne ran into a problem:\n\n" + ex?.Message + (path.Length > 0 ? "\n\nDetails saved to:\n" + path : ""), "Nocturne");
    }
}
