using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Microsoft.Win32;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;
using FluentMessageBox = Wpf.Ui.Controls.MessageBox;
using FluentResult = Wpf.Ui.Controls.MessageBoxResult;
using ListBoxItem = System.Windows.Controls.ListBoxItem;
using TextBlock = System.Windows.Controls.TextBlock;

namespace LlamaUpdater;

public partial class MainWindow : FluentWindow
{
    const string RepoUrl = "https://github.com/ggml-org/llama.cpp";
    readonly ObservableCollection<ReleaseChoice> choices = [];
    readonly ICollectionView view;
    readonly Queue<string> diagnosticEvents = new();
    readonly SpeedMeter meter = new();
    readonly MarkdownRenderer renderer;
    readonly AppSettings settings = AppSettings.Load();
    readonly Dictionary<string, string> translations = new(StringComparer.Ordinal);
    Installation installation = new(AppContext.BaseDirectory);
    CancellationTokenSource? transfer, runtimeRequest, translateRequest, noticeTimer;
    int nextPage = 1;
    AppRelease? pendingUpdate;
    bool busy, loaded, atEnd, canReuseRuntime, checkingRuntime, animateRows, suppressEvents;
    string? localTag, lastVerification, lastError, gpuInfo;
    string runtimeStatus = "";
    string filterText = "";
    CudaDll[] localDlls = [];
    Version? cloudCuda;
    ReleaseChoice? SelectedRelease => ReleaseList.SelectedItem as ReleaseChoice;
    Package? SelectedPackage => CudaPicker.SelectedItem as Package;
    static bool Animate => SystemParameters.ClientAreaAnimation;

    public MainWindow()
    {
        InitializeComponent();
        renderer = new MarkdownRenderer(key => (Brush)FindResource(key switch
        {
            "Ink" => "TextFillColorPrimaryBrush",
            "Muted" => "TextFillColorSecondaryBrush",
            "Accent" => "AccentFillColorDefaultBrush",
            "Link" => "AccentTextFillColorPrimaryBrush",
            "CodeBack" => "SubtleFillColorSecondaryBrush",
            "CodeInk" => "CodeInk",
            _ => "DividerStrokeColorDefaultBrush"
        }), RepoUrl, (FontFamily)FindResource("UiFont"), (FontFamily)FindResource("MonoFont"));
        view = CollectionViewSource.GetDefaultView(choices);
        view.Filter = Matches;
        ReleaseList.ItemsSource = view;
        suppressEvents = true;
        NvidiaOnlyBox.IsChecked = settings.NvidiaOnly;
        (settings.Translate ? ChineseRadio : OriginalRadio).IsChecked = true;
        suppressEvents = false;
        ShowRelease(null);
        UpdateControls();
        App.ThemeApplied += () => Dispatcher.BeginInvoke(RenderNotes);
    }

    async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (loaded) return;
        loaded = true;
        SystemThemeWatcher.Watch(this, WindowBackdropType.Mica, true);
        if (Animate) Motion.Enter(Root, 0, 14, 420);
        // Paint the cached list instantly; the network refresh replaces it a moment later.
        if (Releases.CachedFirstPage() is { Length: > 0 } cached)
        {
            var quick = cached.Where(r => !r.Draft).Select(r => (Release: r, Packages: Releases.PackagesFor(r)))
                .Where(x => x.Packages.Length > 0).Select(x => new ReleaseChoice(x.Release, x.Release, x.Packages)).ToList();
            Populate(quick, Releases.PageSize > cached.Length);
        }
        _ = DetectGpu();
        _ = Task.Run(SelfUpdate.CleanupOld);
        if (settings.CheckForUpdates) _ = CheckSelfUpdate();
        await Refresh(true);
    }

    void OnClosing(object? sender, CancelEventArgs e)
    {
        if (busy)
        {
            e.Cancel = true;
            if (CancelButton.IsVisible) transfer?.Cancel();
            return;
        }
        runtimeRequest?.Cancel();
        translateRequest?.Cancel();
        settings.Save();
    }

    // ---------- local state ----------

    async Task DetectGpu()
    {
        try
        {
            var smi = Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe");
            var start = new ProcessStartInfo(File.Exists(smi) ? smi : "nvidia-smi",
                "--query-gpu=name,driver_version,memory.total --format=csv,noheader,nounits")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using var process = Process.Start(start)!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            var output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            var gpus = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(line => line.Split(',', StringSplitOptions.TrimEntries)).Where(parts => parts.Length >= 3).ToArray();
            if (gpus.Length == 0) throw new IOException("nvidia-smi 未返回显卡。");
            var first = gpus[0];
            var name = first[0].Replace("NVIDIA ", "").Replace("GeForce ", "");
            var memory = double.TryParse(first[2], out var mb) ? $" · {mb / 1024:F0} GB" : "";
            SetText(GpuText, gpus.Length > 1 ? $"{name} ×{gpus.Length}{memory}" : $"{name}{memory}");
            gpuInfo = string.Join("\r\n", gpus.Select(g => $"{g[0]} · 驱动 {g[1]} · {g[2]} MiB"));
            GpuTile.ToolTip = gpuInfo;
        }
        catch (Exception failure)
        {
            SetText(GpuText, "未检测到 NVIDIA 显卡");
            gpuInfo = failure.Message;
            GpuTile.ToolTip = "未能运行 nvidia-smi：" + failure.Message;
        }
    }

    async Task ReadLocal()
    {
        FolderText.Text = installation.Root;
        FolderText.ToolTip = installation.Root;
        localTag = null;
        var target = installation;
        var dllsTask = Task.Run(() => CudaRuntime.Inventory(target.Root));
        var recoverTask = Task.Run(target.Recover);
        Task<BuildInfo>? buildTask = File.Exists(Path.Combine(target.Root, "llama-cli.exe")) ? Installation.ReadBuild(target.Root) : null;

        localDlls = await dllsTask;
        var runtimeVersions = localDlls.Where(dll => dll.ComponentVersion is not null &&
            dll.Name.StartsWith("cudart", StringComparison.OrdinalIgnoreCase))
            .Select(dll => dll.ComponentVersion!.ToString(3)).Distinct().ToArray();
        SetText(LocalCudaText, runtimeVersions.Length > 0 ? string.Join(" / ", runtimeVersions)
            : localDlls.Length == 0 ? "未找到" : "版本未知");
        string? problem = null;
        try { await recoverTask; }
        catch (Exception failure) { problem = failure.Message; }

        if (buildTask is null) SetText(LocalText, "未安装");
        else
        {
            try
            {
                var info = await buildTask;
                localTag = info.Tag;
                SetText(LocalText, localTag ?? "未知");
                LocalText.ToolTip = info.Output;
            }
            catch (Exception failure)
            {
                SetText(LocalText, "无法读取");
                LocalText.ToolTip = failure.Message;
            }
        }
        UpdateLegacyCleanup();
        Redecorate();
        UpdateControls();
        if (problem is not null) throw new IOException("中断操作恢复失败 · " + problem);
    }

    /// <summary>Changes a value with a short fade so live data doesn't just snap.</summary>
    static void SetText(TextBlock block, string text)
    {
        if (block.Text == text) return;
        block.Text = text;
        if (Animate) Motion.Enter(block, 0, 4, 260);
    }

    void UpdateLegacyCleanup()
    {
        var folders = installation.LegacyBackups();
        if (folders.Length == 0) { CleanupButton.Visibility = Visibility.Collapsed; return; }
        long bytes = folders.Sum(folder => new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length));
        CleanupButton.Content = $"清理旧版备份 · {bytes / 1048576d:F0} MB";
        CleanupButton.Visibility = Visibility.Visible;
    }

    async void CleanupClicked(object sender, RoutedEventArgs e)
    {
        var folders = installation.LegacyBackups();
        if (folders.Length == 0) return;
        if (!await Confirm("清理旧版备份", $"将永久删除旧版更新器留下的 {folders.Length} 个回退备份目录：\n\n{string.Join("\n", folders)}\n\n删除后无法恢复。", "删除")) return;
        try
        {
            foreach (var folder in folders) Directory.Delete(folder, true);
            Notify("已删除旧版回退备份", null, InfoBarSeverity.Success);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            Notify("无法删除备份", failure.Message, InfoBarSeverity.Error);
        }
        UpdateLegacyCleanup();
    }

    // ---------- release list ----------

    static int BuildNumber(string? tag) => tag is not null && tag.StartsWith('b') &&
        int.TryParse(tag.AsSpan(1), out var result) ? result : -1;

    ReleaseChoice Decorate(ReleaseChoice item) => item with
    {
        IsInstalled = localTag is not null && item.Build.Tag == localTag,
        IsNewer = localTag is not null && BuildNumber(item.Build.Tag) > BuildNumber(localTag)
    };

    void Populate(IEnumerable<ReleaseChoice> items, bool reachedEnd)
    {
        var selected = SelectedRelease?.Tag;
        var ordered = items.OrderByDescending(item => item.Build.Published).ToArray();
        animateRows = choices.Count == 0;
        choices.Clear();
        for (int i = 0; i < ordered.Length; i++) choices.Add(Decorate(ordered[i] with { IsLatest = i == 0 }));
        atEnd = reachedEnd;
        cloudCuda = choices.SelectMany(item => item.Packages).Select(package => package.Cuda).DefaultIfEmpty().Max();
        Reselect(selected);
        UpdateCount();
        if (animateRows) _ = Task.Delay(900).ContinueWith(_ => animateRows = false);
    }

    /// <summary>First paint of the list: rows slide in one after another.</summary>
    void RowLoaded(object sender, RoutedEventArgs e)
    {
        if (!animateRows || !Animate || sender is not ListBoxItem row) return;
        int index = ReleaseList.ItemContainerGenerator.IndexFromContainer(row);
        if (index is < 0 or > 14) return;
        Motion.Enter(row, index * 32, 12, 380, horizontal: true);
    }

    void Redecorate()
    {
        if (choices.Count == 0) return;
        var selected = SelectedRelease?.Tag;
        var items = choices.Select(Decorate).ToArray();
        choices.Clear();
        foreach (var item in items) choices.Add(item);
        Reselect(selected);
        UpdateCount();
    }

    void Reselect(string? tag)
    {
        var match = choices.FirstOrDefault(c => c.Tag == tag && Matches(c));
        if (match is not null) ReleaseList.SelectedItem = match;
        else if (!ReleaseList.Items.IsEmpty) ReleaseList.SelectedIndex = 0;
        if (ReleaseList.SelectedItem is { } item) ReleaseList.ScrollIntoView(item);
    }

    void UpdateCount()
    {
        int nvidia = choices.Count(c => c.Highlight.Nvidia);
        int newer = choices.Count(c => c.IsNewer);
        int newerNvidia = choices.Count(c => c.IsNewer && c.Highlight.Nvidia);
        CountText.Text = newer > 0 ? $"比本地新 {newer} 个 · ⚡ {newerNvidia}" : $"{choices.Count} 个 · ⚡ {nvidia}";
        CountText.ToolTip = $"已加载 {choices.Count} 个可安装版本，{nvidia} 个涉及 N 卡推理优化";
    }

    bool Matches(object value)
    {
        if (value is not ReleaseChoice item) return false;
        if (NvidiaOnlyBox?.IsChecked == true && !(item.Highlight.Nvidia || item.Highlight.Any)) return false;
        if (filterText.Length == 0) return true;
        return item.Tag.Contains(filterText, StringComparison.OrdinalIgnoreCase) ||
               item.Build.Tag.Contains(filterText, StringComparison.OrdinalIgnoreCase) ||
               item.Notes.Contains(filterText, StringComparison.OrdinalIgnoreCase);
    }

    void ApplyFilter()
    {
        var selected = SelectedRelease?.Tag;
        animateRows = true;
        view.Refresh();
        Reselect(selected);
        _ = Task.Delay(700).ContinueWith(_ => animateRows = false);
    }

    void SearchChanged(object sender, TextChangedEventArgs e)
    {
        filterText = SearchBox.Text.Trim();
        ApplyFilter();
    }

    void FilterChanged(object sender, RoutedEventArgs e)
    {
        if (suppressEvents) return;
        settings.NvidiaOnly = NvidiaOnlyBox.IsChecked == true;
        settings.Save();
        ApplyFilter();
    }

    async void SearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { SearchBox.Clear(); e.Handled = true; return; }
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        var tag = SearchBox.Text.Trim();
        if (tag.Length == 0) return;
        var existing = choices.FirstOrDefault(c => c.Tag.Equals(tag, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            ReleaseList.SelectedItem = existing;
            ReleaseList.ScrollIntoView(existing);
            return;
        }
        await Perform($"正在 GitHub 查找 {tag}…", async _ =>
        {
            var found = Decorate(await Releases.Find(tag));
            choices.Add(found);
            SearchBox.Clear();
            NvidiaOnlyBox.IsChecked = false;
            view.Refresh();
            ReleaseList.SelectedItem = found;
            ReleaseList.ScrollIntoView(found);
            UpdateCount();
            return $"已找到 {found.Tag}";
        });
    }

    async Task Refresh(bool readLocal)
    {
        await Perform("正在获取 GitHub 官方版本…", async _ =>
        {
            string? localProblem = null;
            var pageTask = Releases.List(1);
            var stableTask = Releases.LatestStable();
            // If the page request fails first, this task is never awaited; observe its failure so it is not rethrown later.
            var observed = stableTask.ContinueWith(t => t.Exception?.Handle(ex => true), TaskContinuationOptions.OnlyOnFaulted);
            if (readLocal)
            {
                try { await ReadLocal(); }
                catch (Exception failure) { localProblem = failure.Message; }
            }
            var raw = await pageTask;
            var parsed = await Releases.Parse(raw);
            try
            {
                var stable = await stableTask;
                if (parsed.All(item => item.Display.Tag != stable.Tag)) parsed.Add(await Releases.Resolve(stable));
            }
            catch (Exception failure) { RecordDiagnostic($"稳定版查询未完成 · {failure.Message}"); }
            nextPage = 2;
            Populate(parsed, raw.Length < Releases.PageSize);
            UpdateControls();
            if (localProblem is not null) Notify("本地状态需要处理", localProblem, InfoBarSeverity.Warning);
            else if (Releases.StaleWarning is { } stale) Notify("正在使用缓存的版本列表", stale, InfoBarSeverity.Warning);
            return null;
        }, quiet: true);
    }

    async void RefreshClicked(object sender, RoutedEventArgs e) => await Refresh(true);

    async void MoreClicked(object sender, RoutedEventArgs e)
    {
        await Perform("正在加载更早的版本…", async _ =>
        {
            var added = 0;
            // Keep paging until something installable shows up, so one click always yields results.
            for (int pages = 0; pages < 3 && added == 0 && !atEnd; pages++)
            {
                var raw = await Releases.List(nextPage);
                foreach (var item in await Releases.Parse(raw))
                {
                    if (choices.Any(choice => choice.Display.Tag == item.Display.Tag)) continue;
                    choices.Add(Decorate(item));
                    added++;
                }
                nextPage++;
                atEnd = raw.Length < Releases.PageSize;
            }
            UpdateCount();
            if (SelectedRelease is null && !ReleaseList.Items.IsEmpty) ReleaseList.SelectedIndex = 0;
            return added > 0 ? $"已加载 {added} 个历史版本" : atEnd ? "已到发布列表末尾" : "没有更多兼容版本";
        }, quiet: true);
    }

    void ReleaseChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized || CudaPicker is null) return;
        var item = SelectedRelease;
        ShowRelease(item);
        CudaPicker.ItemsSource = item?.Packages;
        CudaPicker.SelectedIndex = item is null ? -1 : 0;
        UpdateControls();
        if (item is not null && Animate)
        {
            Motion.Enter(DetailHeader, 0, 10, 300);
            Motion.Enter(DetailCards, 50, 10, 300);
            Motion.Enter(NotesHeader, 90, 10, 300);
            Motion.Enter(NotesCard, 110, 14, 340);
        }
    }

    void ShowRelease(ReleaseChoice? item)
    {
        if (item is null)
        {
            DetailTag.Text = "—";
            DetailMeta.Text = "";
            DetailTitle.Text = "选择左侧的版本查看详情";
            DetailBadges.Content = null;
            DetailBadges.Visibility = Visibility.Collapsed;
            NotesViewer.Document = Render("");
            return;
        }
        DetailTag.Text = item.Tag;
        DetailMeta.Text = $"{item.Date}  ·  {item.Kind}{(item.BuildLabel.Length > 0 ? $"  ·  构建 {item.BuildLabel}" : "")}";
        DetailTitle.Text = item.Title;
        DetailBadges.Content = item;
        DetailBadges.Visibility = Visibility.Visible;
        RenderNotes();
    }

    /// <summary>Renders Markdown; a document the renderer can't handle falls back to plain text instead of taking the app down.</summary>
    System.Windows.Documents.FlowDocument Render(string markdown)
    {
        try { return renderer.Render(markdown); }
        catch (Exception failure)
        {
            RecordDiagnostic($"日志渲染失败，已显示纯文本 · {failure.Message}");
            return new System.Windows.Documents.FlowDocument(new System.Windows.Documents.Paragraph(new System.Windows.Documents.Run(markdown)))
            {
                FontFamily = (FontFamily)FindResource("UiFont"), FontSize = 14, PagePadding = new Thickness(0),
                Foreground = (Brush)FindResource("TextFillColorPrimaryBrush")
            };
        }
    }

    void OfficialClicked(object sender, RoutedEventArgs e)
    {
        if (SelectedRelease is not { } item) return;
        try { Releases.OpenInBrowser($"{RepoUrl}/releases/tag/{Uri.EscapeDataString(item.Display.Tag)}"); }
        catch (Win32Exception ex) { Notify("无法打开浏览器", ex.Message, InfoBarSeverity.Warning); }
    }

    // ---------- changelog & translation ----------

    /// <summary>Lets the page scroll when the wheel is over the (non-scrolling) changelog viewer.</summary>
    void NotesWheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        PageScroller.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = MouseWheelEvent, Source = sender });
    }

    void RenderNotes()
    {
        translateRequest?.Cancel();
        translateRequest = null;
        TranslateRing.Visibility = Visibility.Collapsed;
        TranslateStatus.ToolTip = null;
        var item = SelectedRelease;
        if (item is null) { TranslateStatus.Text = ""; return; }
        if (ChineseRadio.IsChecked != true || string.IsNullOrWhiteSpace(item.Notes))
        {
            TranslateStatus.Text = "";
            NotesViewer.Document = Render(item.Notes);
            return;
        }
        var cached = translations.GetValueOrDefault(item.Tag) ?? Translator.Cached(item.Tag);
        if (cached is not null)
        {
            translations[item.Tag] = cached;
            TranslateStatus.Text = "机器翻译";
            NotesViewer.Document = Render(cached);
            return;
        }
        NotesViewer.Document = Render(item.Notes);
        _ = TranslateNotes(item);
    }

    async Task TranslateNotes(ReleaseChoice item)
    {
        using var request = new CancellationTokenSource();
        translateRequest = request;
        TranslateRing.Visibility = Visibility.Visible;
        TranslateStatus.Text = "正在通过 Google 翻译…";
        try
        {
            var text = await Translator.Translate(item.Tag, item.Notes, request.Token);
            translations[item.Tag] = text;
            if (translateRequest != request || SelectedRelease?.Tag != item.Tag) return;
            TranslateStatus.Text = "Google 翻译 · 机器翻译";
            if (Animate)
            {
                var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(120));
                fade.Completed += (_, _) =>
                {
                    NotesViewer.Document = Render(text);
                    Motion.Enter(NotesViewer, 0, 6, 280);
                };
                NotesViewer.BeginAnimation(OpacityProperty, fade);
            }
            else NotesViewer.Document = Render(text);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception failure)
        {
            if (translateRequest != request) return;
            TranslateStatus.Text = "翻译失败，显示原文";
            TranslateStatus.ToolTip = failure.Message;
            RecordDiagnostic($"翻译失败 · {failure.Message}");
            Notify("翻译暂不可用", failure.Message, InfoBarSeverity.Warning);
        }
        finally
        {
            if (translateRequest == request)
            {
                translateRequest = null;
                TranslateRing.Visibility = Visibility.Collapsed;
            }
        }
    }

    void LanguageChanged(object sender, RoutedEventArgs e)
    {
        if (suppressEvents || !IsInitialized) return;
        settings.Translate = ChineseRadio.IsChecked == true;
        settings.Save();
        RenderNotes();
    }

    // ---------- CUDA runtime reuse ----------

    void CudaChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DownloadRuntimeBox is not null) _ = CheckRuntime();
    }

    string LocalCudaDetails() => localDlls.Length == 0 ? "未找到 CUDA DLL。" :
        string.Join("\r\n", localDlls.Select(dll => dll.ComponentVersion is { } component
            ? $"{dll.Name} · 组件 {component} · 文件版本 {dll.FileVersion}"
            : $"{dll.Name} · 文件版本 {dll.FileVersion}"));

    async void CudaDetailsClicked(object sender, MouseButtonEventArgs e) =>
        await Inform("本地 CUDA DLL", $"{installation.Root}\n\n{LocalCudaDetails()}");

    async Task CheckRuntime()
    {
        runtimeRequest?.Cancel();
        runtimeRequest = null;
        var package = SelectedPackage;
        var target = installation;
        canReuseRuntime = false;
        checkingRuntime = package is not null;
        DownloadRuntimeBox.IsChecked = true;
        runtimeStatus = package is null ? "" : "正在比对本地 DLL…";
        UpdateDownloadPlan();
        UpdateControls();
        if (package is null) return;
        using var request = new CancellationTokenSource();
        runtimeRequest = request;
        try
        {
            var match = await Task.Run(() => target.MatchingRuntime(package, request.Token), request.Token);
            if (runtimeRequest != request) return;
            canReuseRuntime = match is not null;
            runtimeStatus = canReuseRuntime ? "本地 DLL 与官方运行库逐文件一致，可以跳过" : "本地 DLL 缺失或不匹配，需要下载";
            DownloadRuntimeBox.IsChecked = !canReuseRuntime;
        }
        catch (Exception failure)
        {
            if (runtimeRequest != request) return;
            runtimeStatus = "无法确认本地 DLL，需要下载";
            RecordDiagnostic($"CUDA DLL 比对未完成 · {failure.Message}");
        }
        finally
        {
            if (runtimeRequest == request)
            {
                runtimeRequest = null;
                checkingRuntime = false;
                UpdateDownloadPlan();
                UpdateControls();
            }
        }
    }

    void RuntimeChoiceChanged(object sender, RoutedEventArgs e) => UpdateDownloadPlan();

    void UpdateDownloadPlan()
    {
        if (AssetText is null || DownloadRuntimeBox is null) return;
        var package = SelectedPackage;
        if (package is null) { AssetText.Text = RuntimeText.Text = ""; return; }
        var downloadRuntime = DownloadRuntimeBox.IsChecked == true;
        var bytes = package.Program.Size + (downloadRuntime ? package.Runtime.Size : 0);
        AssetText.Text = $"共需下载 {bytes / 1048576d:F0} MB · {(downloadRuntime ? "程序包 + 运行库" : "仅程序包")}";
        RuntimeText.Text = $"{runtimeStatus} · {package.Runtime.Size / 1048576d:F0} MB";
    }

    // ---------- actions ----------

    async void FolderClicked(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = "选择 llama.cpp 安装目录", InitialDirectory = installation.Root };
        if (picker.ShowDialog(this) != true) return;
        installation = new(picker.FolderName);
        lastVerification = null;
        await Perform("正在读取安装目录…", async _ =>
        {
            await ReadLocal();
            await CheckRuntime();
            return "已切换安装目录";
        });
    }

    async void VerifyClicked(object sender, RoutedEventArgs e)
    {
        string? details = null;
        await Perform("正在验证本地版本及文件…", async _ =>
        {
            lastVerification = null;
            await Task.Run(installation.Recover);
            details = await installation.Verify();
            lastVerification = details;
            return "本地安装验证通过";
        });
        if (details is not null) await Inform("验证通过", details);
    }

    async void InstallClicked(object sender, RoutedEventArgs e)
    {
        if (SelectedRelease is not { } item || SelectedPackage is not { } package) return;
        var downloadRuntime = DownloadRuntimeBox.IsChecked == true;
        if (item.Build.Tag == localTag && !await Confirm("重新安装", $"当前已是 {localTag}。是否重新下载并安装？", "重新安装")) return;
        if (BuildNumber(item.Build.Tag) < BuildNumber(localTag) &&
            !await Confirm("安装较早的版本", $"将从 {localTag} 切换到较早的 {item.Build.Tag}。", "继续安装")) return;
        await Perform("正在连接下载服务器…", async token =>
        {
            var installed = false;
            BeginTransfer();
            await installation.Install(item, package, (fraction, title) => OnUi(() =>
            {
                EndTransfer();
                UpdateProgress(fraction, title);
                if (fraction == 1 && title.StartsWith("已安装", StringComparison.Ordinal)) installed = true;
            }), t => OnUi(() => ShowTransfer(t)), AskAboutScript, token, downloadRuntime);
            if (!installed) return "已取消安装";
            lastVerification = null;
            await ReadLocal();
            await CheckRuntime();
            return $"已安装 {item.Build.Tag} · CUDA {package.Cuda} · 平均 {meter.AverageText}";
        }, cancellable: true);
    }

    Task<bool> AskAboutScript(string[] missing) => Confirm("检查启动参数",
        "新版 Server 的帮助中找不到现有启动脚本使用的部分参数：\n\n" + string.Join("  ", missing) + "\n\n脚本会保留。是否继续安装？", "继续安装");

    async void DownloadClicked(object sender, RoutedEventArgs e)
    {
        if (SelectedRelease is not { } item || SelectedPackage is not { } package) return;
        var downloadRuntime = DownloadRuntimeBox.IsChecked == true;
        var picker = new OpenFolderDialog { Title = "选择保存 ZIP 的目录", InitialDirectory = installation.Root };
        if (picker.ShowDialog(this) != true) return;
        await Perform("正在连接下载服务器…", async token =>
        {
            BeginTransfer();
            await Task.Run(() => Installation.FetchPair(item, package, picker.FolderName, t => OnUi(() => ShowTransfer(t)), token, downloadRuntime), token);
            return $"已保存{(downloadRuntime ? "程序包与运行库" : "程序包")} · 平均 {meter.AverageText} · {picker.FolderName}";
        }, cancellable: true);
    }

    // ---------- dialogs & notices ----------

    async Task<bool> Confirm(string title, string text, string primary)
    {
        var box = new FluentMessageBox
        {
            Title = title, Content = text, PrimaryButtonText = primary, CloseButtonText = "取消",
            Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner, MaxWidth = 620
        };
        return await box.ShowDialogAsync() == FluentResult.Primary;
    }

    async Task Inform(string title, string text)
    {
        var box = new FluentMessageBox
        {
            Title = title,
            Content = new System.Windows.Controls.TextBox
            {
                Text = text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, BorderThickness = new Thickness(0),
                Background = Brushes.Transparent, FontFamily = (FontFamily)FindResource("MonoFont"), FontSize = 12.5,
                MaxHeight = 360, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            },
            CloseButtonText = "关闭", Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner, MaxWidth = 760
        };
        await box.ShowDialogAsync();
    }

    /// <summary>Shows an InfoBar under the install-folder card. Success and info notices close themselves.</summary>
    void Notify(string title, string? message, InfoBarSeverity severity)
    {
        noticeTimer?.Cancel();
        Notice.Title = title;
        Notice.Message = message ?? "";
        Notice.Severity = severity;
        Notice.IsOpen = true;
        if (Animate) Motion.Enter(Notice, 0, -8, 300);
        if (severity is InfoBarSeverity.Success or InfoBarSeverity.Informational)
        {
            var timer = noticeTimer = new CancellationTokenSource();
            _ = Task.Delay(TimeSpan.FromSeconds(6), timer.Token).ContinueWith(t =>
            {
                if (!t.IsCanceled) Dispatcher.BeginInvoke(() => { if (noticeTimer == timer) Notice.IsOpen = false; });
            });
        }
    }

    // ---------- progress and speed ----------

    void OnUi(Action action)
    {
        if (Dispatcher.CheckAccess()) action();
        else Dispatcher.BeginInvoke(action);
    }

    void BeginTransfer()
    {
        meter.Reset();
        SpeedText.Text = "—";
        EtaText.Text = "正在连接…";
        TransferDetail.Text = "";
        SpeedLine.Points = [];
        SpeedFill.Points = [];
        SpeedPanel.Visibility = SpeedNumbers.Visibility = Visibility.Visible;
        if (Animate) { Motion.Enter(SpeedPanel, 0, 0, 300); Motion.Enter(SpeedNumbers, 60, 0, 300); }
        Progress.IsIndeterminate = false;
    }

    void EndTransfer()
    {
        SpeedPanel.Visibility = SpeedNumbers.Visibility = Visibility.Collapsed;
        TransferDetail.Text = "";
    }

    void ShowTransfer(Transfer t)
    {
        if (!busy || SpeedPanel.Visibility != Visibility.Visible) return;
        var speed = meter.Add(t.Received);
        SpeedText.Text = SpeedMeter.Format(speed);
        var remaining = t.Total - t.Received;
        EtaText.Text = speed > 1 && remaining > 0 ? "剩余 " + FormatTime(remaining / speed) : remaining <= 0 ? "校验中…" : "剩余 —";
        TransferDetail.Text = $"{t.Received / 1048576d:F1} / {t.Total / 1048576d:F1} MB";
        StatusText.Text = remaining <= 0 ? $"正在校验 SHA-256 · {t.Phase}" : $"正在下载 {t.Phase}";
        SetProgress(t.Total == 0 ? 0 : (double)t.Received / t.Total);
        DrawGraph();
    }

    static string FormatTime(double seconds)
    {
        var span = TimeSpan.FromSeconds(Math.Min(seconds, 359999));
        return span.TotalHours >= 1 ? $"{(int)span.TotalHours}:{span:mm\\:ss}" : $"{span:mm\\:ss}";
    }

    void DrawGraph()
    {
        var samples = meter.History;
        if (samples.Count < 2) return;
        double width = SpeedPanel.Width, height = SpeedPanel.Height, top = Math.Max(samples.Max(), 1) * 1.15;
        var line = new PointCollection(samples.Count);
        for (int i = 0; i < samples.Count; i++)
            line.Add(new Point(width * i / (SpeedMeter.HistoryLength - 1), height - samples[i] / top * (height - 4) - 2));
        var fill = new PointCollection(line) { new Point(line[^1].X, height), new Point(0, height) };
        SpeedLine.Points = line;
        SpeedFill.Points = fill;
    }

    /// <summary>Glides the bar to the new value instead of jumping.</summary>
    void SetProgress(double fraction)
    {
        Progress.IsIndeterminate = false;
        if (Animate)
            Progress.BeginAnimation(System.Windows.Controls.Primitives.RangeBase.ValueProperty,
                new DoubleAnimation(fraction, TimeSpan.FromMilliseconds(160)), HandoffBehavior.SnapshotAndReplace);
        else Progress.Value = fraction;
    }

    void UpdateProgress(double fraction, string title)
    {
        StatusText.Text = title;
        Progress.IsIndeterminate = fraction < 0;
        if (fraction >= 0) SetProgress(fraction);
        if (fraction < 0 || fraction == 1) CancelButton.Visibility = Visibility.Collapsed;
    }

    void ShowActivity(bool show)
    {
        if (show)
        {
            ActivityPanel.Visibility = Visibility.Visible;
            if (Animate)
            {
                ActivitySlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(40, 0, TimeSpan.FromMilliseconds(320))
                    { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
                ActivityPanel.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)));
            }
        }
        else if (Animate)
        {
            var slide = new DoubleAnimation(0, 40, TimeSpan.FromMilliseconds(220)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } };
            slide.Completed += (_, _) => { if (!busy) ActivityPanel.Visibility = Visibility.Collapsed; };
            ActivitySlide.BeginAnimation(TranslateTransform.YProperty, slide);
            ActivityPanel.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(220)));
        }
        else ActivityPanel.Visibility = Visibility.Collapsed;
    }

    /// <summary>Runs one user action. A non-null result is shown as a notice.</summary>
    async Task Perform(string status, Func<CancellationToken, Task<string?>> action, bool cancellable = false, bool quiet = false)
    {
        if (busy) return;
        using var request = new CancellationTokenSource();
        transfer = request;
        busy = true;
        UpdateControls();
        StatusText.Text = status;
        RecordDiagnostic(status);
        Progress.BeginAnimation(System.Windows.Controls.Primitives.RangeBase.ValueProperty, null);
        Progress.Value = 0;
        Progress.IsIndeterminate = true;
        CancelButton.IsEnabled = true;
        CancelButton.Visibility = cancellable ? Visibility.Visible : Visibility.Collapsed;
        ShowActivity(true);
        try
        {
            var result = await action(request.Token);
            if (result is not null)
            {
                RecordDiagnostic(result);
                Notify(result, null, quiet ? InfoBarSeverity.Informational : InfoBarSeverity.Success);
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            RecordDiagnostic("操作已取消");
            Notify("操作已取消", null, InfoBarSeverity.Informational);
        }
        catch (OperationCanceledException failure)
        {
            RecordDiagnostic("网络请求超时");
            lastError = failure.ToString();
            Notify("网络请求超时", "请检查网络后重试。", InfoBarSeverity.Warning);
        }
        catch (Exception failure)
        {
            RecordDiagnostic($"操作未完成 · {failure.Message}");
            lastError = failure.ToString();
            try
            {
                var log = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LlamaUpdater", "last-error.txt");
                Directory.CreateDirectory(Path.GetDirectoryName(log)!);
                File.WriteAllText(log, string.Join(Environment.NewLine, DateTimeOffset.Now.ToString("O"), status, lastError));
            }
            catch (IOException) { }
            Notify("操作未完成", failure.Message, InfoBarSeverity.Error);
        }
        finally
        {
            transfer = null;
            busy = false;
            CancelButton.Visibility = Visibility.Collapsed;
            EndTransfer();
            ShowActivity(false);
            UpdateControls();
        }
    }

    void CancelClicked(object sender, RoutedEventArgs e)
    {
        CancelButton.IsEnabled = false;
        transfer?.Cancel();
    }

    // ---------- self-update ----------

    async Task CheckSelfUpdate()
    {
        try
        {
            var newer = await SelfUpdate.Latest();
            if (!SelfUpdate.IsNewer(newer)) return;
            pendingUpdate = newer!;
            UpdateDot.Visibility = Visibility.Visible;
            AboutText.Text = "有更新";
            if (newer!.Tag == settings.SkippedVersion) return;
            UpdateTitle.Text = $"llama.cpp 更新器有新版本 {newer.Tag}";
            UpdateDetail.Text = $"当前 {SelfUpdate.CurrentText} · {newer.Size / 1048576d:F0} MB · 一键下载替换，完成后自动重启";
            UpdateBanner.Visibility = Visibility.Visible;
            if (Animate) Motion.Enter(UpdateBanner, 0, -12, 380);
        }
        catch (Exception failure) { RecordDiagnostic($"检查更新器新版本未完成 · {failure.Message}"); }
    }

    void AboutClicked(object sender, RoutedEventArgs e) =>
        new AboutWindow(settings, renderer, ApplySelfUpdate) { Owner = this }.ShowDialog();

    void SkipUpdateClicked(object sender, RoutedEventArgs e)
    {
        settings.SkippedVersion = pendingUpdate?.Tag;
        settings.Save();
        UpdateBanner.Visibility = Visibility.Collapsed;
    }

    async void SelfUpdateClicked(object sender, RoutedEventArgs e)
    {
        if (pendingUpdate is { } release) await ApplySelfUpdate(release);
    }

    /// <summary>Downloads the new updater, swaps the executable and restarts into it.</summary>
    async Task<bool> ApplySelfUpdate(AppRelease release)
    {
        if (busy)
        {
            Notify("请等待当前操作完成", "下载或安装进行中，完成后再更新本程序。", InfoBarSeverity.Warning);
            return false;
        }
        var restart = false;
        await Perform($"正在下载更新器 {release.Tag}…", async token =>
        {
            BeginTransfer();
            await Task.Run(() => SelfUpdate.Apply(release, (received, total) =>
                OnUi(() => ShowTransfer(new Transfer(received, total, $"更新器 {release.Tag}"))), token), token);
            restart = true;
            return null;
        }, cancellable: true);
        if (!restart) return false;
        settings.Save();
        Application.Current.Shutdown();
        return true;
    }

    // ---------- diagnostics ----------

    void RecordDiagnostic(string message)
    {
        if (diagnosticEvents.Count >= 60) diagnosticEvents.Dequeue();
        diagnosticEvents.Enqueue($"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}  {message}");
    }

    void DiagnosticsClicked(object sender, RoutedEventArgs e)
    {
        var report = string.Join("\r\n", new[]
        {
            $"llama.cpp 更新器 {SelfUpdate.CurrentText}",
            $"{RuntimeInformation.OSDescription} · {RuntimeInformation.ProcessArchitecture} · {RuntimeInformation.FrameworkDescription}",
            $"安装目录 · {installation.Root}",
            $"本地构建 · {localTag ?? "未知"}",
            $"GitHub CUDA · {cloudCuda?.ToString() ?? "未知"}",
            $"选中版本 · {SelectedRelease?.ToString() ?? "未选择"}",
            $"所选资产 · {SelectedPackage?.ToString() ?? "未选择"}",
            $"更新器版本 · {SelfUpdate.CurrentText} · {SelfUpdate.ProjectUrl}",
            "", "显卡", gpuInfo ?? "未检测",
            "", "本地 CUDA DLL", LocalCudaDetails(),
            "", "最近一次本地验证", lastVerification ?? "本次打开更新器后尚未验证当前安装。",
            "", "本次运行记录", string.Join("\r\n", diagnosticEvents),
            "", "最近一次错误详情", lastError ?? "无"
        });
        new DiagnosticsWindow(report) { Owner = this }.ShowDialog();
    }

    void UpdateControls()
    {
        if (InstallButton is null) return;
        FolderButton.IsEnabled = RefreshButton.IsEnabled = !busy;
        MoreButton.IsEnabled = !busy && !atEnd && choices.Count > 0;
        CudaPicker.IsEnabled = !busy && SelectedRelease is not null;
        InstallButton.IsEnabled = DownloadButton.IsEnabled = !busy && !checkingRuntime && SelectedPackage is not null;
        DownloadRuntimeBox.IsEnabled = !busy && !checkingRuntime && canReuseRuntime;
        VerifyButton.IsEnabled = !busy && File.Exists(Path.Combine(installation.Root, "llama-cli.exe"));
        CleanupButton.IsEnabled = !busy;
        OfficialButton.IsEnabled = SelectedRelease is not null;
        InstallButton.Content = SelectedRelease is { } item && localTag is not null
            ? item.Build.Tag == localTag ? "重新安装" : BuildNumber(item.Build.Tag) > BuildNumber(localTag) ? "更新到此版本" : "安装此版本"
            : "安装此版本";
    }
}

/// <summary>Fluent-style entrance motion: fade in while sliding a few pixels, decelerating.</summary>
static class Motion
{
    public static void Enter(UIElement element, int delayMs, double offset, int durationMs, bool horizontal = false)
    {
        var duration = TimeSpan.FromMilliseconds(durationMs);
        var begin = TimeSpan.FromMilliseconds(delayMs);
        var opacity = new DoubleAnimation(0, 1, duration)
        {
            BeginTime = begin, EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop
        };
        if (delayMs > 0) element.Opacity = 0;
        opacity.Completed += (_, _) => element.Opacity = 1;
        element.BeginAnimation(UIElement.OpacityProperty, opacity);
        if (offset == 0) return;
        if (element.RenderTransform is not TranslateTransform slide || slide.IsFrozen)
            element.RenderTransform = slide = new TranslateTransform();
        var move = new DoubleAnimation(offset, 0, duration) { BeginTime = begin, EasingFunction = new QuinticEase { EasingMode = EasingMode.EaseOut } };
        slide.BeginAnimation(horizontal ? TranslateTransform.XProperty : TranslateTransform.YProperty, move);
    }
}

/// <summary>Rolling download speed over the last few seconds, plus a short history for the sparkline.</summary>
sealed class SpeedMeter
{
    public const int HistoryLength = 60;
    readonly Queue<(double Time, long Bytes)> window = new();
    readonly List<double> history = [];
    readonly Stopwatch clock = new();
    double lastSample = -1;
    long lastBytes;
    double smoothed;

    public IReadOnlyList<double> History => history;
    public string AverageText => clock.Elapsed.TotalSeconds > 0.2 ? Format(lastBytes / clock.Elapsed.TotalSeconds) : "—";

    public void Reset()
    {
        window.Clear();
        history.Clear();
        clock.Restart();
        lastSample = -1;
        lastBytes = 0;
        smoothed = 0;
    }

    public double Add(long bytes)
    {
        double now = clock.Elapsed.TotalSeconds;
        lastBytes = bytes;
        window.Enqueue((now, bytes));
        while (window.Count > 2 && now - window.Peek().Time > 3) window.Dequeue();
        var first = window.Peek();
        double instant = now - first.Time > 0.25 ? (bytes - first.Bytes) / (now - first.Time) : smoothed;
        smoothed = smoothed == 0 ? instant : smoothed * 0.7 + instant * 0.3;
        if (now - lastSample >= 0.25)
        {
            lastSample = now;
            history.Add(smoothed);
            if (history.Count > HistoryLength) history.RemoveAt(0);
        }
        return smoothed;
    }

    public static string Format(double bytesPerSecond) => bytesPerSecond >= 1048576
        ? $"{bytesPerSecond / 1048576:F1} MB/s"
        : $"{bytesPerSecond / 1024:F0} KB/s";
}
