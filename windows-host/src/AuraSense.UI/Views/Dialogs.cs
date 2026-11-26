using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using AuraSense.Core;

namespace AuraSense.UI.Views;

/// <summary>Small Windows 11-style message dialog.</summary>
public sealed class MessageWindow : Window
{
    private bool _result;

    private MessageWindow(string title, string message, string primary, string? secondary)
    {
        Title = title;
        Width = 460;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Background = new SolidColorBrush(Color.FromRgb(0x2B, 0x2B, 0x2B));

        var ok = new Button { Content = primary, Classes = { "accent" }, MinWidth = 110, HorizontalContentAlignment = HorizontalAlignment.Center };
        ok.Click += (_, _) => { _result = true; Close(); };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(ok);
        if (secondary is not null)
        {
            var cancel = new Button { Content = secondary, MinWidth = 110, HorizontalContentAlignment = HorizontalAlignment.Center };
            cancel.Click += (_, _) => Close();
            buttons.Children.Add(cancel);
        }

        Content = new StackPanel
        {
            Children =
            {
                new StackPanel
                {
                    Margin = new Thickness(24, 24, 24, 20),
                    Spacing = 10,
                    Children =
                    {
                        new TextBlock { Text = title, FontSize = 18, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                        new TextBlock { Text = message, FontSize = 13, TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.FromArgb(0xD0, 0xFF, 0xFF, 0xFF)) },
                    },
                },
                new Border { Background = new SolidColorBrush(Color.FromRgb(0x20, 0x20, 0x20)), Padding = new Thickness(24, 16), Child = buttons },
            },
        };
    }

    public static async Task<bool> ShowAsync(Window owner, string title, string message, string primary, string? secondary)
    {
        var w = new MessageWindow(title, message, primary, secondary);
        await w.ShowDialog(owner);
        return w._result;
    }
}

/// <summary>
/// Hardened password panel shown before protected actions (port of <c>MacPasswordAuthorizer</c>).
/// The password must be typed key by key: paste, drag-and-drop and multi-character insertion are
/// refused, and nothing in AuraSense can fill this field (it never injects keystrokes on Windows).
/// Windows verifies the password through the AuraSense service; after 5 failures it locks for 30 s.
/// Locking the PC cancels the prompt.
/// </summary>
public sealed class PasswordPromptWindow : Window
{
    private readonly TextBox _box;
    private readonly TextBlock _error;
    private readonly Button _confirm;
    private readonly IAuraHost _host;
    private readonly ProximityEngine _engine;
    private string? _verified;

    private PasswordPromptWindow(ProtectedAction action, IAuraHost host, ProximityEngine engine)
    {
        _host = host;
        _engine = engine;
        Title = action.Title;
        Width = 440;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Topmost = true;
        Background = new SolidColorBrush(Color.FromRgb(0x2B, 0x2B, 0x2B));

        _box = new TextBox { PasswordChar = '●', Watermark = "Windows account password", RevealPassword = false };
        _box.ContextFlyout = null;
        _box.ContextMenu = null;
        _box.AddHandler(TextInputEvent, OnTextInput, RoutingStrategies.Tunnel);
        _box.PastingFromClipboard += (_, e) => { e.Handled = true; Reject(); };
        DragDrop.SetAllowDrop(_box, false);
        _box.KeyDown += (_, e) => { if (e.Key == Key.Enter) _ = SubmitAsync(); };

        _error = new TextBlock { FontSize = 12, Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x99, 0xA4)), TextWrapping = TextWrapping.Wrap, IsVisible = false };
        _confirm = new Button { Content = action.ConfirmLabel, Classes = { "accent" }, MinWidth = 120, HorizontalContentAlignment = HorizontalAlignment.Center };
        _confirm.Click += async (_, _) => await SubmitAsync();
        var cancel = new Button { Content = "Cancel", MinWidth = 110, HorizontalContentAlignment = HorizontalAlignment.Center };
        cancel.Click += (_, _) => Close();

        Content = new StackPanel
        {
            Children =
            {
                new StackPanel
                {
                    Margin = new Thickness(24, 24, 24, 18),
                    Spacing = 10,
                    Children =
                    {
                        new TextBlock { Text = action.Title, FontSize = 18, FontWeight = FontWeight.SemiBold },
                        new TextBlock { Text = action.Explanation, FontSize = 13, TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.FromArgb(0xD0, 0xFF, 0xFF, 0xFF)) },
                        new TextBlock { Text = "Type your Windows account password. AuraSense can't fill it in for you, and pasting is disabled.", FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.FromArgb(0x90, 0xFF, 0xFF, 0xFF)) },
                        _box,
                        _error,
                    },
                },
                new Border
                {
                    Background = new SolidColorBrush(Color.FromRgb(0x20, 0x20, 0x20)),
                    Padding = new Thickness(24, 16),
                    Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { _confirm, cancel } },
                },
            },
        };
        Opened += (_, _) => _box.Focus();
        _engine.PropertyChanged += OnEngineChanged;
        Closed += (_, _) => _engine.PropertyChanged -= OnEngineChanged;
    }

    private void OnEngineChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        // A prompt left open behind the lock screen is pointless; treat locking as Cancel.
        if (e.PropertyName == nameof(ProximityEngine.ProximityState) && _engine.ProximityState.Kind == ProximityKind.LockedOutOfRange)
            Dispatcher.UIThread.Post(Close);
    }

    private void OnTextInput(object? sender, TextInputEventArgs e)
    {
        if (e.Text is { Length: > 1 }) { e.Handled = true; Reject(); }
    }

    private void Reject()
    {
        _error.Text = "Type the password key by key; pasting is turned off here.";
        _error.IsVisible = true;
    }

    private async Task SubmitAsync()
    {
        var candidate = _box.Text ?? "";
        if (candidate.Length == 0)
        {
            _error.Text = "Type your Windows account password.";
            _error.IsVisible = true;
            return;
        }
        _confirm.IsEnabled = false;
        _error.IsVisible = false;
        var err = await _host.VerifyPasswordAsync(candidate);
        _confirm.IsEnabled = true;
        _box.Text = "";
        if (err is null)
        {
            _verified = candidate;
            Close();
            return;
        }
        _error.Text = err;
        _error.IsVisible = true;
        _box.Focus();
    }

    public static async Task<string?> ShowAsync(Window owner, ProtectedAction action, IAuraHost host, ProximityEngine engine)
    {
        var w = new PasswordPromptWindow(action, host, engine);
        await w.ShowDialog(owner);
        return w._verified;
    }
}
