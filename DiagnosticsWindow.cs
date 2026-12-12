using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using Wpf.Ui.Controls;
using Button = Wpf.Ui.Controls.Button;
using TextBox = System.Windows.Controls.TextBox;

namespace LlamaUpdater;

sealed class DiagnosticsWindow : FluentWindow
{
    public DiagnosticsWindow(string report)
    {
        Title = "本地诊断";
        Width = 760;
        Height = 560;
        MinWidth = 520;
        MinHeight = 360;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ExtendsContentIntoTitleBar = true;
        WindowBackdropType = WindowBackdropType.Mica;
        FontFamily = (FontFamily)Application.Current.FindResource("UiFont");

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition());
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.Children.Add(new TitleBar { Title = "本地诊断", ShowMaximize = false, ShowMinimize = false });

        var card = new Border
        {
            Margin = new Thickness(16, 4, 16, 0),
            Style = (Style)Application.Current.FindResource("Tile"),
            Padding = new Thickness(4),
            Child = new TextBox
            {
                Text = report, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, BorderThickness = new Thickness(0),
                Background = Brushes.Transparent, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                FontFamily = (FontFamily)Application.Current.FindResource("MonoFont"), FontSize = 12.5,
                VerticalContentAlignment = VerticalAlignment.Top
            }
        };
        Grid.SetRow(card, 1);
        root.Children.Add(card);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(16, 12, 16, 16) };
        var save = new Button { Content = "保存诊断报告", Appearance = ControlAppearance.Primary, Icon = new SymbolIcon(SymbolRegular.Save24) };
        save.Click += (_, _) =>
        {
            var picker = new SaveFileDialog { Title = "保存本地诊断报告", FileName = "llama-updater-diagnostics.txt", Filter = "文本文件 (*.txt)|*.txt" };
            if (picker.ShowDialog(this) != true) return;
            try { File.WriteAllText(picker.FileName, report, Encoding.UTF8); }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                System.Windows.MessageBox.Show(this, failure.Message, "无法保存诊断报告", System.Windows.MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        };
        var close = new Button { Content = "关闭", Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
        close.Click += (_, _) => Close();
        actions.Children.Add(save);
        actions.Children.Add(close);
        Grid.SetRow(actions, 2);
        root.Children.Add(actions);
        Content = root;
    }
}
