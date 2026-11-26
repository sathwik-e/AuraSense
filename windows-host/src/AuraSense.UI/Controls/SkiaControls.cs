using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using AuraSense.Core;
using AuraSense.UI.Rendering;
using SkiaSharp;

namespace AuraSense.UI.Controls;

/// <summary>Draws with SkiaSharp directly into Avalonia's render pass.</summary>
public abstract class SkiaControl : Control
{
    private sealed class DrawOp : ICustomDrawOperation
    {
        private readonly Action<SKCanvas, SKSize> _draw;
        public DrawOp(Rect bounds, Action<SKCanvas, SKSize> draw) { Bounds = bounds; _draw = draw; }
        public Rect Bounds { get; }
        public void Dispose() { }
        public bool Equals(ICustomDrawOperation? other) => false;
        public bool HitTest(Point p) => false;

        public void Render(ImmediateDrawingContext context)
        {
            var lease = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (lease is null) return;
            using var api = lease.Lease();
            var canvas = api.SkCanvas;
            canvas.Save();
            _draw(canvas, new SKSize((float)Bounds.Width, (float)Bounds.Height));
            canvas.Restore();
        }
    }

    public override void Render(DrawingContext context)
    {
        var b = new Rect(Bounds.Size);
        context.Custom(new DrawOp(b, Draw));
    }

    protected abstract void Draw(SKCanvas canvas, SKSize size);
}

/// <summary>The AuraSense emblem.</summary>
public sealed class LogoControl : SkiaControl
{
    protected override void Draw(SKCanvas canvas, SKSize size)
    {
        var s = Math.Min(size.Width, size.Height);
        canvas.Translate((size.Width - s) / 2, (size.Height - s) / 2);
        Logo.Draw(canvas, s);
    }
}

/// <summary>Plays an unlock animation. Loops when <see cref="Loop"/> is set (the picker tiles).</summary>
public sealed class SceneControl : SkiaControl
{
    public static readonly StyledProperty<UnlockAnimationStyle> StyleKindProperty =
        AvaloniaProperty.Register<SceneControl, UnlockAnimationStyle>(nameof(StyleKind));
    public static readonly StyledProperty<bool> IsPlayingProperty =
        AvaloniaProperty.Register<SceneControl, bool>(nameof(IsPlaying));

    public UnlockAnimationStyle StyleKind { get => GetValue(StyleKindProperty); set => SetValue(StyleKindProperty, value); }
    public bool IsPlaying { get => GetValue(IsPlayingProperty); set => SetValue(IsPlayingProperty, value); }
    public bool Loop { get; set; }
    public bool ShowCaption { get; set; }
    public bool ReduceMotion { get; set; }
    public string? DeviceName { get; set; }
    /// <summary>Time shown while not playing (a representative still).</summary>
    public double StillTime { get; set; } = 1.0;
    public event Action? Finished;

    private DateTime _start = DateTime.UtcNow;
    private bool _finished;

    static SceneControl()
    {
        AffectsRender<SceneControl>(StyleKindProperty, IsPlayingProperty);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsPlayingProperty && IsPlaying)
        {
            _start = DateTime.UtcNow;
            _finished = false;
            RequestFrame();
        }
    }

    public void Restart()
    {
        _start = DateTime.UtcNow;
        _finished = false;
        IsPlaying = true;
        RequestFrame();
    }

    private void RequestFrame() => TopLevel.GetTopLevel(this)?.RequestAnimationFrame(_ => InvalidateVisual());

    protected override void Draw(SKCanvas canvas, SKSize size)
    {
        var duration = StyleKind.Duration();
        double t;
        if (IsPlaying)
        {
            t = (DateTime.UtcNow - _start).TotalSeconds;
            if (t > duration + 0.05)
            {
                if (Loop) { _start = DateTime.UtcNow.AddSeconds(-0.0); t = 0; }
                else if (!_finished) { _finished = true; Avalonia.Threading.Dispatcher.UIThread.Post(() => Finished?.Invoke()); }
            }
            if (!_finished) RequestFrame();
        }
        else
        {
            t = StillTime;
        }
        SceneRenderer.Draw(canvas, StyleKind, size, t, DeviceName, ShowCaption, ReduceMotion);
    }
}

/// <summary>Horizontal meter from weak (-100 dBm) to strong (-35 dBm) with lock and unlock marks.</summary>
public sealed class SignalMeter : Control
{
    public static readonly StyledProperty<double> RssiProperty = AvaloniaProperty.Register<SignalMeter, double>(nameof(Rssi), -100);
    public static readonly StyledProperty<double> UnlockProperty = AvaloniaProperty.Register<SignalMeter, double>(nameof(Unlock), -62);
    public static readonly StyledProperty<double> LockProperty = AvaloniaProperty.Register<SignalMeter, double>(nameof(Lock), -76);
    public static readonly StyledProperty<IBrush?> TintProperty = AvaloniaProperty.Register<SignalMeter, IBrush?>(nameof(Tint));

    public double Rssi { get => GetValue(RssiProperty); set => SetValue(RssiProperty, value); }
    public double Unlock { get => GetValue(UnlockProperty); set => SetValue(UnlockProperty, value); }
    public double Lock { get => GetValue(LockProperty); set => SetValue(LockProperty, value); }
    public IBrush? Tint { get => GetValue(TintProperty); set => SetValue(TintProperty, value); }

    static SignalMeter() => AffectsRender<SignalMeter>(RssiProperty, UnlockProperty, LockProperty, TintProperty);

    private static double Fraction(double v) => Math.Clamp((v + 100.0) / 65.0, 0, 1);

    protected override Size MeasureOverride(Size availableSize) => new(0, 16);

    public override void Render(DrawingContext context)
    {
        var w = Bounds.Width;
        var y = 4.0;
        context.DrawRectangle(new SolidColorBrush(Color.FromArgb(28, 255, 255, 255)), null, new RoundedRect(new Rect(0, y, w, 8), 4));
        var fill = Math.Max(w * Fraction(Rssi), 8);
        context.DrawRectangle(Tint ?? Brushes.White, null, new RoundedRect(new Rect(0, y, fill, 8), 4));
        context.DrawRectangle(new SolidColorBrush(Color.FromArgb(220, 255, 99, 99)), null, new Rect(w * Fraction(Lock) - 1, 1, 2, 14));
        context.DrawRectangle(new SolidColorBrush(Color.FromArgb(220, 108, 203, 95)), null, new Rect(w * Fraction(Unlock) - 1, 1, 2, 14));
    }
}

/// <summary>Four signal bars.</summary>
public sealed class SignalBars : Control
{
    public static readonly StyledProperty<int> BarsProperty = AvaloniaProperty.Register<SignalBars, int>(nameof(Bars), 1);
    public static readonly StyledProperty<IBrush?> TintProperty = AvaloniaProperty.Register<SignalBars, IBrush?>(nameof(Tint));
    public int Bars { get => GetValue(BarsProperty); set => SetValue(BarsProperty, value); }
    public IBrush? Tint { get => GetValue(TintProperty); set => SetValue(TintProperty, value); }

    static SignalBars() => AffectsRender<SignalBars>(BarsProperty, TintProperty);

    protected override Size MeasureOverride(Size availableSize) => new(25, 18);

    public override void Render(DrawingContext context)
    {
        var off = new SolidColorBrush(Color.FromArgb(60, 255, 255, 255));
        for (var i = 1; i <= 4; i++)
        {
            var h = 4 + i * 3;
            var rect = new Rect((i - 1) * 7, 18 - h, 4, h);
            context.DrawRectangle(i <= Math.Clamp(Bars, 1, 4) ? Tint ?? Brushes.White : off, null, new RoundedRect(rect, 1.5));
        }
    }
}

/// <summary>QR code bitmaps for the phone pairing link (black on white, as phone cameras need).</summary>
public static class QrImage
{
    private static string? _cachedText;
    private static Bitmap? _cached;

    public static Bitmap? For(string text)
    {
        if (_cachedText == text && _cached is not null) return _cached;
        try
        {
            using var gen = new QRCoder.QRCodeGenerator();
            using var data = gen.CreateQrCode(text, QRCoder.QRCodeGenerator.ECCLevel.M);
            var png = new QRCoder.PngByteQRCode(data).GetGraphic(8);
            _cached = new Bitmap(new MemoryStream(png));
            _cachedText = text;
            return _cached;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
