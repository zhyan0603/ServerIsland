using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using ServerIsland.Core;

namespace ServerIsland.Desktop.Ui;

/// 和 Swift 版 Theme.swift 一致的配色：默认深色（刘海与桌宠始终深色）；
/// 工作台在浅色外观下通过 `using (Hue.Scope(true))` 切换到浅色自适应色板。
public static class Hue
{
    [ThreadStatic] static bool _light;
    public static bool IsLight => _light;

    public readonly struct ThemeScope : IDisposable
    {
        readonly bool _prev;
        public ThemeScope(bool light) { _prev = _light; _light = light; }
        public void Dispose() => _light = _prev;
    }

    public static ThemeScope Scope(bool light) => new(light);

    static Color Rgb(double r, double g, double b, double a = 1) =>
        Color.FromArgb((byte)Math.Round(a * 255), (byte)Math.Round(r * 255), (byte)Math.Round(g * 255), (byte)Math.Round(b * 255));

    static Color Pick(Color dark, Color light) => _light ? light : dark;

    static readonly Color MintD = Rgb(0.35, 0.91, 0.70), MintL = Rgb(0.05, 0.60, 0.41);
    static readonly Color CyanD = Rgb(0.36, 0.76, 1.00), CyanL = Rgb(0.01, 0.50, 0.78);
    static readonly Color AmberD = Rgb(1.00, 0.75, 0.30), AmberL = Rgb(0.78, 0.45, 0.00);
    static readonly Color CoralD = Rgb(1.00, 0.43, 0.43), CoralL = Rgb(0.84, 0.21, 0.24);
    static readonly Color BlueD = Rgb(0.45, 0.62, 1.00), BlueL = Rgb(0.20, 0.42, 0.87);
    static readonly Color VioletD = Rgb(0.66, 0.55, 1.00), VioletL = Rgb(0.45, 0.30, 0.84);

    static readonly Color TextD = Rgb(1, 1, 1, 0.94), TextL = Rgb(0.08, 0.08, 0.08, 0.94);
    static readonly Color SecondaryD = Rgb(1, 1, 1, 0.58), SecondaryL = Rgb(0.12, 0.12, 0.12, 0.68);
    static readonly Color TertiaryD = Rgb(1, 1, 1, 0.36), TertiaryL = Rgb(0.12, 0.12, 0.12, 0.48);
    static readonly Color HairlineD = Rgb(1, 1, 1, 0.08), HairlineL = Rgb(0, 0, 0, 0.08);
    static readonly Color CardD = Rgb(1, 1, 1, 0.055), CardL = Rgb(1, 1, 1, 1.0);
    static readonly Color CardBorderD = Rgb(1, 1, 1, 0.09), CardBorderL = Rgb(0, 0, 0, 0.085);
    static readonly Color CardShadowD = Rgb(0, 0, 0, 0.0), CardShadowL = Rgb(0, 0, 0, 0.06);
    static readonly Color CanvasD = Rgb(0.068, 0.068, 0.068), CanvasL = Rgb(0.961, 0.965, 0.973);
    static readonly Color SidebarD = Rgb(0.096, 0.096, 0.096), SidebarL = Rgb(0.929, 0.935, 0.947);
    static readonly Color SurfaceD = Rgb(1, 1, 1, 0.055), SurfaceL = Rgb(0, 0, 0, 0.045);
    static readonly Color SurfaceHoverD = Rgb(1, 1, 1, 0.09), SurfaceHoverL = Rgb(0, 0, 0, 0.065);
    static readonly Color SurfaceStrongD = Rgb(1, 1, 1, 0.13), SurfaceStrongL = Rgb(0, 0, 0, 0.095);
    static readonly Color TrackD = Rgb(1, 1, 1, 0.10), TrackL = Rgb(0, 0, 0, 0.085);
    static readonly Color TooltipBgD = Rgb(0.05, 0.05, 0.05, 0.94), TooltipBgL = Rgb(1, 1, 1, 0.96);

    public static Color Mint => Pick(MintD, MintL);
    public static Color Cyan => Pick(CyanD, CyanL);
    public static Color Amber => Pick(AmberD, AmberL);
    public static Color Coral => Pick(CoralD, CoralL);
    public static Color Blue => Pick(BlueD, BlueL);
    public static Color Violet => Pick(VioletD, VioletL);
    public static readonly Color White = Colors.White;

    public static Color WithAlpha(this Color c, double a) => Color.FromArgb((byte)Math.Round(a * c.A), c.R, c.G, c.B);

    /// 深色背景下为白底透明，浅色工作台下自动反转为黑底透明，保证胶囊/悬停/分隔线对比度一致。
    public static Color W(double a) => _light ? Rgb(0, 0, 0, a) : Rgb(1, 1, 1, a);

    public static Color Text => Pick(TextD, TextL);
    public static Color Secondary => Pick(SecondaryD, SecondaryL);
    public static Color Tertiary => Pick(TertiaryD, TertiaryL);
    public static Color Hairline => Pick(HairlineD, HairlineL);
    public static Color Card => Pick(CardD, CardL);
    public static Color CardBorder => Pick(CardBorderD, CardBorderL);
    public static Color CardShadow => Pick(CardShadowD, CardShadowL);
    public static Color Canvas => Pick(CanvasD, CanvasL);
    public static Color Sidebar => Pick(SidebarD, SidebarL);
    public static Color Surface => Pick(SurfaceD, SurfaceL);
    public static Color SurfaceHover => Pick(SurfaceHoverD, SurfaceHoverL);
    public static Color SurfaceStrong => Pick(SurfaceStrongD, SurfaceStrongL);
    public static Color Track => Pick(TrackD, TrackL);
    public static Color TooltipBg => Pick(TooltipBgD, TooltipBgL);

    static readonly Dictionary<Color, IBrush> Cache = [];

    public static IBrush B(this Color c)
    {
        lock (Cache)
        {
            if (!Cache.TryGetValue(c, out var b)) Cache[c] = b = new ImmutableSolidColorBrush(c);
            return b;
        }
    }

    public static IBrush Horizontal(Color a, Color b) => new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
        GradientStops = { new GradientStop(a, 0), new GradientStop(b, 1) },
    };

    public static IBrush Vertical(Color top, Color bottom) => new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0.5, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(0.5, 1, RelativeUnit.Relative),
        GradientStops = { new GradientStop(top, 0), new GradientStop(bottom, 1) },
    };

    public static IBrush Progress => Horizontal(Mint, Cyan);
    public static IBrush TimeProgress => _light
        ? Horizontal(Rgb(0, 0, 0, 0.28), Rgb(0, 0, 0, 0.48))
        : Horizontal(Rgb(1, 1, 1, 0.55 * 0.7), Rgb(1, 1, 1, 0.85 * 0.7));

    public static Color For(JobState s) => s switch
    {
        JobState.Running or JobState.Completing => Mint,
        JobState.Pending => Amber,
        JobState.Completed => Blue,
        JobState.Failed or JobState.Timeout => Coral,
        _ => Tertiary,
    };

    public static Color For(HostHealth h) => h.Kind switch
    {
        HealthKind.Ok => Mint,
        HealthKind.NeedsLogin => Amber,
        HealthKind.Error => Coral,
        _ => Tertiary,
    };

    /// 资源占用越高颜色越"热"。
    public static Color Load(double fraction) => fraction < 0.6 ? Mint : fraction < 0.85 ? Amber : Coral;

    /// 界面字体：Windows 用 Segoe UI Variable / 微软雅黑，Linux 用 Noto / Ubuntu，macOS（开发）用苹方。
    public static readonly FontFamily Sans = new(
        "Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI, PingFang SC, Helvetica Neue, Noto Sans CJK SC, Noto Sans SC, Ubuntu, Cantarell, Noto Sans, DejaVu Sans");
    public static readonly FontFamily Mono = new(
        "Cascadia Mono, Consolas, Menlo, SF Mono, JetBrains Mono, DejaVu Sans Mono, Noto Sans Mono, Liberation Mono, monospace");

    /// SwiftUI 的字号在 Windows / Linux 上视觉偏小，统一略放大一点点，布局尺寸不变。
    public const double FontScale = 1.0;
}
