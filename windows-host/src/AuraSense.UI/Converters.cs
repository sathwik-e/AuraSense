using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;
using AuraSense.Core;
using AuraSense.UI.ViewModels;

namespace AuraSense.UI;

public static class Converters
{
    public static readonly IValueConverter PageIs = new FuncValueConverter<Page, object?, bool>((page, p) => p is Page target && page == target);

    private static readonly IBrush Ok = new SolidColorBrush(Color.FromRgb(0x6C, 0xCB, 0x5F));
    private static readonly IBrush Attention = new SolidColorBrush(Color.FromRgb(0xFC, 0xA1, 0x3C));
    private static readonly IBrush Error = new SolidColorBrush(Color.FromRgb(0xFF, 0x99, 0xA4));

    /// <summary>true → green dot, false → orange dot.</summary>
    public static readonly IValueConverter OkBrush = new FuncValueConverter<bool, IBrush>(ok => ok ? Ok : Attention);
    /// <summary>true (error) → soft red text, false → green text.</summary>
    public static readonly IValueConverter ErrorBrush = new FuncValueConverter<bool, IBrush>(isError => isError ? Error : Ok);
    public static readonly IValueConverter Not = new FuncValueConverter<bool, bool>(b => !b);
    public static readonly IValueConverter NotEmpty = new FuncValueConverter<string?, bool>(s => !string.IsNullOrEmpty(s));
    public static readonly IValueConverter EventIcon = new FuncValueConverter<EventKind, string>(k => k switch
    {
        EventKind.Unlocked => Icons.Unlock,
        EventKind.Locked => Icons.Lock,
        EventKind.GraceStarted => Icons.Timer,
        EventKind.GraceCancelled => Icons.ArrowLeft,
        EventKind.DeviceBound => Icons.Link,
        EventKind.Permission => Icons.ShieldLock,
        EventKind.SystemState => Icons.Desktop,
        _ => Icons.Pulse,
    });

    private static readonly IBrush Dim = new SolidColorBrush(Color.FromArgb(0xB3, 0xFF, 0xFF, 0xFF));
    public static readonly IValueConverter EventBrush = new FuncValueConverter<EventKind, IBrush>(k =>
        k == EventKind.GraceStarted ? Attention : k == EventKind.Permission ? Error : Dim);

    public static readonly IValueConverter OkIcon = new FuncValueConverter<bool, string>(ok => ok ? Icons.Check : Icons.Warning);
}
