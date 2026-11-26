using AuraSense.Core;
using SkiaSharp;

namespace AuraSense.UI.Rendering;

/// <summary>Easing helpers, identical to the macOS <c>UnlockMotion</c>.</summary>
public static class Motion
{
    public static double Clamp(double x, double lo = 0, double hi = 1) => Math.Min(Math.Max(x, lo), hi);
    public static double Progress(double t, double start, double end) => Clamp((t - start) / (end - start));
    public static double Lerp(double a, double b, double x) => a + (b - a) * x;
    public static double EaseOutCubic(double x) => 1 - Math.Pow(1 - x, 3);
    public static double EaseInCubic(double x) => x * x * x;
    public static double EaseInOutCubic(double x) => x < 0.5 ? 4 * x * x * x : 1 - Math.Pow(-2 * x + 2, 3) / 2;
    public static double EaseOutExpo(double x) => x >= 1 ? 1 : 1 - Math.Pow(2, -10 * x);
    public static double EaseOutBack(double x, double s = 1.70158) { var u = x - 1; return 1 + (s + 1) * u * u * u + s * u * u; }
    public static double Smoothstep(double x) { var c = Clamp(x); return c * c * (3 - 2 * c); }
}

/// <summary>The AuraSense palette (macOS <c>UnlockPalette</c>).</summary>
public static class Palette
{
    private static SKColor C(double r, double g, double b) => new((byte)(r * 255), (byte)(g * 255), (byte)(b * 255));
    public static readonly SKColor Midnight = C(0.02, 0.04, 0.09);
    public static readonly SKColor BladeLit = C(0.15, 0.19, 0.29);
    public static readonly SKColor BladeDark = C(0.025, 0.04, 0.085);
    public static readonly SKColor Blue = C(0.24, 0.50, 1.00);
    public static readonly SKColor Cyan = C(0.36, 0.86, 1.00);
    public static readonly SKColor Teal = C(0.42, 1.00, 0.92);
    public static readonly SKColor Violet = C(0.62, 0.55, 1.00);
    public static readonly SKColor Ice = C(0.80, 0.88, 1.00);
    public static readonly SKColor[] Aura = { C(0.12, 0.36, 0.98), C(0.22, 0.78, 1.00), C(0.26, 0.95, 0.92) };

    public static SKColor A(this SKColor c, double alpha) => c.WithAlpha((byte)Math.Clamp(alpha * 255, 0, 255));

    /// <summary>Aura gradient from bottom-left to top-right of a box.</summary>
    public static SKShader AuraShader(SKPoint bottomLeft, SKPoint topRight, double alpha = 1) =>
        SKShader.CreateLinearGradient(bottomLeft, topRight, Aura.Select(c => c.A(alpha)).ToArray(), null, SKShaderTileMode.Clamp);
}

/// <summary>Padlock drawn with paths so its shackle can lift and swing open (macOS <c>UnlockGlyph</c>).</summary>
public static class LockGlyph
{
    public static void Draw(SKCanvas canvas, SKPoint center, float s, double open, double alpha, double glow)
    {
        if (alpha <= 0.001) return;
        canvas.Save();
        canvas.Translate(center);

        var bodyH = s * 0.80f;
        var body = new SKRect(-s / 2, -bodyH / 2 + s * 0.24f, s / 2, -bodyH / 2 + s * 0.24f + bodyH);
        var legX = s * 0.29f;
        var archY = body.Top - s * 0.12f;
        var legBottom = body.Top + s * 0.14f;
        var stroke = s * 0.14f;

        using var shackle = new SKPath();
        shackle.MoveTo(-legX, legBottom);
        shackle.LineTo(-legX, archY);
        for (var i = 1; i <= 28; i++)
        {
            var a = Math.PI + Math.PI * i / 28;
            shackle.LineTo((float)(legX * Math.Cos(a)), (float)(archY + legX * Math.Sin(a)));
        }
        shackle.LineTo(legX, legBottom);

        using var layerPaint = new SKPaint { Color = SKColors.White.A(alpha) };
        if (glow > 0.001)
            layerPaint.ImageFilter = SKImageFilter.CreateDropShadow(0, 0, s * 0.22f, s * 0.22f, Palette.Cyan.A(0.85 * glow));
        canvas.SaveLayer(layerPaint);

        // Shackle: lift straight up, then swing around the left leg.
        canvas.Save();
        var lift = (float)Math.Min(open, 1.15) * s * 0.20f;
        canvas.Translate(-legX, legBottom - lift);
        canvas.RotateDegrees((float)(-16 * open));
        canvas.Translate(legX, -legBottom);
        using (var sp = new SKPaint
        {
            IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = stroke, StrokeCap = SKStrokeCap.Butt, StrokeJoin = SKStrokeJoin.Round,
            Shader = SKShader.CreateLinearGradient(new SKPoint(0, archY - legX), new SKPoint(0, legBottom),
                new[] { SKColors.White, Palette.Ice }, null, SKShaderTileMode.Clamp),
        })
            canvas.DrawPath(shackle, sp);
        canvas.Restore();

        // Body.
        var rr = new SKRoundRect(body, s * 0.20f);
        using (var bp = new SKPaint
        {
            IsAntialias = true,
            Shader = SKShader.CreateLinearGradient(new SKPoint(0, body.Top), new SKPoint(0, body.Bottom),
                new[] { SKColors.White, new SKColor(214, 230, 255) }, null, SKShaderTileMode.Clamp),
        })
            canvas.DrawRoundRect(rr, bp);
        // Soft top sheen.
        var inset = new SKRect(body.Left + s * 0.06f, body.Top + s * 0.05f, body.Right - s * 0.06f, body.Top + s * 0.05f + bodyH * 0.32f);
        using (var sheen = new SKPaint { IsAntialias = true, Color = SKColors.White.A(0.55) })
            canvas.DrawRoundRect(new SKRoundRect(inset, s * 0.14f), sheen);

        // Keyhole.
        var holeY = body.MidY - s * 0.05f;
        var r = s * 0.085f;
        using var hole = new SKPath();
        hole.AddCircle(0, holeY, r);
        hole.AddRoundRect(new SKRoundRect(new SKRect(-s * 0.035f, holeY, s * 0.035f, holeY + s * 0.19f), s * 0.03f));
        using (var hp = new SKPaint { IsAntialias = true, Color = Palette.Midnight.A(0.88) })
            canvas.DrawPath(hole, hp);

        canvas.Restore(); // layer
        canvas.Restore();
    }
}

/// <summary>"Welcome back / Unlocked by …" caption.</summary>
public static class Caption
{
    private static readonly SKTypeface Bold = SKTypeface.FromFamilyName("Segoe UI Variable Display", SKFontStyle.Bold)
                                            ?? SKTypeface.FromFamilyName(null, SKFontStyle.Bold);
    private static readonly SKTypeface Medium = SKTypeface.FromFamilyName("Segoe UI Variable Text", SKFontStyleWeight.Medium, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright)
                                              ?? SKTypeface.Default;

    public static void Draw(SKCanvas canvas, SKPoint center, float baseSize, string? deviceName, double alpha)
    {
        if (alpha <= 0.01) return;
        using var shadow = new SKPaint { IsAntialias = true, ImageFilter = SKImageFilter.CreateDropShadow(0, 2, 5, 5, SKColors.Black.A(0.55 * alpha)) };
        canvas.SaveLayer(shadow);
        using var titleFont = new SKFont(Bold, Math.Max(22, baseSize * 0.032f));
        using var subFont = new SKFont(Medium, Math.Max(13, baseSize * 0.016f));
        using var white = new SKPaint { IsAntialias = true, Color = SKColors.White.A(alpha) };
        using var dim = new SKPaint { IsAntialias = true, Color = SKColors.White.A(0.78 * alpha) };
        const string title = "Welcome back";
        canvas.DrawText(title, center.X - Measure(titleFont, title) / 2, center.Y, titleFont, white);
        if (!string.IsNullOrEmpty(deviceName))
        {
            var sub = $"Unlocked by {deviceName}";
            canvas.DrawText(sub, center.X - Measure(subFont, sub) / 2, center.Y + subFont.Size * 1.6f, subFont, dim);
        }
        canvas.Restore();
    }

    public static float Measure(SKFont font, string text)
    {
        using var p = new SKPaint { Typeface = font.Typeface, TextSize = font.Size };
        return p.MeasureText(text);
    }
}

/// <summary>Draws one frame of an unlock animation at time <c>t</c> seconds.</summary>
public static class SceneRenderer
{
    public static void Draw(SKCanvas canvas, UnlockAnimationStyle style, SKSize size, double t, string? deviceName, bool showCaption, bool reduceMotion)
    {
        switch (style)
        {
            case UnlockAnimationStyle.Aperture: Aperture.Draw(canvas, size, t, deviceName, showCaption); break;
            case UnlockAnimationStyle.Stardust: Stardust.Draw(canvas, size, t, deviceName, showCaption); break;
            default: Eclipse.Draw(canvas, size, t, deviceName, showCaption, reduceMotion); break;
        }
    }
}

/// <summary>Eclipse "bloom": the AuraSense ring expands, the lock opens, ripples radiate, all fades.</summary>
public static class Eclipse
{
    public const double Duration = 2.1;

    public static void Draw(SKCanvas canvas, SKSize size, double t, string? deviceName, bool showCaption, bool reduceMotion)
    {
        float w = size.Width, h = size.Height;
        var b = Math.Min(w, h);
        var c = new SKPoint(w / 2, h / 2);
        var appeared = reduceMotion ? Motion.Progress(t, 0, 0.2) : Motion.Progress(t, 0, 0.18);
        var scale = reduceMotion ? 1.0 : 0.55 + 0.45 * Motion.EaseOutBack(Motion.Progress(t, 0, 0.45), 1.6);
        var unlocked = Motion.EaseInOutCubic(Motion.Progress(t, 0.35, 0.65));
        var fadeStart = Math.Max(0.8, Duration - 0.6);
        var fade = 1 - Motion.EaseInCubic(Motion.Progress(t, fadeStart, fadeStart + 0.55));
        var master = fade;
        if (master <= 0.001) return;

        using (var bg = new SKPaint
        {
            Shader = SKShader.CreateRadialGradient(c, b * 0.6f,
                new[] { Palette.Midnight.A(0.55 * appeared * master), Palette.Midnight.A(0) }, null, SKShaderTileMode.Clamp),
        })
            canvas.DrawRect(new SKRect(0, 0, w, h), bg);

        if (!reduceMotion)
        {
            for (var i = 0; i < 3; i++)
            {
                var p = Motion.EaseOutCubic(Motion.Progress(t, 0.35 + i * 0.16, 0.35 + i * 0.16 + 1.3));
                if (p <= 0 || p >= 1) continue;
                var s = Motion.Lerp(0.8, 2.6 + i * 0.9, p);
                var r = (float)(b * 0.11 * s);
                using var rp = new SKPaint
                {
                    IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 2.5f,
                    Shader = Palette.AuraShader(new SKPoint(c.X - r, c.Y + r), new SKPoint(c.X + r, c.Y - r), 0.75 * (1 - p) * master),
                };
                canvas.DrawCircle(c, r, rp);
            }
        }

        var discR = (float)(b * 0.1 * scale);
        var alpha = appeared * master;
        using (var disc = new SKPaint { IsAntialias = true, Color = Palette.Midnight.A(0.82 * alpha) })
            canvas.DrawCircle(c, discR, disc);
        using (var ring = new SKPaint
        {
            IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 5,
            Shader = Palette.AuraShader(new SKPoint(c.X - discR, c.Y + discR), new SKPoint(c.X + discR, c.Y - discR), alpha),
            ImageFilter = SKImageFilter.CreateDropShadow(0, 0, 11, 11, Palette.Cyan.A(0.8 * alpha)),
        })
            canvas.DrawCircle(c, discR, ring);
        LockGlyph.Draw(canvas, new SKPoint(c.X, c.Y - discR * 0.05f), (float)(b * 0.07 * scale), unlocked, alpha, 0.3 + 0.4 * unlocked);

        if (showCaption) Caption.Draw(canvas, new SKPoint(c.X, c.Y + b * 0.17f), b, deviceName, unlocked * master);
    }
}

/// <summary>
/// Nine-blade camera iris closes over the screen, the lock clicks open, and the iris spins wide to
/// reveal the desktop, its rim lit by the AuraSense gradient (port of <c>ApertureRenderer</c>).
/// </summary>
public static class Aperture
{
    private const int Blades = 9;

    public static double CaptionAlpha(double t) => Motion.Progress(t, 0.55, 0.8) * (1 - Motion.Progress(t, 1.05, 1.35));

    public static void Draw(SKCanvas canvas, SKSize size, double t, string? deviceName, bool showCaption)
    {
        double w = size.Width, h = size.Height;
        var b = Math.Min(w, h);
        var diag = Math.Sqrt(w * w + h * h);
        var c = new SKPoint((float)(w / 2), (float)(h / 2));

        var fadeIn = Motion.EaseOutCubic(Motion.Progress(t, 0, 0.16));
        var fadeOut = 1 - Motion.EaseInCubic(Motion.Progress(t, 1.62, 1.95));
        var master = fadeIn * fadeOut;
        if (master <= 0.001) return;

        var openP = Motion.EaseInOutCubic(Motion.Progress(t, 0.70, 1.62));
        var fullRadius = diag * 0.5 / Math.Cos(Math.PI / Blades) * 1.04;
        var radius = fullRadius * openP;
        var theta = -Math.PI / 2 + 0.14 * Motion.EaseOutCubic(Motion.Progress(t, 0, 0.7)) + 1.25 * openP;
        var far = diag * 3;

        using var layer = new SKPaint { Color = SKColors.White.A(master) };
        canvas.SaveLayer(layer);

        var vertices = new SKPoint[Blades];
        var dirs = new (double X, double Y)[Blades];
        for (var k = 0; k < Blades; k++)
        {
            var a = theta + 2 * Math.PI * k / Blades;
            vertices[k] = new SKPoint((float)(c.X + radius * Math.Cos(a)), (float)(c.Y + radius * Math.Sin(a)));
            var d = a + Math.PI / Blades + Math.PI / 2;
            dirs[k] = (Math.Cos(d), Math.Sin(d));
        }
        SKPoint P(SKPoint p, (double X, double Y) d, double len) => new((float)(p.X + d.X * len), (float)(p.Y + d.Y * len));

        var shadeDepth = b * 0.38;
        for (var k = 0; k < Blades; k++)
        {
            var v1 = vertices[(k + 1) % Blades];
            var v2 = vertices[(k + 2) % Blades];
            var d1 = dirs[k];
            var d2 = dirs[(k + 1) % Blades];
            using var blade = new SKPath();
            blade.MoveTo(v1);
            blade.LineTo(P(v1, d1, far));
            blade.LineTo(P(v2, d2, far));
            blade.LineTo(v2);
            blade.Close();

            var n = (-d1.Y, d1.X);
            using (var fill = new SKPaint
            {
                IsAntialias = true,
                Shader = SKShader.CreateLinearGradient(v1, P(v1, n, shadeDepth),
                    new[] { Palette.BladeLit.A(0.95), Palette.BladeDark.A(0.95) }, null, SKShaderTileMode.Clamp),
            })
                canvas.DrawPath(blade, fill);

            // Contact shadow on the blade underneath, then a fine specular edge.
            using (var shadow = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 3, Color = SKColors.Black.A(0.45) })
            {
                canvas.Save();
                canvas.Translate((float)(-n.Item1 * 2.0), (float)(-n.Item2 * 2.0));
                canvas.DrawLine(v1, P(v1, d1, far), shadow);
                canvas.Restore();
            }
            var specEnd = P(v1, d1, b * 0.75);
            using (var spec = new SKPaint
            {
                IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.2f,
                Shader = SKShader.CreateLinearGradient(v1, specEnd, new[] { Palette.Cyan.A(0.75), Palette.Cyan.A(0) }, null, SKShaderTileMode.Clamp),
            })
                canvas.DrawLine(v1, specEnd, spec);
        }

        // Aperture rim.
        if (radius > 0.5)
        {
            var rimAlpha = 1 - Motion.Progress(openP, 0.55, 0.95);
            using var rim = new SKPath();
            rim.AddPoly(vertices, close: true);
            using (var glow = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = (float)(b * 0.018), Color = Palette.Cyan.A(0.22 * rimAlpha), BlendMode = SKBlendMode.Plus })
                canvas.DrawPath(rim, glow);
            var r = (float)radius;
            using var edge = new SKPaint
            {
                IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = (float)Math.Max(2, b * 0.003), StrokeJoin = SKStrokeJoin.Round,
                Shader = Palette.AuraShader(new SKPoint(c.X - r, c.Y + r), new SKPoint(c.X + r, c.Y - r)),
            };
            canvas.DrawPath(rim, edge);
        }

        // Emblem: a dark disc with the lock, sitting on the closed iris.
        var pop = Motion.EaseOutBack(Motion.Progress(t, 0.08, 0.48), 2.0);
        var appear = Motion.Progress(t, 0.08, 0.26);
        var leave = Motion.EaseInCubic(Motion.Progress(openP, 0, 0.42));
        var emblemAlpha = appear * (1 - leave);
        if (emblemAlpha > 0.001)
        {
            var emblemScale = (0.62 + 0.38 * pop) * (1 + 0.35 * leave);
            var discR = (float)(b * 0.085 * emblemScale);
            using var emLayer = new SKPaint { Color = SKColors.White.A(emblemAlpha) };
            canvas.SaveLayer(emLayer);
            using (var disc = new SKPaint
            {
                IsAntialias = true,
                Shader = SKShader.CreateRadialGradient(new SKPoint(c.X, c.Y - discR * 0.4f), discR * 1.3f,
                    new[] { new SKColor(18, 26, 46), Palette.Midnight }, null, SKShaderTileMode.Clamp),
            })
                canvas.DrawCircle(c, discR, disc);
            using (var g = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = (float)(b * 0.012), Color = Palette.Cyan.A(0.25), BlendMode = SKBlendMode.Plus })
                canvas.DrawCircle(c, discR, g);
            using (var ring = new SKPaint
            {
                IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = (float)Math.Max(2.5, b * 0.0035),
                Shader = Palette.AuraShader(new SKPoint(c.X - discR, c.Y + discR), new SKPoint(c.X + discR, c.Y - discR)),
            })
                canvas.DrawCircle(c, discR, ring);

            // Click flash when the shackle releases.
            var flash = Motion.EaseOutCubic(Motion.Progress(t, 0.50, 0.98));
            if (flash > 0 && flash < 1)
            {
                var fr = discR * (float)(1 + 0.85 * flash);
                using var fp = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = (float)Math.Max(1.5, b * 0.0025), Color = Palette.Teal.A(0.7 * (1 - flash)), BlendMode = SKBlendMode.Plus };
                canvas.DrawCircle(c, fr, fp);
            }
            var open = Motion.EaseOutBack(Motion.Progress(t, 0.46, 0.68), 2.2);
            LockGlyph.Draw(canvas, new SKPoint(c.X, c.Y - discR * 0.06f), (float)(b * 0.058 * emblemScale), open, 1,
                0.35 + 0.5 * Motion.Progress(t, 0.46, 0.6) * (1 - flash));
            canvas.Restore();
        }
        canvas.Restore(); // master layer

        if (showCaption)
        {
            var rise = (1 - Motion.EaseOutCubic(Motion.Progress(t, 0.55, 0.85))) * b * 0.015;
            Caption.Draw(canvas, new SKPoint(c.X, (float)(c.Y + b * 0.16 + rise)), (float)b, deviceName, CaptionAlpha(t));
        }
    }
}

/// <summary>
/// Hundreds of motes spiral in and settle into an orbiting ring; the lock opens, and the ring bursts
/// into twinkling sparks behind a shockwave (port of <c>StardustRenderer</c>, same random seed).
/// </summary>
public static class Stardust
{
    private struct Mote
    {
        public double Phi, Spawn, Spin, Delay, Travel, Jitter, Burst, BurstSpin, BurstTime, Size, Twinkle, TwinkleSpeed;
        public int Color;
        public bool IsSparkle;
    }

    private const double BurstAt = 1.12;
    private const double OrbitSpeed = 0.85;

    private static readonly Mote[] Motes = Build();

    private static Mote[] Build()
    {
        var rng = new SplitMix64(0xA05E45E0);
        var list = new Mote[440];
        for (var i = 0; i < list.Length; i++)
        {
            var roll = rng.Unit();
            var color = roll < 0.16 ? 3 : roll < 0.45 ? 1 : roll < 0.70 ? 0 : roll < 0.90 ? 2 : 4;
            var burstRoll = rng.Unit();
            list[i] = new Mote
            {
                Phi = rng.Range(0, 2 * Math.PI),
                Spawn = rng.Range(0.55, 1.08),
                Spin = rng.Range(0.7, 1.7),
                Delay = rng.Range(0, 0.30),
                Travel = rng.Range(0.55, 0.78),
                Jitter = rng.Range(-0.012, 0.012),
                Burst = 0.16 + 0.72 * Math.Pow(burstRoll, 1.4),
                BurstSpin = rng.Range(-0.35, 0.35),
                BurstTime = rng.Range(0.75, 1.15),
                Size = rng.Range(0.9, 2.6),
                Color = color,
                Twinkle = rng.Range(0, 2 * Math.PI),
                TwinkleSpeed = rng.Range(14, 28),
                IsSparkle = i % 29 == 0,
            };
        }
        return list;
    }

    private static SKColor ColorOf(int i) => i switch
    {
        0 => Palette.Blue,
        1 => Palette.Cyan,
        2 => Palette.Teal,
        3 => SKColors.White,
        _ => Palette.Violet,
    };

    public static double CaptionAlpha(double t) => Motion.Progress(t, 1.18, 1.42) * (1 - Motion.Progress(t, 1.95, 2.3));

    private static (double R, double A, double Alpha, bool Bursting) State(in Mote m, double t, double ring, double b, double halfDiag)
    {
        var ringR = ring + m.Jitter * b;
        if (t < BurstAt)
        {
            var u = Motion.Clamp((t - m.Delay) / m.Travel);
            var r = Motion.Lerp(m.Spawn * halfDiag, ringR, Motion.EaseInOutCubic(u));
            var a = m.Phi + m.Spin * Motion.EaseOutCubic(u) + OrbitSpeed * Math.Max(0, t - m.Delay);
            var alpha = t < m.Delay ? 0 : Motion.Smoothstep(u / 0.3);
            return (r, a, alpha, false);
        }
        var a0 = m.Phi + m.Spin + OrbitSpeed * (BurstAt - m.Delay);
        var q = Motion.Clamp((t - BurstAt) / m.BurstTime);
        var rr = ringR + m.Burst * b * Motion.EaseOutExpo(q);
        var aa = a0 + m.BurstSpin * Motion.EaseOutCubic(q);
        var tw = 0.55 + 0.45 * Math.Sin(m.TwinkleSpeed * t + m.Twinkle);
        var al = Math.Pow(1 - q, 1.6) * Motion.Lerp(1, tw, Motion.Progress(q, 0.05, 0.3));
        return (rr, aa, al, true);
    }

    public static void Draw(SKCanvas canvas, SKSize size, double t, string? deviceName, bool showCaption)
    {
        double w = size.Width, h = size.Height;
        var b = Math.Min(w, h);
        var halfDiag = Math.Sqrt(w * w + h * h) / 2;
        var c = new SKPoint((float)(w / 2), (float)(h / 2));
        var ring = b * 0.105;
        var scale = Math.Max(0.55, b / 900);

        var veil = Motion.Smoothstep(Motion.Progress(t, 0, 0.35)) * (1 - Motion.Smoothstep(Motion.Progress(t, 1.45, 2.2)));
        if (veil > 0.001)
        {
            using var vp = new SKPaint
            {
                Shader = SKShader.CreateRadialGradient(c, (float)(b * 0.75),
                    new[] { Palette.Midnight.A(0.62 * veil), Palette.Midnight.A(0) }, null, SKShaderTileMode.Clamp),
            };
            canvas.DrawRect(new SKRect(0, 0, (float)w, (float)h), vp);
        }

        // Ring of light while the motes orbit.
        var gather = Motion.Smoothstep(Motion.Progress(t, 0.62, 1.0)) * (1 - Motion.Progress(t, BurstAt, BurstAt + 0.18));
        if (gather > 0.001)
        {
            using var g1 = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = (float)(b * 0.035), Color = Palette.Cyan.A(0.16 * gather), BlendMode = SKBlendMode.Plus };
            using var g2 = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = (float)Math.Max(1.5, b * 0.003), Color = Palette.Cyan.A(0.55 * gather), BlendMode = SKBlendMode.Plus };
            canvas.DrawCircle(c, (float)ring, g1);
            canvas.DrawCircle(c, (float)ring, g2);
        }

        // Core flash and shockwave at the burst.
        var flash = Motion.EaseOutCubic(Motion.Progress(t, BurstAt - 0.04, BurstAt + 0.5));
        if (flash > 0 && flash < 1)
        {
            var fr = (float)(b * 0.2 * (0.55 + 0.9 * flash));
            using var fp = new SKPaint
            {
                BlendMode = SKBlendMode.Plus,
                Shader = SKShader.CreateRadialGradient(c, fr,
                    new[] { SKColors.White.A(0.75 * (1 - flash)), Palette.Cyan.A(0.35 * (1 - flash)), Palette.Blue.A(0) },
                    new[] { 0f, 0.35f, 1f }, SKShaderTileMode.Clamp),
            };
            canvas.DrawCircle(c, fr, fp);
        }
        foreach (var (lag, tint, strength) in new[] { (0.0, Palette.Cyan, 0.75), (0.07, Palette.Teal, 0.4) })
        {
            var s = Motion.Progress(t, BurstAt + lag, BurstAt + lag + 0.85);
            if (s <= 0 || s >= 1) continue;
            var e = Motion.EaseOutCubic(s);
            var r = (float)(ring + b * 0.62 * e);
            using var sw = new SKPaint
            {
                IsAntialias = true, Style = SKPaintStyle.Stroke, BlendMode = SKBlendMode.Plus,
                StrokeWidth = (float)Motion.Lerp(b * 0.007, b * 0.001, e), Color = tint.A(strength * Math.Pow(1 - s, 1.3)),
            };
            canvas.DrawCircle(c, r, sw);
        }

        // Motes: a short streak behind each one, then a bright head.
        using var streakPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round, BlendMode = SKBlendMode.Plus };
        using var haloPaint = new SKPaint { IsAntialias = true, BlendMode = SKBlendMode.Plus };
        using var starPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round, BlendMode = SKBlendMode.Plus };
        foreach (var m in Motes)
        {
            var now = State(m, t, ring, b, halfDiag);
            if (now.Alpha <= 0.01) continue;
            var before = State(m, t - 0.03, ring, b, halfDiag);
            var p = new SKPoint((float)(c.X + now.R * Math.Cos(now.A)), (float)(c.Y + now.R * Math.Sin(now.A)));
            var q = new SKPoint((float)(c.X + before.R * Math.Cos(before.A)), (float)(c.Y + before.R * Math.Sin(before.A)));
            var sizeNow = m.Size * scale * (now.Bursting ? Motion.Lerp(1, 0.6, Motion.Progress(t, BurstAt, BurstAt + 1)) : 1);
            var tint = ColorOf(m.Color);

            double dx = p.X - q.X, dy = p.Y - q.Y;
            var length = Math.Sqrt(dx * dx + dy * dy);
            var maxLength = sizeNow * 11;
            if (length > maxLength) q = new SKPoint((float)(p.X - dx / length * maxLength), (float)(p.Y - dy / length * maxLength));
            if (length > 0.5)
            {
                streakPaint.StrokeWidth = (float)sizeNow;
                streakPaint.Shader = SKShader.CreateLinearGradient(q, p, new[] { tint.A(0), tint.A(0.7 * now.Alpha) }, null, SKShaderTileMode.Clamp);
                canvas.DrawLine(q, p, streakPaint);
                streakPaint.Shader?.Dispose();
            }
            var halo = (float)(sizeNow * 2.6);
            haloPaint.Shader = SKShader.CreateRadialGradient(p, halo, new[] { tint.A(0.9 * now.Alpha), tint.A(0) }, null, SKShaderTileMode.Clamp);
            canvas.DrawCircle(p, halo, haloPaint);
            haloPaint.Shader?.Dispose();

            if (m.IsSparkle && now.Bursting)
            {
                var arm = (float)(sizeNow * 5.5 * (0.6 + 0.4 * Math.Sin(m.TwinkleSpeed * 0.6 * t + m.Twinkle)));
                starPaint.StrokeWidth = (float)Math.Max(0.8, sizeNow * 0.45);
                starPaint.Color = SKColors.White.A(0.85 * now.Alpha);
                canvas.DrawLine(p.X - arm, p.Y, p.X + arm, p.Y, starPaint);
                canvas.DrawLine(p.X, p.Y - arm, p.X, p.Y + arm, starPaint);
            }
        }

        // The lock at the center of the ring.
        var appear = Motion.Progress(t, 0.68, 0.92);
        var leave = Motion.Smoothstep(Motion.Progress(t, 1.5, 1.95));
        var lockAlpha = appear * (1 - leave);
        if (lockAlpha > 0.001)
        {
            var pop = Motion.EaseOutBack(Motion.Progress(t, 0.68, 1.0), 1.8);
            var lockScale = (0.78 + 0.22 * pop) * (1 + 0.08 * leave);
            var drift = -b * 0.025 * Motion.EaseInCubic(Motion.Progress(t, 1.4, 1.95));
            LockGlyph.Draw(canvas, new SKPoint(c.X, (float)(c.Y + drift)), (float)(b * 0.055 * lockScale),
                Motion.EaseOutBack(Motion.Progress(t, 0.98, 1.2), 2.2), lockAlpha,
                0.45 + 0.55 * (1 - flash) * Motion.Progress(t, 0.98, 1.1));
        }

        if (showCaption)
        {
            var rise = (1 - Motion.EaseOutCubic(Motion.Progress(t, 1.18, 1.5))) * b * 0.015;
            Caption.Draw(canvas, new SKPoint(c.X, (float)(c.Y + b * 0.17 + rise)), (float)b, deviceName, CaptionAlpha(t));
        }
    }
}

/// <summary>Deterministic random numbers so every frame and every display agree on the motes.</summary>
public struct SplitMix64
{
    private ulong _state;
    public SplitMix64(ulong seed) => _state = seed;

    public ulong Next()
    {
        _state += 0x9E3779B97F4A7C15;
        var z = _state;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EB;
        return z ^ (z >> 31);
    }

    public double Unit() => (Next() >> 11) / (double)(1UL << 53);
    public double Range(double lo, double hi) => lo + (hi - lo) * Unit();
}

/// <summary>The AuraSense emblem: dark squircle, orbit ring and the upper-right eclipse crescent.</summary>
public static class Logo
{
    public static void Draw(SKCanvas canvas, float size, bool background = true)
    {
        if (background)
        {
            using var bg = new SKPaint
            {
                IsAntialias = true,
                Shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(size, size),
                    new[] { new SKColor(3, 5, 13), new SKColor(5, 13, 31), new SKColor(3, 3, 8) }, null, SKShaderTileMode.Clamp),
            };
            canvas.DrawRoundRect(new SKRoundRect(new SKRect(0, 0, size, size), size * 0.24f), bg);
        }
        var c = new SKPoint(size / 2, size / 2);
        var ringR = size * 0.40f - Math.Max(size * 0.038f, 1.4f) / 2;
        using (var ring = new SKPaint
        {
            IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = Math.Max(size * 0.038f, 1.4f),
            Shader = Palette.AuraShader(new SKPoint(c.X - ringR, c.Y + ringR), new SKPoint(c.X + ringR, c.Y - ringR)),
        })
            canvas.DrawCircle(c, ringR, ring);

        var sunR = size * 0.24f;
        var moonR = sunR * 0.95f;
        using var sun = new SKPath();
        sun.AddCircle(c.X, c.Y, sunR);
        using var moon = new SKPath();
        moon.AddCircle(c.X - sunR * 0.085f, c.Y + sunR * 0.115f, moonR);
        using var crescent = sun.Op(moon, SKPathOp.Difference);
        using var cp = new SKPaint
        {
            IsAntialias = true,
            Shader = SKShader.CreateLinearGradient(new SKPoint(c.X - sunR, c.Y + sunR * 0.3f), new SKPoint(c.X + sunR * 0.7f, c.Y - sunR * 0.8f),
                new[] { new SKColor(36, 117, 255), new SKColor(140, 240, 255), SKColors.White }, null, SKShaderTileMode.Clamp),
        };
        if (crescent is not null) canvas.DrawPath(crescent, cp);
    }
}
