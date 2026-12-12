using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LlamaUpdater;

/// <summary>
/// Translates Markdown release notes into Simplified Chinese while keeping the Markdown structure intact.
/// Google Translate gets only the prose: list markers, code, links, identifiers and PR numbers are swapped for
/// [[n]] placeholders first.
/// </summary>
static class Translator
{
    static readonly HttpClient Http = new(new SocketsHttpHandler { AutomaticDecompression = System.Net.DecompressionMethods.All })
    { Timeout = Timeout.InfiniteTimeSpan };
    static readonly string CacheFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LlamaUpdater", "translations");

    static readonly Regex Prefix = new(@"^(\s*(?:(?:[*+-]|\d{1,9}[.)])\s+(?:\[[ xX]\]\s+)?|#{1,6}\s+|>\s?)*)");
    static readonly Regex Keep = new(
        @"^\s*$|^\s*([-*_])(?:\s*\1){2,}\s*$|^\s*(Co-authored-by|Assisted-by|Signed-off-by|Reviewed-by):|^\s*\|?\s*:?-{2,}",
        RegexOptions.IgnoreCase);
    static readonly Regex Fence = new(@"^\s*(```|~~~)");
    static readonly Regex Protect = new(
        @"`+[^`]+`+" +                              // inline code
        @"|\]\([^)\s]+(?:\s+""[^""]*"")?\)" +       // the URL half of [text](url)
        @"|<https?://[^>]+>|https?://[^\s<>()]+" +  // URLs
        @"|<\/?[a-zA-Z][^>]*>" +                    // HTML tags
        @"|(?<![\w/])#\d+\b|(?<![\w`])@[A-Za-z0-9-]+" +
        @"|\b[A-Za-z0-9]+(?:[_.:][A-Za-z0-9]+)+(?:\([^)]*\))?(?:\[[^\]]*\])*" + // identifiers: ggml_backend_x, llama.cpp, a::b
        @"|--[a-z][\w-]+",                          // command-line flags
        RegexOptions.Compiled);
    static readonly Regex Placeholder = new(@"\[\[\s*(\d+)\s*\]\]");

    public static string? Cached(string tag)
    {
        try
        {
            var path = Path.Combine(CacheFolder, Safe(tag) + ".md");
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (IOException) { return null; }
    }

    static string Safe(string tag) => Regex.Replace(tag, @"[^\w.-]", "_");

    /// <summary>Translates with Google and caches the result per release tag.</summary>
    public static async Task<string> Translate(string tag, string markdown, CancellationToken token)
    {
        string text;
        try { text = await GoogleMarkdown(markdown, token); }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            throw new IOException("Google 翻译失败：" + ex.Message, ex);
        }
        try
        {
            Directory.CreateDirectory(CacheFolder);
            await File.WriteAllTextAsync(Path.Combine(CacheFolder, Safe(tag) + ".md"), text, token);
        }
        catch (IOException) { }
        return text;
    }

    // ---------- Google ----------

    record Segment(int Line, string Prefix, string Text, List<string> Tokens);

    static async Task<string> GoogleMarkdown(string markdown, CancellationToken token)
    {
        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        var segments = new List<Segment>();
        bool inFence = false;
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (Fence.IsMatch(line)) { inFence = !inFence; continue; }
            if (inFence || Keep.IsMatch(line)) continue;
            var prefix = Prefix.Match(line).Value;
            var content = line[prefix.Length..];
            if (!Regex.IsMatch(content, "[A-Za-z]{2}")) continue;
            var tokens = new List<string>();
            var masked = Protect.Replace(content, m =>
            {
                tokens.Add(m.Value);
                return $"[[{tokens.Count - 1}]]";
            });
            if (!Regex.IsMatch(Placeholder.Replace(masked, ""), "[A-Za-z]{2}")) continue;
            segments.Add(new(i, prefix, masked, tokens));
        }
        if (segments.Count == 0) return markdown;

        // Pack lines into requests of up to ~4000 characters and send them in parallel.
        var chunks = new List<List<Segment>>();
        var current = new List<Segment>();
        int size = 0;
        foreach (var segment in segments)
        {
            if (current.Count > 0 && size + segment.Text.Length > 4000) { chunks.Add(current); current = []; size = 0; }
            current.Add(segment);
            size += segment.Text.Length + 1;
        }
        if (current.Count > 0) chunks.Add(current);

        using var gate = new SemaphoreSlim(2);
        var results = await Task.WhenAll(chunks.Select(async chunk =>
        {
            await gate.WaitAsync(token);
            try
            {
                var translated = (await Google(string.Join("\n", chunk.Select(s => s.Text)), token)).Split('\n');
                if (translated.Length == chunk.Count) return translated;
                // Line count drifted: fall back to one request per line for this chunk.
                // Sequential on purpose: a burst of per-line requests trips Google's 429 limit.
                var single = new string[chunk.Count];
                for (int i = 0; i < chunk.Count; i++) single[i] = await Google(chunk[i].Text, token);
                return single;
            }
            finally { gate.Release(); }
        }));

        var output = (string[])lines.Clone();
        int index = 0;
        foreach (var (chunk, translated) in chunks.Zip(results))
        {
            for (int k = 0; k < chunk.Count; k++, index++)
            {
                var segment = chunk[k];
                var text = Placeholder.Replace(translated[k].Trim(), m =>
                    int.TryParse(m.Groups[1].Value, out var n) && n < segment.Tokens.Count ? segment.Tokens[n] : m.Value);
                text = Regex.Replace(text, @"\*\*\s+(.+?)\s+\*\*", "**$1**");
                text = Regex.Replace(text, @"(?<=\])\s+(?=\()", "");
                text = Regex.Replace(text, @"\s*([：，。；！？])\s*", "$1");
                output[segment.Line] = segment.Prefix + text;
            }
        }
        return string.Join("\n", output);
    }

    static async Task<string> Google(string text, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://translate.googleapis.com/translate_a/single?client=gtx&sl=en&tl=zh-CN&dt=t")
            { Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["q"] = text }) };
            request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
            using var response = await Http.SendAsync(request, timeout.Token);
            if ((int)response.StatusCode is 429 or 503 && attempt < 3)
            {
                var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(1.5 * (attempt + 1));
                await Task.Delay(wait < TimeSpan.FromSeconds(8) ? wait : TimeSpan.FromSeconds(8), token);
                continue;
            }
            response.EnsureSuccessStatusCode();
            return await ReadGoogle(response, timeout.Token);
        }
    }

    static async Task<string> ReadGoogle(HttpResponseMessage response, CancellationToken token)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        var result = string.Concat(json.RootElement[0].EnumerateArray().Select(segment => segment[0].GetString()));
        if (string.IsNullOrWhiteSpace(result)) throw new IOException("返回空结果。");
        return result.TrimEnd('\n');
    }
}

/// <summary>Small persisted preferences.</summary>
sealed class AppSettings
{
    public bool Translate { get; set; }
    public bool CheckForUpdates { get; set; } = true;
    public string? SkippedVersion { get; set; }
    public bool NvidiaOnly { get; set; }

    static readonly string PathName = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LlamaUpdater", "settings.json");

    public static AppSettings Load()
    {
        try { return File.Exists(PathName) ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(PathName)) ?? new() : new(); }
        catch (Exception ex) when (ex is IOException or JsonException) { return new(); }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(PathName)!);
            File.WriteAllText(PathName, JsonSerializer.Serialize(this));
        }
        catch (IOException) { }
    }
}
