using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LlamaUpdater;

enum UpdateMode { Off, Notify, Auto }
enum MotionLevel { Full, Reduced, Off }
enum ThemeStyle { Fluent, LiquidGlass }
enum ColorMode { System, Light, Dark }
enum ProxyMode { Direct, System, Custom }
enum RenderMode { Hardware, Software }

/// <summary>Persisted preferences. One shared instance; <see cref="Changed"/> fires after every save.</summary>
sealed class AppSettings
{
    // Content
    public bool Translate { get; set; }
    public bool NvidiaOnly { get; set; }

    // Updates
    public UpdateMode Update { get; set; } = UpdateMode.Notify;
    public string? SkippedVersion { get; set; }
    /// <summary>Pre-3.1 flag, read once and folded into <see cref="Update"/>.</summary>
    [JsonPropertyName("CheckForUpdates"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? LegacyCheckForUpdates { get; set; }

    // Appearance
    public ThemeStyle Theme { get; set; } = ThemeStyle.LiquidGlass;
    public ColorMode Color { get; set; } = ColorMode.System;
    public MotionLevel Motion { get; set; } = MotionLevel.Full;
    public RenderMode Render { get; set; } = RenderMode.Hardware;
    /// <summary>0 follows the display.</summary>
    public int FrameRate { get; set; }

    // Network & install
    public ProxyMode Proxy { get; set; } = ProxyMode.System;
    public string ProxyAddress { get; set; } = "";
    public int DownloadThreads { get; set; } = 8;
    public bool DeletePackages { get; set; } = true;

    // Static initializers run in textual order: the path and options must exist before Current loads.
    static readonly string PathName = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LlamaUpdater", "settings.json");
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    public static AppSettings Current { get; } = Load();
    public static event Action<AppSettings>? Changed;

    static AppSettings Load()
    {
        AppSettings settings;
        try { settings = File.Exists(PathName) ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(PathName), Json) ?? new() : new(); }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { settings = new(); }
        if (settings.LegacyCheckForUpdates == false) settings.Update = UpdateMode.Off;
        settings.LegacyCheckForUpdates = null;
        settings.DownloadThreads = Math.Clamp(settings.DownloadThreads, 1, 16);
        return settings;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(PathName)!);
            File.WriteAllText(PathName, JsonSerializer.Serialize(this, Json));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        Changed?.Invoke(this);
    }

    /// <summary>The proxy URI for <see cref="ProxyMode.Custom"/>; a bare host:port is taken as HTTP.</summary>
    public static Uri? ParseProxy(string? text)
    {
        text = (text ?? "").Trim();
        if (text.Length == 0) return null;
        if (!text.Contains("://")) text = "http://" + text;
        return Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "socks4" or "socks4a" or "socks5"
               && uri.Port > 0 ? uri : null;
    }
}
