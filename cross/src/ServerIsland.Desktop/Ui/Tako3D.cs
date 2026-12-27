using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using ServerIsland.Core;
using SkiaSharp;
using static System.Math;

namespace ServerIsland.Desktop.Ui;

public enum PetPeekEdge { None, Left, Right }

/// 薄荷软糖桌宠的内置场景变体（与键盘 / 咖啡 / 打瞌睡 / 开心星星 / 流汗等原动作自然轮换）。
public enum Tako3DScene { Standard, ServerRack, Hourglass, Printer, RackCrash }

public sealed record PetBubble(string Icon, string Text, Color Tint, DateTime ExpiresAt);

/// 薄荷软糖。与 Swift 版共用 200 × 200 的绘图坐标，以脸为中心，y 向下。
public sealed class Tako3DView : Control
{
    public PetMood Mood { get; set; }
    public PetRole Role { get; set; }
    public Tako3DScene Scene { get; set; } = Tako3DScene.Standard;
    public int Tick { get; set; } = 3;
    public double Yaw { get; set; } = -0.16;
    public double Pitch { get; set; } = 0.13;
    public double Roll { get; set; }
    public double Squash { get; set; }
    public bool Dragging { get; set; }
    public PetPeekEdge PeekEdge { get; set; }
    public double PeekProgress { get; set; }
    public double? Phase { get; set; }

    public Tako3DView(PetMood mood, double size = 78, PetRole role = PetRole.Server, Tako3DScene scene = Tako3DScene.Standard)
    {
        Mood = mood;
        Role = role;
        Scene = scene;
        Width = Height = size;
        IsHitTestVisible = false;
        ClipToBounds = true;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Bounds.Width <= 0 || Bounds.Height <= 0) return;
        context.Custom(new DrawPet(new Rect(Bounds.Size), Mood, Role, Scene, Tick, Yaw, Pitch, Roll,
            Squash, Dragging, PeekEdge, PeekProgress, Phase ?? Tick * 0.4));
    }

    // 把一帧所需的状态交给渲染线程，不在渲染时读取控件或创建整张位图。
    sealed record DrawPet(Rect Bounds, PetMood Mood, PetRole Role, Tako3DScene Scene, int Tick, double Yaw, double Pitch,
        double Roll, double Squash, bool Dragging, PetPeekEdge Edge, double Peek, double Time) : ICustomDrawOperation
    {
        public bool HitTest(Point point) => false;
        public bool Equals(ICustomDrawOperation? other) => Equals(other as DrawPet);
        public void Dispose() { }

        public void Render(ImmediateDrawingContext context)
        {
            using var lease = context.TryGetFeature<ISkiaSharpApiLeaseFeature>()?.Lease();
            if (lease == null) return;
            var canvas = lease.SkCanvas;
            using var state = new SKAutoCanvasRestore(canvas);
            canvas.Translate((float)Bounds.Width / 2, (float)Bounds.Height / 2);
            canvas.Scale((float)Bounds.Width / 200, (float)Bounds.Height / 200);
            using var paint = new SKPaint { IsAntialias = true, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round };
            new Painter(canvas, paint, this).Draw();
        }
    }

    sealed class Painter(SKCanvas c, SKPaint paint, DrawPet pose)
    {
        const int Ink = 0x19233b;
        PetMood Mood => pose.Mood;
        double Time => pose.Time;
        Tako3DScene ActiveScene => pose.Scene != Tako3DScene.Standard && pose.Role == PetRole.Server && !pose.Dragging && pose.Peek < 0.05
            ? pose.Scene : Tako3DScene.Standard;
        bool IsPink => ActiveScene == Tako3DScene.RackCrash || (ActiveScene == Tako3DScene.Standard && Mood == PetMood.Sad);
        bool Sleep => ActiveScene == Tako3DScene.Standard && Mood is PetMood.Waiting or PetMood.Moon;
        bool Happy => ActiveScene == Tako3DScene.Printer || (ActiveScene == Tako3DScene.Standard && Mood is PetMood.Happy or PetMood.Sparkle or PetMood.Flower);
        bool Working => ActiveScene == Tako3DScene.Standard && Mood is PetMood.Working or PetMood.Training or PetMood.LongTraining;
        bool Agent => pose.Role == PetRole.Agent && Mood != PetMood.Music;
        bool Wave => ActiveScene == Tako3DScene.Standard && Mood == PetMood.Wave && !Agent && !pose.Dragging && pose.Peek < 0.3;

        static SKColor Rgb(int rgb, double alpha = 1) => new((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb, (byte)(alpha * 255));
        static SKRect RectOf(double x, double y, double w, double h) => SKRect.Create((float)x, (float)y, (float)w, (float)h);

        void Solid(int rgb, double alpha = 1, double width = 0)
        {
            paint.Color = Rgb(rgb, alpha);
            paint.Style = width > 0 ? SKPaintStyle.Stroke : SKPaintStyle.Fill;
            paint.StrokeWidth = (float)width;
        }

        void Oval(double x, double y, double rx, double ry, int rgb, double alpha = 1)
        {
            Solid(rgb, alpha);
            c.DrawOval((float)x, (float)y, (float)rx, (float)ry, paint);
        }

        void Box(double x, double y, double w, double h, double r, int rgb, double alpha = 1)
        {
            Solid(rgb, alpha);
            c.DrawRoundRect(RectOf(x, y, w, h), (float)r, (float)r, paint);
        }

        void Line(double x, double y, double u, double v, int rgb, double width, double alpha = 1)
        {
            Solid(rgb, alpha, width);
            c.DrawLine((float)x, (float)y, (float)u, (float)v, paint);
        }

        void Arc(double x, double y, double cx, double cy, double u, double v, int rgb, double width, double alpha = 1)
        {
            using var p = new SKPath();
            p.MoveTo((float)x, (float)y);
            p.QuadTo((float)cx, (float)cy, (float)u, (float)v);
            Solid(rgb, alpha, width);
            c.DrawPath(p, paint);
        }

        void StrokePath(SKPath p, int rgb, double width, double alpha = 1)
        {
            Solid(rgb, alpha, width);
            c.DrawPath(p, paint);
        }

        void Shade(SKPath p, int[] colors, float[]? stops = null, SKPoint? light = null, float radius = 31, bool horizontal = false)
        {
            var b = p.TightBounds;
            var list = Array.ConvertAll(colors, v => Rgb(v));
            using var g = light is SKPoint center
                ? SKShader.CreateRadialGradient(center, radius, list, stops, SKShaderTileMode.Clamp)
                : horizontal
                    ? SKShader.CreateLinearGradient(new(b.Left, 0), new(b.Right, 0), list, stops, SKShaderTileMode.Clamp)
                    : SKShader.CreateLinearGradient(new(0, b.Top), new(0, b.Bottom), list, stops, SKShaderTileMode.Clamp);
            Solid(0xffffff);
            paint.Shader = g;
            c.DrawPath(p, paint);
            paint.Shader = null;
        }

        void ShadeBox(double x, double y, double w, double h, double r, params int[] colors)
        {
            using var p = new SKPath();
            p.AddRoundRect(RectOf(x, y, w, h), (float)r, (float)r);
            Shade(p, colors);
        }

        void ShadeOval(double x, double y, double rx, double ry, params int[] colors)
        {
            using var p = new SKPath();
            p.AddOval(RectOf(x-rx, y-ry, 2*rx, 2*ry));
            Shade(p, colors);
        }

        void Glow(double x, double y, double rx, double ry, int rgb, double alpha)
        {
            using var state = new SKAutoCanvasRestore(c);
            c.Translate((float)x, (float)y);
            c.Scale((float)rx, (float)ry);
            using var g = SKShader.CreateRadialGradient(new(0, 0), 1, [Rgb(rgb, alpha), Rgb(rgb, 0)], SKShaderTileMode.Clamp);
            Solid(0xffffff);
            paint.Shader = g;
            c.DrawCircle(0, 0, 1, paint);
            paint.Shader = null;
        }

        public void Draw()
        {
            if (ActiveScene != Tako3DScene.Standard)
            {
                DrawScene(ActiveScene);
                return;
            }
            double peek = pose.Peek, side = pose.Edge == PetPeekEdge.Right ? 1 : -1;
            double t = Time * PI;
            double bob = pose.Dragging ? 0 : Cos(t) * (Mood == PetMood.Working ? 3.5 : 2.4);
            double hop = Happy && !pose.Dragging ? Max(0, Sin(Time * 4)) : 0;
            bool small = pose.Bounds.Width <= 64;
            double scale = (Agent ? 0.86 : Wave ? 0.91 : 0.95) * (small ? 0.91 : 1);
            double press = pose.Squash + (Sleep ? 0.077 : 0.013 * Sin(t)) - hop * 0.04;
            double tilt = pose.Roll + (Sleep ? 0.09 : Wave ? -0.10 : 0.013 * Sin(t));
            double turn = pose.Yaw * (1 - peek), front = Cos(turn);
            double y = (small ? 26 : pose.Bounds.Width < 90 ? 19 : 13) + bob - hop * 12 + press * 45;
            if (!pose.Dragging && peek < 0.1) Glow(0, 91, 75, 8, 0x215378, 0.14 - 0.06*hop);
            using (new SKAutoCanvasRestore(c))
            {
                c.Translate((float)(side*81*peek - (Agent ? 11 : Wave ? 6 : 0)*(1-peek)), (float)(y*(1-peek) + 6*peek));
                c.RotateRadians((float)(tilt*(1-peek) - side*1.29*peek));
                c.Scale((float)(scale*(1 + 0.52*press)*(0.9 + 0.1*Abs(front))), (float)(scale*(1-press)));
                for (int s = -1; s <= 1; s += 2)
                {
                    using var state = new SKAutoCanvasRestore(c);
                    c.Scale(s, 1);
                    int[] rear = IsPink ? [0xdb5270, 0xff8896, 0xffadba] : [0x159f90, 0x36c7ac, 0x62e4c3];
                    ShadeOval(39, 46, 17, 12, rear);
                    ShadeOval(13, 43, 11, 9, rear);
                    Arm(s);
                }
                Head();
                for (int s = -1; s <= 1; s += 2)
                {
                    using var state = new SKAutoCanvasRestore(c);
                    c.Scale(s, 1);
                    Foot(s, hop);
                }
                if (front > 0)
                {
                    using (new SKAutoCanvasRestore(c))
                    {
                        double look = Agent ? 8 : 9*Sin(turn) + 45*Pow(Sin(turn), 5);
                        c.Translate((float)(look*(1-peek) - 9*peek), (float)(Agent ? 4 : 5*(pose.Pitch-0.13) - 8*peek));
                        c.Scale((float)Min(1, front*1.28), 1);
                        Face();
                    }
                    if (peek < 0.3 && !pose.Dragging)
                    {
                        Accessories();
                        if (Working && !Agent) Keyboard();
                    }
                }
            }
            if (peek > 0.6)
            {
                for (int y0 = -48; y0 <= 56; y0 += 104)
                    ShadeOval(side*(115-24*peek), y0, 17, 12, 0xc3ffdb, 0x63e8b6, 0x2cbf9f);
            }
            else if (Agent && !pose.Dragging) Laptop();
        }

        void Arm(int s)
        {
            bool raised = s > 0 && Wave;
            float swing = (float)(4*Sin(Time*10)), up = (float)((Mood == PetMood.Working ? 5 : 2)*Sin(Time * PI + s));
            using var p = new SKPath();
            p.MoveTo(36, 21);
            p.QuadTo(48, 12, 61, 22);
            if (raised)
            {
                p.CubicTo(75, 32, 81, 21, 79+swing, 5);
                p.CubicTo(73+swing, -13, 94+swing, -17, 99+swing, 2);
                p.CubicTo(108, 47, 65, 64, 35, 43);
            }
            else
            {
                p.CubicTo(63, 34, 68, 38-up, 76, 39-up);
                p.CubicTo(92, 42-up, 85, 64-up, 65, 64-up);
                p.CubicTo(47, 64-up, 36, 55, 32, 40);
            }
            float lx = raised ? 86+swing : 72, ly = raised ? 0.5f : 40-up;
            int[] colors = IsPink ? [0xffd8d9, 0xffa8b3, 0xff8896, 0xe55b7a, 0xff98a4]
                : [0xaeffcf, 0x76f1bc, 0x41dfb4, 0x1bbc9f, 0x49dcb8];
            Shade(p, colors, [0, 0.33f, 0.62f, 0.86f, 1], new SKPoint(lx, ly), raised ? 49 : 31);
            using var state = new SKAutoCanvasRestore(c);
            c.ClipPath(p, antialias: true);
            Glow(42, 32, 35, 24, IsPink ? 0xbe4965 : 0x008976, 0.72);
            Oval(lx+3, ly+3, 4, 1.9, 0xfaffef, 0.55);
        }

        void Head()
        {
            using var p = new SKPath();
            p.MoveTo(0, -69);
            p.CubicTo(-44, -69, -71, -39, -71, 3);
            p.CubicTo(-71, 35, -48, 45, 0, 45);
            p.CubicTo(48, 45, 71, 35, 71, 3);
            p.CubicTo(71, -39, 44, -69, 0, -69);
            int[] colors = IsPink ? [0xffdbd7, 0xffb5ba, 0xff929d, 0xfb8197, 0xe35f80]
                : [0xbeffdf, 0x83f7c6, 0x5de8b6, 0x42d8ac, 0x26b89f];
            Shade(p, colors, [0, 0.13f, 0.60f, 0.86f, 1]);
            using var state = new SKAutoCanvasRestore(c);
            c.ClipPath(p, antialias: true);
            Glow(-37, -43, 63, 42, 0xfffee0, 0.42);
            if (!IsPink)
            {
                Glow(6, -7, 60, 49, 0x92ffd2, 0.48);
                Glow(60, 0, 19, 52, 0x139d95, 0.25);
                Glow(68, 0, 7, 31, 0xadffe9, 0.54);
            }
            Glow(-68, -3, 6, 31, 0xeaffef, 0.62);
            Arc(-50, -32, -44, -44, -31, -49, 0xe5ffec, 7);
            Oval(-19, -55, 4.5, 3.1, 0xfaffed, 0.85);
        }

        void Foot(int s, double hop)
        {
            float f = (float)(1.5*Sin(PI*Time-s*0.7) + (pose.Dragging ? 8 : hop*4));
            using var p = new SKPath();
            p.MoveTo(4, 34);
            p.CubicTo(5, 46, 1.5f, 51+f, 8, 61+f);
            p.CubicTo(14, 72+f, 35, 71+f, 40, 60+f);
            p.CubicTo(44, 52+f, 35, 43, 38, 34);
            int[] colors = IsPink ? [0xf78094, 0xff9ca1, 0xff96a3, 0xe96586] : [0x42d8ac, 0x58e4b2, 0x61e9b5, 0x27c3a4];
            Shade(p, colors, [0, 0.31f, 0.55f, 1]);
            Glow(17, 50+f, 14, 14, 0xfffee4, 0.32);
            Oval(13, 53+f, 2, 3.6, 0xf7ffeb, 0.58);
        }

        void Face()
        {
            bool blink = (Mood is PetMood.Idle or PetMood.Working) && pose.Tick % 14 == 13;
            bool showGlasses = Working && pose.Role == PetRole.Server;
            if (showGlasses) Arc(-13, 1, 0, -6, 13, 1, Ink, 4.5);
            for (int s = -1; s <= 1; s += 2)
            {
                double x = 30.4*s, cheek = 44.6*s;
                Glow(cheek, 15, 17, 11, 0xff8ea9, 0.69);
                ShadeOval(cheek, 15, 10.1, 5.5, 0xffafbc, 0xff8daa);
                Line(cheek-1.2, 13, cheek-3.2, 16.5, 0xffd5da, 1.4);
                Line(cheek+3.2, 13, cheek+1.2, 16.5, 0xffd5da, 1.4);
                if (showGlasses)
                {
                    Oval(x, 0, 17.5, 17.5, 0xf2ffff, 0.22);
                    Solid(Ink, width: 4.5);
                    c.DrawCircle((float)x, 0, 17.5f, paint);
                    Arc(x-12, -5, x-10, -10, x-6, -11, 0xffffff, 2.6);
                }
                if (Happy || (s > 0 && Wave)) Arc(x-8, 4, x, -10, x+8, 4, Ink, 5);
                else if (Sleep || blink || (Mood == PetMood.Music && pose.Tick % 8 < 5))
                    Arc(x-8, 2, x, Sleep ? 10 : 4, x+8, 2, Ink, 4.4);
                else if (Mood == PetMood.Sad)
                {
                    Line(x-6, -5, x+6, 7, Ink, 4.4);
                    Line(x+6, -5, x-6, 7, Ink, 4.4);
                }
                else
                {
                    ShadeBox(x-8.6, -9, 17.2, 20, 8.6, 0x15223a, 0x19243c, 0x27334c);
                    Oval(x-2.75, -3.25, 3.25, 3.25, 0xffffff);
                    if (Mood == PetMood.Sprint) Line(x-7*s, -11, x+7*s, -18, Ink, 4);
                }
            }
            if (Happy || Wave || Mood == PetMood.Training)
            {
                using var state = new SKAutoCanvasRestore(c);
                using var mouth = new SKRoundRect(RectOf(-8, 10, 16, 13), 6);
                Solid(Ink);
                c.DrawRoundRect(mouth, paint);
                c.ClipRoundRect(mouth, antialias: true);
                Oval(0, 23, 7.2, 6.7, 0xff8da9);
            }
            else if (Mood is PetMood.Sad or PetMood.Worried) Arc(-6, 17, 0, 10, 6, 17, Ink, 4);
            else if (Sleep || Mood == PetMood.Bubble || pose.Dragging) Oval(0, 14, 3.5, 3.2, Ink);
            else Arc(-5.6, 12.3, 0, 19.7, 5.6, 12.3, Ink, 3.9);
        }

        void Star(float x, float y, float r)
        {
            using var p = new SKPath();
            p.MoveTo(x, y-r);
            p.QuadTo(x+r*0.16f, y, x+r, y);
            p.QuadTo(x, y+r*0.16f, x, y+r);
            p.QuadTo(x-r*0.16f, y, x-r, y);
            p.QuadTo(x, y-r*0.16f, x, y-r);
            Solid(0xffbc41);
            c.DrawPath(p, paint);
        }

        void Accessories()
        {
            float beat = (float)Sin(Time * 6);
            switch (Mood)
            {
                case PetMood.Wave:
                case PetMood.Happy:
                case PetMood.Sparkle:
                    Star(-75, -37, 9+beat*2);
                    Star(-85, -20, 4);
                    Star(65, -46, 8-beat*2);
                    break;
                case PetMood.Sad:
                case PetMood.Worried:
                    ShadeOval(57, -27+beat*3, 6, 9, 0xd9fcff, 0x63b9ff);
                    break;
                case PetMood.Waiting:
                    foreach (var (x, y, r) in new[] { (-54, -51, 6), (-75, -68, 8) })
                    {
                        Line(x-r, y-r, x+r, y-r, 0x8595d4, 4);
                        Line(x+r, y-r, x-r, y+r, 0x8595d4, 4);
                        Line(x-r, y+r, x+r, y+r, 0x8595d4, 4);
                    }
                    break;
                case PetMood.Sprint:
                    Line(57, -31, 86, -45+beat*4, 0xffb43d, 8);
                    Arc(-64, -34, 0, -21, 64, -34, 0xffc348, 11);
                    break;
                case PetMood.Flower:
                    for (int i = 0; i < 5; i++)
                    {
                        double a = i*2*PI/5 + beat*0.09;
                        Oval(-40 + 11*Cos(a), -52 + 11*Sin(a), 8, 8, 0xff98b8);
                    }
                    Oval(-40, -52, 7, 7, 0xffda61);
                    break;
                case PetMood.Sprout:
                    Line(0, -67, 2*beat, -83, 0x32b872, 5);
                    for (int s = -1; s <= 1; s += 2)
                    {
                        using var state = new SKAutoCanvasRestore(c);
                        c.Translate(2*beat, -79);
                        c.RotateRadians(-0.45f*s);
                        ShadeOval(11*s, 0, 13, 7, 0xbdfa74, 0x46c76c);
                    }
                    break;
                case PetMood.Moon:
                {
                    using var p = new SKPath();
                    p.MoveTo(-57, -71);
                    p.CubicTo(-83, -64, -61, -30, -42, -50);
                    p.QuadTo(-61, -50, -57, -71);
                    Solid(0xffd567);
                    c.DrawPath(p, paint);
                    Star(-78, -38, 7+beat);
                    break;
                }
                case PetMood.Music:
                {
                    using var p = new SKPath();
                    p.MoveTo(-73, -1);
                    p.CubicTo(-74, -104, 74, -104, 73, -1);
                    Solid(0xb7acf8, width: 10);
                    c.DrawPath(p, paint);
                    for (int s = -1; s <= 1; s += 2) ShadeBox(71*s-11, -20, 22, 42, 10, 0xd1c6ff, 0x8c85ee);
                    Oval(-79, -45+beat*4, 8, 6, 0xffc045);
                    Line(-73, -45+beat*4, -73, -66+beat*4, 0xffc045, 4);
                    Line(-73, -66+beat*4, -64, -62+beat*4, 0xffc045, 4);
                    break;
                }
                case PetMood.Coffee:
                    Solid(0xe2edff, width: 6);
                    c.DrawOval(77, 43, 11, 10, paint);
                    ShadeBox(37, 27, 40, 34, 12, 0xffffff, 0xc6dcfb);
                    Oval(57, 31, 17, 5, 0x9e6249);
                    Arc(62, 19, 54+beat*4, 14, 63, 6, 0xeeffff, 3);
                    break;
                case PetMood.Bubble:
                    int k = pose.Tick % 8;
                    Oval(10+k*5, 14-k*4, 5+k*2, 5+k*2, 0xbbf0ff, 0.55);
                    Solid(0xe0faff, width: 2);
                    c.DrawOval(10+k*5, 14-k*4, 5+k*2, 5+k*2, paint);
                    Oval(9+k*4, 12-k*5, 2.6, 2.6, 0xffffff);
                    break;
            }
        }

        void Keyboard()
        {
            ShadeBox(-55, 43, 110, 30, 9, 0x6477a8, 0x213050);
            Box(-51, 46, 102, 22, 6, 0x263655);
            for (int i = -3; i <= 3; i++)
            {
                int x = i * 13;
                Box(x-5, 49, 10, 6, 2, 0xd2e4ff);
                if (Abs(i) > 1) Box(x-5, 58, 10, 6, 2, i == 3 ? 0x59efc4 : 0xa1bce5);
            }
            Box(-18, 58, 36, 6, 2, 0xf1f6ff);
            for (int s = -1; s <= 1; s += 2)
            {
                double tap = s * 5 * Cos(Time * 2.5 * PI);
                ShadeOval(33*s, 41+tap, 14, 9, 0xaaffd9, 0x58e4b2, 0x19ac94);
                Oval(33*s-4, 38+tap, 4, 2, 0xf1ffed, 0.9);
            }
        }

        void Laptop()
        {
            using var state = new SKAutoCanvasRestore(c);
            c.Translate(34, 81);
            c.Scale(0.94f);
            for (int s = -1; s <= 1; s += 2)
            {
                double tap = Mood == PetMood.Working ? s*3*Sin(Time*12) : 0;
                ShadeBox(s*31-32, -22+tap, 30, 17, 8, 0x93ffd3, 0x50e3b8, 0x1abc9f);
            }
            ShadeBox(-55, -3.4, 110, 6.7, 3, 0xe6f3ff, 0xa5b4db, 0x7185ab);
            c.Translate(-28, 0);
            c.Skew(-0.16f, 0);
            Box(0, -52, 76, 51, 6, 0xf0f6ff);
            ShadeBox(1, -50, 75, 50, 6, 0xd1e3ff, 0x8ea6d0);
            Box(27, -36, 23, 19, 4, 0x324563);
            Line(32, -30, 35, -26.5, 0x8bffce, 2.2);
            Line(35, -26.5, 32, -23, 0x8bffce, 2.2);
            if (pose.Tick % 2 == 1) Box(38, -24, 6, 2, 1, 0xccffe9);
        }

        // 内置 4 组任务道具场景（与 Swift 版 Tako3D.swift 共用坐标与配色）
        void DrawScene(Tako3DScene sc)
        {
            bool small = pose.Bounds.Width <= 64;
            double t = Time * PI;
            double bob = Cos(t) * (sc == Tako3DScene.ServerRack ? 2.6 : 2.1);
            double hop = sc == Tako3DScene.Printer ? Max(0, Sin(Time * 4.5)) : 0;
            double shake = sc == Tako3DScene.RackCrash ? Sin(Time * 22) * 1.4 : 0;
            double takoScale = small ? 0.72 : 0.77;
            double takoX = -16.0 + shake;
            double takoY = (small ? 28.0 : 25.0) + bob - hop * 7.0;
            double cycle = (Max(0, Time) % 3.2) / 3.2;

            Glow(takoX, 87, 50, 7.5, 0x215378, 0.15 - 0.04 * hop);

            // 1. 左侧薄荷软糖 Tako
            using (new SKAutoCanvasRestore(c))
            {
                c.Translate((float)takoX, (float)takoY);
                double tilt = sc switch
                {
                    Tako3DScene.Hourglass => cycle >= 0.75 ? 0.025 : 0.05 + 0.012 * Sin(t),
                    Tako3DScene.ServerRack => -0.02 + 0.015 * Sin(t),
                    Tako3DScene.RackCrash => -0.04 + 0.025 * Sin(Time * 16),
                    Tako3DScene.Printer => -0.015 + 0.015 * Sin(t),
                    _ => 0,
                };
                double press = 0.013 * Sin(t) - hop * 0.035;
                c.RotateRadians((float)tilt);
                c.Scale((float)(takoScale * (1 + 0.42 * press)), (float)(takoScale * (1 - press)));

                for (int s = -1; s <= 1; s += 2)
                {
                    using var st = new SKAutoCanvasRestore(c);
                    c.Scale(s, 1);
                    int[] rear = IsPink ? [0xdb5270, 0xff8896, 0xffadba] : [0x159f90, 0x36c7ac, 0x62e4c3];
                    ShadeOval(39, 46, 17, 12, rear);
                    ShadeOval(13, 43, 11, 9, rear);
                    if (!(sc == Tako3DScene.Hourglass && s > 0)) Arm(s);
                }
                Head();
                if (sc == Tako3DScene.ServerRack)
                {
                    double waveTail = Sin(Time * 6) * 4.0;
                    Line(57, -31, 86, -44 + waveTail, 0xffb43d, 8.5);
                    Arc(-64, -34, 0, -21, 64, -34, 0xffc348, 11.5);
                    Arc(-56, -37, 0, -26, 56, -37, 0xffe89e, 2.8, 0.85);
                }
                for (int s = -1; s <= 1; s += 2)
                {
                    using var st = new SKAutoCanvasRestore(c);
                    c.Scale(s, 1);
                    Foot(s, hop);
                }
                using (new SKAutoCanvasRestore(c))
                {
                    double lookX = sc == Tako3DScene.Hourglass ? 10.5 : sc == Tako3DScene.ServerRack ? 7.5 : sc == Tako3DScene.Printer ? 5.0 : 0.0;
                    double lookY = sc == Tako3DScene.Hourglass
                        ? (cycle < 0.75 ? -1.5 + cycle * 6.0 : -1.5)
                        : 5.0 * (pose.Pitch - 0.13);
                    c.Translate((float)lookX, (float)lookY);
                    SceneFace(sc, cycle);
                }
                if (sc == Tako3DScene.Hourglass)
                {
                    float nudge = (float)(cycle >= 0.75 ? -2.2 : 1.3 * Sin(t));
                    using var p = new SKPath();
                    p.MoveTo(42, 44);
                    p.CubicTo(56, 48, 72, 42 + nudge, 68, 31 + nudge);
                    p.CubicTo(72, 20 + nudge, 63, 13 + nudge, 54, 17 + nudge);
                    p.CubicTo(43, 20 + nudge, 34, 27 + nudge, 34, 34 + nudge);
                    p.Close();
                    Glow(51, 33 + nudge, 22, 16, 0x0f7d72, 0.42);
                    Shade(p, [0xc5ffe0, 0x83f6c4, 0x4be0b4, 0x1fb99e], [0, 0.35f, 0.72f, 1], new SKPoint(59, 22 + nudge), 28);
                    using (new SKAutoCanvasRestore(c))
                    {
                        c.ClipPath(p, antialias: true);
                        Oval(58, 22 + nudge, 4.2, 2.1, 0xfaffef, 0.78);
                    }
                    StrokePath(p, 0x168d7f, 2.0, 0.52);
                }
            }

            // 2. 右侧道具（留出 y < -34 给 64pt 窗口右上角徽章）
            float propScale = small ? 0.92f : 1.0f;
            using (new SKAutoCanvasRestore(c))
            {
                c.Translate(60, small ? 49 : 47);
                c.Scale(propScale);
                switch (sc)
                {
                    case Tako3DScene.ServerRack: DrawServerRackProp(false); break;
                    case Tako3DScene.RackCrash: DrawServerRackProp(true); break;
                    case Tako3DScene.Hourglass: DrawHourglassProp(cycle); break;
                    case Tako3DScene.Printer: DrawPrinterProp(cycle); break;
                }
            }
        }

        void SceneFace(Tako3DScene sc, double cycle)
        {
            bool blink = (sc == Tako3DScene.Hourglass && cycle is >= 0.75 and < 0.88)
                || (sc == Tako3DScene.ServerRack && pose.Tick % 14 == 13);
            for (int s = -1; s <= 1; s += 2)
            {
                double x = 29.5 * s, cheek = 43.6 * s;
                Glow(cheek, 15, 17, 11, 0xff8ea9, 0.69);
                ShadeOval(cheek, 15, 10.1, 5.5, 0xffafbc, 0xff8daa);
                Line(cheek - 1.2, 13, cheek - 3.2, 16.5, 0xffd5da, 1.4);
                Line(cheek + 3.2, 13, cheek + 1.2, 16.5, 0xffd5da, 1.4);
                if (sc == Tako3DScene.Printer)
                    Arc(x - 8, 4, x, -10, x + 8, 4, Ink, 5.0);
                else if (sc == Tako3DScene.RackCrash)
                {
                    Line(x - 6, -5, x + 6, 7, Ink, 4.5);
                    Line(x + 6, -5, x - 6, 7, Ink, 4.5);
                }
                else if (blink)
                    Arc(x - 8, 2, x, 7.5, x + 8, 2, Ink, 4.4);
                else
                {
                    ShadeBox(x - 8.5, -9, 17.0, 19.6, 8.5, 0x15223a, 0x19243c, 0x27334c);
                    double hx = sc == Tako3DScene.Hourglass ? x + 2.2 : x - 2.6;
                    Oval(hx, -3.2, 3.25, 3.25, 0xffffff);
                    if (sc == Tako3DScene.ServerRack) Line(x - 7 * s, -11, x + 7 * s, -17.5, Ink, 4.0);
                }
            }
            if (sc == Tako3DScene.Printer)
            {
                using var st = new SKAutoCanvasRestore(c);
                using var mouth = new SKRoundRect(RectOf(-8, 10, 16, 13), 6);
                Solid(Ink);
                c.DrawRoundRect(mouth, paint);
                c.ClipRoundRect(mouth, antialias: true);
                Oval(0, 23, 7.2, 6.7, 0xff8da9);
            }
            else if (sc == Tako3DScene.RackCrash)
                Arc(-6, 17, 0, 10, 6, 17, Ink, 4.0);
            else if (sc == Tako3DScene.Hourglass)
            {
                if (cycle is >= 0.75 and < 0.88) Arc(-4.5, 13.8, 0, 16.5, 4.5, 13.8, Ink, 3.8);
                else if (cycle >= 0.88) Arc(-5.6, 12.2, 0, 19.4, 5.6, 12.2, Ink, 3.9);
                else
                {
                    Oval(0.5, 14.2, 3.8, 3.3, Ink);
                    Oval(0.5, 15.8, 2.2, 1.3, 0xff8da9, 0.85);
                }
            }
            else Arc(-5.8, 12.0, 0, 19.8, 5.8, 12.0, Ink, 3.9);
        }

        void DrawStatusPill(double y, bool amber)
        {
            double pw = 50, ph = 21;
            using var pill = new SKPath();
            pill.AddRoundRect(RectOf(-pw / 2, y, pw, ph), (float)(ph / 2), (float)(ph / 2));
            StrokePath(pill, 0xf5f9ff, 4.5, 0.90);
            Shade(pill, [0x465573, 0x2c3852], [0, 1]);
            StrokePath(pill, amber ? 0xf7b232 : 0x57ebb8, 2.0, 0.90);
            int phaseIdx = pose.Tick % 4;
            for (int i = 0; i < 3; i++)
            {
                double dx = -12 + i * 12, dy = y + ph / 2;
                bool lit = phaseIdx == 2 || (phaseIdx == 0 && i == 0) || (phaseIdx == 1 && i <= 1) || (phaseIdx == 3 && i >= 1);
                if (lit)
                {
                    Glow(dx, dy, 6.5, 6.5, amber ? 0xffbe3b : 0x45ebb8, 0.55);
                    Oval(dx, dy, 3.8, 3.8, amber ? 0xffc947 : 0x62f7c8);
                    Oval(dx - 1.0, dy - 1.0, 1.3, 1.3, 0xffffff, 0.90);
                }
                else Oval(dx, dy, 3.1, 3.1, 0x70809e, 0.72);
            }
        }

        void DrawServerRackProp(bool crashed)
        {
            double rw = 48, rh = 70, top = -32;
            Glow(0, 40, 27, 5, 0x213b5c, 0.22);

            using var body = new SKPath();
            body.AddRoundRect(RectOf(-rw / 2, top, rw, rh), 10, 10);
            StrokePath(body, 0xf5f9ff, 5.0, 0.90);
            Shade(body, [0xdfeafe, 0xa8bad6, 0x7386a8], [0, 0.55f, 1]);
            StrokePath(body, 0x3b4866, 2.2, 0.92);

            ShadeBox(-rw / 2 + 5.5, top + 6.5, rw - 11, rh - 14, 6, 0x3d4c6b, 0x26324a);

            int litStep = pose.Tick % 3;
            for (int row = 0; row < 3; row++)
            {
                double sy = top + 12.5 + row * 17.5;
                Box(-14.5, sy, 29, 12.5, 3.5, 0x4c5d7e, 0.75);
                double lx = -9.0, ly = sy + 6.2;
                if (crashed)
                {
                    bool flash = (pose.Tick + row) % 2 == 0;
                    if (flash) Glow(lx, ly, 6.0, 6.0, 0xff5a6e, 0.65);
                    Oval(lx, ly, 2.8, 2.8, flash ? 0xff6b7d : 0x993d4d);
                }
                else
                {
                    bool lit = row <= litStep;
                    if (lit) Glow(lx, ly, 6.0, 6.0, 0x4df2bc, 0.60);
                    Oval(lx, ly, 2.8, 2.8, lit ? 0x62f7c8 : 0x7284a3);
                }
                Box(-2.0, sy + 4.8, 12.5, 2.8, 1.4, 0xc5d6f0, 0.65);
            }

            if (!crashed)
            {
                double bobPill = Sin(Time * 2.5);
                DrawStatusPill(-73.0 + bobPill, amber: false);
                double pulse = 0.55 + 0.45 * Abs(Sin(Time * 4));
                Line(-11, -39, -15, -46, 0x5ff2c2, 2.8, pulse);
                Line(0, -40, 0, -48, 0x5ff2c2, 2.8, pulse);
                Line(11, -39, 15, -46, 0x5ff2c2, 2.8, pulse);
            }
            else
            {
                double by = top + 2.0;
                using var badge = new SKPath();
                badge.AddOval(RectOf(-10.5, by - 10.5, 21, 21));
                StrokePath(badge, 0xf5f9ff, 3.8, 0.92);
                Shade(badge, [0xff7a8a, 0xe03d56], [0, 1]);
                Line(-4, by - 4, 4, by + 4, 0xffffff, 2.6);
                Line(4, by - 4, -4, by + 4, 0xffffff, 2.6);

                double puff = Sin(Time * 5.0) * 2.5;
                using (new SKAutoCanvasRestore(c))
                {
                    c.Translate(3, (float)(-62.0 + puff * 0.6));
                    using var cloud = new SKPath();
                    cloud.AddOval(RectOf(-17, -9, 20, 17));
                    cloud.AddOval(RectOf(-6, -15, 22, 20));
                    cloud.AddOval(RectOf(4, -8, 15, 14));
                    StrokePath(cloud, 0x526487, 3.0, 0.35);
                    Shade(cloud, [0xf8fbff, 0xd8e2f0, 0xb8c6db], [0, 0.6f, 1]);
                }

                float zapScale = (float)(0.92 + 0.12 * Sin(Time * 14.0));
                using (new SKAutoCanvasRestore(c))
                {
                    c.Translate(-3, -44);
                    c.Scale(zapScale);
                    using var burst = new SKPath();
                    const int pts = 8;
                    for (int i = 0; i < pts * 2; i++)
                    {
                        double a = i * PI / pts - PI / 2;
                        double r = i % 2 == 0 ? 22.0 : 11.5;
                        float px = (float)(Cos(a) * r), py = (float)(Sin(a) * r);
                        if (i == 0) burst.MoveTo(px, py); else burst.LineTo(px, py);
                    }
                    burst.Close();
                    StrokePath(burst, 0xf5f9ff, 3.6, 0.90);
                    Shade(burst, [0xfff29c, 0xffbe3b, 0xf27d16], [0, 0.55f, 1]);
                    using var bolt = new SKPath();
                    bolt.MoveTo(3, -11); bolt.LineTo(-6, 1); bolt.LineTo(0.5f, 1);
                    bolt.LineTo(-3.5f, 12); bolt.LineTo(6.5f, -1.5f); bolt.LineTo(0, -1.5f);
                    bolt.Close();
                    Solid(0xf03e52);
                    c.DrawPath(bolt, paint);
                }
            }
        }

        void DrawHourglassProp(double cycle)
        {
            double hgH = 74, hgHalfH = hgH / 2.0;
            bool flipping = cycle >= 0.75;
            double flipT = flipping ? (cycle - 0.75) / 0.25 : 0.0;
            double smoothFlip = flipT * flipT * (3 - 2 * flipT);
            double angle = flipping ? smoothFlip * PI : 0.0;
            double lift = flipping ? -Sin(flipT * PI) * 6.5 : 0.0;
            double drainT = flipping ? 1.0 : cycle / 0.75;
            double topFrac = Max(0.06, 0.88 - 0.80 * drainT);
            double botFrac = Min(0.92, 0.12 + 0.80 * drainT);

            double shadowScale = flipping ? (1.0 - 0.22 * Sin(flipT * PI)) : 1.0;
            Glow(0, 40, 26 * shadowScale, 5 * shadowScale, 0x213b5c, 0.22 * shadowScale);

            void DrawBody(bool whiteRimOnly)
            {
                double capW = 47.5, capH = 9.8, capR = 4.9;
                double capY = hgHalfH - capH;
                double glassTopY = -capY + 0.6, glassBotY = capY - 0.6;
                double bulbHalfW = 18.8, waistHalfW = 3.5;

                using var glassPath = new SKPath();
                glassPath.MoveTo((float)-bulbHalfW, (float)glassTopY);
                glassPath.LineTo((float)bulbHalfW, (float)glassTopY);
                glassPath.CubicTo((float)bulbHalfW, (float)(glassTopY + 17), (float)(waistHalfW + 1.6), -6, (float)waistHalfW, 0);
                glassPath.CubicTo((float)(waistHalfW + 1.6), 6, (float)bulbHalfW, (float)(glassBotY - 17), (float)bulbHalfW, (float)glassBotY);
                glassPath.LineTo((float)-bulbHalfW, (float)glassBotY);
                glassPath.CubicTo((float)-bulbHalfW, (float)(glassBotY - 17), (float)(-waistHalfW - 1.6), 6, (float)-waistHalfW, 0);
                glassPath.CubicTo((float)(-waistHalfW - 1.6), -6, (float)-bulbHalfW, (float)(glassTopY + 17), (float)-bulbHalfW, (float)glassTopY);
                glassPath.Close();

                using var topCap = new SKPath(); topCap.AddRoundRect(RectOf(-capW / 2, -hgHalfH, capW, capH), (float)capR, (float)capR);
                using var botCap = new SKPath(); botCap.AddRoundRect(RectOf(-capW / 2, hgHalfH - capH, capW, capH), (float)capR, (float)capR);
                using var leftPost = new SKPath(); leftPost.AddRoundRect(RectOf(-capW / 2 + 3.0, -capY - 1.2, 3.8, capY * 2 + 2.4), 1.9f, 1.9f);
                using var rightPost = new SKPath(); rightPost.AddRoundRect(RectOf(capW / 2 - 6.8, -capY - 1.2, 3.8, capY * 2 + 2.4), 1.9f, 1.9f);

                if (whiteRimOnly)
                {
                    const double rimW = 5.0;
                    StrokePath(glassPath, 0xf5f9ff, rimW, 0.90);
                    StrokePath(topCap, 0xf5f9ff, rimW, 0.90);
                    StrokePath(botCap, 0xf5f9ff, rimW, 0.90);
                    StrokePath(leftPost, 0xf5f9ff, rimW, 0.90);
                    StrokePath(rightPost, 0xf5f9ff, rimW, 0.90);
                    return;
                }

                foreach (var post in new[] { leftPost, rightPost })
                {
                    Shade(post, [0xffe79a, 0xf7a928, 0xc96f0e], [0, 0.48f, 1], horizontal: true);
                    StrokePath(post, 0x3b3348, 1.8, 0.85);
                }

                using (new SKAutoCanvasRestore(c))
                {
                    c.ClipPath(glassPath, antialias: true);
                    Shade(glassPath, [0xf3f9ff, 0xdbeafe, 0xe8f3ff, 0xcbdcf5], [0, 0.35f, 0.65f, 1], horizontal: true);
                    Glow(0, 14, 24, 26, 0xffbe3b, 0.24);

                    double sandH = (Abs(glassTopY) - 2.4) * topFrac;
                    double surfY = -2.4 - sandH;
                    double dip = flipping ? 0.0 : 2.6;
                    using var topSand = new SKPath();
                    topSand.MoveTo((float)(-bulbHalfW - 2), (float)surfY);
                    topSand.QuadTo(0, (float)(surfY + dip), (float)(bulbHalfW + 2), (float)surfY);
                    topSand.LineTo((float)(bulbHalfW + 2), 1.8f);
                    topSand.LineTo((float)(-bulbHalfW - 2), 1.8f);
                    topSand.Close();
                    Shade(topSand, [0xffea8a, 0xffbe33, 0xf5950b, 0xd46b08], [0, 0.3f, 0.72f, 1]);
                    Arc(-bulbHalfW, surfY + 1.0, 0, surfY + dip + 1.0, bulbHalfW, surfY + 1.0, 0xfff8cc, 2.0, 0.9);

                    double maxH = glassBotY - 4.0;
                    double baseH = maxH * botFrac;
                    double peakY = glassBotY - baseH - (flipping ? 1.2 : 3.8);
                    double edgeY = glassBotY - baseH * 0.72;
                    using var mound = new SKPath();
                    mound.MoveTo((float)(-bulbHalfW - 2), (float)(glassBotY + 2));
                    mound.LineTo((float)(-bulbHalfW - 2), (float)edgeY);
                    mound.QuadTo(-10, (float)(peakY + 1.0), 0, (float)peakY);
                    mound.QuadTo(10, (float)(peakY + 1.0), (float)(bulbHalfW + 2), (float)edgeY);
                    mound.LineTo((float)(bulbHalfW + 2), (float)(glassBotY + 2));
                    mound.Close();
                    Shade(mound, [0xffe785, 0xffb82e, 0xf08c0a, 0xc76108], [0, 0.32f, 0.72f, 1]);
                    Arc(-14, edgeY - 0.6, 0, peakY - 0.4, 14, edgeY - 0.6, 0xfff7c2, 2.0, 0.85);

                    if (!flipping)
                    {
                        double targetY = glassBotY - maxH * botFrac - 1.8;
                        Line(0, -1.8, 0, targetY, 0xffca42, 2.8, 0.95);
                        Line(-0.6, -1.8, -0.6, targetY, 0xfff5bd, 1.2, 0.90);
                        double gp = (Max(0, Time) * 2.4) % 1.0;
                        for (int k = 0; k < 2; k++)
                        {
                            double gy = 5.0 + ((gp + k * 0.5) % 1.0) * Max(7.0, targetY - 7.0);
                            Oval(k == 0 ? -1.6 : 1.7, gy, 1.6, 1.6, 0xfff3b0, 0.95);
                        }
                    }

                    Arc(-13, glassTopY + 5, -14.2, glassTopY + 13, -8, -7, 0xffffff, 2.6, 0.82);
                    Arc(-8, 7, -14.2, glassBotY - 13, -13, glassBotY - 5, 0xffffff, 2.6, 0.78);
                }

                StrokePath(glassPath, 0x3b4866, 2.2, 0.90);
                var caps = new[] { topCap, botCap };
                for (int idx = 0; idx < 2; idx++)
                {
                    Shade(caps[idx], [0xffe796, 0xffbe3b, 0xf2930d, 0xc26308], [0, 0.30f, 0.72f, 1]);
                    double ySpec = idx == 0 ? -hgHalfH + 2.4 : hgHalfH - capH + 2.4;
                    Line(-capW / 2 + 6.0, ySpec, capW / 2 - 6.0, ySpec, 0xfffbe0, 2.0, 0.85);
                    StrokePath(caps[idx], 0x3b3348, 2.2, 0.92);
                }
            }

            using (new SKAutoCanvasRestore(c))
            {
                c.Translate(0, (float)(1.0 + lift));
                c.RotateRadians((float)angle);
                DrawBody(true);
            }
            using (new SKAutoCanvasRestore(c))
            {
                c.Translate(0, (float)(1.0 + lift));
                c.RotateRadians((float)angle);
                DrawBody(false);
            }

            if (flipping)
            {
                double a = Sin(flipT * PI) * 0.92;
                Arc(-26, -24, -14, -40, 8, -39, 0xffc642, 3.0, a);
                Arc(24, 20, 16, 37, -6, 38, 0xffc642, 2.6, a * 0.85);
            }

            double bobPill = flipping ? -2.0 * Sin(flipT * PI) : 0.9 * Sin(Time * 2.5);
            DrawStatusPill(-73.0 + bobPill, amber: true);
        }

        void DrawPrinterProp(double cycle)
        {
            double pw = 54, ph = 44, py = -6;
            Glow(0, 40, 30, 5.5, 0x213b5c, 0.20);

            double slide = Min(1.0, cycle / 0.42);
            double ease = 1.0 - Pow(1.0 - slide, 3.0);
            double paperH = 26.0 + 26.0 * ease;
            double paperW = 36.0;
            double paperY = py + 4.0 - paperH;

            using var body = new SKPath(); body.AddRoundRect(RectOf(-pw / 2, py, pw, ph), 11, 11);
            using var paper = new SKPath(); paper.AddRoundRect(RectOf(-paperW / 2, paperY, paperW, paperH + 6.0), 5, 5);

            StrokePath(paper, 0xf5f9ff, 4.6, 0.90);
            StrokePath(body, 0xf5f9ff, 5.0, 0.90);

            Shade(paper, [0xffffff, 0xeef5ff, 0xdde9fb], [0, 0.7f, 1]);
            StrokePath(paper, 0x4b5d7e, 2.0, 0.88);
            if (ease > 0.25)
            {
                Box(-11.5, paperY + 7.5, 23, 3.0, 1.5, 0x8ea2c2, 0.78);
                Box(-11.5, paperY + 13.5, 16, 2.8, 1.4, 0xa8bad6, 0.78);
            }
            if (ease > 0.55)
            {
                double cy = paperY + 26.5;
                float badgeScale = (float)Min(1.0, (ease - 0.55) / 0.35);
                using (new SKAutoCanvasRestore(c))
                {
                    c.Translate(4.5f, (float)cy);
                    c.Scale(badgeScale);
                    ShadeOval(0, 0, 9.5, 9.5, 0x82ffd2, 0x39d9a4, 0x1fb38a);
                    using var chk = new SKPath();
                    chk.MoveTo(-4.2f, 0.2f); chk.LineTo(-1.0f, 3.6f); chk.LineTo(4.6f, -3.2f);
                    StrokePath(chk, 0xffffff, 2.8);
                }
                double sp = 0.6 + 0.4 * Abs(Sin(Time * 5));
                Line(23, paperY + 18, 29, paperY + 13, 0x45e8b5, 2.6, sp);
                Line(24, paperY + 27, 30, paperY + 26, 0x45e8b5, 2.4, sp);
            }

            Shade(body, [0xf3f8ff, 0xc8daf4, 0x90a8ce], [0, 0.55f, 1]);
            StrokePath(body, 0x3b4866, 2.2, 0.92);
            Box(-paperW / 2 - 2.5, py + 2.5, paperW + 5, 5.2, 2.6, 0x3b4a69);
            Box(-18, py + 24, 36, 12, 4, 0xdae7fa, 0.90);
            Box(-13, py + 28.5, 18, 3.0, 1.5, 0x62779c, 0.72);
            Glow(12.5, py + 15.5, 5.5, 5.5, 0x4ef0ba, 0.65);
            Oval(12.5, py + 15.5, 3.0, 3.0, 0x5ff7c8);
        }
    }
}
