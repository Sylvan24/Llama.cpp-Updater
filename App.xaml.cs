using System.IO;
using System.Windows;
using System.Windows.Media;
using Wpf.Ui.Appearance;

namespace LlamaUpdater;

public partial class App : Application
{
    /// <summary>Raised after the light/dark theme switched and the badge palette was updated.</summary>
    public static event Action? ThemeApplied;

    protected override void OnStartup(StartupEventArgs e)
    {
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
        ApplicationThemeManager.ApplySystemTheme(true);
        ApplyPalette();
        ApplicationThemeManager.Changed += (_, _) =>
        {
            ApplyPalette();
            ThemeApplied?.Invoke();
        };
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

    static void ApplyPalette()
    {
        bool dark = ApplicationThemeManager.GetAppTheme() != ApplicationTheme.Light;
        void Set(string key, string color) =>
            Current.Resources[key] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color)!);
        Set("BadgeNvInk", dark ? "#A4DC4E" : "#3D6B00");
        Set("BadgeNvBack", dark ? "#2E76B900" : "#2476B900");
        Set("BadgeMoeInk", dark ? "#CDB3FF" : "#6236C4");
        Set("BadgeMoeBack", dark ? "#33A47BFF" : "#1F7B4FE0");
        Set("BadgeQwenInk", dark ? "#99CCFF" : "#1A5BA8");
        Set("BadgeQwenBack", dark ? "#333B8EEA" : "#1F3B8EEA");
        Set("CodeInk", dark ? "#F2BE85" : "#9A4A00");
    }
}
