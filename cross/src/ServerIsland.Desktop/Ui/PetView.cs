using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using ServerIsland.Core;

namespace ServerIsland.Desktop.Ui;

public enum PetRole { Server, Agent }

/// 刘海里的小宠物：像素小章鱼 "Tako"（与 Swift 版 Pet.swift 的网格、配色、动画完全一致）。
public static class PetSprite
{
    public const int Width = 16, Height = 14;
    public const int AgentWidth = 20, AgentHeight = 16;

    static readonly string[] Head =
    [
        "......BBBB......",
        "....BBBBBBBB....",
        "...BHHBBBBBBB...",
        "..BHHBBBBBBBBB..",
        "..BHBBBBBBBBBB..",
        ".BBBBBBBBBBBBBB.",
        ".BBBBBBBBBBBBBB.",
        ".BBBBBBBBBBBBBB.",
        ".BBBBBBBBBBBBBB.",
        "..SBBBBBBBBBBS..",
    ];
    static readonly string[] LegsA = [".SBB.BB..BB.BBS.", ".BB..BB..BB..BB.", "BB..BB....BB..BB", "B...B......B...B"];
    static readonly string[] LegsB = [".SBB.BB..BB.BBS.", "..BB.BB..BB.BB..", "..B..BB..BB..B..", ".BB...B..B...BB."];
    /// 收拢的腿（开心蹦起来时）
    static readonly string[] LegsTucked = [".SBBBBB..BBBBBS.", "..BB.BB..BB.BB..", "...B.B....B.B...", "................"];

    static readonly string[] Agent =
    [
        "....................",
        "....BBBBB...........",
        "..BBHBBBBBB.........",
        ".BBHBBBBBBBB........",
        ".BHBBBBBBBBBB.......",
        "BBBBBBBBBBBBB.......",
        "BBBBBBBBBWEBB.......",
        "BBBBBBBBBEEBB..UUUUU",
        "BBBBBBBBBBCBB.UIDDUI",
        ".BBBBBBBBBBE..UIDDII",
        ".SBBBBBBBBB...UILDII",
        ".BBSBBSBB.BB.UIIDII.",
        "BB.BB..BB..BBBUUUUU.",
        "B..B....BB..BIUDUII.",
        "............UUUUUUU.",
        "....................",
    ];

    /// 每次只动触手和光标，电脑留在原位。
    static char[][] AgentFrame(PetMood mood, int tick)
    {
        var grid = Agent.Select(row => row.ToCharArray()).ToArray();
        switch (mood)
        {
            case PetMood.Working when tick % 2 != 0:
                grid[11][12] = 'B';
                grid[12][13] = 'U';
                grid[12][14] = 'B';
                grid[10][15] = 'U';
                break;
            case PetMood.Idle when tick % 14 == 0:
            case PetMood.Waiting:
                grid[6][9] = 'B';
                grid[6][10] = 'B';
                break;
            case PetMood.Happy:
                grid[6][9] = 'B';
                grid[7][9] = 'B';
                grid[7][11] = 'E';
                break;
            case PetMood.Worried:
                int top = tick % 2 == 0 ? 0 : 1;
                foreach (var dy in new[] { 0, 1, 2, 4 }) grid[top + dy][16] = 'Y';
                break;
            case PetMood.Sad:
                grid[4][13] = 'R';
                grid[5][14] = 'R';
                break;
        }
        return grid;
    }

    public static char[][] Frame(PetMood mood, int tick, PetRole role = PetRole.Server)
    {
        if (role == PetRole.Agent && mood != PetMood.Music) return AgentFrame(mood, tick);
        var legs = mood switch
        {
            PetMood.Working or PetMood.Training or PetMood.Sprint => tick % 2 == 0 ? LegsA : LegsB,
            PetMood.Happy => tick % 2 == 0 ? LegsTucked : LegsA,
            _ => LegsA,
        };
        var g = Head.Concat(legs).Select(r => r.ToCharArray()).ToArray();
        void Put(int r, int c, char ch) { if (r >= 0 && r < Height && c >= 0 && c < Width) g[r][c] = ch; }
        // 腮红
        Put(8, 3, 'C'); Put(8, 12, 'C');

        bool blink = mood == PetMood.Idle && tick % 14 == 0;
        switch (mood)
        {
            case PetMood.Sprint:
                for (int col = 2; col <= 13; col++) Put(3, col, 'Y');
                Put(2, 13, 'Y'); Put(1, 14, 'Y'); Put(tick % 2, 15, 'Y');
                foreach (var c in new[] { 4, 11 }) {
                    Put(5, c + (c < 8 ? -1 : 1), 'E'); Put(6, c, 'E'); Put(7, c, 'E');
                }
                Put(8, 7, 'M'); Put(8, 8, 'M');
                break;
            case PetMood.Happy:
                // ^ ^ 眯眼笑 + 张嘴
                foreach (var c in new[] { 4, 11 }) { Put(6, c, 'E'); Put(7, c - 1, 'E'); Put(7, c + 1, 'E'); }
                Put(8, 7, 'M'); Put(8, 8, 'M'); Put(9, 7, 'C'); Put(9, 8, 'C');
                break;
            case PetMood.Sad:
                // x x 晕了 + 撇嘴 + 一滴汗
                foreach (var c in new[] { 4, 11 })
                {
                    Put(5, c - 1, 'E'); Put(5, c + 1, 'E'); Put(6, c, 'E'); Put(7, c - 1, 'E'); Put(7, c + 1, 'E');
                }
                Put(9, 7, 'M'); Put(9, 8, 'M'); Put(8, 6, 'M'); Put(8, 9, 'M');
                Put(2, 13, 'R'); Put(3, 13, 'R'); Put(3, 14, 'R');
                break;
            case PetMood.Waiting:
                // 半闭的困眼
                foreach (var c in new[] { 4, 10 }) { Put(6, c, 'S'); Put(6, c + 1, 'S'); Put(7, c, 'E'); Put(7, c + 1, 'E'); }
                break;
            default:
                if (blink) foreach (var c in new[] { 4, 10 }) { Put(7, c, 'E'); Put(7, c + 1, 'E'); }
                else foreach (var c in new[] { 4, 10 }) { Put(6, c, 'W'); Put(6, c + 1, 'E'); Put(7, c, 'E'); Put(7, c + 1, 'E'); }
                if (mood == PetMood.Worried) { Put(2, 13, 'R'); Put(3, 13, 'R'); Put(3, 14, 'R'); }
                Put(8, 7, 'M'); Put(8, 8, 'M');
                break;
        }
        return mood switch
        {
            PetMood.Training or PetMood.Wave or PetMood.Sparkle or PetMood.Bubble or PetMood.Sprout or
                PetMood.Flower or PetMood.Music or PetMood.Coffee or PetMood.Moon => Decorate(g, mood, tick),
            _ => g,
        };
    }

    static char[][] Decorate(char[][] source, PetMood mood, int tick)
    {
        var grid = Enumerable.Range(0, 16).Select(_ => new string('.', 21).ToCharArray()).ToArray();
        for (int r = 0; r < source.Length; r++) source[r].CopyTo(grid[r+2], 2);
        void Put(int x, int y, string pixels)
        {
            for (int j = 0; j < pixels.Length; j++)
                if (pixels[j] != ' ') grid[y+2][x+2+j] = pixels[j];
        }
        int t = tick % 2, k = tick % 8;
        switch (mood)
        {
        case PetMood.Wave:
            Put(10, 6, "BB");
            Put(7, 9, "CC");
            Put(13, 10, "BBB");
            Put(13, 11, "...");
            Put(13, 12, "...");
            Put(13, 13, "...");
            Put(15, 9, "BB");
            Put(16, 8, "BB");
            Put(16+t, 7, "BB");
            Put(15+t*2, 6, "BB");
            break;
        case PetMood.Training:
            Put(7, 8, "MMM");
            Put(8, 9, "FC");
            Put(8, 10, "CC");
            break;
        case PetMood.Sparkle:
            Put(4, 6, "EB");
            Put(10, 6, "BE");
            Put(3, 7, "EBE");
            Put(10, 7, "EBE");
            Put(7, 9, "CC");
            Put(0, 2, "Y");
            Put(15, 0, "Y");
            int x = k < 4 ? 0 : 15; int y = k < 4 ? 2 : 0;
            Put(x-1, y, "YWY"); Put(x, y-1, "Y"); Put(x, y+1, "Y");
            break;
        case PetMood.Bubble:
            Put(7, 8, "BB");
            Put(9, 8, "MM");
            Put(10, 9, "M");
            if (k < 2) {
                Put(11, 8, "RR"); Put(11, 9, "RL");
            } else if (k < 6) {
                int u = 10 + k / 2; int v = 7 - k / 2;
                Put(u, v, " LLL"); Put(u, v+1, "LWUUR"); Put(u, v+2, "LUUUR");
                Put(u, v+3, "LUUUR"); Put(u, v+4, " RRR");
            } else {
                Put(12, 4, "L"); Put(15, 3, "R"); Put(18, 5, "W"); Put(17, 9, "R");
            }
            break;
        case PetMood.Sprout:
            Put(7, 0, "SG");
            Put(4+t, -1, "GGG  GGG");
            Put(5+t, 0, "SGGGGGS");
            Put(10+t, -2, "GGG");
            Put(6, 8, "MBBM");
            Put(7, 9, "MM");
            break;
        case PetMood.Flower:
            Put(11, 0, " CC");
            Put(10, 1, "FCCCCF");
            Put(10, 2, "CCYYCC");
            Put(11, 3, "FCCF");
            Put(12, 4, "CC");
            Put(4, 6, "EB");
            Put(10, 6, "BE");
            Put(3, 7, "EBE");
            Put(10, 7, "EBE");
            Put(7, 9, "CC");
            break;
        case PetMood.Music:
            Put(5, -1, "PPPPPP");
            Put(3, 0, "PP    PP");
            Put(2, 1, "P          P");
            Put(1, 2, "P            P");
            Put(0, 3, "P              P");
            Put(-1, 4, " AA");
            Put(-1, 5, "APA");
            Put(-1, 6, "APA");
            Put(-1, 7, "APA");
            Put(-1, 8, "APA");
            Put(-1, 9, " AA");
            Put(14, 4, " AA");
            Put(14, 5, "APA");
            Put(14, 6, "APA");
            Put(14, 7, "APA");
            Put(14, 8, "APA");
            Put(14, 9, " AA");
            Put(16, 0-t, " YY");
            Put(16, 1-t, " Y");
            Put(15, 2-t, "YY");
            Put(15, 3-t, "YY");
            if (k < 5) { Put(4, 6, "BB"); Put(10, 6, "BB"); }
            break;
        case PetMood.Coffee:
            Put(10, 9, "WWWWWW");
            Put(10, 10, "WKKKKWWW");
            Put(10, 11, "WWWWWW W");
            Put(10, 12, "LWWWWLLL");
            Put(11, 13, "LLLL");
            Put(9, 11, "BB");
            Put(16, 7, "H");
            Put(16+t, 6, "H");
            Put(17-t, 5, "H");
            break;
        case PetMood.Moon:
            Put(4, 6, "SS"); Put(10, 6, "SS");
            Put(12, -2, " YY");
            Put(12, -1, "YY");
            Put(12, 0, "YY");
            Put(12, 1, "YYY  Y");
            Put(13, 2, "YYYY");
            Put(-1, 2+t, "Y");
            Put(2, -1, "W");
            Put(7, 8, "MM");
            break;
        }
        return grid;
    }

    static Color Rgb(double r, double g, double b) => Color.FromRgb((byte)Math.Round(r * 255), (byte)Math.Round(g * 255), (byte)Math.Round(b * 255));

    public static Color? ColorOf(char ch, PetMood mood)
    {
        bool sad = mood == PetMood.Sad;
        return ch switch
        {
            'B' => sad ? Rgb(1.00, 0.55, 0.55) : Rgb(0.36, 0.90, 0.71),
            'S' => sad ? Rgb(0.80, 0.33, 0.36) : Rgb(0.18, 0.68, 0.53),
            'H' => sad ? Rgb(1.00, 0.80, 0.80) : Rgb(0.74, 0.98, 0.87),
            'E' or 'M' => Rgb(0.04, 0.06, 0.12),
            'G' => Rgb(0.69, 0.96, 0.41),
            'F' => Rgb(1, 0.40, 0.52),
            'A' => Rgb(0.59, 0.67, 1),
            'P' => Rgb(0.78, 0.72, 1),
            'K' => Rgb(0.60, 0.34, 0.22),
            'Y' => Hue.Amber,
            'W' => Colors.White,
            'C' => Rgb(1.00, 0.56, 0.67),
            'R' => Rgb(0.49, 0.78, 1.00),
            'U' => Rgb(0.60, 0.73, 1.00),
            'I' => Rgb(0.32, 0.48, 0.78),
            'D' => Rgb(0.16, 0.19, 0.28),
            'L' => Rgb(0.51, 0.84, 1.00),
            _ => null,
        };
    }

    /// 动画帧率很低（2–3 fps），几乎不占资源。
    public static double Interval(PetMood mood) => mood switch
    {
        PetMood.Working or PetMood.Sprint => 0.32,
        PetMood.Happy => 0.26,
        PetMood.Waiting => 0.9,
        _ => 0.45,
    };
}

/// 像素宠物视图。Animated 为 false 时渲染静态帧（预览用）。
public sealed class PetView : Control
{
    public PetMood Mood { get; set; }
    public PetRole Role { get; }
    readonly double _size;
    readonly bool _animated;
    public DateTime WaveUntil { get; set; }
    int _tick = 3;

    PetMood Pose()
    {
        if (!_animated) return Mood;
        if (Role == PetRole.Agent)
            return Mood == PetMood.Working && _tick % 64 < 12 ? PetMood.Music : Mood;
        var now = DateTime.Now;
        if (now < WaveUntil && Mood is PetMood.Idle or PetMood.Working or PetMood.Training or PetMood.LongTraining or PetMood.Coffee or PetMood.Waiting)
            return PetMood.Wave;
        return Mood switch
        {
            PetMood.Idle when now.Hour >= 23 || now.Hour < 6 => _tick % 64 < 48 ? PetMood.Moon : PetMood.Idle,
            PetMood.Idle => _tick % 48 < 8 ? PetMood.Bubble : PetMood.Idle,
            PetMood.LongTraining when _tick % 96 >= 84 => PetMood.Coffee,
            PetMood.Training or PetMood.LongTraining => _tick % 32 < 10 ? PetMood.Training : PetMood.Working,
            PetMood.Coffee => _tick % 64 < 10 ? PetMood.Coffee : PetMood.Working,
            PetMood.Sparkle or PetMood.Flower => _tick % 6 < 2 ? PetMood.Happy : Mood,
            _ => Mood
        };
    }

    static readonly Dictionary<Color, ISolidColorBrush> BrushCache = new();
    static readonly Dictionary<Color, RadialGradientBrush> GlowCache = new();
    static readonly HashSet<PetView> ActiveViews = [];
    static DispatcherTimer? SharedClock;

    static ISolidColorBrush CachedBrush(Color c)
    {
        if (!BrushCache.TryGetValue(c, out var b)) BrushCache[c] = b = new SolidColorBrush(c);
        return b;
    }

    static RadialGradientBrush CachedGlow(Color c)
    {
        if (!GlowCache.TryGetValue(c, out var b))
            GlowCache[c] = b = new RadialGradientBrush
            {
                GradientStops = { new GradientStop(c, 0), new GradientStop(c.WithAlpha(0), 1) },
            };
        return b;
    }

    static void Register(PetView view)
    {
        ActiveViews.Add(view);
        if (SharedClock == null)
        {
            SharedClock = new DispatcherTimer(TimeSpan.FromMilliseconds(220), DispatcherPriority.Background, (_, _) => TickAll());
        }
        if (!SharedClock.IsEnabled) SharedClock.Start();
    }

    static void Unregister(PetView view)
    {
        ActiveViews.Remove(view);
        if (ActiveViews.Count == 0) SharedClock?.Stop();
    }

    static void TickAll()
    {
        if (ActiveViews.Count == 0) { SharedClock?.Stop(); return; }
        var now = DateTime.Now;
        var sec = now.TimeOfDay.TotalSeconds;
        foreach (var v in ActiveViews.ToArray()) v.OnClockTick(now, sec);
    }

    bool _lastWaving;

    void OnClockTick(DateTime now, double seconds)
    {
        if (!IsVisible) return;
        if (TopLevel.GetTopLevel(this) is Window { IsVisible: false } or Window { WindowState: WindowState.Minimized }) return;
        double interval = PetSprite.Interval(Mood);
        int nextTick = (int)(seconds / interval);
        bool waving = now < WaveUntil;
        if (nextTick == _tick && waving == _lastWaving) return;
        _tick = nextTick;
        _lastWaving = waving;
        InvalidateVisual();
    }

    readonly bool _showGlow;

    public PetView(PetMood mood, double size = 20, bool animated = true, PetRole role = PetRole.Server, bool showGlow = true)
    {
        Mood = mood;
        Role = role;
        _size = size;
        _showGlow = showGlow;
        _animated = animated && !Preview.PreviewRenderer.Active;
        double px = size / (role == PetRole.Agent ? PetSprite.AgentHeight : PetSprite.Height);
        Width = px * (role == PetRole.Agent ? PetSprite.AgentWidth : PetSprite.Width);
        Height = size + px * 2;
        IsHitTestVisible = false;
        ClipToBounds = false;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (!_animated) return;
        var interval = PetSprite.Interval(Mood);
        _tick = (int)(DateTime.Now.TimeOfDay.TotalSeconds / interval);
        _lastWaving = DateTime.Now < WaveUntil;
        Register(this);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_animated) Unregister(this);
    }

    public override void Render(DrawingContext ctx)
    {
        base.Render(ctx);
        double px = _size / (Role == PetRole.Agent ? PetSprite.AgentHeight : PetSprite.Height);
        double overlap = Role == PetRole.Agent ? 0.12 : 0.5;
        var pose = Pose();
        var grid = PetSprite.Frame(pose, _tick, Role);
        int pad = grid[0].Length == 21 && Role == PetRole.Server ? 2 : 0;
        double bob = Role == PetRole.Agent ? 0 : pose switch
        {
            PetMood.Working or PetMood.Sprint => _tick % 2 == 0 ? 0 : -px,
            PetMood.Happy => _tick % 2 == 0 ? -px * 2 : 0,
            PetMood.Worried => _tick % 6 == 0 ? -px : 0,
            _ => 0,
        };
        // 柔光（刘海深色背景里保留，桌宠模式关闭以确保像素外完全透明）
        if (_showGlow)
        {
            var glow = (Mood == PetMood.Sad ? Hue.Coral : Hue.Mint).WithAlpha(0.22);
            var center = new Point(Bounds.Width / 2, px * 2 + _size / 2 + bob);
            ctx.DrawEllipse(CachedGlow(glow), null, center, Bounds.Width * 0.62, _size * 0.62);
        }
        for (int r = 0; r < grid.Length; r++)
            for (int c = 0; c < grid[r].Length; c++)
                if (PetSprite.ColorOf(grid[r][c], Mood) is { } color)
                    ctx.DrawRectangle(CachedBrush(color), null, new Rect((c - pad) * px, (r - pad) * px + bob + px * 2, px + overlap, px + overlap));
        if (pose == PetMood.Waiting)
        {
            var z = new FormattedText(_tick % 2 == 0 ? "z" : "Z", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface(Hue.Sans, FontStyle.Normal, FontWeight.Black), Math.Max(7, _size * 0.36), CachedBrush(Hue.Amber.WithAlpha(0.9)));
            ctx.DrawText(z, new Point(Bounds.Width - z.Width + px * 2, _tick % 2 == 0 ? 0 : -px));
        }
    }
}
