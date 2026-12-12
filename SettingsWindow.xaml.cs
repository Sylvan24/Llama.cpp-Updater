using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Wpf.Ui.Controls;

namespace LlamaUpdater;

public partial class SettingsWindow : FluentWindow
{
    readonly string packageFolder;
    readonly RenderMode startRender = AppSettings.Current.Render;
    readonly int startFrameRate = AppSettings.Current.FrameRate;
    bool loading = true;
    CancellationTokenSource? test;

    static AppSettings S => AppSettings.Current;

    internal SettingsWindow(string packageFolder)
    {
        InitializeComponent();
        this.packageFolder = packageFolder;
        Appearance.Attach(this, Shell);
        Fill();
        Closed += (_, _) => test?.Cancel();
    }

    void Fill()
    {
        loading = true;
        ThemeBox.SelectedIndex = (int)S.Theme;
        ColorBox.SelectedIndex = (int)S.Color;
        MotionBox.SelectedIndex = (int)S.Motion;
        RenderBox.SelectedIndex = (int)S.Render;
        FrameBox.SelectedIndex = FrameBox.Items.Cast<ComboBoxItem>().ToList().FindIndex(i => int.Parse((string)i.Tag) == S.FrameRate) is var f && f >= 0 ? f : 0;
        UpdateBox.SelectedIndex = (int)S.Update;
        ProxyBox.SelectedIndex = (int)S.Proxy;
        ProxyAddressBox.Text = S.ProxyAddress;
        ThreadSlider.Value = S.DownloadThreads;
        DeleteBox.IsChecked = S.DeletePackages;
        loading = false;
        Hints();
    }

    void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!Motion.Enabled) return;
        int i = 0;
        foreach (UIElement child in Body.Children) Motion.Enter(child, Motion.Stagger ? Math.Min(i++, 14) * 18 : 0, 10, 320);
    }

    void Hints()
    {
        MotionHint.Text = S.Motion switch
        {
            MotionLevel.Full => "全部动画：列表逐项入场、背景光晕流动、页面过渡",
            MotionLevel.Reduced => "只保留简短的淡入，背景静止，不做逐项入场",
            _ => "不播放任何动画，界面即时切换"
        };
        ProxyCustom.Visibility = S.Proxy == ProxyMode.Custom ? Visibility.Visible : Visibility.Collapsed;
        ProxyHint.Text = Net.Describe(S) + " · 所有请求（版本列表、下载、翻译、自更新）都走这里";
        ThreadText.Text = $"{S.DownloadThreads}";
        PackageHint.Text = S.DeletePackages
            ? "解压后删除下载的 zip，节省磁盘空间"
            : $"保留到 {packageFolder}\\<版本号>";
        OpenPackagesButton.Visibility = !S.DeletePackages && Directory.Exists(packageFolder) ? Visibility.Visible : Visibility.Collapsed;
        bool restart = S.Render != startRender || S.FrameRate != startFrameRate;
        RestartBar.IsOpen = restart;
        RestartButton.Visibility = restart ? Visibility.Visible : Visibility.Collapsed;
    }

    void Changed(object sender, RoutedEventArgs e)
    {
        if (loading) return;
        S.Theme = (ThemeStyle)Math.Max(0, ThemeBox.SelectedIndex);
        S.Color = (ColorMode)Math.Max(0, ColorBox.SelectedIndex);
        S.Motion = (MotionLevel)Math.Max(0, MotionBox.SelectedIndex);
        S.Render = (RenderMode)Math.Max(0, RenderBox.SelectedIndex);
        S.FrameRate = FrameBox.SelectedItem is ComboBoxItem { Tag: string tag } ? int.Parse(tag) : 0;
        S.Update = (UpdateMode)Math.Max(0, UpdateBox.SelectedIndex);
        S.Proxy = (ProxyMode)Math.Max(0, ProxyBox.SelectedIndex);
        S.DeletePackages = DeleteBox.IsChecked == true;
        S.Save();
        TestResult.Visibility = Visibility.Collapsed;
        Hints();
    }

    void ThreadsChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (loading) return;
        S.DownloadThreads = (int)Math.Round(ThreadSlider.Value);
        S.Save();
        Hints();
    }

    void ProxyAddressCommitted(object sender, RoutedEventArgs e) => CommitProxy();

    void ProxyAddressKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) CommitProxy();
    }

    bool CommitProxy()
    {
        var text = ProxyAddressBox.Text.Trim();
        var valid = text.Length == 0 || AppSettings.ParseProxy(text) is not null;
        if (valid && text != S.ProxyAddress)
        {
            S.ProxyAddress = text;
            S.Save();
            Hints();
        }
        if (!valid) ShowResult("地址格式不对：应为 主机:端口，或 http:// / socks5:// 开头", false);
        return valid;
    }

    async void TestClicked(object sender, RoutedEventArgs e)
    {
        if (!CommitProxy()) return;
        test?.Cancel();
        var cts = test = new CancellationTokenSource();
        TestButton.IsEnabled = false;
        ShowResult("正在连接 github.com …", null);
        try { ShowResult(await Net.Test(S, cts.Token), true); }
        catch (Exception ex) when (!cts.IsCancellationRequested)
        {
            var reason = ex is TaskCanceledException ? "连接超时" : (ex.InnerException ?? ex).Message;
            ShowResult("连接失败：" + reason, false);
        }
        catch (Exception) { }
        finally { if (test == cts) TestButton.IsEnabled = true; }
    }

    void ShowResult(string text, bool? ok)
    {
        TestResult.Text = (ok switch { true => "✓ ", false => "✕ ", _ => "" }) + text;
        TestResult.Foreground = (System.Windows.Media.Brush)FindResource(ok switch
        {
            true => "SystemFillColorSuccessBrush",
            false => "SystemFillColorCriticalBrush",
            _ => "TextFillColorSecondaryBrush"
        });
        TestResult.Visibility = Visibility.Visible;
    }

    void OpenPackagesClicked(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{packageFolder}\"") { UseShellExecute = true }); } catch (Exception) { }
    }

    async void ResetClicked(object sender, RoutedEventArgs e)
    {
        var box = new Wpf.Ui.Controls.MessageBox
        {
            Title = "恢复默认设置", Content = "外观、更新、网络和安装选项都会恢复为默认值。",
            PrimaryButtonText = "恢复默认", CloseButtonText = "取消", Owner = this
        };
        if (await box.ShowDialogAsync() != Wpf.Ui.Controls.MessageBoxResult.Primary) return;
        var d = new AppSettings();
        S.Theme = d.Theme; S.Color = d.Color; S.Motion = d.Motion; S.Render = d.Render; S.FrameRate = d.FrameRate;
        S.Update = d.Update; S.Proxy = d.Proxy; S.ProxyAddress = d.ProxyAddress; S.DownloadThreads = d.DownloadThreads;
        S.DeletePackages = d.DeletePackages;
        S.Save();
        Fill();
    }

    void RestartClicked(object sender, RoutedEventArgs e)
    {
        if (Owner is MainWindow { IsBusy: true })
        {
            RestartBar.Severity = InfoBarSeverity.Warning;
            RestartBar.Message = "正在下载或安装，完成后再重启";
            return;
        }
        App.Restart();
    }

    void DoneClicked(object sender, RoutedEventArgs e)
    {
        CommitProxy();
        Close();
    }
}
