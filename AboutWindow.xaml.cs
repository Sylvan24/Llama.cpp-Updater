using System.Windows;
using System.Windows.Media;
using Wpf.Ui.Controls;

namespace LlamaUpdater;

public partial class AboutWindow : FluentWindow
{
    readonly MarkdownRenderer renderer;
    readonly Func<AppRelease, Task<bool>> applyUpdate;
    AppRelease? newer;

    internal AboutWindow(MarkdownRenderer renderer, Func<AppRelease, Task<bool>> applyUpdate)
    {
        InitializeComponent();
        Appearance.Attach(this, Shell);
        this.renderer = renderer;
        this.applyUpdate = applyUpdate;
        VersionText.Text = $"版本 {SelfUpdate.CurrentText} · .NET 8 · WPF UI";
        UpdateModeBox.SelectedIndex = (int)AppSettings.Current.Update;
    }

    async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (Motion.Enabled)
        {
            Motion.Enter(Hero, 0, 10, 340);
            Motion.Enter(UpdateCards, 60, 10, 340);
            Motion.Enter(NotesCard, 120, 14, 380);
        }
        await Check();
    }

    async Task Check()
    {
        Ring.Visibility = Visibility.Visible;
        CheckButton.IsEnabled = false;
        UpdateButton.Visibility = Visibility.Collapsed;
        StateIcon.Symbol = SymbolRegular.ArrowSync24;
        StateTitle.Text = "正在检查更新…";
        StateDetail.Text = SelfUpdate.ProjectUrl;
        try
        {
            var latest = await SelfUpdate.Latest();
            newer = SelfUpdate.IsNewer(latest) ? latest : null;
            if (newer is not null)
            {
                StateIcon.Symbol = SymbolRegular.ArrowCircleDown24;
                StateTitle.Text = $"发现新版本 {newer.Tag}";
                StateDetail.Text = $"当前 {SelfUpdate.CurrentText} · 下载 {newer.Size / 1048576d:F0} MB · 完成后自动重启";
                UpdateButton.Visibility = Visibility.Visible;
            }
            else
            {
                StateIcon.Symbol = SymbolRegular.CheckmarkCircle24;
                StateTitle.Text = "已是最新版本";
                StateDetail.Text = latest is null ? "项目尚未发布任何版本" : $"最新发布 {latest.Tag} · 检查于 {DateTime.Now:HH:mm}";
            }
            try { NotesViewer.Document = Render(await SelfUpdate.Changelog(latest?.Tag)); }
            catch (Exception) { NotesViewer.Document = Render($"无法读取更新日志。\n\n[在浏览器中查看]({SelfUpdate.ProjectUrl}/releases)"); }
        }
        catch (Exception failure)
        {
            StateIcon.Symbol = SymbolRegular.ErrorCircle24;
            StateTitle.Text = "无法检查更新";
            StateDetail.Text = failure.Message;
            NotesViewer.Document = Render($"无法从 GitHub 读取更新日志。\n\n[在浏览器中查看]({SelfUpdate.ProjectUrl}/releases)");
        }
        finally
        {
            Ring.Visibility = Visibility.Collapsed;
            CheckButton.IsEnabled = true;
        }
    }

    System.Windows.Documents.FlowDocument Render(string markdown)
    {
        try { return renderer.Render(markdown); }
        catch (Exception) { return new System.Windows.Documents.FlowDocument(new System.Windows.Documents.Paragraph(new System.Windows.Documents.Run(markdown))); }
    }

    async void CheckClicked(object sender, RoutedEventArgs e) => await Check();

    async void UpdateClicked(object sender, RoutedEventArgs e)
    {
        if (newer is null) return;
        var release = newer;
        Close();
        await applyUpdate(release);
    }

    void ProjectClicked(object sender, RoutedEventArgs e)
    {
        try { Releases.OpenInBrowser(SelfUpdate.ProjectUrl); } catch (Exception) { }
    }

    void UpdateModeChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!IsLoaded || UpdateModeBox.SelectedIndex < 0) return;
        AppSettings.Current.Update = (UpdateMode)UpdateModeBox.SelectedIndex;
        AppSettings.Current.Save();
    }
}
