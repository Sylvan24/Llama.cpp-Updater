using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace LlamaUpdater;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        // Rendering choices are process-wide and must be set before the first window exists.
        var settings = AppSettings.Current;
        if (settings.Render == RenderMode.Software) RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
        if (settings.FrameRate > 0)
            Timeline.DesiredFrameRateProperty.OverrideMetadata(typeof(Timeline), new FrameworkPropertyMetadata { DefaultValue = settings.FrameRate });

        base.OnStartup(e);
        // Last line of defence: log and report instead of vanishing.
        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
            var log = Log(args.Exception);
            var nl = Environment.NewLine;
            MessageBox.Show($"发生未预期的错误，操作已中止，程序会继续运行。{nl}{nl}{args.Exception.Message}{nl}{nl}详情已写入：{log}",
                "llama.cpp 更新器", MessageBoxButton.OK, MessageBoxImage.Warning);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) => { if (args.ExceptionObject is Exception ex) Log(ex); };
        TaskScheduler.UnobservedTaskException += (_, args) => { Log(args.Exception); args.SetObserved(); };
        Appearance.Initialize();
    }

    /// <summary>Starts a fresh copy of the app and closes this one (for settings that only apply at startup).</summary>
    public static void Restart()
    {
        if (Environment.ProcessPath is { } exe && exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = AppContext.BaseDirectory });
        Current.Shutdown();
    }

    static string Log(Exception exception)
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LlamaUpdater", "crash.txt");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.AppendAllText(path, $"{DateTimeOffset.Now:O}  v{typeof(App).Assembly.GetName().Version}{Environment.NewLine}{exception}{Environment.NewLine}{Environment.NewLine}");
        }
        catch (IOException) { }
        return path;
    }
}
