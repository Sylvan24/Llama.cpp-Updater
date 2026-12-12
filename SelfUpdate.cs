using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace LlamaUpdater;

/// <summary>The newest published version of this updater.</summary>
record AppRelease(string Tag, Version Version, long Size, string? Sha256)
{
    public string DownloadUrl => $"{SelfUpdate.ProjectUrl}/releases/download/{Uri.EscapeDataString(Tag)}/{SelfUpdate.AssetName}";
}

/// <summary>
/// Checks this project's GitHub releases and replaces the running executable in place:
/// download next to it, verify, rename the running file aside (Windows allows that), move the new one in, restart.
/// Everything goes through public github.com / raw.githubusercontent.com URLs, never api.github.com,
/// so update checks don't spend the 60-requests-per-hour API quota that the llama.cpp release list needs.
/// </summary>
static class SelfUpdate
{
    public const string Repo = "Sylvan24/Llama.cpp-Updater";
    public const string ProjectUrl = "https://github.com/" + Repo;
    public const string AssetName = "LlamaUpdater.exe";
    const string RawUrl = "https://raw.githubusercontent.com/" + Repo;

    // Declared first on purpose: static initializers run in textual order and CreateClient reads Current.
    public static Version Current { get; } = typeof(SelfUpdate).Assembly.GetName().Version is { } v
        ? new Version(v.Major, v.Minor, Math.Max(v.Build, 0)) : new Version(0, 0, 0);
    static readonly HttpClient Http = CreateClient(true);
    static readonly HttpClient NoRedirect = CreateClient(false);

    public static string CurrentText => "v" + Current.ToString(3);

    static HttpClient CreateClient(bool redirect)
    {
        var client = new HttpClient(new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All, AllowAutoRedirect = redirect })
        { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"LlamaUpdater/{Current.ToString(3)}");
        return client;
    }

    public static Version? ParseVersion(string? tag)
    {
        var text = (tag ?? "").Trim().TrimStart('v', 'V');
        var dash = text.IndexOfAny(['-', '+']);
        if (dash >= 0) text = text[..dash];
        if (!Version.TryParse(text, out var version)) return null;
        return new Version(version.Major, version.Minor, Math.Max(version.Build, 0));
    }

    static CancellationTokenSource Limit(CancellationToken token, int seconds)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(token);
        source.CancelAfter(TimeSpan.FromSeconds(seconds));
        return source;
    }

    /// <summary>
    /// The latest release, read from where github.com/…/releases/latest redirects (…/releases/tag/vX.Y.Z).
    /// Returns null when the project has no release yet or the release has no executable.
    /// </summary>
    public static async Task<AppRelease?> Latest(CancellationToken token = default)
    {
        using var timeout = Limit(token, 20);
        string tag;
        using (var response = await NoRedirect.GetAsync(ProjectUrl + "/releases/latest", HttpCompletionOption.ResponseHeadersRead, timeout.Token))
        {
            var location = response.Headers.Location?.ToString() ?? "";
            var match = Regex.Match(location, @"/releases/tag/([^/?#]+)");
            if (!match.Success)
            {
                if ((int)response.StatusCode is >= 300 and < 400 or 404) return null; // no release published yet
                throw new IOException($"GitHub 返回 {(int)response.StatusCode}。");
            }
            tag = Uri.UnescapeDataString(match.Groups[1].Value);
        }
        if (ParseVersion(tag) is not { } version) return null;

        long size;
        var exeUrl = $"{ProjectUrl}/releases/download/{Uri.EscapeDataString(tag)}/{AssetName}";
        using (var head = await Http.SendAsync(new HttpRequestMessage(HttpMethod.Head, exeUrl), timeout.Token))
        {
            if (head.StatusCode == HttpStatusCode.NotFound) return null;
            head.EnsureSuccessStatusCode();
            size = head.Content.Headers.ContentLength ?? 0;
        }

        string? sha256 = null;
        try
        {
            var text = await Http.GetStringAsync(exeUrl + ".sha256", timeout.Token);
            var hash = Regex.Match(text, @"[0-9a-fA-F]{64}");
            if (hash.Success) sha256 = hash.Value;
        }
        catch (HttpRequestException) { } // older releases ship without a checksum file
        return new AppRelease(tag, version, size, sha256);
    }

    public static bool IsNewer(AppRelease? release) => release is not null && release.Version > Current;

    /// <summary>CHANGELOG.md as committed at the given tag (or main), read from raw.githubusercontent.com.</summary>
    public static async Task<string> Changelog(string? tag, CancellationToken token = default)
    {
        using var timeout = Limit(token, 20);
        foreach (var reference in new[] { tag, "main" }.Where(r => !string.IsNullOrEmpty(r)).Distinct())
        {
            using var response = await Http.GetAsync($"{RawUrl}/{Uri.EscapeDataString(reference!)}/CHANGELOG.md", timeout.Token);
            if (response.StatusCode == HttpStatusCode.NotFound) continue;
            response.EnsureSuccessStatusCode();
            var text = await response.Content.ReadAsStringAsync(timeout.Token);
            // The About page already titles this section; drop the file's own "# 更新日志" heading.
            return Regex.Replace(text, @"\A\s*#\s[^\n]*\n", "");
        }
        throw new IOException("仓库中没有 CHANGELOG.md。");
    }

    static string ExePath => Environment.ProcessPath ?? throw new IOException("无法确定程序路径。");

    /// <summary>Removes the previous executable left behind by an update.</summary>
    public static void CleanupOld()
    {
        try
        {
            var old = ExePath + ".old";
            for (int i = 0; i < 10 && File.Exists(old); i++)
            {
                try { File.Delete(old); }
                catch (IOException) { Thread.Sleep(300); }
                catch (UnauthorizedAccessException) { Thread.Sleep(300); }
            }
            File.Delete(ExePath + ".new");
        }
        catch (Exception) { }
    }

    /// <summary>Downloads the new executable, swaps it in and starts it. The caller shuts the app down afterwards.</summary>
    public static async Task Apply(AppRelease release, Action<long, long> progress, CancellationToken token)
    {
        var exe = ExePath;
        if (!exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(exe).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
            throw new IOException("只有发布版（单文件 exe）支持自动更新。");
        var staged = exe + ".new";
        var old = exe + ".old";

        try
        {
            using (var response = await Http.GetAsync(release.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, token))
            {
                response.EnsureSuccessStatusCode();
                var total = response.Content.Headers.ContentLength ?? release.Size;
                await using var source = await response.Content.ReadAsStreamAsync(token);
                await using var target = new FileStream(staged, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, true);
                var buffer = new byte[1 << 16];
                long received = 0;
                int read;
                var clock = Stopwatch.StartNew();
                while ((read = await source.ReadAsync(buffer, token)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read), token);
                    received += read;
                    if (clock.ElapsedMilliseconds >= 100) { clock.Restart(); progress(received, total); }
                }
                progress(received, total);
                if (total > 0 && received != total) throw new IOException("下载不完整，已放弃更新。");
            }

            if (release.Sha256 is { } expected)
            {
                await using var stream = File.OpenRead(staged);
                var actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, token));
                if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("新版本的 SHA-256 校验失败，已放弃更新。");
            }

            if (File.Exists(old)) File.Delete(old);
            File.Move(exe, old);
            try { File.Move(staged, exe); }
            catch
            {
                File.Move(old, exe); // put the running version back
                throw;
            }
        }
        catch (UnauthorizedAccessException)
        {
            TryDelete(staged);
            throw new IOException("没有写入程序目录的权限，请以管理员身份运行后再更新。");
        }
        catch
        {
            TryDelete(staged);
            throw;
        }

        Process.Start(new ProcessStartInfo(exe, "--updated") { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)! });
    }

    static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (Exception) { }
    }
}
