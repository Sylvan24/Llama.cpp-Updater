using System.Diagnostics;
using System.Net;
using System.Net.Http;

namespace LlamaUpdater;

/// <summary>
/// Builds every HttpClient in the app from the proxy setting. Clients are cached per purpose and rebuilt when the
/// proxy setting changes; requests already in flight finish on the old client.
/// </summary>
static class Net
{
    static readonly object Gate = new();
    static readonly Dictionary<string, HttpClient> Clients = [];
    static string applied = "";

    static Net()
    {
        AppSettings.Changed += settings =>
        {
            var key = Key(settings);
            lock (Gate)
            {
                if (key == applied) return;
                applied = key;
                Clients.Clear(); // old clients are left to finish their requests and be collected
            }
        };
        applied = Key(AppSettings.Current);
    }

    static string Key(AppSettings s) => $"{s.Proxy}|{(s.Proxy == ProxyMode.Custom ? s.ProxyAddress.Trim() : "")}";

    public static string UserAgent => $"LlamaUpdater/{SelfUpdate.CurrentText.TrimStart('v')}";

    /// <summary>A client for one purpose (e.g. "github", "download"), honouring the current proxy setting.</summary>
    public static HttpClient Client(string purpose, bool redirect = true, TimeSpan? timeout = null)
    {
        var key = $"{purpose}|{redirect}";
        lock (Gate)
        {
            if (Clients.TryGetValue(key, out var existing)) return existing;
            var client = new HttpClient(Handler(AppSettings.Current, redirect)) { Timeout = timeout ?? Timeout.InfiniteTimeSpan };
            client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
            Clients[key] = client;
            return client;
        }
    }

    static SocketsHttpHandler Handler(AppSettings settings, bool redirect)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = redirect,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            MaxConnectionsPerServer = 32,
            EnableMultipleHttp2Connections = true,
            ConnectTimeout = TimeSpan.FromSeconds(15)
        };
        switch (settings.Proxy)
        {
            case ProxyMode.Direct:
                handler.UseProxy = false;
                break;
            case ProxyMode.Custom when AppSettings.ParseProxy(settings.ProxyAddress) is { } uri:
                handler.UseProxy = true;
                handler.Proxy = new WebProxy(uri) { BypassProxyOnLocal = true };
                break;
            default: // System: HttpClient.DefaultProxy reads the Windows proxy settings
                handler.UseProxy = true;
                break;
        }
        return handler;
    }

    public static string Describe(AppSettings s) => s.Proxy switch
    {
        ProxyMode.Direct => "直连",
        ProxyMode.Custom => AppSettings.ParseProxy(s.ProxyAddress) is { } uri ? $"自定义代理 {uri.Scheme}://{uri.Authority}" : "自定义代理（地址无效，按系统代理）",
        _ => HttpClient.DefaultProxy.GetProxy(new Uri("https://github.com")) is { } p && p.Host != "github.com" ? $"系统代理 {p.Authority}" : "系统代理（当前未设置，等同直连）"
    };

    /// <summary>Times a small request to github.com with the given (possibly unsaved) settings.</summary>
    public static async Task<string> Test(AppSettings settings, CancellationToken token = default)
    {
        using var client = new HttpClient(Handler(settings, false)) { Timeout = TimeSpan.FromSeconds(12) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        var clock = Stopwatch.StartNew();
        using var response = await client.GetAsync("https://github.com/" + SelfUpdate.Repo + "/releases/latest", HttpCompletionOption.ResponseHeadersRead, token);
        return $"连接正常 · {clock.ElapsedMilliseconds} ms · HTTP {(int)response.StatusCode}";
    }
}
