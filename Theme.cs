using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Microsoft.Win32;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace LlamaUpdater;

/// <summary>
/// Applies the theme style (Windows 11 Mica or liquid glass) and color mode to every window that registered itself.
/// Liquid glass = slowly drifting colored light behind translucent, rim-lit glass cards.
/// </summary>
static class Appearance
{
    static readonly List<WeakReference<FluentWindow>> Windows = [];
    static string applied = "";

    /// <summary>Raised after brushes changed, so content rendered with brushes (the changelog) can redraw.</summary>
    public static event Action? Applied;

    public static bool IsDark { get; private set; } = true;
    public static bool IsGlass => AppSettings.Current.Theme == ThemeStyle.LiquidGlass;

    public static void Initialize()
    {
        Apply(force: true);
        AppSettings.Changed += _ => Apply();
        SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.VisualStyle or UserPreferenceCategory.Color)
                Application.Current?.Dispatcher.BeginInvoke(() => Apply(force: true));
        };
    }

    static bool SystemIsDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is not int light || light == 0;
        }
        catch (Exception) { return true; }
    }

    /// <summary>Puts the glass backdrop into a window's root grid and keeps the window in sync with the theme.</summary>
    public static void Attach(FluentWindow window, Grid root)
    {
        var backdrop = new GlassBackdrop();
        Grid.SetRowSpan(backdrop, Math.Max(1, root.RowDefinitions.Count));
        Grid.SetColumnSpan(backdrop, Math.Max(1, root.ColumnDefinitions.Count));
        Panel.SetZIndex(backdrop, -100);
        root.Children.Insert(0, backdrop);
        window.Tag = backdrop;
        Windows.Add(new WeakReference<FluentWindow>(window));
        window.Closed += (_, _) => backdrop.Stop();
        Style(window);
    }

    static void Apply(bool force = false)
    {
        var s = AppSettings.Current;
        var dark = s.Color switch { ColorMode.Light => false, ColorMode.Dark => true, _ => SystemIsDark() };
        var key = $"{s.Theme}|{dark}|{s.Motion}";
        if (!force && key == applied) return;
        var themeChanged = dark != IsDark || applied.Length == 0 || force;
        applied = key;
        IsDark = dark;
        if (themeChanged) ApplicationThemeManager.Apply(dark ? ApplicationTheme.Dark : ApplicationTheme.Light, WindowBackdropType.None, true);
        Palette(dark);
        Glass(dark, s.Theme == ThemeStyle.LiquidGlass);
        foreach (var reference in Windows.ToArray())
        {
            if (reference.TryGetTarget(out var window)) Style(window);
            else Windows.Remove(reference);
        }
        Applied?.Invoke();
    }

    static void Style(FluentWindow window)
    {
        var glass = IsGlass;
        window.WindowBackdropType = glass ? WindowBackdropType.None : WindowBackdropType.Mica;
        window.Background = glass ? new SolidColorBrush(IsDark ? Color.FromRgb(0x0B, 0x10, 0x20) : Color.FromRgb(0xEE, 0xF1, 0xFB)) : Brushes.Transparent;
        if (window.Tag is GlassBackdrop backdrop)
            backdrop.Show(glass, IsDark, AppSettings.Current.Motion == MotionLevel.Full);
    }

    static Color Hex(string hex) => (Color)ColorConverter.ConvertFromString(hex)!;
    static void Set(string key, Brush brush) { brush.Freeze(); Application.Current.Resources[key] = brush; }
    static void Set(string key, string color) => Set(key, new SolidColorBrush(Hex(color)));
    static LinearGradientBrush Vertical(string top, string bottom) => new(Hex(top), Hex(bottom), 90);

    static void Palette(bool dark)
    {
        Set("BadgeNvInk", dark ? "#A4DC4E" : "#3D6B00");
        Set("BadgeNvBack", dark ? "#2E76B900" : "#2476B900");
        Set("BadgeMoeInk", dark ? "#CDB3FF" : "#6236C4");
        Set("BadgeMoeBack", dark ? "#33A47BFF" : "#1F7B4FE0");
        Set("BadgeQwenInk", dark ? "#99CCFF" : "#1A5BA8");
        Set("BadgeQwenBack", dark ? "#333B8EEA" : "#1F3B8EEA");
        Set("CodeInk", dark ? "#F2BE85" : "#9A4A00");
    }

    static readonly string[] GlassKeys =
        ["LayerFillColorDefaultBrush", "CardBackgroundFillColorDefaultBrush", "CardBackgroundFillColorSecondaryBrush", "CardStrokeColorDefaultBrush"];

    /// <summary>Glass surfaces: translucent fills with a light top edge, so the backdrop glows through.</summary>
    static void Glass(bool dark, bool on)
    {
        var resources = Application.Current.Resources;
        if (!on)
        {
            foreach (var key in GlassKeys) resources.Remove(key);
            return;
        }
        if (dark)
        {
            Set("LayerFillColorDefaultBrush", "#12FFFFFF");
            Set("CardBackgroundFillColorDefaultBrush", Vertical("#22FFFFFF", "#0EFFFFFF"));
            Set("CardBackgroundFillColorSecondaryBrush", "#14FFFFFF");
            Set("CardStrokeColorDefaultBrush", Vertical("#4DFFFFFF", "#0FFFFFFF"));
        }
        else
        {
            Set("LayerFillColorDefaultBrush", "#4DFFFFFF");
            Set("CardBackgroundFillColorDefaultBrush", Vertical("#C8FFFFFF", "#8CFFFFFF"));
            Set("CardBackgroundFillColorSecondaryBrush", "#99FFFFFF");
            Set("CardStrokeColorDefaultBrush", Vertical("#FFFFFFFF", "#40FFFFFF"));
        }
    }
}

/// <summary>Soft blobs of colored light that drift slowly; drawn under everything in liquid-glass mode.</summary>
sealed class GlassBackdrop : Grid
{
    record Blob(double X, double Y, double R, string Dark, string Light, double DarkAlpha, double LightAlpha, double Dx, double Dy, double Seconds);

    static readonly Blob[] Blobs =
    [
        new(260, 170, 560, "#7C3AED", "#C4B5FD", .60, .80, 170, 90, 26),
        new(1360, 220, 500, "#0EA5E9", "#A5F3FC", .50, .85, -150, 130, 31),
        new(1180, 920, 620, "#DB2777", "#FBCFE8", .34, .75, -130, -110, 37),
        new(330, 960, 540, "#2563EB", "#BFDBFE", .50, .80, 140, -90, 29),
        new(820, 520, 380, "#14B8A6", "#DDD6FE", .28, .65, 100, 120, 23),
    ];

    readonly Canvas canvas = new() { Width = 1600, Height = 1000 };
    readonly List<(Ellipse Shape, TranslateTransform Move, ScaleTransform Scale, Blob Spec)> shapes = [];
    bool? lastDark;
    bool animating;

    public GlassBackdrop()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
        Children.Add(new Viewbox { Stretch = Stretch.UniformToFill, Child = canvas });
        foreach (var blob in Blobs)
        {
            var move = new TranslateTransform();
            var scale = new ScaleTransform(1, 1, blob.R, blob.R);
            var ellipse = new Ellipse { Width = blob.R * 2, Height = blob.R * 2, RenderTransform = new TransformGroup { Children = { scale, move } } };
            Canvas.SetLeft(ellipse, blob.X - blob.R);
            Canvas.SetTop(ellipse, blob.Y - blob.R);
            canvas.Children.Add(ellipse);
            shapes.Add((ellipse, move, scale, blob));
        }
        Visibility = Visibility.Collapsed;
    }

    public void Show(bool visible, bool dark, bool animate)
    {
        Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (lastDark != dark)
        {
            lastDark = dark;
            foreach (var (shape, _, _, spec) in shapes)
            {
                var color = (Color)ColorConverter.ConvertFromString(dark ? spec.Dark : spec.Light)!;
                var alpha = (byte)(255 * (dark ? spec.DarkAlpha : spec.LightAlpha));
                var brush = new RadialGradientBrush(new GradientStopCollection
                {
                    new(Color.FromArgb(alpha, color.R, color.G, color.B), 0),
                    new(Color.FromArgb((byte)(alpha * 0.45), color.R, color.G, color.B), 0.5),
                    new(Color.FromArgb(0, color.R, color.G, color.B), 1)
                });
                brush.Freeze();
                shape.Fill = brush;
            }
        }
        if (visible && animate) Start(); else Stop();
    }

    void Start()
    {
        if (animating) return;
        animating = true;
        foreach (var (_, move, scale, spec) in shapes)
        {
            var duration = TimeSpan.FromSeconds(spec.Seconds);
            DoubleAnimation Drift(double to, double factor = 1) =>
                Timeline30(new DoubleAnimation(0, to, duration * factor)
                { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } });
            move.BeginAnimation(TranslateTransform.XProperty, Drift(spec.Dx));
            move.BeginAnimation(TranslateTransform.YProperty, Drift(spec.Dy, 1.3));
            var breathe = Timeline30(new DoubleAnimation(1, 1.14, duration * 0.8)
            { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } });
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, breathe);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, breathe);
        }
    }

    /// <summary>The drift is slow; 30 fps is indistinguishable and halves the GPU work.</summary>
    static DoubleAnimation Timeline30(DoubleAnimation animation)
    {
        Timeline.SetDesiredFrameRate(animation, 30);
        return animation;
    }

    public void Stop()
    {
        if (!animating) return;
        animating = false;
        foreach (var (_, move, scale, _) in shapes)
        {
            move.BeginAnimation(TranslateTransform.XProperty, null);
            move.BeginAnimation(TranslateTransform.YProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        }
    }
}

/// <summary>Fluent-style entrance motion, scaled by the animation setting.</summary>
static class Motion
{
    public static MotionLevel Level => AppSettings.Current.Motion;
    public static bool Enabled => Level != MotionLevel.Off;
    /// <summary>Staggered list entrances only in the full setting.</summary>
    public static bool Stagger => Level == MotionLevel.Full;

    public static void Enter(UIElement element, int delayMs, double offset, int durationMs, bool horizontal = false)
    {
        if (Level == MotionLevel.Off) { element.BeginAnimation(UIElement.OpacityProperty, null); element.Opacity = 1; return; }
        if (Level == MotionLevel.Reduced) { delayMs = 0; offset = 0; durationMs = (int)(durationMs * 0.6); }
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
