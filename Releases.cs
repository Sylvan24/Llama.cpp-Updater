using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace LlamaUpdater;

record Asset(
    string Name, long Size, string? Digest,
    [property: JsonPropertyName("browser_download_url")] string Url);

record Release(
    [property: JsonPropertyName("tag_name")] string Tag,
    [property: JsonPropertyName("published_at")] DateTimeOffset Published,
    [property: JsonPropertyName("html_url")] string Url,
    bool Draft, bool Prerelease, string? Body, Asset[] Assets);

record Package(Version Cuda, Asset Program, Asset Runtime)
{
    public string Label => $"CUDA {Cuda}  ·  Windows x64  ·  {(Program.Size + Runtime.Size) / 1048576d:F0} MB";
    public override string ToString() => $"CUDA {Cuda}  ·  Windows x64";
}

/// <summary>Keyword analysis of a release's commit message, used to flag NVIDIA-relevant builds.</summary>
record Highlight(bool Nvidia, bool Cuda, bool Moe, bool Qwen, bool Perf, string Title)
{
    public bool Any => Cuda || Moe || Qwen;

    static readonly Regex CudaWords = new(
        @"\bCUDA\b|ggml-cuda|cuBLAS|\bNVIDIA\b|\bMMQ\b|\bMMVQ\b|\bMMF\b|tensor ?cores?|\bsm_?\d{2,3}\b|Blackwell|Ada Lovelace|\bHopper\b|NVFP4|\bcuda graphs?\b|\bnvcc\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex MoeWords = new(@"\bMoE\b|moe[-_]|\bexperts?\b|mul_mat_id|\bmmid\b|expert routing",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex QwenWords = new(@"\bqwen\w*", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    /// <summary>Names that mean CUDA even in another backend's commit; MMQ/MMVQ alone also exist in Vulkan.</summary>
    static readonly Regex ExplicitCuda = new(@"\bCUDA\b|ggml-cuda|cuBLAS|\bNVIDIA\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex CudaPrefix = new(@"^\s*(?:CUDA|ggml-cuda)(?:/\w+)*\s*:", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex FixTitle = new(@"\bfix(?:es|ed)?\b|\brevert\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex PerfWords = new(
        @"\bfaster\b|\bspeed ?ups?\b|\bperf(?:ormance)?\b|optimi[sz]|\bfuse[ds]?\b|\bfusion\b|\bthroughput\b|\blatency\b|\bimprove|\bt/s\b|\bkernels?\b|\bflash[ -]?attn\b|flash attention|\bFA\b|\bgraph\b|\breduce[ds]? (?:overhead|memory)|\bvectori[sz]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex OtherBackendTitle = new(
        @"^\s*(?:vulkan|metal|sycl|opencl|cann|musa|hip|rocm|webgpu|ggml-(?:cpu|hrx|vulkan|metal|sycl|opencl|webgpu|zdnn|hexagon)|rpc|kleidiai|rvv|wasm|android|ios|server\s*:\s*webui)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static Highlight Analyze(string? notes)
    {
        var text = notes ?? "";
        var lines = text.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0 && !line.StartsWith('<')).ToArray();
        // Stable releases open with a "## Overview" style heading; prefer the first real sentence.
        var title = lines.FirstOrDefault(line => !line.StartsWith('#')) ?? lines.FirstOrDefault() ?? "";
        title = Regex.Replace(title, @"^#+\s*|\*\*|__", "");
        title = Regex.Replace(title, @"\s*\(#\d+\)\s*$", "");
        // The title is the strongest signal. The body only adds evidence when it repeats a keyword, so a Vulkan
        // commit that mentions CUDA once in passing does not light up as an NVIDIA optimization.
        bool otherBackend = OtherBackendTitle.IsMatch(title) && !ExplicitCuda.IsMatch(title);
        bool cudaTitle = otherBackend ? ExplicitCuda.IsMatch(title) : CudaWords.IsMatch(title);
        bool cuda = cudaTitle || (!otherBackend && CudaWords.Matches(text).Count >= 2);
        bool moeTitle = MoeWords.IsMatch(title), qwenTitle = QwenWords.IsMatch(title);
        bool moe = moeTitle || (!otherBackend && MoeWords.Matches(text).Count >= 2);
        bool qwen = qwenTitle || (!otherBackend && QwenWords.Matches(text).Count >= 2);
        bool perf = PerfWords.IsMatch(text);
        bool fix = FixTitle.IsMatch(title);
        bool nvidia = !otherBackend && (
            // CUDA work: a "CUDA:" commit, or CUDA plus a performance / MoE / Qwen angle.
            (cuda && (CudaPrefix.IsMatch(title) || (!fix && (perf || moe || qwen)))) ||
            // Backend-neutral MoE / Qwen speedups (e.g. moe-cache) run on the CUDA backend too.
            ((moeTitle || qwenTitle) && perf && !fix));
        return new(nvidia, cuda, moe, qwen, perf, Shorten(title));
    }

    /// <summary>Stable releases open with a whole overview paragraph; the list only needs its first clause.</summary>
    static string Shorten(string title)
    {
        title = title.Replace("`", "");
        if (title.Length <= 110) return title;
        var cut = Regex.Match(title, @"^.{30,110}?(?:[.;:](?=\s)|,(?=\s)|\s(?=and\s|together\s|with\s))");
        if (cut.Success) return cut.Value.TrimEnd('.', ',', ';', ':', ' ') + " …";
        return title[..107].TrimEnd() + "…";
    }
}

record ReleaseChoice(Release Display, Release Build, Package[] Packages, bool IsLatest = false)
{
    Highlight? highlight;
    // Identity, not value, equality: the lazily cached fields below would otherwise change the hash after the item
    // is in a list, and WPF's selection tracking (which hashes items) then loses or duplicates the selection.
    public virtual bool Equals(ReleaseChoice? other) => ReferenceEquals(this, other);
    public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);

    string? notes;
    /// <summary>The changelog without GitHub's generated download list (which always mentions CUDA).</summary>
    public string Notes => notes ??= Releases.Notes(Display.Body);
    public Highlight Highlight => highlight ??= Highlight.Analyze(Notes);

    public string Tag => Display.Tag;
    public string BuildLabel => Display.Tag == Build.Tag ? "" : Build.Tag;
    public string Date => Display.Published.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public string Kind => Display.Prerelease ? "构建版" : "稳定版";
    public string Title => Highlight.Title.Length > 0 ? Highlight.Title : "（未提供更新说明）";
    public bool IsInstalled { get; init; }
    public bool IsNewer { get; init; }

    public override string ToString() =>
        $"{Display.Tag}{(Display.Tag == Build.Tag ? "" : $"  /  {Build.Tag}")}  ·  {Kind}{(IsLatest ? "  ·  最新" : "")}";
}

/// <summary>Byte counts reported by a running download.</summary>
readonly record struct Transfer(long Received, long Total, string Phase);

static class Releases
{
    const string Api = "https://api.github.com/repos/ggml-org/llama.cpp/releases";
    const string Downloads = "https://github.com/ggml-org/llama.cpp/releases/download/";
    public const int PageSize = 40;
    static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    const int SegmentFloor = 8 * 1024 * 1024;
    const int MaxSegments = 8;
    const int BufferSize = 1024 * 1024;

    static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        MaxConnectionsPerServer = 32,
        EnableMultipleHttp2Connections = true,
        ConnectTimeout = TimeSpan.FromSeconds(15)
    })
    { Timeout = Timeout.InfiniteTimeSpan };

    static readonly Regex CudaArchive = new(@"^llama-(?<tag>[\w.-]+)-bin-win-cuda-(?<cuda>\d+(?:\.\d+){0,2})-x64\.zip$", RegexOptions.IgnoreCase);
    static readonly Regex TagFormat = new(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,80}$");
    static readonly string CacheFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LlamaUpdater", "cache");

    static Releases()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("LlamaUpdater/3");
        Http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    }

    /// <summary>Sends API requests with an optional GITHUB_TOKEN; the token never goes to download hosts.</summary>
    static HttpRequestMessage ApiRequest(string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        var token = Environment.GetEnvironmentVariable("GITHUB_TOKEN");
        if (!string.IsNullOrWhiteSpace(token)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
        return request;
    }

    static async Task<T> GetApi<T>(string url, CancellationToken token = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await Http.SendAsync(ApiRequest(url), timeout.Token);
        await EnsureApiSuccess(response);
        return await response.Content.ReadFromJsonAsync<T>(timeout.Token) ?? throw new IOException("GitHub 返回了空数据。");
    }

    static async Task EnsureApiSuccess(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests &&
            response.Headers.TryGetValues("x-ratelimit-remaining", out var left) && left.FirstOrDefault() == "0")
        {
            var reset = response.Headers.TryGetValues("x-ratelimit-reset", out var r) && long.TryParse(r.FirstOrDefault(), out var unix)
                ? DateTimeOffset.FromUnixTimeSeconds(unix).ToLocalTime().ToString("HH:mm") : "稍后";
            throw new IOException($"GitHub API 调用次数已用尽，{reset} 后恢复。设置环境变量 GITHUB_TOKEN 可提高限额。");
        }
        var detail = await response.Content.ReadAsStringAsync();
        throw new IOException($"GitHub 返回 {(int)response.StatusCode} {response.ReasonPhrase}。\n{detail[..Math.Min(detail.Length, 200)]}");
    }

    public static Package[] PackagesFor(Release release)
    {
        var packages = new List<Package>();
        foreach (Asset program in release.Assets)
        {
            var match = CudaArchive.Match(program.Name);
            if (!match.Success || match.Groups["tag"].Value != release.Tag) continue;
            var cuda = match.Groups["cuda"].Value;
            if (!Version.TryParse(cuda.Contains('.') ? cuda : cuda + ".0", out var version) || version.Major < 13) continue;
            var runtime = release.Assets.FirstOrDefault(a => a.Name == $"cudart-llama-bin-win-cuda-{cuda}-x64.zip");
            if (runtime is not null) packages.Add(new(version, program, runtime));
        }
        return packages.OrderByDescending(p => p.Cuda).ToArray();
    }

    record CachedPage(string? ETag, string Json, DateTimeOffset? Fetched = null);

    /// <summary>Set when the last API read had to fall back to the local cache (quota exhausted or offline).</summary>
    public static string? StaleWarning { get; private set; }

    static string CachePath(string name) => Path.Combine(CacheFolder, Regex.Replace(name, @"[^\w.-]", "_") + ".json");

    static CachedPage? ReadCache(string name)
    {
        try
        {
            var path = CachePath(name);
            return File.Exists(path) ? JsonSerializer.Deserialize<CachedPage>(File.ReadAllText(path)) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// GET an API URL with a disk cache. Revalidation uses If-None-Match: per GitHub's docs a 304 answer does not count
    /// against the rate limit. When the quota is gone or the network fails, the cached copy is served instead.
    /// <paramref name="fresh"/> lets callers skip the request entirely for data that can no longer change.
    /// </summary>
    static async Task<string?> GetCached(string url, string name, CancellationToken token, Func<CachedPage, bool>? fresh = null)
    {
        var cached = ReadCache(name);
        if (cached is not null && fresh?.Invoke(cached) == true) return cached.Json;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        HttpResponseMessage response;
        using (var request = ApiRequest(url))
        {
            if (cached?.ETag is { } etag) request.Headers.TryAddWithoutValidation("If-None-Match", etag);
            try { response = await Http.SendAsync(request, timeout.Token); }
            catch (Exception ex) when (cached is not null && !token.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException)
            {
                StaleWarning = "无法连接 GitHub，显示的是本地缓存。";
                return cached.Json;
            }
        }
        using (response)
        {
            if (response.StatusCode == HttpStatusCode.NotModified && cached is not null) return cached.Json;
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            try { await EnsureApiSuccess(response); }
            catch (IOException failure) when (cached is not null)
            {
                StaleWarning = failure.Message + " 当前显示的是本地缓存。";
                return cached.Json;
            }
            var json = await response.Content.ReadAsStringAsync(timeout.Token);
            try
            {
                Directory.CreateDirectory(CacheFolder);
                await File.WriteAllTextAsync(CachePath(name), JsonSerializer.Serialize(new CachedPage(response.Headers.ETag?.ToString(), json, DateTimeOffset.UtcNow)), token);
            }
            catch (IOException) { }
            return json;
        }
    }

    /// <summary>Reads a release page through the conditional-request cache.</summary>
    public static async Task<Release[]> List(int page, CancellationToken token = default)
    {
        if (page == 1) StaleWarning = null;
        var json = await GetCached($"{Api}?per_page={PageSize}&page={page}", $"releases-{page}", token);
        return json is null ? [] : JsonSerializer.Deserialize<Release[]>(json, Web) ?? [];
    }

    /// <summary>The first page from the local cache, for an instant first paint before the network answers.</summary>
    public static Release[]? CachedFirstPage()
    {
        try { return ReadCache("releases-1") is { } cached ? JsonSerializer.Deserialize<Release[]>(cached.Json, Web) : null; }
        catch (JsonException) { return null; }
    }

    static readonly HttpClient NoRedirect = new(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };

    /// <summary>
    /// The latest stable release. Its tag comes from where github.com/…/releases/latest redirects, which costs no API quota;
    /// the release itself then comes from the (cached) per-tag lookup.
    /// </summary>
    public static async Task<Release> LatestStable(CancellationToken token = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://github.com/ggml-org/llama.cpp/releases/latest");
            request.Headers.UserAgent.ParseAdd("LlamaUpdater/3");
            using var response = await NoRedirect.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            var match = Regex.Match(response.Headers.Location?.ToString() ?? "", @"/releases/tag/([^/?#]+)");
            if (match.Success) return await ByTag(Uri.UnescapeDataString(match.Groups[1].Value));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !token.IsCancellationRequested) { }
        var json = await GetCached($"{Api}/latest", "latest", token) ?? throw new IOException("GitHub 未返回稳定版信息。");
        return JsonSerializer.Deserialize<Release>(json, Web) ?? throw new IOException("GitHub 未返回稳定版信息。");
    }

    static async Task<Release> ByTag(string tag)
    {
        if (!TagFormat.IsMatch(tag)) throw new IOException("请输入 GitHub Release 标签，例如 b12977 或 v1.1.1。");
        // A b-build that has been out for a day has all its assets uploaded and never changes again.
        static bool Settled(CachedPage page) => page.Fetched is { } at && DateTimeOffset.UtcNow - at < TimeSpan.FromDays(30) &&
            JsonSerializer.Deserialize<Release>(page.Json, Web) is { Tag: var t, Published: var p } &&
            t.StartsWith('b') && at - p > TimeSpan.FromDays(1);
        var json = await GetCached($"{Api}/tags/{Uri.EscapeDataString(tag)}", "tag-" + tag, CancellationToken.None, Settled)
            ?? throw new IOException($"官方 Releases 中未找到 {tag}。");
        return JsonSerializer.Deserialize<Release>(json, Web) ?? throw new IOException("GitHub 未返回版本信息。");
    }

    public static async Task<ReleaseChoice> Resolve(Release release)
    {
        var packages = PackagesFor(release);
        if (packages.Length > 0) return new(release, release, packages);
        var pointer = release.Assets.FirstOrDefault(a => a.Name == "nightly-tag.txt");
        if (pointer is not null && pointer.Size is > 0 and <= 128)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var tag = (await Http.GetStringAsync(AssetUri(release, pointer), timeout.Token)).Trim();
            if (!Regex.IsMatch(tag, @"^b\d+$")) throw new IOException("稳定版的构建标签格式无效。");
            var build = await ByTag(tag);
            packages = PackagesFor(build);
            if (packages.Length > 0) return new(release, build, packages);
        }
        throw new IOException($"{release.Tag} 没有配套的 Windows x64 CUDA 13+ 程序包与运行库。");
    }

    /// <summary>Turns a raw page into installable choices; stable pointers are resolved in parallel.</summary>
    public static async Task<List<ReleaseChoice>> Parse(IEnumerable<Release> releases)
    {
        var tasks = releases.Where(r => !r.Draft).Select(async release =>
        {
            var packages = PackagesFor(release);
            if (packages.Length > 0) return new ReleaseChoice(release, release, packages);
            if (release.Assets.All(asset => asset.Name != "nightly-tag.txt")) return null;
            try { return await Resolve(release); }
            catch (Exception) { return null; } // A stable label can outlive its underlying build.
        });
        return (await Task.WhenAll(tasks)).OfType<ReleaseChoice>().ToList();
    }

    public static async Task<ReleaseChoice> Find(string tag) => await Resolve(await ByTag(tag));

    static Uri AssetUri(Release release, Asset asset)
    {
        var expected = Downloads + Uri.EscapeDataString(release.Tag) + "/" + Uri.EscapeDataString(asset.Name);
        if (asset.Url != expected) throw new IOException("GitHub 资产下载地址与所选版本不一致。");
        return new Uri(expected);
    }

    /// <summary>
    /// Downloads one asset with several parallel HTTP range requests, retrying each range from where it stopped,
    /// then checks the size and SHA-256 against the GitHub release metadata.
    /// </summary>
    public static async Task Download(Release release, Asset asset, string path, Action<long> progress, CancellationToken token)
    {
        if (asset.Digest is not null && !Regex.IsMatch(asset.Digest, @"^sha256:[0-9a-fA-F]{64}$"))
            throw new IOException("GitHub 返回的资产摘要格式不受支持。");
        var uri = AssetUri(release, asset);
        long received = 0;
        void Add(long count) => progress(Interlocked.Add(ref received, count));

        // Every range request goes through the GitHub URL, so a retry late in a long download gets a freshly signed CDN link.
        var ranged = await Probe(uri, asset.Size, token);
        using (var handle = File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                   FileOptions.Asynchronous, asset.Size))
        {
            int segments = !ranged || asset.Size < SegmentFloor * 2 ? 1
                : (int)Math.Clamp(asset.Size / SegmentFloor, 2, MaxSegments);
            if (segments == 1)
                await Stream(uri, handle, 0, asset.Size, ranged, Add, token);
            else
            {
                long chunk = asset.Size / segments;
                await Task.WhenAll(Enumerable.Range(0, segments).Select(i =>
                {
                    long start = i * chunk, end = i == segments - 1 ? asset.Size : start + chunk;
                    return Stream(uri, handle, start, end, true, Add, token);
                }));
            }
        }
        if (Interlocked.Read(ref received) != asset.Size) throw new IOException($"下载大小与 GitHub 发布信息不一致。\n{asset.Name}");
        if (asset.Digest is not null)
        {
            var digest = "sha256:" + await Task.Run(() => HashFile(path, token), token);
            if (!asset.Digest.Equals(digest, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"SHA-256 校验失败。\n{asset.Name}");
        }
    }

    static async Task<bool> Probe(Uri uri, long size, CancellationToken token)
    {
        if (size < SegmentFloor) return false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Range = new RangeHeaderValue(0, 0);
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            return response.StatusCode == HttpStatusCode.PartialContent &&
                   response.Content.Headers.ContentRange?.Length == size;
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !token.IsCancellationRequested))
        {
            return false;
        }
    }

    static async Task Stream(Uri uri, SafeFileHandle handle, long start, long end, bool ranged, Action<long> added, CancellationToken token)
    {
        var buffer = new byte[BufferSize];
        long position = start;
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                if (ranged) request.Headers.Range = new RangeHeaderValue(position, end - 1);
                else if (position != start) throw new IOException("服务器不支持断点续传。");
                using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                response.EnsureSuccessStatusCode();
                if (ranged && response.StatusCode != HttpStatusCode.PartialContent) throw new IOException("服务器未按范围返回数据。");
                await using var source = await response.Content.ReadAsStreamAsync(token);
                while (position < end)
                {
                    using var stall = CancellationTokenSource.CreateLinkedTokenSource(token);
                    stall.CancelAfter(TimeSpan.FromSeconds(30));
                    int wanted = (int)Math.Min(buffer.Length, end - position);
                    int length = await source.ReadAsync(buffer.AsMemory(0, wanted), stall.Token);
                    if (length == 0) throw new IOException("连接提前结束。");
                    await RandomAccess.WriteAsync(handle, buffer.AsMemory(0, length), position, token);
                    position += length;
                    added(length);
                }
                return;
            }
            catch (Exception ex) when (!token.IsCancellationRequested && attempt < 4 &&
                                       ex is HttpRequestException or IOException or OperationCanceledException)
            {
                if (!ranged && position != start) throw;
                await Task.Delay(TimeSpan.FromMilliseconds(600 * (attempt + 1)), token);
            }
        }
    }

    static string HashFile(string path, CancellationToken token)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.SequentialScan);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[BufferSize];
        int length;
        while ((length = input.Read(buffer)) > 0)
        {
            token.ThrowIfCancellationRequested();
            hash.AppendData(buffer, 0, length);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    /// <summary>The release notes without the auto-generated download and attestation sections.</summary>
    public static string Notes(string? raw)
    {
        var body = (raw ?? "").Replace("\r\n", "\n");
        var end = Regex.Match(body, @"(?im)^(\*\*(Website|Attestations|macOS/iOS|Windows|Linux|Android|openEuler):\*\*|#{1,4}\s+(Downloads|Assets)\s*$)");
        if (end.Success) body = body[..end.Index];
        return body.Trim();
    }

    public static void OpenInBrowser(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)) return;
        Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    }
}
