using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LlamaUpdater;

/// <summary>One published version of this updater.</summary>
record AppRelease(
    [property: JsonPropertyName("tag_name")] string Tag,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("body")] string? Body,
    [property: JsonPropertyName("html_url")] string Url,
    [property: JsonPropertyName("draft")] bool Draft,
    [property: JsonPropertyName("prerelease")] bool Prerelease,
    [property: JsonPropertyName("published_at")] DateTimeOffset? Published,
    [property: JsonPropertyName("assets")] AppAsset[] Assets)
{
    public Version? Version => SelfUpdate.ParseVersion(Tag);
    public AppAsset? Executable => Assets.FirstOrDefault(a => a.Name.Equals(SelfUpdate.AssetName, StringComparison.OrdinalIgnoreCase));
}

record AppAsset(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("digest")] string? Digest,
    [property: JsonPropertyName("browser_download_url")] string DownloadUrl);

/// <summary>
/// Checks this project's GitHub releases and replaces the running executable in place:
/// download next to it, verify, rename the running file aside (Windows allows that), move the new one in, restart.
/// </summary>
static class SelfUpdate
{
    public const string Repo = "Sylvan24/Llama.cpp-Updater";
    public const string ProjectUrl = "https://github.com/" + Repo;
    public const string AssetName = "LlamaUpdater.exe";
    const string Api = "https://api.github.com/repos/" + Repo + "/releases";

    // Declared first on purpose: static initializers run in textual order and CreateClient reads Current.
    public static Version Current { get; } = typeof(SelfUpdate).Assembly.GetName().Version is { } v
        ? new Version(v.Major, v.Minor, Math.Max(v.Build, 0)) : new Version(0, 0, 0);

    static readonly HttpClient Http = CreateClient();
    static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public static string CurrentText => "v" + Current.ToString(3);

    static HttpClient CreateClient()
    {
        var client = new HttpClient(new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All })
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

    static HttpRequestMessage ApiRequest(string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
        var token = Environment.GetEnvironmentVariable("GITHUB_TOKEN");
        if (!string.IsNullOrWhiteSpace(token)) request.Headers.Authorization = new("Bearer", token.Trim());
        return request;
    }

    /// <summary>All published versions, newest first (drafts and pre-releases skipped).</summary>
    public static async Task<AppRelease[]> History(CancellationToken token = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var response = await Http.SendAsync(ApiRequest(Api + "?per_page=30"), timeout.Token);
        if (response.StatusCode == HttpStatusCode.NotFound) return [];
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            throw new IOException("GitHub API 调用次数已用尽，请稍后再试。");
        response.EnsureSuccessStatusCode();
        var releases = await response.Content.ReadFromJsonAsync<AppRelease[]>(Web, timeout.Token) ?? [];
        return releases.Where(r => !r.Draft && !r.Prerelease && r.Version is not null)
            .OrderByDescending(r => r.Version).ToArray();
    }

    /// <summary>The newest release that is newer than this build and ships an executable, or null.</summary>
    public static AppRelease? Newer(IEnumerable<AppRelease> history) =>
        history.FirstOrDefault(r => r.Version > Current && r.Executable is not null);

    /// <summary>Release notes of every version newer than this one, newest first, as one Markdown document.</summary>
    public static string Changelog(IEnumerable<AppRelease> history, bool onlyNewer = false)
    {
        var parts = history.Where(r => !onlyNewer || r.Version > Current).Select(r =>
        {
            var date = r.Published?.ToLocalTime().ToString("yyyy-MM-dd") ?? "";
            var body = string.IsNullOrWhiteSpace(r.Body) ? "此版本未提供更新说明。" : r.Body.Trim();
            var mark = r.Version == Current ? " · 当前版本" : "";
            return $"## {r.Tag}  {date}{mark}\n\n{body}";
        });
        return string.Join("\n\n---\n\n", parts);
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
        var asset = release.Executable ?? throw new IOException($"{release.Tag} 没有附带 {AssetName}。");
        var exe = ExePath;
        if (!exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(exe).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
            throw new IOException("只有发布版（单文件 exe）支持自动更新。");
        var staged = exe + ".new";
        var old = exe + ".old";

        try
        {
            using (var response = await Http.GetAsync(asset.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, token))
            {
                response.EnsureSuccessStatusCode();
                var total = response.Content.Headers.ContentLength ?? asset.Size;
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
                if (asset.Size > 0 && received != asset.Size) throw new IOException("下载的文件大小与发布信息不一致。");
            }

            if (asset.Digest is { } digest && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            {
                await using var stream = File.OpenRead(staged);
                var actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, token));
                if (!actual.Equals(digest[7..], StringComparison.OrdinalIgnoreCase))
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
